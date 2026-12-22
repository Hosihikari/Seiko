namespace Seiko;

public static class Urls
{
    public static bool TryGetHttp(string? value, out Uri? uri)
    {
        if (
            Uri.TryCreate(value, UriKind.Absolute, out var parsed)
            && (parsed.Scheme == Uri.UriSchemeHttp || parsed.Scheme == Uri.UriSchemeHttps)
            && !string.IsNullOrWhiteSpace(parsed.Host)
        )
        {
            uri = parsed;
            return true;
        }

        uri = null;
        return false;
    }

    // Text that already contains addresses: redact every http(s) URL in place,
    // then any remaining whitespace-delimited token that carries userinfo so a
    // malformed address next to a normal URL cannot keep its credentials.
    public static string RedactText(string text)
    {
        var start = 0;
        var builder = new System.Text.StringBuilder();
        while (true)
        {
            var index = FindNextHttp(text, start);
            if (index < 0)
            {
                AppendProse(builder, text.AsSpan(start));
                return builder.ToString();
            }

            AppendProse(builder, text.AsSpan(start, index - start));
            var end = index;
            var quoted = index > 0 && text[index - 1] is '\'' or '"';
            if (quoted)
            {
                end = FindQuotedUrlEnd(text, index, text[index - 1]);
            }
            else
            {
                while (end < text.Length && IsUriChar(text[end]))
                {
                    end++;
                }

                end = ExtendUrlSpan(text, index, end);
            }

            var candidate = TrimTrailing(text[index..end], out var trimmed);
            builder.Append(RedactAddress(candidate));
            builder.Append(trimmed);
            start = end;
        }
    }

    private static int FindNextHttp(string text, int start)
    {
        var best = -1;
        foreach (var marker in (string[])["http://", "https://", "http:/", "https:/", "http//", "https//"])
        {
            var found = text.IndexOf(marker, start, StringComparison.OrdinalIgnoreCase);
            if (found >= 0 && (best < 0 || found < best))
            {
                best = found;
            }
        }

        return best;
    }

    // A quoted address may contain the same quote character in its query
    // value. A quote only closes the span when the following text can start
    // prose; a quote followed by more URL text belongs to the address.
    private static int FindQuotedUrlEnd(string text, int start, char quote)
    {
        var index = start;
        var last = -1;
        while (index < text.Length)
        {
            var newline = text.IndexOfAny(['\r', '\n'], index);
            var lineEnd = newline < 0 ? text.Length : newline;
            if (index >= lineEnd)
            {
                return last >= start ? last : lineEnd;
            }

            var found = text.IndexOf(quote, index, lineEnd - index);
            if (found < 0)
            {
                return last >= start ? last : lineEnd;
            }

            last = found;
            var after = found + 1;
            if (
                after >= text.Length
                || char.IsWhiteSpace(text[after])
                || text[after] is '.' or ',' or ';' or ':' or ')' or ']' or '}'
            )
            {
                return found;
            }

            index = after;
        }

        return last >= start ? last : text.Length;
    }

    // A valid address may contain spaces in its path or query. Once a query
    // or fragment is present, plain trailing tokens remain inside the span so
    // the query tail cannot escape into prose.
    private static int ExtendUrlSpan(string text, int start, int end)
    {
        var spanEnd = end;
        if (spanEnd == start)
        {
            return end;
        }

        if (text[spanEnd - 1] is ')' or ']' or '}' or ',' or ';')
        {
            return spanEnd;
        }

        var inQueryOrFragment = text.AsSpan(start, spanEnd - start).ContainsAny('?', '#');
        while (spanEnd < text.Length && text[spanEnd] is ' ' or '\t')
        {
            var tokenStart = spanEnd;
            while (tokenStart < text.Length && text[tokenStart] is ' ' or '\t')
            {
                tokenStart++;
            }

            if (tokenStart == spanEnd || tokenStart >= text.Length)
            {
                break;
            }

            var tokenEnd = tokenStart;
            while (tokenEnd < text.Length && IsUriChar(text[tokenEnd]))
            {
                tokenEnd++;
            }

            var token = text.AsSpan(tokenStart, tokenEnd - tokenStart);
            if (
                token.Length == 0
                || (!inQueryOrFragment && !LooksLikeUrlContinuation(token))
                || (
                    !inQueryOrFragment
                    && token[0] == '/'
                    && TokenHasUserInfo(token.ToString())
                )
            )
            {
                break;
            }

            spanEnd = tokenEnd;
            if (token.ContainsAny('?', '#'))
            {
                inQueryOrFragment = true;
            }
        }

        return spanEnd;
    }

    private static bool LooksLikeUrlContinuation(ReadOnlySpan<char> token)
    {
        foreach (var value in token)
        {
            if ("/\\?#@=%{}|".Contains(value, StringComparison.Ordinal))
            {
                return true;
            }
        }

        return false;
    }

    private static void AppendProse(System.Text.StringBuilder builder, ReadOnlySpan<char> text)
    {
        var tokens = new List<(int Start, int End)>();
        var index = 0;
        while (index < text.Length)
        {
            if (char.IsWhiteSpace(text[index]))
            {
                index++;
                continue;
            }

            var start = index;
            while (index < text.Length && !char.IsWhiteSpace(text[index]))
            {
                index++;
            }

            tokens.Add((start, index));
        }

        var cursor = 0;
        var tokenIndex = 0;
        while (tokenIndex < tokens.Count)
        {
            var (start, end) = tokens[tokenIndex];
            builder.Append(text[cursor..start]);
            var token = text[start..end].ToString();
            if (
                !token.Contains('@', StringComparison.Ordinal)
                && token.Contains(':', StringComparison.Ordinal)
                && tokenIndex + 1 < tokens.Count
            )
            {
                var (nextStart, nextEnd) = tokens[tokenIndex + 1];
                var between = text[end..nextStart];
                var next = text[nextStart..nextEnd].ToString();
                if (
                    between.Length > 0
                    && !between.ContainsAny('\r', '\n')
                    && next.Contains('@', StringComparison.Ordinal)
                    && !TokenHasUserInfo(next)
                )
                {
                    builder.Append(RedactAddress(text[start..nextEnd].ToString()));
                    cursor = nextEnd;
                    tokenIndex += 2;
                    continue;
                }
            }

            builder.Append(
                token.Contains('@', StringComparison.Ordinal)
                    ? RedactAddress(token)
                    : token
            );
            cursor = end;
            tokenIndex++;
        }

        builder.Append(text[cursor..]);
    }

    // Everything that can appear inside a URL. A quote is kept in the span:
    // it may sit in userinfo or a query, and a quote that merely surrounds the
    // URL is removed again by TrimTrailing. Non-ASCII is allowed because a raw
    // IRI can carry Unicode userinfo or query text; stopping there would leave
    // the secret tail outside the redacted span. A JSON escape (`\uXXXX`) is
    // also accepted so already-serialized text stays one span.
    private static bool IsUriChar(char value) =>
        !char.IsWhiteSpace(value)
        && value is not ('<' or '>')
        && (
            char.IsAsciiLetterOrDigit(value)
            || !char.IsAscii(value)
            || "-._~:/?#[]@!$&'()*+,;=%\\'\"{}|".Contains(value, StringComparison.Ordinal)
        );

    // Sentence punctuation commonly follows a URL. Only characters that are
    // rarely meaningful at the very end of a URL are trimmed, and never from
    // the inside of a bracket pair or a percent escape.
    private static string TrimTrailing(string candidate, out string trimmed)
    {
        var end = candidate.Length;
        while (end > 0 && candidate[end - 1] is '.' or ',' or ';' or ':' or '\'' or '"')
        {
            end--;
        }

        if (
            end > 0
            && candidate[end - 1] == ')'
            && candidate.Count(c => c == '(') < candidate.Count(c => c == ')')
        )
        {
            end--;
        }

        if (
            end > 0
            && candidate[end - 1] == ']'
            && candidate.Count(c => c == '[') < candidate.Count(c => c == ']')
        )
        {
            end--;
        }

        trimmed = candidate[end..];
        return candidate[..end];
    }

    // Last resort for an address the parser rejected: drop query, fragment and
    // userinfo textually so credentials are gone even when malformed scheme
    // separators defeat the URI parser. The credential region extends across
    // any number of separator segments and may contain whitespace; a leading
    // scheme or drive prefix is kept, as are path segments before the
    // credential-bearing segment.
    private static string StripTextually(string candidate)
    {
        var cut = candidate.IndexOfAny(['?', '#']);
        var visible = cut < 0 ? candidate : candidate[..cut];
        var search = 0;
        while (true)
        {
            var at = visible.IndexOf('@', search);
            if (at < 0)
            {
                return visible;
            }

            var start = FindCredentialStart(visible, at);
            visible = visible[..start] + visible[(at + 1)..];
            search = start;
        }
    }

    private static int FindCredentialStart(string visible, int at)
    {
        var fallback = -1;
        var earliestColon = -1;
        var segmentEnd = at;
        while (true)
        {
            var segmentStart = segmentEnd;
            while (segmentStart > 0 && !IsSeparator(visible[segmentStart - 1]))
            {
                segmentStart--;
            }

            if (segmentStart < segmentEnd)
            {
                if (fallback < 0)
                {
                    fallback = segmentStart;
                }

                var segment = visible.AsSpan(segmentStart, segmentEnd - segmentStart);
                if (
                    segment.Contains(':')
                    && !IsPrefixAtStart(visible, segmentStart, segmentEnd)
                )
                {
                    earliestColon = segmentStart;
                }
            }

            if (segmentStart == 0)
            {
                break;
            }

            var previousEnd = segmentStart;
            while (previousEnd > 0 && IsSeparator(visible[previousEnd - 1]))
            {
                previousEnd--;
            }

            if (previousEnd == 0)
            {
                break;
            }

            segmentEnd = previousEnd;
        }

        return earliestColon >= 0 ? earliestColon : (fallback >= 0 ? fallback : at);
    }

    private static bool IsSeparator(char value) => value is '/' or '\\';

    private static bool IsPrefixAtStart(string visible, int start, int end)
    {
        if (start != 0 || end == 0)
        {
            return false;
        }

        var segment = visible.AsSpan(0, end);
        if (segment[^1] != ':')
        {
            return false;
        }

        var prefix = segment[..^1];
        return (prefix.Length == 1 && char.IsAsciiLetter(prefix[0])) || IsScheme(prefix);
    }

    // One classification and one redaction path for every address output:
    // validation errors, status locations/problems, local source display,
    // logs, MCP results and audited arguments.
    public static string RedactAddress(string value)
    {
        var trimmed = value.Trim();
        if (TryRedactHttp(trimmed, out var redacted))
        {
            return redacted;
        }

        if (trimmed.StartsWith("file:", StringComparison.OrdinalIgnoreCase))
        {
            if (
                Uri.TryCreate(trimmed, UriKind.Absolute, out var fileUri)
                && fileUri.IsFile
            )
            {
                return Redact(fileUri);
            }

            return StripTextually(trimmed);
        }

        if (IsLocalPath(trimmed))
        {
            if (trimmed.StartsWith("\\\\", StringComparison.Ordinal))
            {
                return value;
            }

            if (trimmed.Contains('?', StringComparison.Ordinal))
            {
                var path = trimmed[..trimmed.IndexOf('?')];
                var driveRelative = IsDriveRelative(path);
                if (
                    HasSchemelessUserInfo(path, driveRelative)
                    || (driveRelative && HasSegmentUserInfo(path, ignoreDrive: true))
                )
                {
                    return StripTextually(trimmed);
                }

                return path;
            }

            var ignoreDrive = IsDriveRelative(trimmed);
            return HasSchemelessUserInfo(trimmed, ignoreDrive)
                ? StripTextually(trimmed)
                : value;
        }

        return StripTextually(trimmed);
    }

    // Values that are not necessarily a single URL (MCP arguments and JSON
    // results): an argument that is exactly one URL is redacted as a URI first,
    // including path and query text containing spaces; mixed text redacts every
    // address it contains.
    public static string RedactValue(string text)
    {
        var trimmed = text.Trim();
        if (
            IsSingleHttpAddress(trimmed)
            || StartsHttpText(trimmed)
            || LooksLikeCredentialAddress(trimmed)
            || !trimmed.Any(char.IsWhiteSpace)
        )
        {
            return RedactAddress(text);
        }

        return RedactText(text);
    }

    private static bool LooksLikeCredentialAddress(string value)
    {
        if (!value.Contains('@', StringComparison.Ordinal))
        {
            return false;
        }

        if (value.StartsWith("//", StringComparison.Ordinal))
        {
            return true;
        }

        var end = value.IndexOfAny([' ', '\t', '\r', '\n']);
        var first = end < 0 ? value : value[..end];
        return first.IndexOf(':') > 0;
    }

    private static bool IsLocalPath(string value)
    {
        if (IsDrivePath(value) || value.StartsWith("\\\\", StringComparison.Ordinal))
        {
            return true;
        }

        if (value.StartsWith("//", StringComparison.Ordinal))
        {
            return false;
        }

        var colon = value.IndexOf(':');
        return colon <= 0 || !IsScheme(value.AsSpan(0, colon));
    }

    private static bool IsScheme(ReadOnlySpan<char> value)
    {
        if (value.Length == 0 || !char.IsAsciiLetter(value[0]))
        {
            return false;
        }

        foreach (var current in value[1..])
        {
            if (!char.IsAsciiLetterOrDigit(current) && current is not ('+' or '-' or '.'))
            {
                return false;
            }
        }

        return true;
    }

    private static bool HasSchemelessUserInfo(string value, bool ignoreDrivePrefix)
    {
        var segmentStart = ignoreDrivePrefix && IsDriveRelative(value) ? 2 : 0;
        for (var i = segmentStart; i <= value.Length; i++)
        {
            if (i < value.Length && value[i] is not ('/' or '\\'))
            {
                continue;
            }

            var segment = value.AsSpan(segmentStart, i - segmentStart);
            var at = segment.LastIndexOf('@');
            if (at > 0 && segment[..at].Contains(':'))
            {
                return true;
            }

            segmentStart = i + 1;
        }

        return false;
    }

    private static bool HasSegmentUserInfo(string value, bool ignoreDrive)
    {
        var segmentStart = ignoreDrive && IsDriveRelative(value) ? 2 : 0;
        for (var i = segmentStart; i <= value.Length; i++)
        {
            if (i < value.Length && value[i] is not ('/' or '\\'))
            {
                continue;
            }

            var segment = value.AsSpan(segmentStart, i - segmentStart);
            var at = segment.LastIndexOf('@');
            if (at > 0)
            {
                return true;
            }

            segmentStart = i + 1;
        }

        return false;
    }

    private static bool IsDrivePath(string value) =>
        value.Length >= 2 && char.IsAsciiLetter(value[0]) && value[1] == ':';

    private static bool IsDriveRelative(string value) =>
        IsDrivePath(value) && value.Length > 2 && value[2] is not ('/' or '\\');

    // Validation errors describe arbitrary configured addresses, even when
    // the input is not a syntactically valid URL at all. They use the same
    // address redaction as every other visible output.
    public static string RedactUrlAddress(string value)
    {
        var trimmed = value.Trim();
        if (TryRedactHttp(trimmed, out var redacted))
        {
            return redacted;
        }

        if (
            trimmed.StartsWith("file:", StringComparison.OrdinalIgnoreCase)
            && Uri.TryCreate(trimmed, UriKind.Absolute, out var fileUri)
            && fileUri.IsFile
        )
        {
            return Redact(fileUri);
        }

        return StripTextually(trimmed);
    }

    private static bool IsSingleHttpAddress(string value) =>
        (
            value.StartsWith("http://", StringComparison.OrdinalIgnoreCase)
            || value.StartsWith("https://", StringComparison.OrdinalIgnoreCase)
        )
        && Uri.TryCreate(value, UriKind.Absolute, out var uri)
        && !string.IsNullOrWhiteSpace(uri.Host);

    private static bool StartsHttpText(string value) =>
        value.StartsWith("http://", StringComparison.OrdinalIgnoreCase)
        || value.StartsWith("https://", StringComparison.OrdinalIgnoreCase)
        || value.StartsWith("http:/", StringComparison.OrdinalIgnoreCase)
        || value.StartsWith("https:/", StringComparison.OrdinalIgnoreCase)
        || value.StartsWith("http//", StringComparison.OrdinalIgnoreCase)
        || value.StartsWith("https//", StringComparison.OrdinalIgnoreCase);

    private static bool TokenHasUserInfo(string token)
    {
        var start = 0;
        while (start < token.Length && IsSeparator(token[start]))
        {
            start++;
        }

        var end = token.IndexOfAny(['/', '\\', '?', '#'], start);
        if (end < 0)
        {
            end = token.Length;
        }

        var segment = token.AsSpan(start, end - start);
        var at = segment.LastIndexOf('@');
        return at > 0 && segment[..at].Contains(':');
    }

    private static bool HasSeparatedAddress(string value)
    {
        var firstEnd = value.IndexOfAny([' ', '\t', '\r', '\n']);
        if (firstEnd < 0 || value.AsSpan(0, firstEnd).ContainsAny('?', '#'))
        {
            return false;
        }

        var first = value.AsSpan(0, firstEnd);
        var index = firstEnd;
        while (index < value.Length)
        {
            while (index < value.Length && char.IsWhiteSpace(value[index]))
            {
                index++;
            }

            if (index >= value.Length)
            {
                return false;
            }

            var start = index;
            while (index < value.Length && !char.IsWhiteSpace(value[index]))
            {
                index++;
            }

            var token = value[start..index];
            if (
                token.StartsWith("http://", StringComparison.OrdinalIgnoreCase)
                || token.StartsWith("https://", StringComparison.OrdinalIgnoreCase)
                || (
                    first.Contains('@')
                    && token.StartsWith('/')
                    && TokenHasUserInfo(token)
                )
            )
            {
                return true;
            }
        }

        return false;
    }

    private static bool TryRedactHttp(string value, out string redacted)
    {
        if (
            IsSingleHttpAddress(value)
            && Uri.TryCreate(value, UriKind.Absolute, out var uri)
        )
        {
            redacted = HasSeparatedAddress(value) ? RedactText(value) : Redact(uri);
            return true;
        }

        redacted = "";
        return false;
    }

    // Logs and errors may be persisted or handed to MCP callers. Drop userinfo,
    // query, and fragment so signed URLs and embedded credentials do not leak.
    public static string Redact(Uri uri)
    {
        var builder = new UriBuilder(uri)
        {
            UserName = string.Empty,
            Password = string.Empty,
            Query = string.Empty,
            Fragment = string.Empty,
        };
        return builder.Uri.GetLeftPart(UriPartial.Path);
    }
}

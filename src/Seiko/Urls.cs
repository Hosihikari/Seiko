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
                var quote = text[index - 1];
                while (end < text.Length && text[end] != quote && text[end] is not ('\r' or '\n'))
                {
                    end++;
                }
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

    // A valid address may contain spaces in its path or query. Extend an
    // unquoted span across whitespace only when the next token looks like
    // address text, or follows a space already accepted into a query/fragment.
    // Plain prose after an ordinary URL stays outside the span.
    private static int ExtendUrlSpan(string text, int start, int end)
    {
        var spanEnd = end;
        var continued = false;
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
            var inQueryOrFragment = text.AsSpan(start, spanEnd - start).ContainsAny('?', '#');
            if (
                token.Length == 0
                || (
                    !LooksLikeUrlContinuation(token)
                    && !(continued && inQueryOrFragment)
                )
            )
            {
                break;
            }

            spanEnd = tokenEnd;
            continued = true;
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
        var index = 0;
        while (index < text.Length)
        {
            if (char.IsWhiteSpace(text[index]))
            {
                builder.Append(text[index]);
                index++;
                continue;
            }

            var start = index;
            while (index < text.Length && !char.IsWhiteSpace(text[index]))
            {
                index++;
            }

            var token = text[start..index].ToString();
            builder.Append(
                token.Contains('@', StringComparison.Ordinal) ? RedactAddress(token) : token
            );
        }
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
        var fallback = at;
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
                var segment = visible.AsSpan(segmentStart, segmentEnd - segmentStart);
                if (
                    segment.Contains(':')
                    && !IsPrefixAtStart(visible, segmentStart, segmentEnd)
                )
                {
                    return segmentStart;
                }

                if (fallback == at)
                {
                    fallback = segmentStart;
                }
            }

            if (segmentStart == 0)
            {
                return fallback;
            }

            var previousEnd = segmentStart;
            while (previousEnd > 0 && IsSeparator(visible[previousEnd - 1]))
            {
                previousEnd--;
            }

            if (previousEnd == 0)
            {
                return fallback;
            }

            segmentEnd = previousEnd;
        }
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
            || !trimmed.Any(char.IsWhiteSpace)
            || (StartsHttpText(trimmed) && !HasSeparatedAddressToken(trimmed))
        )
        {
            return RedactAddress(text);
        }

        return RedactText(text);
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
        && !string.IsNullOrWhiteSpace(uri.Host)
        && !HasSeparatedAddressToken(value);

    private static bool StartsHttpText(string value) =>
        value.StartsWith("http://", StringComparison.OrdinalIgnoreCase)
        || value.StartsWith("https://", StringComparison.OrdinalIgnoreCase)
        || value.StartsWith("http:/", StringComparison.OrdinalIgnoreCase)
        || value.StartsWith("https:/", StringComparison.OrdinalIgnoreCase)
        || value.StartsWith("http//", StringComparison.OrdinalIgnoreCase)
        || value.StartsWith("https//", StringComparison.OrdinalIgnoreCase);

    private static bool HasSeparatedAddressToken(string value)
    {
        var index = 0;
        var skippedFirst = false;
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

            if (!skippedFirst)
            {
                skippedFirst = true;
                continue;
            }

            var token = value[start..index];
            if (
                token.StartsWith("http://", StringComparison.OrdinalIgnoreCase)
                || token.StartsWith("https://", StringComparison.OrdinalIgnoreCase)
                || TokenHasUserInfo(token)
            )
            {
                return true;
            }
        }

        return false;
    }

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

    private static bool TryRedactHttp(string value, out string redacted)
    {
        if (
            IsSingleHttpAddress(value)
            && Uri.TryCreate(value, UriKind.Absolute, out var uri)
        )
        {
            redacted = Redact(uri);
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

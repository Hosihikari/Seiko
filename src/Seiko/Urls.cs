using System.Text;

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

    // Free text keeps ordinary words and diagnostics. Only http(s) URL spans
    // and explicit credential shapes (`user:pass...@host`) are rewritten; the
    // scan is linear and never re-enters the text classifier.
    public static string RedactText(string text)
    {
        var builder = new StringBuilder();
        var cursor = 0;
        while (cursor < text.Length)
        {
            var urlStart = FindNextHttp(text, cursor);
            if (urlStart < 0)
            {
                builder.Append(RedactProse(text[cursor..]));
                break;
            }

            if (urlStart > cursor)
            {
                builder.Append(RedactProse(text[cursor..urlStart]));
            }

            var quoted = urlStart > 0 && text[urlStart - 1] is '\'' or '"';
            var end = quoted
                ? FindQuotedUrlEnd(text, urlStart, text[urlStart - 1])
                : FindUrlSpanEnd(text, urlStart);
            if (quoted)
            {
                var candidate = text[urlStart..end];
                builder.Append(RedactSingleAddress(candidate));
            }
            else
            {
                var candidate = TrimTrailing(text[urlStart..end], out var trailing);
                builder.Append(RedactSingleAddress(candidate));
                builder.Append(trailing);
            }

            cursor = end;
        }

        return builder.ToString();
    }

    private static int FindNextHttp(string text, int start)
    {
        var best = -1;
        foreach (
            var marker in (string[])
                ["http://", "https://", "http:/", "https:/", "http//", "https//"]
        )
        {
            var found = text.IndexOf(marker, start, StringComparison.OrdinalIgnoreCase);
            if (found >= 0 && (best < 0 || found < best))
            {
                best = found;
            }
        }

        return best;
    }

    private static int FindQuotedUrlEnd(string text, int start, char quote)
    {
        var newline = text.IndexOfAny(['\r', '\n'], start);
        var lineEnd = newline < 0 ? text.Length : newline;
        var index = start;
        var fallback = -1;
        while (index < lineEnd)
        {
            var found = text.IndexOf(quote, index, lineEnd - index);
            if (found < 0)
            {
                return fallback >= start ? fallback : lineEnd;
            }

            if (fallback < 0)
            {
                fallback = found;
            }

            var after = found + 1;
            if (after >= lineEnd)
            {
                return found;
            }

            if (char.IsWhiteSpace(text[after]))
            {
                var next = after;
                while (next < lineEnd && char.IsWhiteSpace(text[next]))
                {
                    next++;
                }

                if (next >= lineEnd)
                {
                    return found;
                }

                // A quote inside the query followed by another quoted token
                // (`...?sig=FIRST' SECRETTAIL'`) is still inside the address.
                var tokenEnd = next;
                while (tokenEnd < lineEnd && !char.IsWhiteSpace(text[tokenEnd]))
                {
                    tokenEnd++;
                }

                if (text[tokenEnd - 1] == quote)
                {
                    return tokenEnd - 1;
                }

                return found;
            }

            if (text[after] is '.' or ',' or ';' or ':' or ')' or ']' or '}')
            {
                var probe = after;
                while (
                    probe < lineEnd
                    && text[probe] is '.' or ',' or ';' or ':' or ')' or ']' or '}'
                )
                {
                    probe++;
                }

                if (probe >= lineEnd || char.IsWhiteSpace(text[probe]))
                {
                    return found;
                }
            }

            index = after;
        }

        return fallback >= start ? fallback : lineEnd;
    }

    private static int FindUrlSpanEnd(string text, int start)
    {
        var end = start;
        while (end < text.Length && IsUrlChar(text[end]))
        {
            end++;
        }

        if (end == start)
        {
            return end;
        }

        var firstToken = text[start..end];
        var inQuery = firstToken.ContainsAny('?', '#');
        var splitAfterAuthorityUserInfo =
            !inQuery && AuthorityHasUserInfo(firstToken);
        while (end < text.Length && text[end] is ' ' or '\t')
        {
            var tokenStart = end;
            while (tokenStart < text.Length && text[tokenStart] is ' ' or '\t')
            {
                tokenStart++;
            }

            if (tokenStart >= text.Length || text[tokenStart] is '\r' or '\n')
            {
                break;
            }

            var tokenEnd = tokenStart;
            while (tokenEnd < text.Length && !char.IsWhiteSpace(text[tokenEnd]))
            {
                tokenEnd++;
            }

            var token = text[tokenStart..tokenEnd];
            if (
                splitAfterAuthorityUserInfo
                && (
                    token.StartsWith("http://", StringComparison.OrdinalIgnoreCase)
                    || token.StartsWith("https://", StringComparison.OrdinalIgnoreCase)
                    || (token.StartsWith('/') && TokenHasUserInfo(token))
                )
            )
            {
                break;
            }

            var include = inQuery
                ? ShouldExtendQueryToken(token)
                : LooksLikeUrlContinuation(token);
            if (!include)
            {
                break;
            }

            end = tokenEnd;
            if (token.ContainsAny('?', '#'))
            {
                inQuery = true;
            }
        }

        return end;
    }

    private static bool IsUrlChar(char value) =>
        !char.IsWhiteSpace(value) && !char.IsControl(value) && value is not ('<' or '>');

    private static bool LooksLikeUrlContinuation(string token)
    {
        foreach (var value in token)
        {
            if ("/\\?#@=%{}|:".Contains(value, StringComparison.Ordinal))
            {
                return true;
            }
        }

        return false;
    }

    private static bool ShouldExtendQueryToken(string token)
    {
        foreach (var value in token)
        {
            if (char.IsAsciiLetterUpper(value))
            {
                return true;
            }

            if ("/\\?#@=%{}|^:".Contains(value, StringComparison.Ordinal))
            {
                return true;
            }
        }

        return false;
    }

    private static string RedactProse(string text)
    {
        if (!text.Contains('@', StringComparison.Ordinal))
        {
            return text;
        }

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

        var builder = new StringBuilder();
        var cursor = 0;
        var tokenIndex = 0;
        while (tokenIndex < tokens.Count)
        {
            var (start, end) = tokens[tokenIndex];
            var token = text[start..end];
            var colon = CredentialColon(token);
            if (colon < 0)
            {
                tokenIndex++;
                continue;
            }

            var atToken = -1;
            for (var next = tokenIndex; next < tokens.Count; next++)
            {
                var (nextStart, nextEnd) = tokens[next];
                if (next > tokenIndex && text.AsSpan(end, nextStart - end).ContainsAny('\r', '\n'))
                {
                    break;
                }

                var candidate = text[nextStart..nextEnd];
                var at =
                    next == tokenIndex
                        ? candidate.IndexOf('@', colon + 1)
                        : candidate.IndexOf('@');
                if (at > 0)
                {
                    atToken = next;
                    break;
                }
            }

            if (atToken < 0)
            {
                tokenIndex++;
                continue;
            }

            builder.Append(text[cursor..start]);
            var regionEnd = tokens[atToken].End;
            builder.Append(StripTextually(text[start..regionEnd]));
            cursor = regionEnd;
            tokenIndex = atToken + 1;
        }

        builder.Append(text[cursor..]);
        return builder.ToString();
    }

    private static int CredentialColon(string token)
    {
        var colon = token.IndexOf(':');
        if (colon <= 0 || colon == token.Length - 1)
        {
            return -1;
        }

        if (
            colon == 1
            && char.IsAsciiLetter(token[0])
            && token.Length > 2
            && token[2] != '/'
            && !token.Contains('?', StringComparison.Ordinal)
            && !token.Contains('#', StringComparison.Ordinal)
        )
        {
            return -1;
        }

        return colon;
    }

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

    private static string RedactSingleAddress(string candidate)
    {
        var trimmed = candidate.Trim();
        if (trimmed.Length == 0)
        {
            return candidate;
        }

        if (TryStrictHttp(trimmed, out var uri))
        {
            return Redact(uri!);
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

    // Last resort for an address the parser rejected: remove every
    // credential-bearing `...@` region before stripping query/fragment, so a
    // `?` or `#` inside the credential cannot hide the `@` boundary.
    private static string StripTextually(string candidate)
    {
        var visible = candidate;
        var search = 0;
        while (true)
        {
            var at = visible.IndexOf('@', search);
            if (at < 0)
            {
                break;
            }

            var start = FindCredentialStart(visible, at);
            visible = visible[..start] + visible[(at + 1)..];
            search = start;
        }

        var cut = visible.IndexOfAny(['?', '#']);
        return cut < 0 ? visible : visible[..cut];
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

    // One classification and one redaction path for every structured address
    // output: validation errors, status locations/problems, local source display,
    // logs, MCP results and audited arguments.
    public static string RedactAddress(string value)
    {
        var trimmed = value.Trim();
        if (TryStrictHttp(trimmed, out var uri))
        {
            return HasSeparatedAddress(trimmed) ? RedactText(trimmed) : Redact(uri!);
        }

        if (
            trimmed.StartsWith("file:", StringComparison.OrdinalIgnoreCase)
            && Uri.TryCreate(trimmed, UriKind.Absolute, out var fileUri)
            && fileUri.IsFile
        )
        {
            return Redact(fileUri);
        }

        if (IsLocalPath(trimmed))
        {
            if (trimmed.StartsWith("\\\\", StringComparison.Ordinal))
            {
                return value;
            }

            if (HasLocalCredentials(trimmed))
            {
                return StripTextually(trimmed);
            }

            if (trimmed.Contains('?', StringComparison.Ordinal))
            {
                return trimmed[..trimmed.IndexOf('?')];
            }

            return value;
        }

        return StripTextually(trimmed);
    }

    public static string RedactUrlAddress(string value) => RedactAddress(value);

    // Values that are not necessarily a single URL (MCP arguments and JSON
    // results): a single structured address keeps its URI shape; prose is
    // scanned once by RedactText.
    public static string RedactValue(string text)
    {
        var trimmed = text.Trim();
        if (
            trimmed.Length == 0
            || !trimmed.Any(char.IsWhiteSpace)
            || StartsHttpScheme(trimmed)
            || trimmed.StartsWith("//", StringComparison.Ordinal)
            || trimmed.StartsWith("file:", StringComparison.OrdinalIgnoreCase)
        )
        {
            return RedactAddress(text);
        }

        return RedactText(text);
    }

    private static bool StartsHttpScheme(string value) =>
        value.StartsWith("http://", StringComparison.OrdinalIgnoreCase)
        || value.StartsWith("https://", StringComparison.OrdinalIgnoreCase)
        || value.StartsWith("http:/", StringComparison.OrdinalIgnoreCase)
        || value.StartsWith("https:/", StringComparison.OrdinalIgnoreCase)
        || value.StartsWith("http//", StringComparison.OrdinalIgnoreCase)
        || value.StartsWith("https//", StringComparison.OrdinalIgnoreCase);

    private static bool TryStrictHttp(string value, out Uri? uri)
    {
        if (
            StartsHttpScheme(value)
            && value.StartsWith("http", StringComparison.OrdinalIgnoreCase)
            && Uri.TryCreate(value, UriKind.Absolute, out var parsed)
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

    private static bool HasSeparatedAddress(string value)
    {
        var firstEnd = value.IndexOfAny([' ', '\t', '\r', '\n']);
        if (firstEnd < 0)
        {
            return false;
        }

        var first = value[..firstEnd];
        if (!AuthorityHasUserInfo(first) || first.ContainsAny('?', '#'))
        {
            return false;
        }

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
                || (token.StartsWith('/') && TokenHasUserInfo(token))
            )
            {
                return true;
            }
        }

        return false;
    }

    private static bool AuthorityHasUserInfo(string token)
    {
        var schemeEnd = token.IndexOf("://", StringComparison.Ordinal);
        if (schemeEnd < 0)
        {
            return false;
        }

        var authorityStart = schemeEnd + 3;
        var authorityEnd = token.IndexOfAny(['/', '?', '#'], authorityStart);
        if (authorityEnd < 0)
        {
            authorityEnd = token.Length;
        }

        return token.AsSpan(authorityStart, authorityEnd - authorityStart).Contains('@');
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

    private static bool HasLocalCredentials(string value)
    {
        if (!value.Contains('@', StringComparison.Ordinal))
        {
            return false;
        }

        if (IsDriveRelative(value) && value.Contains('?', StringComparison.Ordinal))
        {
            return true;
        }

        var start = IsDrivePath(value) ? 2 : 0;
        var at = value.IndexOf('@', start);
        while (at >= 0)
        {
            if (value.AsSpan(start, at - start).Contains(':'))
            {
                return true;
            }

            at = value.IndexOf('@', at + 1);
        }

        return false;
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

    private static bool IsDrivePath(string value) =>
        value.Length >= 2 && char.IsAsciiLetter(value[0]) && value[1] == ':';

    private static bool IsDriveRelative(string value) =>
        IsDrivePath(value) && value.Length > 2 && value[2] is not ('/' or '\\');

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

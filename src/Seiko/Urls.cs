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

    // Free text is scanned once, left to right. A URL token is processed to its
    // whitespace-delimited boundary; the scan then resumes after it so later
    // URLs and scheme-less credentials in the same line are still redacted.
    // Prose credentials use the same structural redactor as structured fields.
    public static string RedactText(string text)
    {
        if (string.IsNullOrEmpty(text))
        {
            return text;
        }

        var builder = new StringBuilder(text.Length);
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
            if (quoted)
            {
                var end = FindQuotedUrlEnd(text, urlStart, text[urlStart - 1]);
                var quotedCandidate = text[urlStart..end];
                builder.Append(RedactHttpCandidate(quotedCandidate));
                cursor = end;
                continue;
            }

            var candidateEnd = FindProseUrlEnd(text, urlStart);
            var candidate = text[urlStart..candidateEnd];
            var trimmedCandidate = TrimTrailing(candidate, out var punctuation);
            builder.Append(RedactHttpCandidate(trimmedCandidate));
            builder.Append(punctuation);
            cursor = candidateEnd;
        }

        return builder.ToString();
    }

    private static int FindProseUrlEnd(string text, int urlStart)
    {
        var end = urlStart;
        while (end < text.Length && IsUrlChar(text[end]))
        {
            end++;
        }

        if (end == urlStart)
        {
            return urlStart + 1;
        }

        var query = text.AsSpan(urlStart, end - urlStart).IndexOfAny('?', '#') >= 0;
        var position = end;
        while (position < text.Length)
        {
            var tokenStart = position;
            while (tokenStart < text.Length && text[tokenStart] is ' ' or '\t')
            {
                tokenStart++;
            }

            if (tokenStart >= text.Length || text[tokenStart] is '\r' or '\n')
            {
                break;
            }

            var tokenEnd = tokenStart;
            while (tokenEnd < text.Length && text[tokenEnd] is not (' ' or '\t' or '\r' or '\n'))
            {
                tokenEnd++;
            }

            if (IsHttpMarkerAt(text, tokenStart))
            {
                if (query)
                {
                    end = tokenEnd;
                    position = tokenEnd;
                    continue;
                }
            }

            if (query)
            {
                if (IsQueryTailContinuation(text, tokenStart, tokenEnd))
                {
                    end = tokenEnd;
                    position = tokenEnd;
                    continue;
                }

                if (
                    TryExtendPathCandidate(
                        text,
                        position,
                        out var extendedEnd,
                        out _,
                        rejectCredentialLike: true
                    )
                    && extendedEnd > tokenEnd
                )
                {
                    end = extendedEnd;
                    position = extendedEnd;
                    continue;
                }

                break;
            }

            if (!TryExtendPathCandidate(text, position, out var includeEnd, out var hasQuery))
            {
                break;
            }

            end = includeEnd;
            position = includeEnd;
            if (hasQuery)
            {
                query = true;
            }
        }

        return end;
    }

    private static bool TryExtendPathCandidate(
        string text,
        int from,
        out int includeEnd,
        out bool hasQuery,
        bool rejectCredentialLike = false
    )
    {
        includeEnd = from;
        hasQuery = false;
        var position = from;
        while (position < text.Length)
        {
            var tokenStart = position;
            while (tokenStart < text.Length && text[tokenStart] is ' ' or '\t')
            {
                tokenStart++;
            }

            if (tokenStart >= text.Length || text[tokenStart] is '\r' or '\n')
            {
                return false;
            }

            var tokenEnd = tokenStart;
            while (tokenEnd < text.Length && text[tokenEnd] is not (' ' or '\t' or '\r' or '\n'))
            {
                tokenEnd++;
            }

            var token = text.AsSpan(tokenStart, tokenEnd - tokenStart);
            if (IsHttpMarkerAt(text, tokenStart))
            {
                if (position != from)
                {
                    return false;
                }

                includeEnd = tokenEnd;
                hasQuery = token.IndexOfAny('?', '#') >= 0;
                return true;
            }

            if (IsUrlStructuralToken(token))
            {
                if (
                    rejectCredentialLike
                    && (token.IndexOf('@') >= 0 || token.IndexOf(':') >= 0)
                )
                {
                    return false;
                }

                includeEnd = tokenEnd;
                hasQuery = token.IndexOfAny('?', '#') >= 0;
                return true;
            }

            if (!IsPathWordToken(token))
            {
                return false;
            }

            position = tokenEnd;
        }

        return false;
    }

    private static bool IsPathWordToken(ReadOnlySpan<char> token)
    {
        if (token.Length == 0)
        {
            return false;
        }

        foreach (var value in token)
        {
            if (!char.IsLetterOrDigit(value) && value is not ('_' or '-' or '.'))
            {
                return false;
            }
        }

        return true;
    }

    private static bool IsUrlStructuralToken(ReadOnlySpan<char> token)
    {
        if (
            token.IndexOfAny(['/', '\\', '?', '#', '@', '=', '%', '{', '}', '|']) >= 0
        )
        {
            return true;
        }

        var colon = token.IndexOf(':');
        return colon > 0 && colon < token.Length - 1;
    }

    private static bool IsQueryTailContinuation(string text, int tokenStart, int tokenEnd)
    {
        var token = text.AsSpan(tokenStart, tokenEnd - tokenStart);
        if (IsHttpStatusToken(text, tokenStart, tokenEnd, token))
        {
            return false;
        }

        var length = token.Length;
        while (
            length > 0
            && token[length - 1] is '.' or ',' or ';' or ':' or '!' or '?' or ')' or ']' or '}'
        )
        {
            length--;
        }

        if (length == 0)
        {
            return false;
        }

        var hasUpper = false;
        var hasLower = false;
        var firstUpper = char.IsAsciiLetterUpper(token[0]);
        var restLower = true;
        for (var index = 0; index < length; index++)
        {
            var value = token[index];
            if (char.IsAsciiDigit(value))
            {
                return true;
            }

            if (
                value is '/'
                    or '\\'
                    or '?'
                    or '#'
                    or '@'
                    or '='
                    or '%'
                    or '{'
                    or '}'
                    or '|'
                    or '^'
                    or '\''
                    or '"'
                    or ':'
                    or ';'
                    or ','
            )
            {
                return true;
            }

            if (char.IsAsciiLetterUpper(value))
            {
                hasUpper = true;
                if (index > 0)
                {
                    restLower = false;
                }
            }
            else if (char.IsAsciiLetterLower(value))
            {
                hasLower = true;
            }
            else if (!char.IsLetter(value))
            {
                return true;
            }
        }

        if (!hasUpper)
        {
            return false;
        }

        return !(firstUpper && restLower && hasLower);
    }

    private static bool IsHttpStatusToken(
        string text,
        int tokenStart,
        int tokenEnd,
        ReadOnlySpan<char> token
    )
    {
        if (
            !string.Equals(token.ToString(), "http", StringComparison.OrdinalIgnoreCase)
            && !string.Equals(token.ToString(), "https", StringComparison.OrdinalIgnoreCase)
        )
        {
            return false;
        }

        var next = tokenEnd;
        while (next < text.Length && text[next] is ' ' or '\t')
        {
            next++;
        }

        if (next >= text.Length || text[next] is '\r' or '\n')
        {
            return false;
        }

        var numberEnd = next;
        while (numberEnd < text.Length && text[numberEnd] is not (' ' or '\t' or '\r' or '\n'))
        {
            numberEnd++;
        }

        var length = numberEnd - next;
        while (length > 0 && text[next + length - 1] is '.' or ',' or ';' or ')' or ']' or '}')
        {
            length--;
        }

        if (length == 0)
        {
            return false;
        }

        for (var index = 0; index < length; index++)
        {
            if (!char.IsAsciiDigit(text[next + index]))
            {
                return false;
            }
        }

        return true;
    }

    private static bool IsUrlChar(char value) =>
        !char.IsWhiteSpace(value) && !char.IsControl(value) && value is not ('<' or '>');

    private static int FindNextHttp(string text, int start)
    {
        for (var index = start; index + 4 < text.Length; index++)
        {
            if (text[index] is 'h' or 'H' && IsHttpMarkerAt(text, index))
            {
                return index;
            }
        }

        return -1;
    }

    private static bool IsHttpMarkerAt(string text, int index)
    {
        if (index + 4 >= text.Length)
        {
            return false;
        }

        if (
            char.ToLowerInvariant(text[index]) != 'h'
            || char.ToLowerInvariant(text[index + 1]) != 't'
            || char.ToLowerInvariant(text[index + 2]) != 't'
            || char.ToLowerInvariant(text[index + 3]) != 'p'
        )
        {
            return false;
        }

        var cursor = index + 4;
        if (cursor < text.Length && char.ToLowerInvariant(text[cursor]) == 's')
        {
            cursor++;
        }

        if (cursor >= text.Length)
        {
            return false;
        }

        if (text[cursor] == ':')
        {
            cursor++;
            return cursor < text.Length && text[cursor] == '/';
        }

        if (text[cursor] == '/')
        {
            cursor++;
            return cursor < text.Length && text[cursor] == '/';
        }

        return false;
    }

    private static bool StartsHttpMarkerToken(string token) =>
        token.Length >= 4 && IsHttpMarkerAt(token, 0);

    private static int FindQuotedUrlEnd(string text, int start, char quote)
    {
        var index = start;
        var fallback = -1;
        while (index < text.Length)
        {
            var value = text[index];
            if (value is '\r' or '\n')
            {
                return fallback >= start ? fallback : index;
            }

            if (value != quote)
            {
                index++;
                continue;
            }

            if (fallback < 0)
            {
                fallback = index;
            }

            var after = index + 1;
            if (after >= text.Length || text[after] is '\r' or '\n')
            {
                return index;
            }

            var nextChar = text[after];
            if (char.IsWhiteSpace(nextChar))
            {
                var next = after;
                while (
                    next < text.Length
                    && text[next] is not ('\r' or '\n')
                    && char.IsWhiteSpace(text[next])
                )
                {
                    next++;
                }

                if (next >= text.Length || text[next] is '\r' or '\n')
                {
                    return index;
                }

                var closing = FindQuotedClosingQuote(text, next, quote);
                return closing >= 0 ? closing : index;
            }

            if (nextChar is '.' or ',' or ';' or ':' or ')' or ']' or '}')
            {
                var probe = after;
                while (
                    probe < text.Length
                    && text[probe] is not ('\r' or '\n')
                    && text[probe] is '.' or ',' or ';' or ':' or ')' or ']' or '}'
                )
                {
                    probe++;
                }

                if (
                    probe >= text.Length
                    || text[probe] is '\r' or '\n'
                    || char.IsWhiteSpace(text[probe])
                )
                {
                    return index;
                }
            }

            index = after;
        }

        return fallback >= start ? fallback : text.Length;
    }

    private static int FindQuotedClosingQuote(string text, int start, char quote)
    {
        for (var index = start; index < text.Length; index++)
        {
            var value = text[index];
            if (value is '\r' or '\n')
            {
                return -1;
            }

            if (value is '(' or ')' or '[' or ']' or '{' or '}')
            {
                return -1;
            }

            if (value != quote)
            {
                continue;
            }

            var after = index + 1;
            if (after < text.Length && !char.IsWhiteSpace(text[after]) && text[after] != quote)
            {
                return -1;
            }

            return index;
        }

        return -1;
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

    private static string RedactHttpCandidate(string candidate)
    {
        var trimmed = candidate.Trim();
        if (trimmed.Length == 0)
        {
            return candidate;
        }

        if (HasSeparatedAddress(trimmed))
        {
            return RedactSeparatedAddresses(trimmed);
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

        return StripMalformedAddress(trimmed);
    }

    private static string RedactSeparatedAddresses(string value)
    {
        var builder = new StringBuilder(value.Length);
        var cursor = 0;
        while (cursor < value.Length)
        {
            var whitespaceStart = cursor;
            while (cursor < value.Length && char.IsWhiteSpace(value[cursor]))
            {
                cursor++;
            }

            builder.Append(value, whitespaceStart, cursor - whitespaceStart);
            if (cursor >= value.Length)
            {
                break;
            }

            var tokenStart = cursor;
            while (cursor < value.Length && !char.IsWhiteSpace(value[cursor]))
            {
                cursor++;
            }

            var token = value[tokenStart..cursor];
            builder.Append(
                StartsHttpMarkerToken(token) || StartsHttpScheme(token)
                    ? RedactSingleHttpAddress(token)
                    : StripMalformedAddress(token)
            );
        }

        return builder.ToString();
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

        return token.AsSpan(start, end - start).Contains('@');
    }

    private static bool IsSeparator(char value) => value is '/' or '\\';

    private static string RedactSingleHttpAddress(string candidate) =>
        RedactHttpCandidate(candidate);

    private static string RedactProse(string text)
    {
        if (!text.Contains('@', StringComparison.Ordinal))
        {
            return text;
        }

        var tokens = new List<(int Start, int End, int Line, bool HasAt)>();
        var index = 0;
        var line = 0;
        while (index < text.Length)
        {
            var whitespaceStart = index;
            while (index < text.Length && char.IsWhiteSpace(text[index]))
            {
                index++;
            }

            if (text.AsSpan(whitespaceStart, index - whitespaceStart).ContainsAny('\r', '\n'))
            {
                line++;
            }

            if (index >= text.Length)
            {
                break;
            }

            var start = index;
            while (index < text.Length && !char.IsWhiteSpace(text[index]))
            {
                index++;
            }

            tokens.Add((start, index, line, text.AsSpan(start, index - start).Contains('@')));
        }

        if (tokens.Count == 0)
        {
            return text;
        }

        var nextAt = new int[tokens.Count];
        var nearest = -1;
        for (var tokenIndex = tokens.Count - 1; tokenIndex >= 0; tokenIndex--)
        {
            if (
                tokenIndex == tokens.Count - 1
                || tokens[tokenIndex + 1].Line != tokens[tokenIndex].Line
            )
            {
                nearest = -1;
            }

            if (tokens[tokenIndex].HasAt)
            {
                nearest = tokenIndex;
            }

            nextAt[tokenIndex] = nearest;
        }

        var builder = new StringBuilder(text.Length);
        var cursor = 0;
        var current = 0;
        while (current < tokens.Count)
        {
            var (start, end, tokenLine, _) = tokens[current];
            var token = text[start..end];
            var regionStart = start;
            var regionEnd = -1;
            var nextToken = current + 1;
            var colon = CredentialColon(token);
            if (colon >= 0)
            {
                var atToken = -1;
                if (token.IndexOf('@', colon + 1) >= 0)
                {
                    atToken = current;
                }
                else if (
                    current + 1 < tokens.Count
                    && tokens[current + 1].Line == tokenLine
                )
                {
                    atToken = nextAt[current + 1];
                }

                if (atToken >= 0)
                {
                    regionEnd = tokens[atToken].End;
                    nextToken = atToken + 1;
                }
            }
            else if (
                token.Contains('@', StringComparison.Ordinal)
                && TryStripQuotedNetworkCredential(token, out var replaced)
            )
            {
                builder.Append(text[cursor..start]);
                builder.Append(replaced);
                cursor = end;
                current++;
                continue;
            }

            if (regionEnd < 0)
            {
                current++;
                continue;
            }

            builder.Append(text[cursor..regionStart]);
            builder.Append(StripMalformedAddress(text[regionStart..regionEnd]));
            cursor = regionEnd;
            current = nextToken;
        }

        builder.Append(text[cursor..]);
        return builder.ToString();
    }

    private static int CredentialColon(string token)
    {
        if (token.Length < 3)
        {
            return -1;
        }

        if (IsDrivePath(token))
        {
            if (IsDriveRelative(token) && !LooksLikeDriveRelativeCredential(token))
            {
                var relativeColon = token.IndexOf(':', 2);
                return relativeColon > 0 && relativeColon < token.Length - 1
                    ? relativeColon
                    : -1;
            }

            if (IsDriveRelative(token))
            {
                return 1;
            }

            var colon = token.IndexOf(':', 2);
            return colon > 0 && colon < token.Length - 1 ? colon : -1;
        }

        var value = token.IndexOf(':');
        return value > 0 && value < token.Length - 1 ? value : -1;
    }

    private static bool TryStripQuotedNetworkCredential(
        string token,
        out string replaced
    )
    {
        replaced = token;
        var lead = 0;
        while (
            lead < token.Length
            && token[lead] is '\'' or '"' or '(' or '['
        )
        {
            lead++;
        }

        var trail = token.Length;
        while (
            trail > lead
            && token[trail - 1] is '\'' or '"' or ')' or ']'
        )
        {
            trail--;
        }

        if (trail <= lead)
        {
            return false;
        }

        var core = token[lead..trail];
        if (
            !(core.StartsWith("//", StringComparison.Ordinal)
                || core.StartsWith("\\\\", StringComparison.Ordinal))
            || !core.Contains('@', StringComparison.Ordinal)
        )
        {
            return false;
        }

        replaced = token[..lead] + StripMalformedAddress(core) + token[trail..];
        return true;
    }

    private static string StripMalformedAddress(string candidate)
    {
        var visible = TryFindCredentialSpan(candidate, out var start, out var end)
            ? candidate[..start] + candidate[end..]
            : candidate;
        var cut = visible.IndexOfAny(['?', '#']);
        return cut < 0 ? visible : visible[..cut];
    }

    private static bool TryFindCredentialSpan(
        string value,
        out int start,
        out int end
    )
    {
        start = -1;
        end = -1;
        if (value.Length == 0)
        {
            return false;
        }

        var schemeColon = FindUrlSchemeColon(value);
        int authorityStart;
        if (schemeColon >= 0)
        {
            var index = schemeColon + 1;
            if (
                index + 1 < value.Length
                && value[index] == '/'
                && value[index + 1] == '/'
            )
            {
                index += 2;
            }
            else if (index < value.Length && value[index] is '/' or '\\')
            {
                index++;
            }

            authorityStart = index;
        }
        else
        {
            var index = 0;
            while (index < value.Length && IsSeparator(value[index]))
            {
                index++;
            }

            authorityStart = index;
        }

        var authorityEnd = authorityStart;
        while (authorityEnd < value.Length && !IsSeparator(value[authorityEnd]))
        {
            authorityEnd++;
        }

        var authorityAt = LastIndexOfChar(value, '@', authorityEnd - 1, authorityStart);
        if (authorityAt >= authorityStart)
        {
            start = authorityStart;
            end = authorityAt + 1;
            return true;
        }

        var lastAt = value.LastIndexOf('@');
        if (lastAt < 0)
        {
            return false;
        }

        var segmentStart = 0;
        for (var index = 0; index <= value.Length; index++)
        {
            if (index == value.Length || IsSeparator(value[index]))
            {
                if (index > segmentStart)
                {
                    var colon = value.IndexOf(':', segmentStart, index - segmentStart);
                    if (colon > segmentStart)
                    {
                        var skip = false;
                        if (colon == index - 1)
                        {
                            skip = true;
                        }

                        if (
                            colon == segmentStart + 1
                            && index - segmentStart == 2
                            && char.IsAsciiLetter(value[segmentStart])
                        )
                        {
                            skip = true;
                        }

                        if (segmentStart == 0 && colon == schemeColon)
                        {
                            skip = true;
                        }

                        if (!skip && lastAt > colon)
                        {
                            start = segmentStart;
                            end = lastAt + 1;
                            return true;
                        }
                    }
                }

                segmentStart = index + 1;
            }
        }

        return false;
    }

    private static int FindUrlSchemeColon(string value)
    {
        if (value.Length < 3 || !char.IsAsciiLetter(value[0]))
        {
            return -1;
        }

        var index = 1;
        while (
            index < value.Length
            && (
                char.IsAsciiLetterOrDigit(value[index])
                || value[index] is '+' or '-' or '.'
            )
        )
        {
            index++;
        }

        if (
            index >= value.Length - 1
            || value[index] != ':'
            || value[index + 1] is not ('/' or '\\')
        )
        {
            return -1;
        }

        return index;
    }

    private static int LastIndexOfChar(
        string value,
        char marker,
        int from,
        int minimum
    )
    {
        for (var index = from; index >= minimum; index--)
        {
            if (value[index] == marker)
            {
                return index;
            }
        }

        return -1;
    }

    private static bool IsDrivePath(string value) =>
        value.Length >= 2 && char.IsAsciiLetter(value[0]) && value[1] == ':';

    private static bool IsDriveRelative(string value) =>
        IsDrivePath(value) && value.Length > 2 && value[2] is not ('/' or '\\');

    private static bool LooksLikeDriveRelativeCredential(string value)
    {
        if (!IsDriveRelative(value))
        {
            return false;
        }

        var at = value.IndexOf('@', 2);
        if (at < 0)
        {
            return false;
        }

        var firstSeparator = value.IndexOfAny(['/', '\\'], 2);
        if (firstSeparator >= 0 && at > firstSeparator)
        {
            return false;
        }

        var hasUpper = false;
        var hasLower = false;
        for (var index = 2; index < at; index++)
        {
            if (char.IsAsciiLetterUpper(value[index]))
            {
                hasUpper = true;
            }
            else if (char.IsAsciiLetterLower(value[index]))
            {
                hasLower = true;
            }
        }

        if (hasUpper && !hasLower)
        {
            return true;
        }

        if (value.IndexOfAny(['?', '#'], at + 1) >= 0)
        {
            return true;
        }

        return at + 1 < value.Length && char.IsAsciiDigit(value[at + 1]);
    }

    private static bool IsLocalPathValue(string value)
    {
        if (value.StartsWith("//", StringComparison.Ordinal))
        {
            return false;
        }

        if (value.StartsWith("\\\\", StringComparison.Ordinal))
        {
            var start = 2;
            var end = value.IndexOfAny(['/', '\\'], start);
            if (end < 0)
            {
                end = value.Length;
            }

            var authority = value[start..end];
            return !authority.Contains('@', StringComparison.Ordinal)
                && !LocalHasCredentialColon(value);
        }

        if (IsDrivePath(value))
        {
            return !LooksLikeDriveRelativeCredential(value);
        }

        if (value.StartsWith('/'))
        {
            return true;
        }

        var colon = value.IndexOf(':');
        return colon <= 0 || !IsScheme(value.AsSpan(0, colon));
    }

    private static bool LocalHasCredentialColon(string value)
    {
        var lastAt = value.LastIndexOf('@');
        if (lastAt < 0)
        {
            return false;
        }

        var start = IsDrivePath(value) ? 2 : 0;
        var segmentStart = start;
        while (segmentStart < value.Length)
        {
            var segmentEnd = segmentStart;
            while (
                segmentEnd < value.Length
                && !IsSeparator(value[segmentEnd])
            )
            {
                segmentEnd++;
            }

            if (segmentEnd > segmentStart)
            {
                var colon = value.IndexOf(':', segmentStart, segmentEnd - segmentStart);
                if (colon > segmentStart && colon < lastAt)
                {
                    return true;
                }
            }

            segmentStart = segmentEnd + 1;
        }

        return false;
    }

    // Address fields are the primary source location, which may be a local
    // drive-relative path; URL-only fields (mirrors, token hosts) never get
    // that exemption, so credentials there are always stripped.
    public static string RedactAddress(string value) =>
        RedactStructuredAddress(value, allowLocalPath: true);

    public static string RedactUrlAddress(string value) =>
        RedactStructuredAddress(value, allowLocalPath: false);

    private static string RedactStructuredAddress(string value, bool allowLocalPath = true)
    {
        var trimmed = value.Trim();
        if (trimmed.Length == 0)
        {
            return value;
        }

        if (StartsHttpScheme(trimmed))
        {
            return RedactHttpCandidate(trimmed);
        }

        if (
            trimmed.StartsWith("file:", StringComparison.OrdinalIgnoreCase)
            && Uri.TryCreate(trimmed, UriKind.Absolute, out var fileUri)
            && fileUri.IsFile
        )
        {
            return Redact(fileUri);
        }

        if (allowLocalPath && IsLocalPathValue(trimmed))
        {
            if (LocalHasCredentialColon(trimmed))
            {
                return StripMalformedAddress(trimmed);
            }

            if (trimmed.Contains('?', StringComparison.Ordinal))
            {
                return trimmed[..trimmed.IndexOf('?')];
            }

            return value;
        }

        return StripMalformedAddress(trimmed);
    }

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
            || trimmed.StartsWith("\\\\", StringComparison.Ordinal)
            || trimmed.StartsWith("file:", StringComparison.OrdinalIgnoreCase)
        )
        {
            return RedactStructuredAddress(text, allowLocalPath: true);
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

    // Logs and errors may be persisted or handed to MCP callers. Drop userinfo,
    // query, and fragment from the parsed URI; its path keeps its exact text
    // (case, ports and whitespace-encoded segments), except that credentials
    // from an HTTP address embedded in the path are stripped.
    public static string Redact(Uri uri)
    {
        var builder = new UriBuilder(uri)
        {
            UserName = string.Empty,
            Password = string.Empty,
            Query = string.Empty,
            Fragment = string.Empty,
        };
        return RedactPathUserInfo(builder.Uri.GetLeftPart(UriPartial.Path));
    }

    private static string RedactPathUserInfo(string value)
    {
        var schemeSeparator = value.IndexOf("://", StringComparison.Ordinal);
        if (schemeSeparator < 0)
        {
            return value;
        }

        var pathStart = value.IndexOf('/', schemeSeparator + 3);
        if (pathStart < 0)
        {
            return value;
        }

        var builder = new StringBuilder(value.Length);
        builder.Append(value, 0, pathStart);
        var cursor = pathStart;
        var scan = pathStart;
        while (scan < value.Length)
        {
            var marker = FindNextHttp(value, scan);
            if (marker < 0)
            {
                break;
            }

            var authorityStart = HttpAuthorityStart(value, marker);
            if (authorityStart < 0 || authorityStart > value.Length)
            {
                scan = marker + 4;
                continue;
            }

            var authorityEnd = value.IndexOfAny(['/', '?', '#'], authorityStart);
            if (authorityEnd < 0)
            {
                authorityEnd = value.Length;
            }

            var at = LastIndexOfChar(value, '@', authorityEnd - 1, authorityStart);
            if (at >= authorityStart)
            {
                builder.Append(value, cursor, authorityStart - cursor);
                cursor = at + 1;
                scan = cursor;
            }
            else
            {
                scan = marker + 4;
            }
        }

        if (cursor < value.Length)
        {
            builder.Append(value, cursor, value.Length - cursor);
        }

        return builder.ToString();
    }

    private static int HttpAuthorityStart(string value, int marker)
    {
        var cursor = marker + 4;
        if (cursor < value.Length && char.ToLowerInvariant(value[cursor]) == 's')
        {
            cursor++;
        }

        if (cursor >= value.Length || value[cursor] != ':')
        {
            return -1;
        }

        cursor++;
        while (cursor < value.Length && value[cursor] is ('/' or '\\'))
        {
            cursor++;
        }

        return cursor;
    }
}

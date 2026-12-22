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
    // and explicit credential shapes (`user:pass...@host`) are rewritten.
    // Every pass advances monotonically over the input, so the total work is
    // linear in the text length.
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
            if (quoted)
            {
                var end = FindQuotedUrlEnd(text, urlStart, text[urlStart - 1]);
                var candidate = text[urlStart..end];
                builder.Append(RedactSingleAddress(candidate));
                cursor = end;
            }
            else
            {
                var end = FindUrlSpanEnd(text, urlStart);
                var candidate = TrimTrailing(text[urlStart..end], out var trailing);
                builder.Append(RedactSingleAddress(candidate));
                builder.Append(trailing);
                cursor = end;
            }
        }

        return builder.ToString();
    }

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

            var nextChar = text[after];
            if (char.IsWhiteSpace(nextChar))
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

                var closing = FindQuotedClosingQuote(text, next, lineEnd, quote);
                return closing >= 0 ? closing : found;
            }

            if (nextChar is '.' or ',' or ';' or ':' or ')' or ']' or '}')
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

    private static int FindQuotedClosingQuote(
        string text,
        int start,
        int lineEnd,
        char quote
    )
    {
        var quotePos = text.IndexOf(quote, start, lineEnd - start);
        if (quotePos < 0)
        {
            return -1;
        }

        for (var index = start; index < quotePos; index++)
        {
            if (text[index] is '(' or ')' or '[' or ']' or '{' or '}')
            {
                return -1;
            }
        }

        var after = quotePos + 1;
        if (after < lineEnd && !char.IsWhiteSpace(text[after]) && text[after] != quote)
        {
            return -1;
        }

        return quotePos;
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
        var hasQuery = firstToken.IndexOfAny(['?', '#']) >= 0;
        if (hasQuery && IsNumericSimpleQuery(firstToken))
        {
            return end;
        }

        var queryDelimiter = hasQuery && EndsQueryDelimiter(firstToken);
        var queryTailStarted = false;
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
            while (tokenEnd < text.Length && !char.IsWhiteSpace(text[tokenEnd]))
            {
                tokenEnd++;
            }

            var token = text[tokenStart..tokenEnd];
            if (hasQuery)
            {
                var afterToken = tokenEnd;
                while (afterToken < text.Length && text[afterToken] is ' ' or '\t')
                {
                    afterToken++;
                }

                var isLastOnLine =
                    afterToken >= text.Length || text[afterToken] is '\r' or '\n';
                if (
                    !ShouldExtendQueryToken(
                        token,
                        ref queryDelimiter,
                        isLastOnLine && !queryTailStarted
                    )
                )
                {
                    break;
                }

                queryTailStarted = true;
                end = tokenEnd;
                position = tokenEnd;
                continue;
            }

            if (IsUrlStructuralToken(token))
            {
                end = tokenEnd;
                position = tokenEnd;
                if (token.IndexOfAny(['?', '#']) >= 0)
                {
                    hasQuery = true;
                    queryDelimiter = EndsQueryDelimiter(token);
                    if (IsNumericSimpleQuery(token))
                    {
                        break;
                    }
                }

                continue;
            }

            if (!IsPlainPathToken(token))
            {
                break;
            }

            if (
                !TryIncludePlainPathTokens(
                    text,
                    tokenEnd,
                    out var includeEnd,
                    out var structuralToken
                )
            )
            {
                break;
            }

            end = includeEnd;
            position = includeEnd;
            if (
                structuralToken is not null
                && structuralToken.IndexOfAny(['?', '#']) >= 0
            )
            {
                hasQuery = true;
                queryDelimiter = EndsQueryDelimiter(structuralToken);
                if (IsNumericSimpleQuery(structuralToken))
                {
                    break;
                }
            }
        }

        return end;
    }

    private static bool TryIncludePlainPathTokens(
        string text,
        int from,
        out int includeEnd,
        out string? structuralToken
    )
    {
        includeEnd = from;
        structuralToken = null;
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
            while (tokenEnd < text.Length && !char.IsWhiteSpace(text[tokenEnd]))
            {
                tokenEnd++;
            }

            var token = text[tokenStart..tokenEnd];
            if (StartsHttpMarkerToken(token))
            {
                return false;
            }

            if (IsUrlStructuralToken(token))
            {
                includeEnd = tokenEnd;
                structuralToken = token;
                return true;
            }

            if (!IsPlainPathToken(token))
            {
                return false;
            }

            position = tokenEnd;
        }

        return false;
    }

    private static bool IsUrlChar(char value) =>
        !char.IsWhiteSpace(value) && !char.IsControl(value) && value is not ('<' or '>');

    private static bool IsUrlStructuralToken(string token)
    {
        if (token.IndexOfAny(['/', '\\', '?', '#', '@', '=', '%', '{', '}', '|']) >= 0)
        {
            return true;
        }

        var colon = token.IndexOf(':');
        return colon > 0 && colon < token.Length - 1;
    }

    private static bool IsPlainPathToken(string token)
    {
        if (token.Length == 0)
        {
            return false;
        }

        foreach (var value in token)
        {
            if (!char.IsLetterOrDigit(value) && value is not ('_' or '-'))
            {
                return false;
            }
        }

        return true;
    }

    private static bool EndsQueryDelimiter(string token) =>
        token.Length > 0 && token[^1] is ';' or ',';

    private static bool ShouldExtendQueryToken(
        string token,
        ref bool delimiter,
        bool isLastOnLine
    )
    {
        var extend = delimiter;
        delimiter = false;
        if (!extend)
        {
            foreach (var value in token)
            {
                if (char.IsAsciiDigit(value))
                {
                    extend = true;
                    break;
                }
            }
        }

        if (!extend)
        {
            extend = IsAllUpperToken(token);
        }

        if (!extend && isLastOnLine)
        {
            extend = IsAllLowerLetterToken(token);
        }

        if (!extend)
        {
            foreach (var value in token)
            {
                if ("/\\?#@=&;,:^'\"%{}|".Contains(value, StringComparison.Ordinal))
                {
                    extend = true;
                    break;
                }
            }
        }

        if (extend)
        {
            delimiter = EndsQueryDelimiter(token);
        }

        return extend;
    }

    private static bool IsAllLowerLetterToken(string token)
    {
        if (token.Length == 0)
        {
            return false;
        }

        foreach (var value in token)
        {
            if (!char.IsAsciiLetterLower(value))
            {
                return false;
            }
        }

        return true;
    }

    private static bool IsAllUpperToken(string token)
    {
        var hasLetter = false;
        foreach (var value in token)
        {
            if (char.IsAsciiLetterLower(value))
            {
                return false;
            }

            if (char.IsAsciiLetterUpper(value))
            {
                hasLetter = true;
            }
        }

        return hasLetter;
    }

    private static bool IsNumericSimpleQuery(string token)
    {
        var queryStart = token.IndexOfAny(['?', '#']);
        if (queryStart < 0 || queryStart == token.Length - 1)
        {
            return false;
        }

        var query = token[(queryStart + 1)..];
        var end = query.Length;
        while (end > 0 && query[end - 1] is '.' or ',' or ')' or ']' or '}')
        {
            end--;
        }

        query = query[..end];
        var equals = query.IndexOf('=');
        if (equals <= 0 || equals == query.Length - 1)
        {
            return false;
        }

        for (var index = 0; index < equals; index++)
        {
            if (
                !char.IsAsciiLetterOrDigit(query[index])
                && query[index] is not ('_' or '-' or '.')
            )
            {
                return false;
            }
        }

        for (var index = equals + 1; index < query.Length; index++)
        {
            if (!char.IsAsciiDigit(query[index]))
            {
                return false;
            }
        }

        return true;
    }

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

        var builder = new StringBuilder();
        var cursor = 0;
        var current = 0;
        while (current < tokens.Count)
        {
            var (start, end, _, _) = tokens[current];
            var token = text[start..end];
            var colon = CredentialColon(token);
            if (colon < 0)
            {
                current++;
                continue;
            }

            var atToken = -1;
            if (token.IndexOf('@', colon + 1) >= 0)
            {
                atToken = current;
            }
            else if (
                current + 1 < tokens.Count
                && tokens[current + 1].Line == tokens[current].Line
            )
            {
                atToken = nextAt[current + 1];
            }

            if (atToken < 0)
            {
                current++;
                continue;
            }

            builder.Append(text[cursor..start]);
            var regionEnd = tokens[atToken].End;
            builder.Append(StripTextually(text[start..regionEnd]));
            cursor = regionEnd;
            current = atToken + 1;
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

        if (colon == 1 && char.IsAsciiLetter(token[0]) && token.Length > 2)
        {
            if (
                token[2] != '/'
                && !token.Contains('?', StringComparison.Ordinal)
                && !token.Contains('#', StringComparison.Ordinal)
                && IsDriveRelativePathShape(token)
            )
            {
                return -1;
            }
        }

        return colon;
    }

    // A drive-relative local path shares `x:...@...` syntax with a single-letter
    // username. Uppercase drive prefixes without a host-like dotted authority
    // stay paths; the ambiguous credential shape is redacted.
    private static bool IsDriveRelativePathShape(string token) =>
        IsDrivePrefixExempt(token) && !HasDottedAuthorityAfterAt(token, '@');

    private static bool IsDrivePrefixExempt(string value) =>
        value.Length >= 2
        && char.IsAsciiLetterUpper(value[0])
        && value[1] == ':'
        && (value.Length == 2 || value[2] is not ('/' or '\\'));

    private static bool HasDottedAuthorityAfterAt(string value, char atMarker)
    {
        var inAuthority = false;
        foreach (var current in value)
        {
            if (current == atMarker)
            {
                inAuthority = true;
                continue;
            }

            if (!inAuthority)
            {
                continue;
            }

            if (current is '/' or '\\' or '?' or '#')
            {
                inAuthority = false;
                continue;
            }

            if (current == '.')
            {
                return true;
            }
        }

        return false;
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

        return StripTextually(trimmed);
    }

    private static string RedactHttpCandidate(string candidate)
    {
        if (HasSeparatedAddress(candidate))
        {
            return RedactSeparatedAddresses(candidate);
        }

        var parts = SplitEmbeddedHttpAddresses(candidate);
        if (parts.Count <= 1)
        {
            return RedactSingleHttpAddress(candidate);
        }

        return string.Join(
            "%20",
            parts.Select(part => RedactSingleHttpAddress(part.Trim()))
        );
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
                    : StripTextually(token)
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

        var segment = token.AsSpan(start, end - start);
        var at = segment.LastIndexOf('@');
        return at > 0 && segment[..at].Contains(':');
    }

    private static bool IsSeparator(char value) => value is '/' or '\\';

    private static List<string> SplitEmbeddedHttpAddresses(string value)
    {
        var parts = new List<string>();
        var start = 0;
        for (var index = 1; index < value.Length; index++)
        {
            if (!IsHttpMarkerAt(value, index) || !char.IsWhiteSpace(value[index - 1]))
            {
                continue;
            }

            var boundary = index - 1;
            while (boundary > start && char.IsWhiteSpace(value[boundary - 1]))
            {
                boundary--;
            }

            var current = value[start..boundary];
            if (current.IndexOfAny(['?', '#']) >= 0)
            {
                if (parts.Count == 0)
                {
                    return [value];
                }

                parts.Add(value[start..]);
                return parts;
            }

            parts.Add(current);
            start = index;
        }

        if (parts.Count == 0)
        {
            return [value];
        }

        parts.Add(value[start..]);
        return parts;
    }

    private static string RedactSingleHttpAddress(string trimmed)
    {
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
        var removals = new List<(int Start, int End)>();
        var segmentStart = 0;
        var earliestCredential = -1;

        void ObserveSegment(int end)
        {
            if (earliestCredential >= 0 || end <= segmentStart)
            {
                return;
            }

            var segment = candidate.AsSpan(segmentStart, end - segmentStart);
            if (
                segment.Contains(':')
                && !IsSchemeOrDrivePrefix(candidate, segmentStart, end)
            )
            {
                earliestCredential = segmentStart;
            }
        }

        for (var index = 0; index < candidate.Length; index++)
        {
            var value = candidate[index];
            if (value is '/' or '\\')
            {
                ObserveSegment(index);
                segmentStart = index + 1;
                continue;
            }

            if (value != '@')
            {
                continue;
            }

            ObserveSegment(index);
            if (earliestCredential >= 0)
            {
                removals.Add((earliestCredential, index + 1));
                earliestCredential = -1;
            }

            segmentStart = index + 1;
        }

        if (removals.Count == 0)
        {
            var cutIndex = candidate.IndexOfAny(['?', '#']);
            return cutIndex < 0 ? candidate : candidate[..cutIndex];
        }

        var builder = new StringBuilder(candidate.Length);
        var cursor = 0;
        foreach (var (start, end) in removals)
        {
            if (start > cursor)
            {
                builder.Append(candidate, cursor, start - cursor);
            }

            cursor = end;
        }

        if (cursor < candidate.Length)
        {
            builder.Append(candidate, cursor, candidate.Length - cursor);
        }

        var visible = builder.ToString();
        var cut = visible.IndexOfAny(['?', '#']);
        return cut < 0 ? visible : visible[..cut];
    }

    private static bool IsSchemeOrDrivePrefix(string visible, int start, int end)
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

        if (IsLocalPath(trimmed))
        {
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

    // Mirrors and token hosts are always URL/hostname fields. They never get a
    // local-path or drive-relative exemption, including for UNC-shaped input.
    public static string RedactUrlAddress(string value)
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

        return StripTextually(trimmed);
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

    private static bool HasLocalCredentials(string value)
    {
        if (!value.Contains('@', StringComparison.Ordinal))
        {
            return false;
        }

        if (IsDrivePath(value) && IsDriveRelative(value) && value.Contains('?'))
        {
            return true;
        }

        var start =
            IsDrivePath(value) && IsDrivePrefixExempt(value) ? 2 : 0;
        var colon = value.IndexOf(':', start);
        if (colon < 0)
        {
            return false;
        }

        return value.IndexOf('@', Math.Max(start, colon + 1)) >= 0;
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
        return RedactEmbeddedHttpPath(builder.Uri.GetLeftPart(UriPartial.Path));
    }

    private static string RedactEmbeddedHttpPath(string value)
    {
        var search = 1;
        while (search < value.Length)
        {
            var marker = -1;
            for (var index = search; index < value.Length; index++)
            {
                if (value[index] is 'h' or 'H' && IsHttpMarkerAt(value, index))
                {
                    marker = index;
                    break;
                }
            }

            if (marker < 0)
            {
                return value;
            }

            var suffix = value[marker..];
            var redacted = RedactHttpCandidate(suffix);
            value = value[..marker] + redacted;
            search = marker + Math.Max(redacted.Length, 1);
        }

        return value;
    }
}

using System.Net;
using System.Text;

namespace Seiko;

public static class Urls
{
    private static readonly HashSet<string> s_diagnosticWords = new(
        StringComparer.OrdinalIgnoreCase
    )
    {
        "aborted",
        "canceled",
        "cancelled",
        "closed",
        "complete",
        "completed",
        "connected",
        "connecting",
        "denied",
        "done",
        "end",
        "error",
        "fail",
        "failed",
        "failure",
        "fatal",
        "fetching",
        "finished",
        "found",
        "invalid",
        "loading",
        "ok",
        "open",
        "opening",
        "parsing",
        "reading",
        "refused",
        "reset",
        "retry",
        "retrying",
        "starting",
        "status",
        "stopped",
        "stopping",
        "success",
        "succeeded",
        "timeout",
        "unavailable",
        "unreachable",
        "warn",
        "warning",
        "writing",
    };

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

    // Free text is scanned once, left to right. URL candidates are rewrites of
    // syntactic URI components; prose credentials use the same structural
    // redactor as structured fields so every exit classifies them identically.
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
                builder.Append(RedactSingleHttpAddress(quotedCandidate));
                cursor = end;
                continue;
            }

            var lineEnd = FindLineEnd(text, urlStart);
            var (candidateEnd, suffixStart) = SplitProseCandidateEnd(
                text,
                urlStart,
                lineEnd
            );
            var candidate = text[urlStart..candidateEnd];
            var trailing = text[candidateEnd..suffixStart];
            var suffix = text[suffixStart..lineEnd];
            var trimmedCandidate = TrimTrailing(candidate, out var punctuation);
            builder.Append(RedactHttpCandidate(trimmedCandidate));
            builder.Append(punctuation);
            builder.Append(trailing);
            builder.Append(suffix);
            cursor = lineEnd;
        }

        return builder.ToString();
    }

    private static int FindLineEnd(string text, int start)
    {
        var index = start;
        while (index < text.Length && text[index] is not ('\r' or '\n'))
        {
            index++;
        }

        return index;
    }

    private static (int CandidateEnd, int SuffixStart) SplitProseCandidateEnd(
        string text,
        int urlStart,
        int lineEnd
    )
    {
        var position = urlStart;
        while (position < lineEnd && !char.IsWhiteSpace(text[position]))
        {
            position++;
        }

        while (position < lineEnd)
        {
            var whitespaceStart = position;
            while (position < lineEnd && char.IsWhiteSpace(text[position]))
            {
                position++;
            }

            if (position >= lineEnd)
            {
                break;
            }

            var tokenStart = position;
            while (position < lineEnd && !char.IsWhiteSpace(text[position]))
            {
                position++;
            }

            if (
                IsDiagnosticStartToken(
                    text,
                    tokenStart,
                    position,
                    lineEnd
                )
            )
            {
                var candidateEnd = whitespaceStart;
                while (
                    candidateEnd > urlStart
                    && char.IsWhiteSpace(text[candidateEnd - 1])
                )
                {
                    candidateEnd--;
                }

                return (candidateEnd, whitespaceStart);
            }
        }

        var end = lineEnd;
        while (end > urlStart && char.IsWhiteSpace(text[end - 1]))
        {
            end--;
        }

        return (end, lineEnd);
    }

    private static bool IsDiagnosticStartToken(
        string text,
        int tokenStart,
        int tokenEnd,
        int lineEnd
    )
    {
        var token = text[tokenStart..tokenEnd];
        if (token.EndsWith(':'))
        {
            return true;
        }

        var normalized = token.TrimEnd('.', ',', ';', ':', '!', '?', ')', ']', '}');
        if (normalized.Length == 0)
        {
            return false;
        }

        var allDigits = true;
        foreach (var value in normalized)
        {
            if (!char.IsAsciiDigit(value))
            {
                allDigits = false;
                break;
            }
        }

        if (allDigits)
        {
            return true;
        }

        if (
            string.Equals(normalized, "http", StringComparison.OrdinalIgnoreCase)
            || string.Equals(normalized, "https", StringComparison.OrdinalIgnoreCase)
        )
        {
            var next = tokenEnd;
            while (next < lineEnd && char.IsWhiteSpace(text[next]))
            {
                next++;
            }

            if (next >= lineEnd)
            {
                return false;
            }

            var numberEnd = next;
            while (numberEnd < lineEnd && !char.IsWhiteSpace(text[numberEnd]))
            {
                numberEnd++;
            }

            var number = text[next..numberEnd]
                .TrimEnd('.', ',', ';', ')', ']', '}');
            if (number.Length == 0)
            {
                return false;
            }

            foreach (var value in number)
            {
                if (!char.IsAsciiDigit(value))
                {
                    return false;
                }
            }

            return true;
        }

        return s_diagnosticWords.Contains(normalized);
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

    private static string RedactSingleHttpAddress(string candidate)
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

        return StripMalformedAddress(trimmed);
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
            if (IsDriveRelative(token))
            {
                if (!LooksLikeDriveUserInfo(token))
                {
                    var relativeColon = token.IndexOf(':', 2);
                    return relativeColon > 0 && relativeColon < token.Length - 1
                        ? relativeColon
                        : -1;
                }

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

    private static bool LooksLikeDriveUserInfo(string value)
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

        var authorityStart = at + 1;
        var authorityEnd = value.IndexOfAny(
            ['/', '\\', '?', '#'],
            authorityStart
        );
        if (authorityEnd < 0)
        {
            authorityEnd = value.Length;
        }

        if (authorityEnd <= authorityStart)
        {
            return false;
        }

        var authority = value[authorityStart..authorityEnd];
        if (
            string.Equals(authority, "localhost", StringComparison.OrdinalIgnoreCase)
            && authorityEnd + 1 < value.Length
            && value[authorityEnd] == '/'
            && value[authorityEnd + 1] == '/'
        )
        {
            return false;
        }

        return IsHostLikeAuthority(authority);
    }

    private static bool IsHostLikeAuthority(string authority)
    {
        if (IPAddress.TryParse(authority, out _))
        {
            return true;
        }

        if (authority.StartsWith("[", StringComparison.Ordinal))
        {
            var close = authority.IndexOf(']');
            if (
                close > 1
                && IPAddress.TryParse(authority[1..close], out _)
            )
            {
                return true;
            }
        }

        var colon = authority.LastIndexOf(':');
        if (colon > 0 && colon < authority.Length - 1)
        {
            var port = authority[(colon + 1)..];
            var allDigits = true;
            foreach (var value in port)
            {
                if (!char.IsAsciiDigit(value))
                {
                    allDigits = false;
                    break;
                }
            }

            if (allDigits && IsHostLikeAuthority(authority[..colon]))
            {
                return true;
            }
        }

        if (string.Equals(authority, "localhost", StringComparison.OrdinalIgnoreCase))
        {
            return true;
        }

        if (!authority.Contains('.', StringComparison.Ordinal))
        {
            return false;
        }

        var labels = authority.Split('.');
        if (labels.Length < 2)
        {
            return false;
        }

        foreach (var label in labels)
        {
            if (label.Length == 0)
            {
                return false;
            }

            foreach (var value in label)
            {
                if (!char.IsAsciiLetterOrDigit(value) && value != '-')
                {
                    return false;
                }
            }
        }

        var lastLabel = labels[^1];
        foreach (var value in lastLabel)
        {
            if (char.IsAsciiLetter(value))
            {
                return true;
            }
        }

        return false;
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
            return !IsDriveRelative(value) || !LooksLikeDriveUserInfo(value);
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

    // One classification and one redaction path for every structured field:
    // addresses, mirrors, token hosts, validation errors and audit arguments.
    public static string RedactAddress(string value) => RedactStructuredAddress(value);

    public static string RedactUrlAddress(string value) => RedactStructuredAddress(value);

    private static string RedactStructuredAddress(string value)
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

        if (IsLocalPathValue(trimmed))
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
            return RedactStructuredAddress(text);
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
    // query, and fragment from the parsed URI; its path is never parsed again.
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

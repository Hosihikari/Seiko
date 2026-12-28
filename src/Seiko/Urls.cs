using System.Security.Cryptography;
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

    // Free text is scanned once, left to right. Each URL token is processed at
    // its whitespace-delimited boundary; following prose keeps its own structure
    // and is never folded into the previous URL. Prose credentials use the same
    // structural redactor as structured fields.
    public static string RedactText(string text)
    {
        if (string.IsNullOrEmpty(text))
        {
            return text;
        }

        return TryRedactDriveRelativeWithTail(text, allowLocalPath: true, out var redacted)
            ? redacted
            : RedactFreeText(text);
    }

    private static bool TryRedactDriveRelativeWithTail(
        string text,
        bool allowLocalPath,
        out string redacted
    )
    {
        redacted = text;
        var leading = 0;
        while (leading < text.Length && char.IsWhiteSpace(text[leading]))
        {
            leading++;
        }

        var trailing = text.Length;
        while (trailing > leading && char.IsWhiteSpace(text[trailing - 1]))
        {
            trailing--;
        }

        if (leading >= trailing)
        {
            return false;
        }

        var trimmed = text[leading..trailing];
        if (
            !IsDriveRelativePath(trimmed)
            || !trimmed.Contains('@', StringComparison.Ordinal)
        )
        {
            return false;
        }

        var tailStart = FindIndependentAddressStart(text, leading, trailing);
        var localEnd = tailStart >= 0 ? tailStart : trailing;
        if (tailStart >= 0)
        {
            while (localEnd > leading && char.IsWhiteSpace(text[localEnd - 1]))
            {
                localEnd--;
            }
        }

        var local = text[leading..localEnd];
        var localRedacted = RedactStructuredAddressCore(
            local,
            tailStart >= 0 || allowLocalPath
        );
        if (tailStart < 0)
        {
            redacted = text[..leading] + localRedacted + text[trailing..];
            return true;
        }

        var tail = text[localEnd..trailing];
        redacted =
            text[..leading] + localRedacted + RedactFreeText(tail) + text[trailing..];
        return true;
    }

    private static int FindIndependentAddressStart(string text, int leading, int trailing)
    {
        var token = new AddressTokenScan();
        for (var index = leading + 1; index < trailing; index++)
        {
            if (
                !IsAddressStartBoundary(text[index - 1])
                || (index == leading + 2 && text[leading + 1] == ':')
            )
            {
                continue;
            }

            if (IsHttpMarkerAt(text, index))
            {
                return index;
            }

            if (
                index + 1 < trailing
                && (
                    (text[index] == '/' && text[index + 1] == '/')
                    || (text[index] == '\\' && text[index + 1] == '\\')
                )
                && ProtocolRelativeHasUserInfo(text, index + 2, trailing)
            )
            {
                return index;
            }

            if (index >= token.TokenEnd)
            {
                token.Prepare(text, index, trailing);
            }

            if (token.IsEmbeddedAddressToken(text, index))
            {
                return index;
            }
        }

        return -1;
    }

    // Scans each whitespace-delimited token once while still answering every
    // boundary candidate inside it in constant time. The previous shape
    // rescanned the suffix from every comma or separator, making long
    // separator-heavy drive-relative values quadratic.
    private struct AddressTokenScan
    {
        private int _tokenEnd;
        private int _trimEnd;
        private int _lastAt;
        private int _lead;
        private bool _leadValid;
        private int _firstAt;
        private bool _firstAtValid;
        private bool _firstAtExhausted;
        private int _colon;
        private bool _colonValid;

        public readonly int TokenEnd => _tokenEnd;

        public void Prepare(string text, int start, int trailing)
        {
            _tokenEnd = start;
            while (_tokenEnd < trailing && !char.IsWhiteSpace(text[_tokenEnd]))
            {
                _tokenEnd++;
            }

            _trimEnd = _tokenEnd;
            while (_trimEnd > start && text[_trimEnd - 1] is ')' or ']' or '}' or '\'' or '"' or ',' or ';')
            {
                _trimEnd--;
            }

            _lastAt = -1;
            for (var index = _trimEnd - 1; index >= start; index--)
            {
                if (text[index] == '@')
                {
                    _lastAt = index;
                    break;
                }
            }

            _leadValid = false;
            _firstAtValid = false;
            _firstAtExhausted = false;
            _colonValid = false;
        }

        public bool IsEmbeddedAddressToken(string text, int start)
        {
            var lead = FindLead(text, start);
            if (lead < _tokenEnd && IsHttpMarkerAt(text, lead))
            {
                return true;
            }

            if (_trimEnd <= lead)
            {
                return false;
            }

            if (
                lead + 1 < _trimEnd
                && (
                    (text[lead] == '/' && text[lead + 1] == '/')
                    || (text[lead] == '\\' && text[lead + 1] == '\\')
                )
                && _lastAt >= lead
            )
            {
                return true;
            }

            var at = FindFirstAt(text, lead);
            if (at <= lead || at >= _trimEnd)
            {
                return false;
            }

            var colon = FindFirstColonAfter(text, lead);
            return colon > lead && colon < at;
        }

        private int FindLead(string text, int start)
        {
            if (!_leadValid || start > _lead)
            {
                _lead = start;
                while (_lead < _tokenEnd && IsAddressWrapper(text[_lead]))
                {
                    _lead++;
                }

                _leadValid = true;
            }

            return _lead;
        }

        private int FindFirstAt(string text, int lead)
        {
            if (_firstAtExhausted)
            {
                return -1;
            }

            if (!_firstAtValid || lead > _firstAt)
            {
                var from = _firstAtValid ? Math.Max(lead, _firstAt + 1) : lead;
                _firstAt = -1;
                for (var index = from; index < _trimEnd; index++)
                {
                    if (text[index] == '@')
                    {
                        _firstAt = index;
                        break;
                    }
                }

                _firstAtValid = true;
                _firstAtExhausted = _firstAt < 0;
            }

            return _firstAt;
        }

        private int FindFirstColonAfter(string text, int lead)
        {
            if (_colonValid && _colon > lead)
            {
                return _colon;
            }

            if (_colonValid && _colon < 0)
            {
                return -1;
            }

            var from = lead + 1;
            if (_colonValid && _colon + 1 > from)
            {
                from = _colon + 1;
            }

            _colon = -1;
            for (var index = from; index < _trimEnd; index++)
            {
                if (text[index] == ':')
                {
                    _colon = index;
                    break;
                }
            }

            _colonValid = true;
            return _colon;
        }
    }

    private static bool IsAddressStartBoundary(char value) =>
        char.IsWhiteSpace(value)
        || value is '\'' or '"' or '(' or '[' or '{' or ',' or ';' or ':' or '<'
            or ')' or ']' or '}' or '>' or '|';

    private static bool ProtocolRelativeHasUserInfo(string text, int start, int trailing)
    {
        var end = start;
        while (
            end < trailing
            && text[end] is not ('/' or '\\' or '?' or '#' or ' ' or '\t' or '\r' or '\n')
        )
        {
            end++;
        }

        return end > start
            && text.AsSpan(start, end - start).Contains('@');
    }

    private static string RedactFreeText(string text)
    {
        var builder = new StringBuilder(text.Length);
        var cursor = 0;
        var hadUrl = false;
        QuotedUrlScan? quotedScan = null;
        FreeTextTokens? tokens = null;
        while (cursor < text.Length)
        {
            var urlStart = FindNextHttp(text, cursor);
            if (urlStart < 0)
            {
                builder.Append(RedactProse(text[cursor..], preservePathIdentity: hadUrl));
                break;
            }

            if (urlStart > cursor)
            {
                var proseEnd = urlStart;
                while (proseEnd > cursor && text[proseEnd - 1] is ' ' or '\t')
                {
                    proseEnd--;
                }

                builder.Append(RedactProse(text[cursor..proseEnd], preservePathIdentity: hadUrl));
                builder.Append(text, proseEnd, urlStart - proseEnd);
            }

            hadUrl = true;
            var quoted = urlStart > 0 && text[urlStart - 1] is '\'' or '"';
            if (quoted)
            {
                quotedScan ??= new QuotedUrlScan(text);
                var end = quotedScan.FindEnd(urlStart, text[urlStart - 1]);
                var quotedCandidate = text[urlStart..end];
                builder.Append(RedactHttpCandidate(quotedCandidate));
                cursor = end;
                continue;
            }

            var urlEnd = ScanUrlEnd(text, urlStart);

            var extendedOpenCredential = false;
            if (HasOpenCredential(text.AsSpan(urlStart, urlEnd - urlStart), text, urlEnd))
            {
                tokens ??= new FreeTextTokens(text);
                var atEnd = tokens.FindNextAtTokenEnd(urlEnd);
                if (atEnd >= 0)
                {
                    urlEnd = atEnd;
                    extendedOpenCredential = true;
                }
            }

            var candidate = extendedOpenCredential
                ? StripOpenCredentialPrefix(text[urlStart..urlEnd])
                : text[urlStart..urlEnd];
            var hasQuery = candidate.IndexOfAny(['?', '#']) >= 0;
            var trimmedCandidate = TrimTrailing(candidate, out var punctuation);
            builder.Append(RedactHttpCandidate(trimmedCandidate));
            builder.Append(punctuation);
            cursor = hasQuery ? SkipQueryTail(text, urlEnd, builder) : urlEnd;
        }

        return builder.ToString();
    }

    private static string StripOpenCredentialPrefix(string candidate)
    {
        var schemeColon = candidate.IndexOf(':');
        if (schemeColon < 0)
        {
            return candidate;
        }

        var start = schemeColon + 1;
        while (start < candidate.Length && candidate[start] is '/' or '\\')
        {
            start++;
        }

        var at = candidate.LastIndexOf('@');
        return at >= start ? candidate[..start] + candidate[(at + 1)..] : candidate;
    }

    // Whitespace token index for look-ahead from an unclosed HTTP userinfo
    // token to the next token carrying '@' on the same line.
    private sealed class FreeTextTokens
    {
        private readonly List<(int Start, int End, int Line)> _tokens = [];
        private readonly int[] _nextAt;
        private int _cursor;
        private int _lastFrom;

        public FreeTextTokens(string text)
        {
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

                _tokens.Add((start, index, line));
            }

            _nextAt = new int[_tokens.Count];
            var nearest = -1;
            for (var tokenIndex = _tokens.Count - 1; tokenIndex >= 0; tokenIndex--)
            {
                if (
                    tokenIndex == _tokens.Count - 1
                    || _tokens[tokenIndex + 1].Line != _tokens[tokenIndex].Line
                )
                {
                    nearest = -1;
                }

                var (start, end, _) = _tokens[tokenIndex];
                if (text.AsSpan(start, end - start).Contains('@'))
                {
                    nearest = tokenIndex;
                }

                _nextAt[tokenIndex] = nearest;
            }
        }

        public int FindNextAtTokenEnd(int from)
        {
            if (from < _lastFrom)
            {
                _cursor = 0;
            }

            _lastFrom = from;
            while (_cursor < _tokens.Count && _tokens[_cursor].End < from)
            {
                _cursor++;
            }

            if (_cursor >= _tokens.Count)
            {
                return -1;
            }

            var line = _tokens[_cursor].Line;
            while (_cursor < _tokens.Count && _tokens[_cursor].Start < from)
            {
                _cursor++;
            }

            if (_cursor >= _tokens.Count)
            {
                return -1;
            }

            var at = _nextAt[_cursor];
            return at >= 0 && _tokens[at].Line == line ? _tokens[at].End : -1;
        }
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

    private static bool IsUrlChar(char value) =>
        !char.IsWhiteSpace(value) && !char.IsControl(value) && value is not ('<' or '>');

    private static bool HasOpenCredential(ReadOnlySpan<char> token, string text, int tokenEnd)
    {
        if (
            token.IndexOf("://", StringComparison.Ordinal) < 0
            && !token.StartsWith("https:/", StringComparison.OrdinalIgnoreCase)
            && !token.StartsWith("http:/", StringComparison.OrdinalIgnoreCase)
        )
        {
            return false;
        }

        var schemeColon = token.IndexOf(':');
        if (schemeColon < 0)
        {
            return false;
        }

        var start = schemeColon + 1;
        while (start < token.Length && token[start] is '/' or '\\')
        {
            start++;
        }

        var end = start;
        while (end < token.Length && token[end] is not ('/' or '\\' or '?' or '#'))
        {
            end++;
        }

        if (end <= start)
        {
            return false;
        }

        var authority = token[start..end];
        if (authority.Contains('@'))
        {
            return false;
        }

        if (authority.IndexOf(':') < 0)
        {
            return false;
        }

        if (IsCompleteAuthority(authority))
        {
            // A normal authority is complete at whitespace. Only a following
            // credential token that itself carries a path continues an open
            // userinfo; a package spec or a separate address token is its own
            // value and must not swallow the completed address.
            return NextTokenContinuesAuthority(text, tokenEnd);
        }

        return true;
    }

    private static bool IsCompleteAuthority(ReadOnlySpan<char> authority)
    {
        if (authority.Length == 0)
        {
            return false;
        }

        if (authority[0] == '[')
        {
            var close = authority.IndexOf(']');
            if (close < 0)
            {
                return false;
            }

            var rest = authority[(close + 1)..];
            return rest.IsEmpty
                || (rest.Length > 1 && rest[0] == ':' && IsAllAsciiDigits(rest[1..]));
        }

        var colon = authority.IndexOf(':');
        if (colon <= 0 || colon >= authority.Length - 1)
        {
            return false;
        }

        return authority[(colon + 1)..].IndexOf(':') < 0
            && IsAllAsciiDigits(authority[(colon + 1)..]);
    }

    private static bool NextTokenContinuesAuthority(string text, int from)
    {
        var index = from;
        while (index < text.Length && text[index] is ' ' or '\t')
        {
            index++;
        }

        if (index >= text.Length || text[index] is '\r' or '\n')
        {
            return false;
        }

        var start = index;
        while (
            index < text.Length
            && text[index] is not (' ' or '\t' or '\r' or '\n')
        )
        {
            index++;
        }

        var token = text.AsSpan(start, index - start);
        if (TokenStartsHttp(text, start, index))
        {
            return false;
        }

        var at = token.IndexOf('@');
        if (at <= 0 || at >= token.Length - 1)
        {
            return false;
        }

        var hostStart = at + 1;
        var hostEnd = hostStart;
        while (
            hostEnd < token.Length
            && token[hostEnd] is not ('/' or '\\' or '?' or '#')
        )
        {
            hostEnd++;
        }

        var host = token[hostStart..hostEnd];
        var port = host.IndexOf(':');
        if (port >= 0)
        {
            if (!IsAllAsciiDigits(host[(port + 1)..]))
            {
                return false;
            }

            host = host[..port];
        }

        return IsAddressLiteralHost(host);
    }

    private static bool IsAllAsciiDigits(ReadOnlySpan<char> value)
    {
        if (value.Length == 0)
        {
            return false;
        }

        foreach (var current in value)
        {
            if (!char.IsAsciiDigit(current))
            {
                return false;
            }
        }

        return true;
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

    private static int FindLineEnd(string text, int start)
    {
        var index = start;
        while (index < text.Length && text[index] is not ('\r' or '\n'))
        {
            index++;
        }

        return index;
    }

    private static int SkipQueryTail(string text, int from, StringBuilder builder)
    {
        var cursor = from;
        while (true)
        {
            var whitespaceStart = cursor;
            while (cursor < text.Length && text[cursor] is ' ' or '\t')
            {
                cursor++;
            }

            if (cursor >= text.Length)
            {
                return text.Length;
            }

            if (text[cursor] is '\r' or '\n')
            {
                return cursor;
            }

            var tokenStart = cursor;
            if (TokenStartsWithHttp(text, tokenStart))
            {
                AppendTailQuote(builder, text, whitespaceStart);
                builder.Append(text, whitespaceStart, tokenStart - whitespaceStart);
                return tokenStart;
            }

            while (cursor < text.Length && text[cursor] is not (' ' or '\t' or '\r' or '\n'))
            {
                cursor++;
            }

            if (IsDiagnosticTailStart(text, tokenStart))
            {
                AppendTailQuote(builder, text, whitespaceStart);
                builder.Append(text, whitespaceStart, tokenStart - whitespaceStart);
                return tokenStart;
            }
        }
    }

    private static bool TokenStartsWithHttp(string text, int start)
    {
        var probe = start;
        while (probe < text.Length && IsAddressWrapper(text[probe]))
        {
            probe++;
        }

        return probe < text.Length && IsHttpMarkerAt(text, probe);
    }

    private static void AppendTailQuote(StringBuilder builder, string text, int whitespaceStart)
    {
        if (
            whitespaceStart <= 0
            || builder.Length > 0 && builder[^1] == text[whitespaceStart - 1]
        )
        {
            return;
        }

        var quote = text[whitespaceStart - 1];
        if (quote is not ('\'' or '"'))
        {
            return;
        }

        var lineStart = whitespaceStart - 1;
        while (lineStart > 0 && text[lineStart - 1] is not ('\r' or '\n'))
        {
            lineStart--;
        }

        for (var index = lineStart; index < whitespaceStart - 1; index++)
        {
            if (text[index] == quote)
            {
                builder.Append(quote);
                return;
            }
        }
    }

    private static bool TokenStartsHttp(string text, int start, int end)
    {
        var probe = start;
        while (probe < end && IsAddressWrapper(text[probe]))
        {
            probe++;
        }

        return probe < end && IsHttpMarkerAt(text, probe);
    }

    private static bool IsAddressWrapper(char value) =>
        value
            is '\''
                or '"'
                or '('
                or '['
                or '{'
                or ','
                or ';'
                or ':'
                or '<';

    private static int ScanUrlEnd(string text, int urlStart)
    {
        var index = urlStart;
        var query = -1;
        while (index < text.Length && IsUrlChar(text[index]))
        {
            var current = text[index];
            if (query < 0 && current is '?' or '#')
            {
                query = index;
            }

            if (
                query >= 0
                && index > query
                && IsAddressSeparator(current)
                && index + 1 < text.Length
                && IsHttpMarkerAt(text, index + 1)
            )
            {
                return index;
            }

            index++;
        }

        return index;
    }

    private static bool IsAddressSeparator(char value) =>
        value is ',' or ';' or ':' or '|';

    private static bool SkipProseQueryTail(
        string text,
        List<(int Start, int End, int Line, bool HasAt)> tokens,
        int current,
        int line,
        int lineEnd,
        StringBuilder builder,
        out int nextToken,
        out int nextCursor
    )
    {
        nextToken = current + 1;
        nextCursor = tokens[current].End;
        var tokenEnd = tokens[current].End;
        for (var probe = current + 1; probe < tokens.Count; probe++)
        {
            var (start, _, tokenLine, _) = tokens[probe];
            if (tokenLine != line)
            {
                break;
            }

            var words = new string[DiagnosticWordLimit];
            var count = 0;
            var wordIndex = probe;
            var stoppedAtBoundary = false;
            for (; wordIndex < tokens.Count && count < words.Length; wordIndex++)
            {
                if (tokens[wordIndex].Line != line)
                {
                    break;
                }

                var token = tokens[wordIndex];
                var word = text[token.Start..token.End];
                words[count++] = word;
                if (word[^1] is '\'' or '"')
                {
                    wordIndex++;
                    stoppedAtBoundary = true;
                    break;
                }
            }

            var hasMore =
                !stoppedAtBoundary
                && wordIndex < tokens.Count
                && tokens[wordIndex].Line == line;
            if (IsDiagnosticTail(words, count, hasMore))
            {
                var whitespaceStart = start;
                while (whitespaceStart > tokenEnd && text[whitespaceStart - 1] is ' ' or '\t')
                {
                    whitespaceStart--;
                }

                AppendTailQuote(builder, text, whitespaceStart);
                builder.Append(text, whitespaceStart, start - whitespaceStart);
                nextToken = probe;
                nextCursor = start;
                return true;
            }
        }

        nextCursor = lineEnd;
        nextToken = tokens.Count;
        for (var probe = current + 1; probe < tokens.Count; probe++)
        {
            if (tokens[probe].Start >= lineEnd)
            {
                nextToken = probe;
                break;
            }
        }

        return true;
    }

    private const int DiagnosticWordLimit = 8;

    private static bool IsDiagnosticTailStart(string text, int start)
    {
        var words = new string[DiagnosticWordLimit];
        var count = ReadDiagnosticWords(text, start, words, out var hasMore);
        return IsDiagnosticTail(words, count, hasMore);
    }

    private static int ReadDiagnosticWords(
        string text,
        int start,
        string[] words,
        out bool hasMore
    )
    {
        hasMore = false;
        var count = 0;
        var cursor = start;
        while (true)
        {
            while (cursor < text.Length && text[cursor] is ' ' or '\t')
            {
                cursor++;
            }

            if (cursor >= text.Length || text[cursor] is '\r' or '\n')
            {
                break;
            }

            if (count == words.Length)
            {
                hasMore = true;
                break;
            }

            var wordStart = cursor;
            while (cursor < text.Length && text[cursor] is not (' ' or '\t' or '\r' or '\n'))
            {
                cursor++;
            }

            var word = text[wordStart..cursor];
            words[count++] = word;
            if (word[^1] is '\'' or '"')
            {
                break;
            }
        }

        return count;
    }

    private static bool IsDiagnosticTail(string[] words, int count, bool hasMore)
    {
        if (count == 0 || hasMore)
        {
            return false;
        }

        return IsDiagnosticPhrase(words, count) || IsDiagnosticWithStructuredSuffix(words, count);
    }

    private static bool IsDiagnosticPhrase(string[] words, int count)
    {
        var first = CleanDiagnosticWord(words[0]);
        if (count == 1)
        {
            return IsSingleDiagnosticWord(first)
                || IsUnsegmentedDiagnosticWord(words[0])
                || IsProtocolDiagnosticToken(words[0])
                || IsStructuredDiagnosticCodeToken(words[0]);
        }

        var second = CleanDiagnosticWord(words[1]);
        if (first == "http" && count == 2 && IsAllAsciiDigits(second))
        {
            return second.Length == 3;
        }

        if (
            (first is "status:" or "status=")
            && count == 2
            && IsDiagnosticStatusValue(second)
        )
        {
            return true;
        }

        return AllWordsAreDiagnosticTerms(words, 0, count)
            || IsCompositionalDiagnosticPhrase(words, count);
    }

    // Ordinary words are allowed when the phrase has a diagnostic anchor, so
    // unseen combinations such as "disk full" or "request entity too large"
    // survive without extending a phrase table. Prefix markers keep their
    // stricter old behavior so "error secret" still hides. Protocol/version
    // tokens and numeric error codes count as structured diagnostic evidence.
    private static bool IsCompositionalDiagnosticPhrase(string[] words, int count)
    {
        if (count < 2)
        {
            return false;
        }

        var first = CleanDiagnosticWord(words[0]);
        var knownCount = 0;
        var unknownCount = 0;
        var firstKnown = false;
        var hasUnsegmented = false;
        var hasAllCapsUnknown = false;
        var hasCode = false;
        for (var index = 0; index < count; index++)
        {
            var token = words[index];
            var clean = CleanDiagnosticWord(token);
            if (IsDiagnosticTerm(clean) || IsStructuredDiagnosticSuffixWord(token))
            {
                knownCount++;
                firstKnown |= index == 0;
                continue;
            }

            if (IsErrorDomainIdentifier(token))
            {
                knownCount++;
                firstKnown |= index == 0;
                continue;
            }

            var isCode = IsDiagnosticCodeWord(token);
            if (IsProtocolDiagnosticToken(token) || isCode)
            {
                knownCount++;
                firstKnown |= index == 0;
                hasCode |= isCode;
                continue;
            }

            if (!IsOrdinaryDiagnosticWord(token) && !IsUnsegmentedDiagnosticWord(token))
            {
                return false;
            }

            hasAllCapsUnknown |= IsAllUppercaseAsciiWord(TrimDiagnosticWord(token));
            hasUnsegmented |= ContainsNonAsciiLetter(token);
            unknownCount++;
        }

        if (hasAllCapsUnknown)
        {
            // All-caps ordinary words are accepted only as part of a fully
            // uppercase phrase (not a two-word pair such as "dns SECRET"),
            // without a numeric code or mixed-case words.
            if (
                count < 3
                || hasCode
                || !AllWordsHaveNoLowercaseAscii(words, count)
                || first is ("status:" or "status=")
            )
            {
                return false;
            }
        }

        if (hasUnsegmented)
        {
            return true;
        }

        if (knownCount == 0)
        {
            return false;
        }

        if (unknownCount == 0)
        {
            return true;
        }

        if (IsSingleDiagnosticWord(CleanDiagnosticWord(words[0])) && KeepsStrictPrefix(first))
        {
            return false;
        }

        return count >= 3 || firstKnown;
    }

    // These leading words announce an outcome or status rather than a normal
    // error phrase, so they keep the old strict boundary (for example
    // "error secret" still hides). Other single-word diagnostics such as
    // "invalid" may prefix ordinary descriptive words ("invalid argument").
    private static bool KeepsStrictPrefix(string first) =>
        first
            is "error"
                or "fail"
                or "failed"
                or "failure"
                or "timeout"
                or "retry"
                or "done"
                or "success"
                or "succeeded"
                or "complete"
                or "completed"
        || first.StartsWith("status", StringComparison.Ordinal)
        || (first.Length == 3 && IsAllAsciiDigits(first));

    private static bool IsAllUppercaseAsciiWord(string word)
    {
        var hasLetter = false;
        foreach (var character in word)
        {
            if (char.IsAsciiLetterLower(character))
            {
                return false;
            }

            hasLetter |= char.IsAsciiLetterUpper(character);
        }

        return hasLetter;
    }

    private static bool AllWordsHaveNoLowercaseAscii(string[] words, int count)
    {
        for (var index = 0; index < count; index++)
        {
            foreach (var character in TrimDiagnosticWord(words[index]))
            {
                if (char.IsAsciiLetterLower(character))
                {
                    return false;
                }
            }
        }

        return true;
    }

    private static bool IsProtocolDiagnosticToken(string token)
    {
        var word = TrimDiagnosticWord(token);
        var split = 0;
        while (
            split < word.Length
            && char.IsAsciiLetter(word[split])
            && !(split >= 2 && word[split] is 'v' or 'V')
        )
        {
            split++;
        }

        if (split < 2 || split >= word.Length)
        {
            return false;
        }

        var name = word[..split].ToLowerInvariant();
        if (
            name
                is not (
                    "http"
                    or "https"
                    or "tls"
                    or "ssl"
                    or "ftp"
                    or "sftp"
                    or "smtp"
                    or "imap"
                    or "pop3"
                    or "spdy"
                    or "quic"
                    or "tcp"
                    or "udp"
                )
        )
        {
            return false;
        }

        var version = word[split..];
        if (version[0] is '/' or 'v' or 'V')
        {
            version = version[1..];
        }

        if (version.Length == 0)
        {
            return false;
        }

        var hasDigit = false;
        foreach (var character in version)
        {
            if (char.IsAsciiDigit(character))
            {
                hasDigit = true;
                continue;
            }

            if (character != '.')
            {
                return false;
            }
        }

        return hasDigit;
    }

    private static bool IsDiagnosticCodeWord(string token)
    {
        var core = TrimDiagnosticWord(token);
        if (core.Length is >= 1 and <= 8 && IsAllAsciiDigits(core))
        {
            return true;
        }

        if (
            core.Length is >= 3 and <= 18
            && core.StartsWith("0x", StringComparison.OrdinalIgnoreCase)
            && core[2..].All(char.IsAsciiHexDigit)
        )
        {
            return true;
        }

        if (IsErrnoDiagnosticToken(core))
        {
            return true;
        }

        return IsSymbolicErrorCode(core);
    }

    private static bool IsErrnoDiagnosticToken(string token)
    {
        if (
            token.Length <= 6
            || !token.StartsWith("errno", StringComparison.OrdinalIgnoreCase)
            || token[5] is not ('=' or ':')
        )
        {
            return false;
        }

        var value = token[6..];
        if (value.Length is >= 1 and <= 8 && IsAllAsciiDigits(value))
        {
            return true;
        }

        return IsSymbolicErrorCode(value);
    }

    private static bool IsStructuredDiagnosticCodeToken(string token)
    {
        if (IsProtocolDiagnosticToken(token))
        {
            return true;
        }

        var core = TrimDiagnosticWord(token);
        if (IsAllAsciiDigits(core))
        {
            return core.Length == 3 || IsSignedDiagnosticNumericToken(token);
        }

        return IsDiagnosticCodeWord(token);
    }

    private static bool IsSignedDiagnosticNumericToken(string token)
    {
        var index = 0;
        while (
            index < token.Length
            && IsDiagnosticCodePunctuation(token[index])
            && token[index] is not ('-' or '+')
        )
        {
            index++;
        }

        if (index >= token.Length || token[index] is not ('-' or '+'))
        {
            return false;
        }

        var digitsStart = ++index;
        while (index < token.Length && char.IsAsciiDigit(token[index]))
        {
            index++;
        }

        var digitCount = index - digitsStart;
        if (digitCount is < 1 or > 8)
        {
            return false;
        }

        while (index < token.Length && IsDiagnosticCodePunctuation(token[index]))
        {
            index++;
        }

        return index == token.Length;
    }

    // Platform and protocol error domains are identifiers beside a numeric
    // error code, such as HRESULT, WinError and NSURLErrorDomain. Requiring a
    // domain/status spelling and identifier casing keeps ordinary mixed-case
    // words such as "SeCrEt" in the ordinary-word path.
    private static bool IsErrorDomainIdentifier(string token)
    {
        var word = TrimDiagnosticWord(token);
        if (word.Length is < 3 or > 64 || !char.IsAsciiLetter(word[0]))
        {
            return false;
        }

        var upper = 0;
        var lower = 0;
        foreach (var character in word)
        {
            if (char.IsAsciiLetterUpper(character))
            {
                upper++;
                continue;
            }

            if (char.IsAsciiLetterLower(character))
            {
                lower++;
                continue;
            }

            if (!char.IsAsciiDigit(character) && character != '_')
            {
                return false;
            }
        }

        if (lower == 0)
        {
            return word.Equals("HRESULT", StringComparison.OrdinalIgnoreCase)
                || word.Equals("NTSTATUS", StringComparison.OrdinalIgnoreCase)
                || word.Equals("SQLSTATE", StringComparison.OrdinalIgnoreCase)
                || word.Equals("OSSTATUS", StringComparison.OrdinalIgnoreCase)
                || word.EndsWith("ERROR", StringComparison.Ordinal)
                || word.EndsWith("STATUS", StringComparison.Ordinal)
                || word.EndsWith("RESULT", StringComparison.Ordinal)
                || word.EndsWith("STATE", StringComparison.Ordinal);
        }

        return upper >= 2
            && (
                word.Contains("Error", StringComparison.Ordinal)
                || word.EndsWith("Domain", StringComparison.Ordinal)
                || word.EndsWith("Status", StringComparison.Ordinal)
                || word.EndsWith("Result", StringComparison.Ordinal)
                || word.EndsWith("Exception", StringComparison.Ordinal)
            );
    }

    private static bool IsSymbolicErrorCode(string word)
    {
        var start = word.StartsWith("WSA", StringComparison.Ordinal) ? 3 : 0;
        if (
            word.Length - start < 3
            || word[start] != 'E'
            || word.Length > 32
        )
        {
            return false;
        }

        for (var index = start + 1; index < word.Length; index++)
        {
            var character = word[index];
            if (
                !char.IsAsciiLetterUpper(character)
                && !char.IsAsciiDigit(character)
                && character != '_'
            )
            {
                return false;
            }
        }

        return true;
    }

    private static bool IsOrdinaryDiagnosticWord(string token)
    {
        var word = TrimDiagnosticWord(token);
        if (word.Length < 2)
        {
            return false;
        }

        var letters = 0;
        var allLower = true;
        var allUpper = true;
        var titleCase = true;
        var sentenceCase = true;
        var asciiOnly = true;
        var seenLetter = false;
        var segmentStart = true;
        for (var index = 0; index < word.Length; index++)
        {
            var current = word[index];
            if (current == '-')
            {
                if (segmentStart || index == word.Length - 1 || word[index + 1] == '-')
                {
                    return false;
                }

                segmentStart = true;
                continue;
            }

            if (!char.IsLetter(current))
            {
                return false;
            }

            letters++;
            if (!char.IsAscii(current))
            {
                asciiOnly = false;
                seenLetter = true;
                segmentStart = false;
                continue;
            }

            var lower = char.IsAsciiLetterLower(current);
            allLower &= lower;
            allUpper &= !lower;
            titleCase &= segmentStart ? !lower : lower;
            sentenceCase &= seenLetter ? lower : !lower;
            seenLetter = true;
            segmentStart = false;
        }

        if (letters < 2 || segmentStart)
        {
            return false;
        }

        return allLower || (allUpper && asciiOnly) || titleCase || sentenceCase;
    }

    private static bool IsUnsegmentedDiagnosticWord(string token)
    {
        var word = TrimDiagnosticWord(token);
        if (word.Length < 2 || !ContainsNonAsciiLetter(word))
        {
            return false;
        }

        var letters = 0;
        var segmentStart = true;
        foreach (var current in word)
        {
            if (current == '-')
            {
                if (segmentStart)
                {
                    return false;
                }

                segmentStart = true;
                continue;
            }

            if (char.IsLetter(current))
            {
                if (char.IsAscii(current) && !char.IsAsciiLetterLower(current))
                {
                    return false;
                }

                letters++;
                segmentStart = false;
                continue;
            }

            if (!char.IsPunctuation(current) && !char.IsSymbol(current))
            {
                return false;
            }

            if (segmentStart)
            {
                return false;
            }
        }

        return letters >= 2 && !segmentStart;
    }

    private static bool ContainsNonAsciiLetter(string word) =>
        word.Any(character => char.IsLetter(character) && !char.IsAscii(character));

    // Phrases are compositional rather than a fixed phrase table: every word
    // must belong to the diagnostic vocabulary, with at least one content
    // word beyond connectors/modifiers. This admits unseen combinations such
    // as "cannot resolve hostname" and "operation canceled" without letting
    // arbitrary secret-shaped words qualify.
    private static bool AllWordsAreDiagnosticTerms(string[] words, int start, int count)
    {
        if (count <= 0 || count > DiagnosticWordLimit)
        {
            return false;
        }

        var hasContent = false;
        for (var index = start; index < count; index++)
        {
            var word = CleanDiagnosticWord(words[index]);
            if (!IsDiagnosticTerm(word))
            {
                return false;
            }

            if (!s_diagnosticConnectors.Contains(word))
            {
                hasContent = true;
            }
        }

        return hasContent;
    }

    private static bool IsDiagnosticTerm(string word) =>
        s_diagnosticTerms.Contains(word)
        || s_diagnosticConnectors.Contains(word)
        || IsDiagnosticInflection(word)
        || IsDiagnosticHyphenTerm(word);

    private static bool IsDiagnosticHyphenTerm(string word)
    {
        if (!word.Contains('-', StringComparison.Ordinal))
        {
            return false;
        }

        var parts = word.Split('-');
        if (parts.Length < 2)
        {
            return false;
        }

        foreach (var part in parts)
        {
            if (part.Length == 0)
            {
                return false;
            }

            if (
                !s_diagnosticTerms.Contains(part)
                && !s_diagnosticConnectors.Contains(part)
                && !IsDiagnosticInflection(part)
            )
            {
                return false;
            }
        }

        return true;
    }

    private static bool IsDiagnosticInflection(string word)
    {
        if (word.Length < 5 || !word.All(char.IsAsciiLetter))
        {
            return false;
        }

        foreach (
            var suffix in new[] { "ing", "ed", "able", "ible", "less", "ous", "ive" }
        )
        {
            if (
                word.EndsWith(suffix, StringComparison.Ordinal)
                && s_diagnosticTerms.Contains(word[..^suffix.Length])
            )
            {
                return true;
            }
        }

        return false;
    }

    private static readonly HashSet<string> s_diagnosticConnectors = new(
        StringComparer.Ordinal
    )
    {
        "a",
        "about",
        "after",
        "again",
        "against",
        "all",
        "already",
        "also",
        "an",
        "and",
        "any",
        "are",
        "as",
        "at",
        "be",
        "because",
        "been",
        "before",
        "between",
        "but",
        "by",
        "during",
        "each",
        "even",
        "ever",
        "every",
        "for",
        "from",
        "had",
        "has",
        "have",
        "here",
        "if",
        "in",
        "into",
        "is",
        "it",
        "its",
        "just",
        "many",
        "more",
        "next",
        "no",
        "not",
        "now",
        "of",
        "on",
        "once",
        "one",
        "only",
        "onto",
        "or",
        "over",
        "so",
        "some",
        "still",
        "than",
        "that",
        "the",
        "then",
        "there",
        "these",
        "this",
        "those",
        "through",
        "to",
        "too",
        "under",
        "very",
        "was",
        "were",
        "when",
        "while",
        "with",
        "within",
        "without",
        "yet",
    };

    private static readonly HashSet<string> s_diagnosticTerms = new(StringComparer.Ordinal)
    {
        "aborted",
        "access",
        "address",
        "argument",
        "authentication",
        "authorization",
        "available",
        "bad",
        "blocked",
        "body",
        "broken",
        "buffer",
        "busy",
        "call",
        "canceled",
        "cancelled",
        "cannot",
        "certificate",
        "chain",
        "client",
        "close",
        "closed",
        "complete",
        "completed",
        "conflict",
        "connect",
        "connected",
        "connecting",
        "connection",
        "connections",
        "content",
        "corrupt",
        "corrupted",
        "decode",
        "decoding",
        "denied",
        "descriptor",
        "disconnected",
        "disk",
        "directory",
        "dns",
        "domain",
        "done",
        "down",
        "duplicate",
        "empty",
        "encode",
        "encoding",
        "end",
        "entity",
        "eof",
        "errno",
        "econnaborted",
        "econnrefused",
        "econnreset",
        "ehostunreach",
        "enetunreach",
        "enotfound",
        "etimedout",
        "error",
        "errors",
        "exceeded",
        "exhausted",
        "expired",
        "fail",
        "failed",
        "failing",
        "failure",
        "family",
        "file",
        "finish",
        "finished",
        "forbidden",
        "format",
        "found",
        "full",
        "function",
        "gateway",
        "handshake",
        "handshaking",
        "handle",
        "header",
        "headers",
        "host",
        "hostname",
        "hostnames",
        "http",
        "https",
        "illegal",
        "implemented",
        "incomplete",
        "insecure",
        "input",
        "input/output",
        "interrupted",
        "invalid",
        "io",
        "i/o",
        "large",
        "length",
        "limit",
        "link",
        "list",
        "load",
        "loading",
        "long",
        "lookup",
        "lost",
        "malformed",
        "medium",
        "message",
        "mismatched",
        "missing",
        "name",
        "network",
        "number",
        "nxdomain",
        "ok",
        "okay",
        "open",
        "operation",
        "operations",
        "option",
        "out",
        "output",
        "overflow",
        "oversized",
        "parse",
        "parsing",
        "payload",
        "peer",
        "permission",
        "permitted",
        "pipe",
        "port",
        "process",
        "protocol",
        "proxy",
        "query",
        "quota",
        "range",
        "read",
        "reading",
        "receive",
        "receiving",
        "redirect",
        "redirected",
        "redirecting",
        "redirects",
        "refused",
        "rejected",
        "remote",
        "request",
        "required",
        "resolution",
        "resolve",
        "resolved",
        "resolving",
        "resource",
        "resources",
        "reset",
        "response",
        "result",
        "retry",
        "retrylater",
        "retrying",
        "return",
        "seek",
        "send",
        "sending",
        "server",
        "servfail",
        "service",
        "signature",
        "size",
        "slow",
        "socket",
        "ssl",
        "stale",
        "start",
        "started",
        "status",
        "space",
        "stop",
        "stopped",
        "stream",
        "streams",
        "succeed",
        "succeeded",
        "succeeding",
        "success",
        "such",
        "system",
        "text",
        "timeout",
        "timeouts",
        "timed",
        "temporarily",
        "left",
        "device",
        "tls",
        "truncated",
        "unable",
        "unavailable",
        "unauthorized",
        "unhandled",
        "unknown",
        "unreachable",
        "unrecognized",
        "unsupported",
        "unexpected",
        "upstream",
        "value",
        "verification",
        "verify",
        "verifying",
        "wait",
        "waiting",
        "write",
        "writing",
    };

    private static bool IsDiagnosticWithStructuredSuffix(string[] words, int count)
    {
        if (count < 2 || !IsSingleDiagnosticWord(CleanDiagnosticWord(words[0])))
        {
            return false;
        }

        for (var index = 1; index < count; index++)
        {
            if (!IsStructuredDiagnosticSuffixWord(words[index]))
            {
                return false;
            }
        }

        return true;
    }

    private static bool IsStructuredDiagnosticSuffixWord(string word)
    {
        if (TokenStartsHttp(word, 0, word.Length))
        {
            return true;
        }

        var lead = 0;
        while (lead < word.Length && word[lead] is '(' or '[' or '{' or '\'' or '"')
        {
            lead++;
        }

        var end = word.Length;
        while (
            end > lead
            && word[end - 1]
                is ')' or ']' or '}' or '\'' or '"' or ',' or ';' or '!' or '?' or '.' or ':'
        )
        {
            end--;
        }

        if (end <= lead)
        {
            return false;
        }

        var core = word[lead..end];
        var at = core.IndexOf('@');
        if (at < 0)
        {
            return IsPortShapedDiagnosticSuffix(core);
        }

        if (core.IndexOf('@', at + 1) >= 0)
        {
            return false;
        }

        var left = core[..at];
        var right = core[(at + 1)..];
        if (
            right.Length == 0
            || left.ContainsAny('=', '?', '#')
            || right.ContainsAny('=', '?', '#')
        )
        {
            return false;
        }

        if (left.Length == 0)
        {
            return IsMentionDiagnosticSuffix(right);
        }

        // Credential-shaped addresses are redacted by the prose pass; they
        // are recognized here so their diagnostic tail is not swallowed.
        if (left.Contains(':'))
        {
            return true;
        }

        if (!IsEmailLocalPart(left))
        {
            return false;
        }

        var slash = right.IndexOfAny(['/', '\\']);
        var authority = slash < 0 ? right : right[..slash];
        if (!TrySplitHostAndPort(authority, out var host, out var port))
        {
            return false;
        }

        if (port is not null && !IsAllAsciiDigits(port))
        {
            return false;
        }

        if (host.Length == 0)
        {
            return false;
        }

        if (host.IndexOf('.') >= 0)
        {
            return IsDottedHostSyntax(host);
        }

        if (host.Equals("localhost", StringComparison.OrdinalIgnoreCase))
        {
            return true;
        }

        // A single-label host is only email-like with an ordinary lowercase
        // local part; all-uppercase or mixed synthetic markers stay hidden.
        return IsLowercaseLocalPart(left);
    }

    private static bool IsMentionDiagnosticSuffix(string right)
    {
        if (right.ContainsAny(':', '@'))
        {
            return false;
        }

        var segments = right.Split('/');
        if (segments.Length == 0 || segments.Length > 2)
        {
            return false;
        }

        foreach (var segment in segments)
        {
            if (segment.Length == 0)
            {
                return false;
            }

            var hasLowercase = false;
            var allDigits = true;
            foreach (var current in segment)
            {
                if (!char.IsAsciiLetterOrDigit(current) && current is not ('-' or '_' or '.'))
                {
                    return false;
                }

                hasLowercase |= char.IsAsciiLetterLower(current);
                allDigits &= char.IsAsciiDigit(current);
            }

            if (!hasLowercase && !allDigits)
            {
                return false;
            }
        }

        return true;
    }

    private static bool IsEmailLocalPart(string left)
    {
        if (left.Length == 0)
        {
            return false;
        }

        foreach (var current in left)
        {
            if (
                !char.IsAsciiLetterOrDigit(current)
                && current is not ('.' or '_' or '%' or '+' or '-')
            )
            {
                return false;
            }
        }

        return true;
    }

    private static bool IsLowercaseLocalPart(string left)
    {
        if (left.Length == 0)
        {
            return false;
        }

        foreach (var current in left)
        {
            if (
                current is not ('.' or '_' or '%' or '+' or '-')
                && !char.IsAsciiLetterLower(current)
                && !char.IsAsciiDigit(current)
            )
            {
                return false;
            }
        }

        return true;
    }

    private static bool IsDottedHostSyntax(string host)
    {
        if (host.Length == 0 || host[0] == '.' || host[^1] == '.')
        {
            return false;
        }

        foreach (var current in host)
        {
            if (
                !char.IsAsciiLetterOrDigit(current)
                && current is not ('.' or '-' or '_')
            )
            {
                return false;
            }
        }

        return host.Any(char.IsAsciiLetterOrDigit);
    }

    private static bool TrySplitHostAndPort(
        string authority,
        out string host,
        out string? port
    )
    {
        host = authority;
        port = null;
        if (authority.Length == 0)
        {
            return false;
        }

        if (authority[0] == '[')
        {
            var close = authority.IndexOf(']');
            if (close <= 1)
            {
                return false;
            }

            host = authority[..(close + 1)];
            var rest = authority[(close + 1)..];
            if (rest.Length == 0)
            {
                return true;
            }

            if (rest[0] != ':')
            {
                return false;
            }

            port = rest[1..];
            return port.Length > 0;
        }

        var colon = authority.IndexOf(':');
        if (colon < 0)
        {
            return true;
        }

        if (colon == 0 || colon != authority.LastIndexOf(':'))
        {
            return false;
        }

        host = authority[..colon];
        port = authority[(colon + 1)..];
        return port.Length > 0;
    }

    private static bool IsPortShapedDiagnosticSuffix(string core)
    {
        if (
            core.Length < 3
            || core.IndexOfAny(['=', '?', '#', '/', '\\', '@']) >= 0
        )
        {
            return false;
        }

        if (!TrySplitHostAndPort(core, out var host, out var port) || port is null)
        {
            return false;
        }

        if (!IsAllAsciiDigits(port) || host.Length == 0)
        {
            return false;
        }

        if (host[0] == '[')
        {
            return host.IndexOf(']') > 0;
        }

        foreach (var current in host)
        {
            if (
                !char.IsAsciiLetterOrDigit(current)
                && current is not ('.' or '-' or '_')
            )
            {
                return false;
            }
        }

        return true;
    }

    private static bool IsSingleDiagnosticWord(string word)
    {
        if (
            word
            is "done"
                or "econnreset"
                or "econnrefused"
                or "econnaborted"
                or "etimedout"
                or "ehostunreach"
                or "enetunreach"
                or "enotfound"
                or "retrylater"
                or "retry"
                or "failed"
                or "fail"
                or "failure"
                or "error"
                or "missing"
                or "timeout"
                or "refused"
                or "denied"
                or "unavailable"
                or "unreachable"
                or "invalid"
                or "cancelled"
                or "canceled"
                or "expired"
                or "succeeded"
                or "success"
                or "complete"
                or "completed"
        )
        {
            return true;
        }

        if (word.Length == 3 && IsAllAsciiDigits(word))
        {
            return true;
        }

        if (word.StartsWith("status", StringComparison.Ordinal))
        {
            if (word.Length == 6)
            {
                return true;
            }

            var separator = word[6];
            return separator is '=' or ':'
                && word.Length > 7
                && IsDiagnosticStatusValue(word[7..]);
        }

        return false;
    }

    private static bool IsDiagnosticStatusValue(string value) =>
        (value.Length == 3 && IsAllAsciiDigits(value)) || value == "timeout";

    private static string CleanDiagnosticWord(string raw)
    {
        var lower = raw.ToLowerInvariant();
        if (lower == "status:")
        {
            return lower;
        }

        return TrimDiagnosticWord(lower);
    }

    private static string TrimDiagnosticWord(string word)
    {
        var start = 0;
        var end = word.Length;
        while (start < end && IsDiagnosticCodePunctuation(word[start]))
        {
            start++;
        }

        while (end > start && IsDiagnosticCodePunctuation(word[end - 1]))
        {
            end--;
        }

        return word[start..end];
    }

    private static bool IsDiagnosticCodePunctuation(char character) =>
        char.IsPunctuation(character) || char.IsSymbol(character);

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

    private static string RedactProse(string text, bool preservePathIdentity = false)
    {
        if (
            !text.Contains('@', StringComparison.Ordinal)
            && !text.Contains('?', StringComparison.Ordinal)
            && !text.Contains('#', StringComparison.Ordinal)
        )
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
        var cachedLine = -1;
        var cachedLineEnd = -1;
        while (current < tokens.Count)
        {
            var (start, end, tokenLine, _) = tokens[current];
            var token = text[start..end];
            if (
                token.Contains('@', StringComparison.Ordinal)
                && TryStripQuotedNetworkCredential(token, out var quotedReplaced)
            )
            {
                builder.Append(text[cursor..start]);
                builder.Append(quotedReplaced);
                cursor = end;
                current++;
                continue;
            }

            if (
                token.Contains('@', StringComparison.Ordinal)
                && IsWrappedUnambiguousDrivePath(token)
            )
            {
                current++;
                continue;
            }

            var colon = CredentialColon(token);
            if (colon >= 0)
            {
                var atToken = -1;
                var atInToken = token.IndexOf('@', colon + 1);
                if (atInToken >= 0)
                {
                    atToken = current;
                }
                else if (current + 1 < tokens.Count && tokens[current + 1].Line == tokenLine)
                {
                    atToken = nextAt[current + 1];
                }

                if (atToken >= 0)
                {
                    var regionStart = start;
                    var regionEnd = tokens[atToken].End;
                    var region = text[regionStart..regionEnd];
                    builder.Append(text[cursor..regionStart]);
                    builder.Append(RedactProseCredentialRegion(region, preservePathIdentity));
                    cursor = regionEnd;
                    current = atToken + 1;
                    continue;
                }
            }

            if (TryStripTokenQuery(token, out var queryReplaced))
            {
                builder.Append(text[cursor..start]);
                builder.Append(queryReplaced);
                cursor = end;
                if (tokenLine != cachedLine)
                {
                    cachedLine = tokenLine;
                    cachedLineEnd = FindLineEnd(text, end);
                }

                if (
                    SkipProseQueryTail(
                        text,
                        tokens,
                        current,
                        tokenLine,
                        cachedLineEnd,
                        builder,
                        out var nextToken,
                        out var nextCursor
                    )
                )
                {
                    cursor = nextCursor;
                    current = nextToken;
                    continue;
                }

                current++;
                continue;
            }

            current++;
        }

        builder.Append(text[cursor..]);
        return builder.ToString();
    }

    private static string RedactProseCredentialRegion(string region, bool preservePathIdentity)
    {
        if (TryUnwrapWrappedDriveRelative(region, out var lead, out var core, out var trail))
        {
            if (TryRedactDriveRelativeWithTail(core, allowLocalPath: true, out var coreRedacted))
            {
                return lead + coreRedacted + trail;
            }
        }

        return region.StartsWith("//", StringComparison.Ordinal)
            || region.StartsWith("\\\\", StringComparison.Ordinal)
            || StartsSchemedAuthority(region)
            ? StripMalformedAddress(region)
            : IsDrivePath(region)
                ? EncodeDrivePathIdentity(region)
                : preservePathIdentity
                    ? EncodePathDataIdentity(region)
                    : StripMalformedAddress(region);
    }

    private static bool TryUnwrapWrappedDriveRelative(
        string region,
        out string lead,
        out string core,
        out string trail
    )
    {
        lead = "";
        core = region;
        trail = "";
        if (region.Length < 3)
        {
            return false;
        }

        var close = region[0] switch
        {
            '\'' => '\'',
            '"' => '"',
            '(' => ')',
            '[' => ']',
            _ => '\0',
        };
        if (close == '\0' || region[^1] != close)
        {
            return false;
        }

        var inner = region[1..^1];
        if (!IsDriveRelativePath(inner))
        {
            return false;
        }

        lead = region[..1];
        core = inner;
        trail = region[^1..];
        return true;
    }

    private static int SegmentIndex(string token, int index)
    {
        var segment = 0;
        for (var i = 0; i < index && i < token.Length; i++)
        {
            if (token[i] is '/' or '\\')
            {
                segment++;
            }
        }

        return segment;
    }

    private static bool TryStripTokenQuery(string token, out string replaced)
    {
        replaced = token;
        var cut = token.IndexOfAny(['?', '#']);
        if (cut <= 0)
        {
            return false;
        }

        var prefix = token.AsSpan(0, cut);
        var end = token.Length;
        var closing = '\0';
        if (end > cut + 1 && token[end - 1] is '\'' or '"')
        {
            closing = token[end - 1];
            end--;
        }

        var rest = token.AsSpan(cut + 1, end - (cut + 1));
        if (
            rest.Length == 0
            || (token[cut] == '#' && !rest.Contains('='))
            || (
                !rest.Contains('=')
                && !prefix.Contains('@')
                && !prefix.Contains('/')
                && !prefix.Contains('\\')
                && !prefix.Contains(':')
            )
        )
        {
            return false;
        }

        replaced = closing == '\0' ? token[..cut] : token[..cut] + closing;
        return true;
    }

    private static int CredentialColon(string token)
    {
        if (token.Length < 3)
        {
            return -1;
        }

        if (IsDrivePath(token))
        {
            if (token.Length > 2 && token[2] is '/' or '\\')
            {
                var driveColon = token.IndexOf(':', 2);
                return driveColon > 0 && driveColon < token.Length - 1 ? driveColon : -1;
            }

            // A drive-relative path whose `@` already follows a directory
            // separator is a legal local path; its drive colon is not
            // userinfo punctuation.
            return IsAmbiguousDriveRelativePath(token) ? 1 : -1;
        }

        var value = token.IndexOf(':');
        return value > 0 && value < token.Length - 1 ? value : -1;
    }

    private static bool IsWrappedUnambiguousDrivePath(string token)
    {
        var lead = 0;
        while (lead < token.Length && token[lead] is '\'' or '"' or '(' or '[')
        {
            lead++;
        }

        var trail = token.Length;
        while (trail > lead && token[trail - 1] is '\'' or '"' or ')' or ']')
        {
            trail--;
        }

        if (trail <= lead || lead == 0 && trail == token.Length)
        {
            return false;
        }

        var core = token[lead..trail];
        return IsDriveRelativePath(core)
            && !LocalHasCredentialColon(core)
            && !IsAmbiguousDriveRelativePath(core)
            && FindIndependentAddressStart(core, 0, core.Length) < 0;
    }

    private static bool TryStripQuotedNetworkCredential(string token, out string replaced)
    {
        replaced = token;
        var lead = 0;
        while (lead < token.Length && token[lead] is '\'' or '"' or '(' or '[')
        {
            lead++;
        }

        var trail = token.Length;
        while (trail > lead && token[trail - 1] is '\'' or '"' or ')' or ']')
        {
            trail--;
        }

        if (trail <= lead)
        {
            return false;
        }

        var core = token[lead..trail];
        if (
            !(
                core.StartsWith("//", StringComparison.Ordinal)
                || core.StartsWith("\\\\", StringComparison.Ordinal)
            ) || !core.Contains('@', StringComparison.Ordinal)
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
        var stripped = cut < 0 ? visible : visible[..cut];
        return FindNextHttp(stripped, 0) >= 0
            ? RedactEmbeddedHttpMarkers(stripped)
            : stripped;
    }

    // A ready-made credential-bearing address token has its userinfo stripped
    // per ADR-0015 rather than turned into a credential-derived identifier;
    // path-data identity is handled separately for ambiguous tokens.
    private static string StripIndependentAddressToken(string token)
    {
        var visible = TryFindCredentialSpan(
            token,
            out var start,
            out var end,
            allowPathFallback: !HasPlainHttpAuthority(token)
        )
            ? token[..start] + token[end..]
            : token;
        var cut = visible.IndexOfAny(['?', '#']);
        var stripped = cut < 0 ? visible : visible[..cut];
        return FindNextHttp(stripped, 0) >= 0
            ? RedactEmbeddedHttpMarkers(stripped)
            : stripped;
    }

    private static bool StartsIndependentAddressToken(string token) =>
        StartsHttpScheme(token)
        || StartsSchemedAuthority(token)
        || token.StartsWith("//", StringComparison.Ordinal)
        || token.StartsWith("\\\\", StringComparison.Ordinal);

    // A nested HTTP(S) marker inside path data has two separate roles:
    // - a DNS-domain authority is repository/path data: its userinfo may be
    //   any legal label, including one-letter, uppercase, Unicode or
    //   punctuation-only labels, so the whole location is fingerprinted;
    // - a loopback, IP-literal or single-label intranet authority is a
    //   credential-bearing address unless its userinfo has the legacy
    //   path-label spelling (a version label with a digit or at least two
    //   lowercase letters); ADR-0015 strips its userinfo instead of deriving
    //   a stable credential identity.
    private static bool IsCredentialBearingAddress(string token)
    {
        int authorityStart;
        if (
            token.StartsWith("//", StringComparison.Ordinal)
            || token.StartsWith("\\\\", StringComparison.Ordinal)
        )
        {
            authorityStart = 2;
        }
        else
        {
            var separator = token.IndexOf("://", StringComparison.Ordinal);
            if (separator <= 0)
            {
                return false;
            }

            authorityStart = separator + 3;
        }

        var authorityEnd = token.IndexOfAny(['/', '?', '#'], authorityStart);
        if (authorityEnd < 0)
        {
            authorityEnd = token.Length;
        }

        if (authorityEnd <= authorityStart)
        {
            return false;
        }

        var at = token.LastIndexOf('@', authorityEnd - 1, authorityEnd - authorityStart);
        if (at < authorityStart)
        {
            return false;
        }

        var hostStart = at + 1;
        var host = token.AsSpan(hostStart, authorityEnd - hostStart);
        return IsCredentialUserInfo(
            token.AsSpan(authorityStart, at - authorityStart),
            host
        );
    }

    private static bool IsDnsDomainHost(ReadOnlySpan<char> host)
    {
        if (host.IsEmpty || host[0] == '[')
        {
            return false;
        }

        var port = host.IndexOf(':');
        if (port >= 0)
        {
            host = host[..port];
        }

        if (host.IsEmpty || host.IndexOf('.') < 0)
        {
            return false;
        }

        var hasLetter = false;
        foreach (var rune in host.EnumerateRunes())
        {
            if (Rune.IsLetter(rune))
            {
                hasLetter = true;
                continue;
            }

            if (Rune.IsLetterOrDigit(rune) || rune.Value is '.' or '-')
            {
                continue;
            }

            return false;
        }

        return hasLetter;
    }

    private static bool IsCredentialUserInfo(ReadOnlySpan<char> userInfo, ReadOnlySpan<char> host)
    {
        if (userInfo.IsEmpty)
        {
            return false;
        }

        if (IsDnsDomainHost(host))
        {
            return false;
        }

        var colon = userInfo.IndexOf(':');
        if (colon < 0)
        {
            return !IsPathDataLabel(userInfo);
        }

        var password = userInfo[(colon + 1)..];
        return password.IsEmpty || !IsPathDataPassword(password);
    }

    private static bool IsPathDataPassword(ReadOnlySpan<char> password)
    {
        if (password.IsEmpty)
        {
            return false;
        }

        if (IsRepeatedPunctuationLabel(password))
        {
            return true;
        }

        var hasDigit = false;
        var hasLower = false;
        foreach (var rune in password.EnumerateRunes())
        {
            if (rune.IsAscii)
            {
                var character = (char)rune.Value;
                if (!IsPathLabelCharacter(character))
                {
                    return false;
                }

                hasDigit |= char.IsAsciiDigit(character);
                hasLower |= char.IsAsciiLetterLower(character);
                continue;
            }

            if (Rune.IsLetterOrDigit(rune))
            {
                hasDigit = true;
                continue;
            }

            if (rune.Value is '.' or '-' or '_' or '+' or '~')
            {
                continue;
            }

            return false;
        }

        return hasDigit || (hasLower && password.Length >= 2);
    }

    private static bool IsPathDataLabel(ReadOnlySpan<char> label)
    {
        if (label.IsEmpty)
        {
            return false;
        }

        var hasDigit = false;
        var hasLower = false;
        foreach (var rune in label.EnumerateRunes())
        {
            if (rune.IsAscii)
            {
                var character = (char)rune.Value;
                if (!IsPathLabelCharacter(character))
                {
                    return false;
                }

                hasDigit |= char.IsAsciiDigit(character);
                hasLower |= char.IsAsciiLetterLower(character);
                continue;
            }

            if (Rune.IsLetterOrDigit(rune))
            {
                hasDigit = true;
                continue;
            }

            if (rune.Value is '.' or '-' or '_' or '+' or '~')
            {
                continue;
            }

            return false;
        }

        return hasDigit || hasLower;
    }

    private static bool IsRepeatedPunctuationLabel(ReadOnlySpan<char> value)
    {
        if (value.IsEmpty)
        {
            return false;
        }

        var first = value[0];
        if (!char.IsPunctuation(first) && !char.IsSymbol(first))
        {
            return false;
        }

        foreach (var character in value)
        {
            if (character != first)
            {
                return false;
            }
        }

        return true;
    }

    private static bool IsPathLabelCharacter(char character) =>
        char.IsAsciiLetterOrDigit(character) || character is '.' or '-' or '_' or '+' or '~';

    private static bool HasPlainHttpAuthority(string value)
    {
        var separator = value.IndexOf("://", StringComparison.Ordinal);
        if (separator <= 0)
        {
            return false;
        }

        var scheme = value.AsSpan(0, separator);
        if (
            !scheme.Equals("http", StringComparison.OrdinalIgnoreCase)
            && !scheme.Equals("https", StringComparison.OrdinalIgnoreCase)
        )
        {
            return false;
        }

        var authorityStart = separator + 3;
        var authorityEnd = value.IndexOfAny(['/', '?', '#'], authorityStart);
        if (authorityEnd < 0)
        {
            authorityEnd = value.Length;
        }

        if (authorityEnd <= authorityStart)
        {
            return false;
        }

        var colon = value.IndexOf(':', authorityStart, authorityEnd - authorityStart);
        if (colon < 0)
        {
            return true;
        }

        if (value.IndexOf(':', colon + 1, authorityEnd - colon - 1) >= 0)
        {
            return false;
        }

        var port = value.AsSpan(colon + 1, authorityEnd - colon - 1);
        if (port.Length == 0)
        {
            return false;
        }

        foreach (var character in port)
        {
            if (!char.IsAsciiDigit(character))
            {
                return false;
            }
        }

        return true;
    }

    private static bool StartsSchemedAuthority(string value)
    {
        var separator = value.IndexOf("://", StringComparison.Ordinal);
        return separator > 0 && IsScheme(value.AsSpan(0, separator));
    }

    private static string EncodePathDataIdentity(string candidate)
    {
        var query = candidate.IndexOfAny(['?', '#']);
        var marker = FindNextHttp(candidate, 0);
        if (marker > 0 && (query < 0 || marker < query))
        {
            var maskedPrefix = EncodePathDataSpan(
                candidate[..marker],
                out var prefixStart,
                out var prefixEnd
            );
            var combined = maskedPrefix + candidate[marker..];
            var combinedCut = combined.IndexOfAny(['?', '#']);
            var strippedCombined = combinedCut < 0 ? combined : combined[..combinedCut];
            if (FindNextHttp(strippedCombined, 0) < 0)
            {
                return strippedCombined;
            }

            (int Start, int End)? prefixFingerprint =
                prefixStart >= 0 && prefixEnd <= strippedCombined.Length
                    ? (prefixStart, prefixEnd)
                    : null;
            return RedactEmbeddedHttpMarkers(
                strippedCombined,
                preservePathIdentity: true,
                prefixFingerprint
            );
        }

        var masked = EncodePathDataSpan(
            candidate,
            out var fingerprintStart,
            out var fingerprintEnd
        );
        var cut = masked.IndexOfAny(['?', '#']);
        var stripped = cut < 0 ? masked : masked[..cut];
        if (FindNextHttp(stripped, 0) < 0)
        {
            return stripped;
        }

        (int Start, int End)? fingerprint =
            fingerprintStart >= 0 && fingerprintEnd <= stripped.Length
                ? (fingerprintStart, fingerprintEnd)
                : null;
        return RedactEmbeddedHttpMarkers(
            stripped,
            preservePathIdentity: true,
            fingerprint
        );
    }

    private static string EncodePathDataSpan(
        string candidate,
        out int fingerprintStart,
        out int fingerprintEnd
    )
    {
        fingerprintStart = -1;
        fingerprintEnd = -1;
        if (!TryFindCredentialSpan(candidate, out var start, out var end) || end <= start)
        {
            return candidate;
        }

        var drivePrefix = start == 0 && IsDrivePath(candidate) && candidate[1] == ':';
        var contentStart = drivePrefix ? 2 : start;
        var at = end - 1;
        if (at < contentStart || candidate[at] != '@')
        {
            return candidate;
        }

        var builder = new StringBuilder(candidate.Length + 20);
        builder.Append(candidate, 0, contentStart);
        fingerprintStart = builder.Length;
        builder.Append(FingerprintPathData(candidate[contentStart..at]));
        fingerprintEnd = builder.Length;
        builder.Append('@');
        builder.Append(candidate, end, candidate.Length - end);
        return builder.ToString();
    }

    // Location identity for ambiguous path data (drive-relative prefixes,
    // bare local hash tails, and credential-shaped path tokens). Userinfo in
    // a definite URL authority is stripped instead of fingerprinted.
    // Display identity is a pure function of the raw path data. A raw path
    // that happens to equal another path's displayed fingerprint is still a
    // distinct location and must hash to a distinct display; callers must
    // not feed an already-redacted display back through this function.
    private static string FingerprintPathData(string content)
    {
        var hash = SHA256.HashData(Encoding.UTF8.GetBytes(content));
        return "*" + Convert.ToHexString(hash.AsSpan(0, 8)).ToLowerInvariant();
    }

    private static string EncodeDrivePathIdentity(string value)
    {
        var masked = EncodePathDataSpan(value, out _, out _);
        // `?` cannot occur in a Windows file name, while `#` is an ordinary
        // path character: keep its directory suffix, and identify a bare
        // trailing fragment so it still locates the same path.
        var query = masked.IndexOf('?');
        if (query >= 0)
        {
            masked = masked[..query];
        }

        var hash = masked.IndexOf('#');
        if (
            hash >= 0
            && hash + 1 < masked.Length
            && masked.IndexOf('/', hash + 1) < 0
        )
        {
            masked =
                masked[..(hash + 1)]
                + FingerprintPathData(masked[(hash + 1)..]);
        }

        return masked;
    }

    private static bool TryFindCredentialSpan(
        string value,
        out int start,
        out int end,
        bool allowPathFallback = true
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
            if (index + 1 < value.Length && value[index] == '/' && value[index + 1] == '/')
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

        if (!allowPathFallback)
        {
            return false;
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
            && (char.IsAsciiLetterOrDigit(value[index]) || value[index] is '+' or '-' or '.')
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

    private static int LastIndexOfChar(string value, char marker, int from, int minimum)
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

    private static bool IsDriveRelativePath(string value) =>
        IsDrivePath(value) && (value.Length == 2 || value[2] is not ('/' or '\\'));

    private static bool IsAmbiguousDriveRelativePath(string value)
    {
        if (!IsDriveRelativePath(value))
        {
            return false;
        }

        var pathEnd = value.IndexOfAny(['?', '#']);
        var path = pathEnd < 0 ? value : value[..pathEnd];
        var at = path.IndexOf('@', 2);
        if (at < 0)
        {
            return false;
        }

        var firstSeparator = path.IndexOfAny(['/', '\\'], 2);
        return firstSeparator < 0
            || at < firstSeparator
            || LocalHasCredentialColon(path);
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
            return true;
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
        var queryOrFragment = value.IndexOfAny(['?', '#']);
        if (queryOrFragment >= 0)
        {
            value = value[..queryOrFragment];
        }

        var lastAt = value.LastIndexOf('@');
        if (lastAt < 0)
        {
            return false;
        }

        if (IsDrivePath(value))
        {
            var colon = value.IndexOf(':', 2);
            return colon > 0 && colon < lastAt;
        }

        var atSegment = SegmentIndex(value, lastAt);
        var segmentStart = 0;
        while (segmentStart < value.Length)
        {
            var segmentEnd = segmentStart;
            while (segmentEnd < value.Length && !IsSeparator(value[segmentEnd]))
            {
                segmentEnd++;
            }

            if (segmentEnd > segmentStart)
            {
                var colon = value.IndexOf(':', segmentStart, segmentEnd - segmentStart);
                if (
                    colon > segmentStart
                    && colon < lastAt
                    && SegmentIndex(value, colon) != atSegment
                )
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
        if (
            TryRedactDriveRelativeWithTail(value, allowLocalPath, out var redacted)
        )
        {
            return redacted;
        }

        return RedactStructuredAddressCore(value, allowLocalPath);
    }

    private static string RedactStructuredAddressCore(string value, bool allowLocalPath)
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

        if (allowLocalPath && IsLocalPathValue(trimmed))
        {
            if (LocalHasCredentialColon(trimmed))
            {
                return StripMalformedAddress(trimmed);
            }

            if (IsAmbiguousDriveRelativePath(trimmed))
            {
                return EncodeDrivePathIdentity(trimmed);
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
    // results): a complete HTTP URI keeps its structured redaction, even when
    // its query contains whitespace; other text is scanned as prose.
    public static string RedactValue(string text)
    {
        var trimmed = text.Trim();
        if (trimmed.Length == 0)
        {
            return text;
        }

        if (StartsHttpScheme(trimmed) && TryStrictHttp(trimmed, out _))
        {
            return RedactStructuredAddress(text, allowLocalPath: true);
        }

        if (
            IsDriveRelativePath(trimmed)
            && trimmed.Contains('@', StringComparison.Ordinal)
        )
        {
            return RedactStructuredAddress(text, allowLocalPath: true);
        }

        if (!trimmed.Any(char.IsWhiteSpace))
        {
            if (
                IsLocalPathValue(trimmed)
                && (
                    IsDriveRelativePath(trimmed)
                    || !trimmed.Contains(':', StringComparison.Ordinal)
                    || !trimmed.Contains('@', StringComparison.Ordinal)
                )
            )
            {
                return RedactStructuredAddress(text, allowLocalPath: true);
            }

            return RedactStructuredAddress(text, allowLocalPath: false);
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
    // (case, ports and whitespace-encoded segments), except that embedded
    // credential tokens with host-like suffixes are stripped.
    public static string Redact(Uri uri)
    {
        var original = uri.OriginalString;
        var pathSpan = OriginalPathSpan(original);
        if (pathSpan is null || !HasPathWhitespace(original, pathSpan.Value))
        {
            var builder = new UriBuilder(uri)
            {
                UserName = string.Empty,
                Password = string.Empty,
                Query = string.Empty,
                Fragment = string.Empty,
            };
            return RedactHttpPath(builder.Uri.GetLeftPart(UriPartial.Path), null);
        }

        try
        {
            var markers = BuildWhitespaceMarkers(original, pathSpan.Value, out var markedOriginal);
            var marked = new Uri(markedOriginal);
            var markedBuilder = new UriBuilder(marked)
            {
                UserName = string.Empty,
                Password = string.Empty,
                Query = string.Empty,
                Fragment = string.Empty,
            };
            return RedactHttpPath(markedBuilder.Uri.GetLeftPart(UriPartial.Path), markers);
        }
        catch (UriFormatException)
        {
            var builder = new UriBuilder(uri)
            {
                UserName = string.Empty,
                Password = string.Empty,
                Query = string.Empty,
                Fragment = string.Empty,
            };
            // Without markers every path token is conservatively treated as an
            // independent address so embedded userinfo can never survive a
            // marker-encoding fallback.
            return RedactHttpPath(
                builder.Uri.GetLeftPart(UriPartial.Path),
                null,
                stripUnmarkedTokens: true
            );
        }
    }

    private static (int Start, int End)? OriginalPathSpan(string original)
    {
        var scheme = original.IndexOf("://", StringComparison.Ordinal);
        if (scheme < 0)
        {
            return null;
        }

        var authorityEnd = original.IndexOfAny(['/', '?', '#'], scheme + 3);
        if (authorityEnd < 0 || original[authorityEnd] is '?' or '#')
        {
            return null;
        }

        var pathEnd = original.IndexOfAny(['?', '#'], authorityEnd);
        if (pathEnd < 0)
        {
            pathEnd = original.Length;
        }

        return (authorityEnd, pathEnd);
    }

    private static bool HasPathWhitespace(string text, (int Start, int End) span)
    {
        for (var index = span.Start; index < span.End; index++)
        {
            if (char.IsWhiteSpace(text[index]))
            {
                return true;
            }
        }

        return false;
    }

    private static Dictionary<string, string> BuildWhitespaceMarkers(
        string original,
        (int Start, int End) span,
        out string markedOriginal
    )
    {
        var originalPath = original[span.Start..span.End];
        var normalizedPath = NormalizePathForWhitespaceMarkers(original, span);
        // Only path characters can collide with markers; query/fragment bytes
        // are discarded and must not consume the marker pool.
        var usedScalars = new HashSet<int>();
        foreach (var rune in originalPath.EnumerateRunes())
        {
            usedScalars.Add(rune.Value);
        }

        var usedMarkers = new HashSet<string>(StringComparer.Ordinal);
        var markerByWhitespace = new Dictionary<char, string>();
        var encodings = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        var nextBmp = 0xE000;
        var nextAstral = 0xF0000;
        for (var index = span.Start; index < span.End; index++)
        {
            var current = original[index];
            if (!char.IsWhiteSpace(current) || markerByWhitespace.ContainsKey(current))
            {
                continue;
            }

            var marker = NextWhitespaceMarker(
                originalPath,
                normalizedPath,
                usedScalars,
                usedMarkers,
                ref nextBmp,
                ref nextAstral,
                out var escape
            );
            markerByWhitespace[current] = marker;
            encodings[escape] = Uri.EscapeDataString(current.ToString());
        }

        var builder = new StringBuilder(original.Length);
        builder.Append(original, 0, span.Start);
        for (var index = span.Start; index < span.End; index++)
        {
            if (markerByWhitespace.TryGetValue(original[index], out var marker))
            {
                builder.Append(marker);
            }
            else
            {
                builder.Append(original[index]);
            }
        }

        builder.Append(original, span.End, original.Length - span.End);
        markedOriginal = builder.ToString();
        return encodings;
    }

    private static string NormalizePathForWhitespaceMarkers(
        string original,
        (int Start, int End) span
    )
    {
        var probe = original.ToCharArray();
        for (var index = span.Start; index < span.End; index++)
        {
            if (char.IsWhiteSpace(probe[index]))
            {
                probe[index] = 'x';
            }
        }

        if (!Uri.TryCreate(new string(probe), UriKind.Absolute, out var uri))
        {
            return "";
        }

        var left = uri.GetLeftPart(UriPartial.Path);
        var schemeSeparator = left.IndexOf("://", StringComparison.Ordinal);
        if (schemeSeparator < 0)
        {
            return left;
        }

        var pathStart = left.IndexOf('/', schemeSeparator + 3);
        return pathStart < 0 ? "" : left[pathStart..];
    }

    private static bool MarkerCollides(
        string originalPath,
        string normalizedPath,
        string marker,
        string escape
    ) =>
        originalPath.Contains(marker, StringComparison.Ordinal)
        || originalPath.Contains(escape, StringComparison.OrdinalIgnoreCase)
        || normalizedPath.Contains(escape, StringComparison.OrdinalIgnoreCase)
        || normalizedPath.Contains(marker, StringComparison.Ordinal);

    private static string NextWhitespaceMarker(
        string originalPath,
        string normalizedPath,
        HashSet<int> usedScalars,
        HashSet<string> usedMarkers,
        ref int nextBmp,
        ref int nextAstral,
        out string escape
    )
    {
        while (nextBmp <= 0xF8FF)
        {
            var candidate = (char)nextBmp++;
            var marker = candidate.ToString();
            if (
                usedScalars.Contains(candidate)
                || usedMarkers.Contains(marker)
            )
            {
                continue;
            }

            escape = Uri.EscapeDataString(marker);
            if (MarkerCollides(originalPath, normalizedPath, marker, escape))
            {
                continue;
            }

            usedMarkers.Add(marker);
            return marker;
        }

        while (nextAstral <= 0xFFFFD)
        {
            var codePoint = nextAstral++;
            var marker = char.ConvertFromUtf32(codePoint);
            if (
                usedScalars.Contains(codePoint)
                || usedMarkers.Contains(marker)
            )
            {
                continue;
            }

            escape = Uri.EscapeDataString(marker);
            if (MarkerCollides(originalPath, normalizedPath, marker, escape))
            {
                continue;
            }

            usedMarkers.Add(marker);
            return marker;
        }

        // The single-scalar private-use pools can be exhausted by a finite
        // path; two-scalar markers keep whitespace boundaries markable
        // without falling back to treating every path token as an address.
        for (var first = 0xE000; first <= 0xF8FF; first++)
        {
            var firstChar = (char)first;
            for (var second = 0xE000; second <= 0xF8FF; second++)
            {
                if (first == second)
                {
                    continue;
                }

                var marker = string.Concat(firstChar, (char)second);
                if (
                    usedMarkers.Contains(marker)
                    || MarkerCollides(
                        originalPath,
                        normalizedPath,
                        marker,
                        Uri.EscapeDataString(marker)
                    )
                )
                {
                    continue;
                }

                escape = Uri.EscapeDataString(marker);
                usedMarkers.Add(marker);
                return marker;
            }
        }

        throw new UriFormatException("no whitespace marker available");
    }

    private static string RedactHttpPath(
        string value,
        IReadOnlyDictionary<string, string>? markerEncodings,
        bool stripUnmarkedTokens = false
    )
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

        var path = value[pathStart..];
        var builder = new StringBuilder(value.Length);
        builder.Append(value, 0, pathStart);
        var index = 0;
        var pendingIndependent = false;
        while (index < path.Length)
        {
            while (
                index < path.Length
                && TryReadPathDelimiter(
                    path,
                    index,
                    markerEncodings,
                    out var length,
                    out var replacement,
                    out var delimiterIndependent
                )
            )
            {
                builder.Append(replacement);
                if (delimiterIndependent)
                {
                    pendingIndependent = true;
                }

                index += length;
            }

            if (index >= path.Length)
            {
                break;
            }

            var tokenStart = index;
            while (
                index < path.Length
                && !TryReadPathDelimiter(
                    path,
                    index,
                    markerEncodings,
                    out _,
                    out _,
                    out _
                )
            )
            {
                index++;
            }

            var independent = pendingIndependent || stripUnmarkedTokens;
            pendingIndependent = false;
            builder.Append(RedactPathDataToken(path[tokenStart..index], independent));
        }

        return builder.ToString();
    }

    private static bool TryReadPathDelimiter(
        string path,
        int index,
        IReadOnlyDictionary<string, string>? markerEncodings,
        out int length,
        out string replacement,
        out bool independent
    )
    {
        if (IsEncodedSpace(path, index))
        {
            length = 3;
            replacement = "%20";
            independent = true;
            return true;
        }

        if (markerEncodings is not null)
        {
            foreach (var pair in markerEncodings)
            {
                if (
                    index + pair.Key.Length <= path.Length
                    && string.Compare(
                        path,
                        index,
                        pair.Key,
                        0,
                        pair.Key.Length,
                        StringComparison.OrdinalIgnoreCase
                    ) == 0
                )
                {
                    length = pair.Key.Length;
                    replacement = pair.Value;
                    independent = true;
                    return true;
                }
            }
        }

        if (char.IsWhiteSpace(path[index]))
        {
            length = 1;
            replacement = "%20";
            independent = false;
            return true;
        }

        length = 0;
        replacement = "";
        independent = false;
        return false;
    }

    private static bool IsEncodedSpace(string value, int index) =>
        index + 2 < value.Length
        && value[index] == '%'
        && value[index + 1] == '2'
        && value[index + 2] == '0';

    private static string RedactPathDataToken(string token, bool independentToken)
    {
        if (!independentToken)
        {
            // A path segment keeps its own text unless whitespace in the
            // original address separates it from a following token; both a
            // literal space and its encoded form draw the same boundary.
            return token;
        }

        if (
            StartsIndependentAddressToken(token)
            && IsCredentialBearingAddress(token)
        )
        {
            return StripIndependentAddressToken(token);
        }

        if (
            token.StartsWith("//", StringComparison.Ordinal)
            || token.StartsWith("\\\\", StringComparison.Ordinal)
        )
        {
            return EncodePathDataIdentity(token);
        }

        if (token.StartsWith('/'))
        {
            var slashAt = token.LastIndexOf('@');
            return slashAt <= 0 || slashAt + 1 >= token.Length
                ? token
                : EncodePathDataIdentity(token);
        }

        if (IsDrivePath(token))
        {
            var driveAt = token.LastIndexOf('@');
            return driveAt <= 1 || driveAt + 1 >= token.Length
                ? token
                : EncodePathDataIdentity(token);
        }

        return token.Contains('@', StringComparison.Ordinal)
            ? EncodePathDataIdentity(token)
            : token;
    }

    private static string RedactEmbeddedHttpMarkers(
        string token,
        bool preservePathIdentity = false,
        (int Start, int End)? existingFingerprint = null
    )
    {
        StringBuilder? builder = null;
        var cursor = 0;
        var scan = 0;
        while (scan < token.Length)
        {
            var marker = FindNextHttp(token, scan);
            if (marker < 0)
            {
                break;
            }

            var authorityStart = HttpAuthorityStart(token, marker);
            if (authorityStart < 0 || authorityStart > token.Length)
            {
                scan = marker + 4;
                continue;
            }

            var authorityEnd = token.IndexOfAny(['/', '?', '#'], authorityStart);
            if (authorityEnd < 0)
            {
                authorityEnd = token.Length;
            }

            var at = LastIndexOfChar(token, '@', authorityEnd - 1, authorityStart);
            if (at >= authorityStart)
            {
                if (
                    preservePathIdentity
                    && existingFingerprint is { } fingerprint
                    && authorityStart == fingerprint.Start
                    && at == fingerprint.End
                )
                {
                    scan = at + 1;
                    continue;
                }

                builder ??= new StringBuilder(token.Length);
                builder.Append(token, cursor, authorityStart - cursor);
                if (preservePathIdentity)
                {
                    var hostStart = at + 1;
                    if (
                        IsCredentialUserInfo(
                            token.AsSpan(authorityStart, at - authorityStart),
                            token.AsSpan(hostStart, authorityEnd - hostStart)
                        )
                    )
                    {
                        cursor = at + 1;
                        scan = cursor;
                        continue;
                    }

                    builder.Append(FingerprintPathData(token[authorityStart..at]));
                    cursor = at;
                    scan = at;
                    continue;
                }

                cursor = at + 1;
                scan = cursor;
                continue;
            }

            scan = marker + 4;
        }

        if (builder is null)
        {
            return token;
        }

        builder.Append(token, cursor, token.Length - cursor);
        return builder.ToString();
    }

    private static bool IsAddressLiteralHost(ReadOnlySpan<char> host)
    {
        if (host.Length == 0)
        {
            return false;
        }

        if (host[0] == '[')
        {
            return host.IndexOf(']') > 0;
        }

        if (host.Equals("localhost".AsSpan(), StringComparison.OrdinalIgnoreCase))
        {
            return true;
        }

        var dots = 0;
        foreach (var current in host)
        {
            if (current == '.')
            {
                dots++;
            }
            else if (!char.IsAsciiDigit(current))
            {
                return false;
            }
        }

        return dots == 3;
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

    // Quote-aware URL end lookup with one linear pre-pass per RedactText call.
    // The old scanner re-walked the remaining line for every malformed quote.
    private sealed class QuotedUrlScan
    {
        private readonly string _text;
        private readonly int[] _nextNewline;
        private readonly int[] _nextQuoteSingle;
        private readonly int[] _nextQuoteDouble;
        private readonly int[] _nextValidSingle;
        private readonly int[] _nextValidDouble;
        private readonly int[] _validResultSingle;
        private readonly int[] _validResultDouble;

        public QuotedUrlScan(string text)
        {
            _text = text;
            var length = text.Length;
            _nextNewline = new int[length + 1];
            _nextNewline[length] = length;
            for (var index = length - 1; index >= 0; index--)
            {
                _nextNewline[index] = text[index] is '\r' or '\n' ? index : _nextNewline[index + 1];
            }

            Build('\'', out _nextQuoteSingle, out _nextValidSingle, out _validResultSingle);
            Build('"', out _nextQuoteDouble, out _nextValidDouble, out _validResultDouble);
        }

        public int FindEnd(int start, char quote)
        {
            var length = _text.Length;
            var lineEnd = start < length ? _nextNewline[start] : length;
            var nextQuote = Next(start, quote, _nextQuoteSingle, _nextQuoteDouble);
            if (nextQuote < 0 || nextQuote >= lineEnd)
            {
                return lineEnd;
            }

            var nextValid = Next(start, quote, _nextValidSingle, _nextValidDouble);
            if (nextValid >= 0 && nextValid < lineEnd)
            {
                return quote == '\''
                    ? _validResultSingle[nextValid]
                    : _validResultDouble[nextValid];
            }

            return nextQuote;
        }

        private void Build(
            char quote,
            out int[] nextQuote,
            out int[] nextValid,
            out int[] validResult
        )
        {
            var text = _text;
            var length = text.Length;
            nextQuote = new int[length + 1];
            nextValid = new int[length + 1];
            validResult = new int[length];
            Array.Fill(validResult, -1);
            var nextCloser = new int[length + 1];
            nextCloser[length] = -1;
            var nearest = -1;
            for (var index = length - 1; index >= 0; index--)
            {
                var value = text[index];
                if (value is '\r' or '\n' || value is '(' or ')' or '[' or ']' or '{' or '}')
                {
                    nearest = -1;
                    nextCloser[index] = -1;
                    continue;
                }

                if (value == quote && IsClosingAcceptable(index, quote))
                {
                    nearest = index;
                }

                nextCloser[index] = nearest;
            }

            for (var index = 0; index < length; index++)
            {
                if (text[index] == quote)
                {
                    validResult[index] = ComputeValid(index, quote, nextCloser);
                }
            }

            nextQuote[length] = -1;
            nextValid[length] = -1;
            var nearestQuote = -1;
            var nearestValid = -1;
            for (var index = length - 1; index >= 0; index--)
            {
                if (text[index] == quote)
                {
                    nearestQuote = index;
                    if (validResult[index] >= 0)
                    {
                        nearestValid = index;
                    }
                }

                nextQuote[index] = nearestQuote;
                nextValid[index] = nearestValid;
            }
        }

        private bool IsClosingAcceptable(int index, char quote)
        {
            var after = index + 1;
            return after >= _text.Length
                || char.IsWhiteSpace(_text[after])
                || _text[after] == quote;
        }

        private int ComputeValid(int index, char quote, int[] nextCloser)
        {
            var text = _text;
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

                var closing = nextCloser[next];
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

            return -1;
        }

        private static int Next(int start, char quote, int[] single, int[] quoted) =>
            start < single.Length ? (quote == '\'' ? single[start] : quoted[start]) : -1;
    }
}

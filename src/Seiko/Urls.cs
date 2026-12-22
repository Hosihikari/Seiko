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
            var http = text.IndexOf("http://", start, StringComparison.OrdinalIgnoreCase);
            var https = text.IndexOf("https://", start, StringComparison.OrdinalIgnoreCase);
            var index =
                http < 0 ? https
                : https < 0 ? http
                : Math.Min(http, https);
            if (index < 0)
            {
                AppendProse(builder, text.AsSpan(start));
                return builder.ToString();
            }

            AppendProse(builder, text.AsSpan(start, index - start));
            var end = index;
            while (end < text.Length && IsUriChar(text[end]))
            {
                end++;
            }

            var candidate = TrimTrailing(text[index..end], out var trimmed);
            builder.Append(RedactAddress(candidate));
            builder.Append(trimmed);
            start = end;
        }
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
            || "-._~:/?#[]@!$&'()*+,;=%\\'\"".Contains(value, StringComparison.Ordinal)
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
    // separators defeat the URI parser. The segment before `@` and any
    // credential-shaped segment before it are treated as userinfo; the rule is
    // independent of scheme or slash spellings and does not stop at whitespace
    // inside a credential.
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

            var start = at;
            while (start > 0 && visible[start - 1] is not ('/' or '\\'))
            {
                start--;
            }

            if (start == at)
            {
                search = at + 1;
                continue;
            }

            // Credentials such as `user:PASS` can contain another separator
            // (`https:/user:PASS/WORD@host`): fold in preceding colon-bearing
            // segments, but stop at the scheme or drive prefix.
            while (start > 0)
            {
                var separator = start - 1;
                var previousEnd = separator;
                var previousStart = previousEnd;
                while (previousStart > 0 && visible[previousStart - 1] is not ('/' or '\\'))
                {
                    previousStart--;
                }

                if (previousStart == previousEnd)
                {
                    break;
                }

                var previous = visible[previousStart..previousEnd];
                if (
                    !previous.Contains(':', StringComparison.Ordinal)
                    || IsPrefixAtStart(visible, previousStart, previousEnd)
                )
                {
                    break;
                }

                start = previousStart;
            }

            visible = visible[..start] + visible[(at + 1)..];
            search = start;
        }
    }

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
    // including query tails containing spaces or other text separators; mixed
    // text redacts every address it contains.
    public static string RedactValue(string text)
    {
        var trimmed = text.Trim();
        if (IsSingleHttpAddress(trimmed) || !trimmed.Any(char.IsWhiteSpace))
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
        && !value[..FirstQueryOrFragment(value)].Any(char.IsWhiteSpace)
        && Uri.TryCreate(value, UriKind.Absolute, out var uri)
        && !string.IsNullOrWhiteSpace(uri.Host);

    private static int FirstQueryOrFragment(string value)
    {
        var query = value.IndexOf('?');
        var fragment = value.IndexOf('#');
        return query < 0 ? fragment < 0 ? value.Length : fragment
            : fragment < 0 ? query
            : Math.Min(query, fragment);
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

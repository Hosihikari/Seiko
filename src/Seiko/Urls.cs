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

    // Text that already contains URLs: redact every http(s) URL in place.
    // A URL is scanned to the end of its RFC 3986 character run, because
    // commas, semicolons and brackets are legal inside userinfo, queries and
    // IPv6 hosts. If the run does not parse, it is still stripped textually so
    // a malformed URL cannot persist credentials.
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
                builder.Append(text, start, text.Length - start);
                return builder.ToString();
            }

            builder.Append(text, start, index - start);
            var end = index;
            while (end < text.Length && IsUriChar(text[end]))
            {
                end++;
            }

            var candidate = TrimTrailing(text[index..end], out var trimmed);
            builder.Append(
                Uri.TryCreate(candidate, UriKind.Absolute, out var uri)
                && (uri.Scheme == Uri.UriSchemeHttp || uri.Scheme == Uri.UriSchemeHttps)
                    ? Redact(uri)
                    : StripTextually(candidate)
            );
            builder.Append(trimmed);
            start = end;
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
    // separators defeat the URI parser. Every non-empty segment before `@`
    // after a path boundary is treated as userinfo; the rule is independent
    // of scheme or slash spellings and does not stop at whitespace inside a
    // credential.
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

            visible = visible[..start] + visible[(at + 1)..];
            search = start;
        }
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
            if (IsDrivePath(trimmed) || trimmed.StartsWith("\\\\", StringComparison.Ordinal))
            {
                return value;
            }

            if (trimmed.Contains('?'))
            {
                var path = trimmed[..trimmed.IndexOf('?')];
                return HasSchemelessUserInfo(path) ? StripTextually(trimmed) : path;
            }

            return HasSchemelessUserInfo(trimmed) ? StripTextually(trimmed) : value;
        }

        return StripTextually(trimmed);
    }

    // Values that are not necessarily a single URL (MCP arguments and JSON
    // results) take the same path: first redact ordinary http(s) URLs in
    // place, otherwise treat the whole value as one address so a malformed
    // schemeless or slash-mangled URL cannot retain credentials.
    public static string RedactValue(string text)
    {
        var redacted = RedactText(text);
        return string.Equals(redacted, text, StringComparison.Ordinal)
            ? RedactAddress(text)
            : redacted;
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

        return !LooksLikeSchemeAddress(value);
    }

    private static bool LooksLikeSchemeAddress(string value)
    {
        var colon = value.IndexOf(':');
        if (colon > 0 && IsScheme(value.AsSpan(0, colon)))
        {
            return true;
        }

        // Malformed scheme separators such as `https//host`: the scheme token
        // is still followed by two slashes even though the colon is missing.
        var slash = value.IndexOf("//", StringComparison.Ordinal);
        return slash > 0 && IsScheme(value.AsSpan(0, slash));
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

    private static bool HasSchemelessUserInfo(string value)
    {
        var segmentStart = 0;
        for (var i = 0; i <= value.Length; i++)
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

    private static bool IsDrivePath(string value)
    {
        if (value.Length < 2 || !char.IsAsciiLetter(value[0]) || value[1] != ':')
        {
            return false;
        }

        if (value.Length == 2 || value[2] is '\\' or '/')
        {
            return true;
        }

        // Windows drive-relative paths such as `C:pkg@v1/index.json` are legal
        // local paths; only an actual drive letter can introduce one.
        if (!OperatingSystem.IsWindows())
        {
            return false;
        }

        try
        {
            var letter = char.ToUpperInvariant(value[0]);
            return System.IO.DriveInfo
                .GetDrives()
                .Any(drive =>
                    drive.Name.Length > 0
                    && char.ToUpperInvariant(drive.Name[0]) == letter
                );
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return false;
        }
    }

    // Validation errors describe arbitrary configured addresses, even when
    // the input is not a syntactically valid URL at all. They use the same
    // address redaction as every other visible output.
    public static string RedactUrlAddress(string value) => RedactAddress(value);

    private static bool TryRedactHttp(string value, out string redacted)
    {
        if (
            (
                value.StartsWith("http://", StringComparison.OrdinalIgnoreCase)
                || value.StartsWith("https://", StringComparison.OrdinalIgnoreCase)
            )
            && Uri.TryCreate(value, UriKind.Absolute, out var uri)
            && !string.IsNullOrEmpty(uri.Host)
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

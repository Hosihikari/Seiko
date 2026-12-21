namespace Seiko;

internal static class Urls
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

    // Last resort for a URL the parser rejected: drop userinfo, query and
    // fragment textually so the credential part is gone even then.
    private static string StripTextually(string candidate)
    {
        var cut = candidate.IndexOfAny(['?', '#']);
        var visible = cut < 0 ? candidate : candidate[..cut];
        // A leading `//` introduces the authority before any later `://`
        // inside the path, so check it first. Malformed scheme separators such
        // as `scheme:/` and `scheme:///` still bound the authority after the
        // scheme's colon and slash run.
        int authorityStart;
        if (visible.StartsWith("//", StringComparison.Ordinal))
        {
            authorityStart = 0;
            while (authorityStart < visible.Length && visible[authorityStart] == '/')
            {
                authorityStart++;
            }
        }
        else if (TryGetSchemeAndSlashes(visible, out var colon, out var slashCount))
        {
            var slashStart = colon + 1;
            var skip = string.Equals(
                visible[..colon],
                "file",
                StringComparison.OrdinalIgnoreCase
            )
                ? Math.Min(slashCount, 2)
                : slashCount;
            authorityStart = slashStart + skip;
        }
        else
        {
            authorityStart = 0;
        }

        var authorityEnd = visible.IndexOf('/', authorityStart);
        if (authorityEnd < 0)
        {
            authorityEnd = visible.Length;
        }

        if (authorityEnd > authorityStart)
        {
            var authority = visible[authorityStart..authorityEnd];
            var at = authority.LastIndexOf('@');
            if (at >= 0)
            {
                visible =
                    visible[..authorityStart] + authority[(at + 1)..] + visible[authorityEnd..];
            }
        }

        return visible;
    }

    // Configured source addresses can be file URLs, protocol-relative URLs, or
    // invalid addresses with a non-http scheme. Strip userinfo, query and
    // fragment from URLs and leave ordinary local paths untouched.
    public static string RedactAddress(string value)
    {
        var trimmed = value.Trim();
        if (TryRedactHttp(trimmed, out var redacted))
        {
            return redacted;
        }

        if (
            trimmed.StartsWith("file:", StringComparison.OrdinalIgnoreCase)
            || trimmed.StartsWith("//", StringComparison.Ordinal)
            || SchemeDelimiterIndex(trimmed) >= 0
            || HasSchemelessCredentialOrQuery(trimmed)
        )
        {
            return StripTextually(trimmed);
        }

        return value;
    }

    // Validation errors describe arbitrary configured addresses, even when
    // the input is not a syntactically valid URL at all.
    public static string RedactUrlAddress(string value)
    {
        var trimmed = value.Trim();
        return TryRedactHttp(trimmed, out var redacted) ? redacted : StripTextually(trimmed);
    }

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

    // A scheme delimiter only counts at the start of the text, not inside a
    // path that happens to contain `://`. Malformed separators with one or
    // more slashes still delimit an authority for redaction purposes.
    private static bool TryGetSchemeAndSlashes(string value, out int colon, out int slashCount)
    {
        colon = value.IndexOf(':');
        slashCount = 0;
        if (colon <= 0 || colon >= value.Length - 1 || !char.IsAsciiLetter(value[0]))
        {
            return false;
        }

        for (var i = 1; i < colon; i++)
        {
            var c = value[i];
            if (!char.IsAsciiLetterOrDigit(c) && c is not ('+' or '-' or '.'))
            {
                return false;
            }
        }

        var slashStart = colon + 1;
        while (slashStart + slashCount < value.Length && value[slashStart + slashCount] == '/')
        {
            slashCount++;
        }

        return slashCount > 0;
    }

    // A scheme delimiter only counts at the start of the text, not inside a
    // path that happens to contain `://`.
    private static int SchemeDelimiterIndex(string value)
    {
        var index = value.IndexOf("://", StringComparison.Ordinal);
        if (index <= 0 || !char.IsAsciiLetter(value[0]))
        {
            return -1;
        }

        for (var i = 1; i < index; i++)
        {
            var c = value[i];
            if (!char.IsAsciiLetterOrDigit(c) && c is not ('+' or '-' or '.'))
            {
                return -1;
            }
        }

        return index;
    }

    // Schemeless addresses can still carry userinfo or a query/fragment; an
    // ordinary local path usually has neither. Backslash ends an authority
    // too, so a Windows path component with `@` stays a path.
    private static bool HasSchemelessCredentialOrQuery(string value)
    {
        if (value.Contains('?') || value.Contains('#'))
        {
            return true;
        }

        var authorityEnd = value.IndexOfAny(['/', '\\']);
        if (authorityEnd < 0)
        {
            authorityEnd = value.Length;
        }

        return value.AsSpan(0, authorityEnd).Contains('@');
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

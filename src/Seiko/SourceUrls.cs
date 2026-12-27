using System.Text.Json;

namespace Seiko;

// Shared validation and offline location selection for HTTP(S) sources and
// their same-origin mirrors (ADR-0046). Local sources keep using the existing
// path rules.
internal static class SourceUrls
{
    internal enum RootParseFailure
    {
        None,
        InvalidJson,
        NotObject,
        MissingSchemaVersion,
        UnsupportedSchemaVersion,
        InvalidIndex,
    }

    public static bool IsHttp(string value)
    {
        var trimmed = value.Trim();
        return trimmed.StartsWith("http://", StringComparison.OrdinalIgnoreCase)
            || trimmed.StartsWith("https://", StringComparison.OrdinalIgnoreCase);
    }

    internal static bool IsLocationFailure(Exception ex) =>
        ex is SeikoException or JsonException or IOException or InvalidDataException;

    public static bool TryParseHttp(string? value, out Uri? uri, out string? reason)
    {
        uri = null;
        reason = null;
        var trimmed = value?.Trim();
        if (trimmed is null || !Urls.TryGetHttp(trimmed, out var parsed))
        {
            reason = "must be an absolute http(s) URL with a host";
            return false;
        }

        if (parsed!.UserInfo.Length > 0 || AuthorityContainsAt(trimmed))
        {
            reason = "must not contain userinfo";
            return false;
        }

        if (parsed.Fragment.Length > 0 || trimmed.Contains('#'))
        {
            reason = "must not contain a fragment";
            return false;
        }

        uri = parsed;
        return true;
    }

    private static bool AuthorityContainsAt(string value)
    {
        var schemeEnd = value.IndexOf("://", StringComparison.Ordinal);
        if (schemeEnd < 0)
        {
            return false;
        }

        var authorityStart = schemeEnd + 3;
        var authorityEnd = value.IndexOfAny(['/', '?', '#'], authorityStart);
        if (authorityEnd < 0)
        {
            authorityEnd = value.Length;
        }

        return value.AsSpan(authorityStart, authorityEnd - authorityStart).Contains('@');
    }

    public static void Validate(SourceConfig source, string? context = null)
    {
        foreach (var host in source.TokenHosts ?? [])
        {
            if (!IsTokenHost(host))
            {
                throw Fail(
                    source,
                    context,
                    $"invalid token host '{host}'",
                    $"invalid token host '{Urls.RedactUrlAddress(host)}'"
                );
            }
        }

        var mirrors = source.Mirrors ?? [];
        if (!IsHttp(source.Index))
        {
            if (source.Mirrors is not null)
            {
                throw Fail(source, context, "mirrors are only allowed on http(s) sources");
            }

            return;
        }

        if (!TryParseHttp(source.Index, out var primary, out var reason))
        {
            throw Fail(
                source,
                context,
                $"invalid http index '{source.Index}' ({reason})",
                $"invalid http index '{RedactedAddress(source.Index)}' ({reason})"
            );
        }

        var seen = new HashSet<string>(StringComparer.Ordinal) { primary!.AbsoluteUri };
        foreach (var mirror in mirrors)
        {
            if (string.IsNullOrWhiteSpace(mirror))
            {
                throw Fail(source, context, "mirror URLs must not be empty");
            }

            if (!TryParseHttp(mirror, out var parsed, out reason))
            {
                throw Fail(
                    source,
                    context,
                    $"invalid mirror '{mirror}' ({reason})",
                    $"invalid mirror '{RedactedAddress(mirror)}' ({reason})"
                );
            }

            if (!seen.Add(parsed!.AbsoluteUri))
            {
                throw Fail(
                    source,
                    context,
                    $"duplicate source address '{mirror}'",
                    $"duplicate source address '{Urls.Redact(parsed)}'"
                );
            }
        }
    }

    public static IReadOnlyList<Uri> HttpLocations(SourceConfig source)
    {
        Validate(source);
        if (!IsHttp(source.Index))
        {
            throw Fail(
                source,
                null,
                $"invalid http index '{source.Index}' (must be an absolute http(s) URL)",
                $"invalid http index '{RedactedAddress(source.Index)}' (must be an absolute http(s) URL)"
            );
        }

        var locations = new List<Uri> { new(source.Index.Trim(), UriKind.Absolute) };
        foreach (var mirror in source.Mirrors ?? [])
        {
            locations.Add(new Uri(mirror.Trim(), UriKind.Absolute));
        }

        return locations;
    }

    // Offline mode picks the first location with a valid cached root index;
    // when none is cached, the primary stays the base so per-name cache reads
    // and missing-cache reporting keep their existing shape.
    public static Uri SelectOfflineLocation(SourceConfig source, string? metadataRoot)
    {
        var locations = HttpLocations(source);
        return FindFirstCachedLocation(metadataRoot, locations).Location;
    }

    internal static (Uri Location, IndexRoot? Index) FindFirstCachedLocation(
        string? metadataRoot,
        IReadOnlyList<Uri> locations
    )
    {
        foreach (var uri in locations)
        {
            if (TryReadCachedRoot(metadataRoot, uri) is { } cached)
            {
                return (uri, cached);
            }
        }

        return (locations[0], null);
    }

    public static IndexRoot? TryReadCachedRoot(string? metadataRoot, Uri indexUri) =>
        TryReadCachedRoot(metadataRoot, indexUri, out _, out _);

    public static IndexRoot? TryReadCachedRoot(
        string? metadataRoot,
        Uri indexUri,
        out string? problem,
        out RootParseFailure failure
    )
    {
        problem = null;
        failure = RootParseFailure.None;
        if (string.IsNullOrEmpty(metadataRoot))
        {
            return null;
        }

        var path = MetadataCache.PathFor(metadataRoot, indexUri.AbsoluteUri);
        if (!File.Exists(path))
        {
            return null;
        }

        try
        {
            return TryParseRoot(File.ReadAllBytes(path), out var index, out problem, out failure)
                ? index
                : null;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return null;
        }
    }

    // A valid root is a JSON object with a supported integer schemaVersion.
    // Checking the document first keeps `{}` or an arbitrary object from
    // passing only because IndexRoot's schema property has a default.
    public static bool TryParseRoot(byte[] bytes, out IndexRoot? index, out string? problem) =>
        TryParseRoot(bytes, out index, out problem, out _);

    public static bool TryParseRoot(
        byte[] bytes,
        out IndexRoot? index,
        out string? problem,
        out RootParseFailure failure
    )
    {
        index = null;
        problem = null;
        failure = RootParseFailure.None;
        try
        {
            using var document = JsonDocument.Parse(bytes);
            if (document.RootElement.ValueKind != JsonValueKind.Object)
            {
                problem = "index is not a JSON object";
                failure = RootParseFailure.NotObject;
                return false;
            }

            if (
                !document.RootElement.TryGetProperty("schemaVersion", out var schemaElement)
                || schemaElement.ValueKind != JsonValueKind.Number
                || !schemaElement.TryGetInt32(out var schema)
            )
            {
                problem = "index has no integer schemaVersion";
                failure = RootParseFailure.MissingSchemaVersion;
                return false;
            }

            if (schema != IndexRoot.CurrentSchemaVersion)
            {
                problem = $"unsupported index schemaVersion {schema}";
                failure = RootParseFailure.UnsupportedSchemaVersion;
                return false;
            }

            index = JsonSerializer.Deserialize(bytes, SeikoJsonContext.Default.IndexRoot);
            if (index is null)
            {
                problem = "invalid index";
                failure = RootParseFailure.InvalidIndex;
                return false;
            }

            return true;
        }
        catch (JsonException ex)
        {
            problem = $"invalid JSON ({ex.Message})";
            failure = RootParseFailure.InvalidJson;
            return false;
        }
    }

    private static bool IsTokenHost(string host)
    {
        if (
            string.IsNullOrWhiteSpace(host)
            || !string.Equals(host, host.Trim(), StringComparison.Ordinal)
            || host.IndexOfAny(['/', '\\', '@', '?', '#']) >= 0
            || host.Any(char.IsWhiteSpace)
        )
        {
            return false;
        }

        return Uri.CheckHostName(host) != UriHostNameType.Unknown;
    }

    private static string RedactedAddress(string value) => Urls.RedactUrlAddress(value);

    private static SeikoException Fail(
        SourceConfig source,
        string? context,
        string rawDetail,
        string? displayDetail = null
    )
    {
        var rawPrefix = string.IsNullOrEmpty(context)
            ? $"source '{source.Id}': "
            : $"{context}: source '{source.Id}': ";
        var displayPrefix = string.IsNullOrEmpty(context)
            ? $"source '{Urls.RedactValue(source.Id)}': "
            : $"{context}: source '{Urls.RedactValue(source.Id)}': ";
        return SeikoException.FromParts(
            rawPrefix + rawDetail,
            displayPrefix + (displayDetail ?? rawDetail),
            "config"
        );
    }
}

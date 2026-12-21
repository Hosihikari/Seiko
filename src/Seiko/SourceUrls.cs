using System.Text.Json;

namespace Seiko;

// Shared validation and offline location selection for HTTP(S) sources and
// their same-origin mirrors (ADR-0046). Local sources keep using the existing
// path rules.
internal static class SourceUrls
{
    public static bool IsHttp(string value) =>
        value.StartsWith("http://", StringComparison.OrdinalIgnoreCase)
        || value.StartsWith("https://", StringComparison.OrdinalIgnoreCase);

    public static bool TryParseHttp(string? value, out Uri? uri, out string? reason)
    {
        uri = null;
        reason = null;
        if (value is null || !Urls.TryGetHttp(value, out var parsed))
        {
            reason = "must be an absolute http(s) URL with a host";
            return false;
        }

        if (parsed!.UserInfo.Length > 0)
        {
            reason = "must not contain userinfo";
            return false;
        }

        if (parsed.Fragment.Length > 0 || value.Contains('#'))
        {
            reason = "must not contain a fragment";
            return false;
        }

        uri = parsed;
        return true;
    }

    public static bool TryParseHttp(string? value, out Uri? uri) =>
        TryParseHttp(value, out uri, out _);

    public static void Validate(SourceConfig source, string? prefix = null)
    {
        var mirrors = source.Mirrors ?? [];
        if (!IsHttp(source.Index))
        {
            if (mirrors.Count > 0)
            {
                throw Fail(source, prefix, "mirrors are only allowed on http(s) sources");
            }

            return;
        }

        if (!TryParseHttp(source.Index, out var primary, out var reason))
        {
            throw Fail(source, prefix, $"invalid http index '{Show(source.Index)}' ({reason})");
        }

        var seen = new HashSet<string>(StringComparer.Ordinal) { primary!.AbsoluteUri };
        foreach (var mirror in mirrors)
        {
            if (string.IsNullOrWhiteSpace(mirror))
            {
                throw Fail(source, prefix, "mirror URLs must not be empty");
            }

            if (!TryParseHttp(mirror, out var parsed, out reason))
            {
                throw Fail(source, prefix, $"invalid mirror '{Show(mirror)}' ({reason})");
            }

            if (!seen.Add(parsed!.AbsoluteUri))
            {
                throw Fail(
                    source,
                    prefix,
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
                $"invalid http index '{Show(source.Index)}' (must be an absolute http(s) URL)"
            );
        }

        var locations = new List<Uri> { new(source.Index, UriKind.Absolute) };
        foreach (var mirror in source.Mirrors ?? [])
        {
            locations.Add(new Uri(mirror, UriKind.Absolute));
        }

        return locations;
    }

    // Offline mode picks the first location with a valid cached root index;
    // when none is cached, the primary stays the base so per-name cache reads
    // and missing-cache reporting keep their existing shape.
    public static Uri SelectOfflineLocation(SourceConfig source, string? metadataRoot)
    {
        var locations = HttpLocations(source);
        foreach (var uri in locations)
        {
            if (TryReadCachedRoot(metadataRoot, uri) is not null)
            {
                return uri;
            }
        }

        return locations[0];
    }

    public static IndexRoot? TryReadCachedRoot(string? metadataRoot, Uri indexUri)
    {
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
            return TryParseRoot(File.ReadAllBytes(path), out var index, out _) ? index : null;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return null;
        }
    }

    // A valid root is a JSON object with a supported integer schemaVersion.
    // Checking the document first keeps `{}` or an arbitrary object from
    // passing only because IndexRoot's schema property has a default.
    public static bool TryParseRoot(byte[] bytes, out IndexRoot? index, out string? problem)
    {
        index = null;
        problem = null;
        try
        {
            using var document = JsonDocument.Parse(bytes);
            if (document.RootElement.ValueKind != JsonValueKind.Object)
            {
                problem = "index is not a JSON object";
                return false;
            }

            if (
                !document.RootElement.TryGetProperty("schemaVersion", out var schemaElement)
                || schemaElement.ValueKind != JsonValueKind.Number
                || !schemaElement.TryGetInt32(out var schema)
            )
            {
                problem = "index has no integer schemaVersion";
                return false;
            }

            if (schema != IndexRoot.CurrentSchemaVersion)
            {
                problem = $"unsupported index schemaVersion {schema}";
                return false;
            }

            index = JsonSerializer.Deserialize(bytes, SeikoJsonContext.Default.IndexRoot);
            if (index is null)
            {
                problem = "invalid index";
                return false;
            }

            return true;
        }
        catch (JsonException ex)
        {
            problem = $"invalid JSON ({ex.Message})";
            return false;
        }
    }

    private static string Show(string value)
    {
        if (TryParseHttp(value, out var uri, out _) && uri is not null)
        {
            return Urls.Redact(uri);
        }

        return Urls.RedactText(value);
    }

    private static SeikoException Fail(SourceConfig source, string? prefix, string detail) =>
        new(
            string.IsNullOrEmpty(prefix)
                ? $"source '{source.Id}': {detail}"
                : $"{prefix}: source '{source.Id}': {detail}",
            "config"
        );
}

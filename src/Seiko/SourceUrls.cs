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

    internal static bool IsLocationFailure(Exception ex) =>
        ex is SeikoException or JsonException or IOException;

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

    public static void Validate(SourceConfig source, string? context = null)
    {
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
                    $"invalid mirror '{RedactedAddress(mirror)}' ({reason})"
                );
            }

            if (!seen.Add(parsed!.AbsoluteUri))
            {
                throw Fail(
                    source,
                    context,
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
                $"invalid http index '{RedactedAddress(source.Index)}' (must be an absolute http(s) URL)"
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
        out IndexParseFailure failure
    )
    {
        problem = null;
        failure = IndexParseFailure.None;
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
            return IndexDocument.TryParseRoot(
                File.ReadAllBytes(path),
                out var index,
                out problem,
                out failure
            )
                ? index
                : null;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return null;
        }
    }

    public static bool TryParseRoot(byte[] bytes, out IndexRoot? index, out string? problem) =>
        IndexDocument.TryParseRoot(bytes, out index, out problem);

    public static bool TryParseRoot(
        byte[] bytes,
        out IndexRoot? index,
        out string? problem,
        out IndexParseFailure failure
    ) => IndexDocument.TryParseRoot(bytes, out index, out problem, out failure);

    private static string RedactedAddress(string value) => Urls.RedactAddress(value);

    private static SeikoException Fail(SourceConfig source, string? context, string detail) =>
        new(
            string.IsNullOrEmpty(context)
                ? $"source '{source.Id}': {detail}"
                : $"{context}: source '{source.Id}': {detail}",
            "config"
        );
}

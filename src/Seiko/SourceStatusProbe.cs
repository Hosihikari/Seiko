using System.Text.Json;

namespace Seiko;

// Probes every location of a source so `sk source status` can report the
// full picture (ADR-0046). Each location gets its own root-index and catalog
// check; the top-level result comes from the first usable location in
// declaration order, while non-selected failures are still visible.
internal static class SourceStatusProbe
{
    public static SourceStatus Probe(
        SourceConfig source,
        string root,
        string? proxy,
        bool offline,
        DownloadSession session,
        string? storePath
    )
    {
        var locations = new List<SourceLocationStatus>();
        if (SourceUrls.IsHttp(source.Index))
        {
            foreach (var uri in SourceUrls.HttpLocations(source))
            {
                var url = Urls.Redact(uri);
                var (reachable, seiCount, catalogPresent, problems) = offline
                    ? ProbeOffline(uri, storePath)
                    : ProbeOnline(source, uri, proxy, session, storePath);
                locations.Add(
                    new SourceLocationStatus(
                        url,
                        reachable,
                        false,
                        seiCount,
                        catalogPresent,
                        problems
                    )
                );
            }
        }
        else
        {
            var (reachable, seiCount, catalogPresent, problems) = ProbeLocal(source, root);
            locations.Add(
                new SourceLocationStatus(
                    source.Index,
                    reachable,
                    false,
                    seiCount,
                    catalogPresent,
                    problems
                )
            );
        }

        var selectedIndex = locations.FindIndex(location => location.Reachable);
        if (selectedIndex >= 0)
        {
            var selected = locations[selectedIndex];
            var marked = locations
                .Select((location, index) => location with { Selected = index == selectedIndex })
                .ToList();
            var problems = new List<string>(selected.Problems);
            for (var i = 0; i < marked.Count; i++)
            {
                if (i == selectedIndex)
                {
                    continue;
                }

                foreach (var problem in marked[i].Problems)
                {
                    problems.Add($"{marked[i].Url}: {problem}");
                }
            }

            return new SourceStatus(
                source.Id,
                true,
                selected.SeiCount,
                selected.CatalogPresent,
                problems,
                selected.Url,
                marked
            );
        }

        var allProblems = new List<string>();
        foreach (var location in locations)
        {
            if (location.Problems.Count == 0)
            {
                allProblems.Add($"{location.Url}: unreachable");
                continue;
            }

            foreach (var problem in location.Problems)
            {
                allProblems.Add($"{location.Url}: {problem}");
            }
        }

        return new SourceStatus(source.Id, false, null, false, allProblems, null, locations);
    }

    private static (bool Reachable, int? SeiCount, bool CatalogPresent, List<string> Problems) ProbeOnline(
        SourceConfig source,
        Uri uri,
        string? proxy,
        DownloadSession session,
        string? storePath
    )
    {
        try
        {
            var single = new SourceConfig
            {
                Id = source.Id,
                Index = uri.AbsoluteUri,
                TokenHosts = source.TokenHosts,
            };
            using var probe = new HttpSource(single, proxy, session, storePath, offline: false);
            var catalog = probe.Catalog;
            return (true, probe.Index.Sei?.Count, catalog is not null, []);
        }
        catch (Exception ex) when (ex is SeikoException or JsonException or IOException)
        {
            return (false, null, false, [ex.Message]);
        }
    }

    private static (bool Reachable, int? SeiCount, bool CatalogPresent, List<string> Problems) ProbeOffline(
        Uri uri,
        string? storePath
    )
    {
        var index = SourceUrls.TryReadCachedRoot(storePath, uri);
        if (index is null)
        {
            return (
                false,
                null,
                false,
                ["offline: index metadata is not cached or invalid"]
            );
        }

        var catalog = storePath is null
            ? null
            : CatalogFile.TryRead(
                MetadataCache.PathFor(
                    storePath,
                    new Uri(new Uri(uri, "."), CatalogFile.FileName).AbsoluteUri
                )
            );
        return (true, index.Sei?.Count, catalog is not null, []);
    }

    private static (bool Reachable, int? SeiCount, bool CatalogPresent, List<string> Problems) ProbeLocal(
        SourceConfig source,
        string root
    )
    {
        try
        {
            var local = new LocalSource(source, root);
            var catalog = local.Catalog;
            return (true, local.Index.Sei?.Count, catalog is not null, []);
        }
        catch (Exception ex) when (ex is SeikoException or JsonException or IOException)
        {
            return (false, null, false, [ex.Message]);
        }
    }
}

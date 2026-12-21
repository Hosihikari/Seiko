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
            var url = Urls.RedactAddress(source.Index);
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
        HttpSource probe;
        try
        {
            var single = new SourceConfig
            {
                Id = source.Id,
                Index = uri.AbsoluteUri,
                TokenHosts = source.TokenHosts,
            };
            probe = new HttpSource(single, proxy, session, storePath, offline: false);
        }
        catch (Exception ex) when (ex is SeikoException or JsonException or IOException)
        {
            return (false, null, false, [ex.Message]);
        }

        using (probe)
        {
            var catalogPresent = false;
            try
            {
                catalogPresent = probe.Catalog is not null;
            }
            catch (Exception)
            {
                // A catalog failure is a warning, not an unreachable location.
            }

            return (true, probe.Index.Sei?.Count, catalogPresent, []);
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

        var catalogPresent = false;
        if (storePath is not null)
        {
            try
            {
                catalogPresent =
                    CatalogFile.TryRead(
                        MetadataCache.PathFor(
                            storePath,
                            new Uri(new Uri(uri, "."), CatalogFile.FileName).AbsoluteUri
                        )
                    ) is not null;
            }
            catch (Exception)
            {
                // A broken cached catalog does not make the cached root invalid.
            }
        }

        return (true, index.Sei?.Count, catalogPresent, []);
    }

    private static (bool Reachable, int? SeiCount, bool CatalogPresent, List<string> Problems) ProbeLocal(
        SourceConfig source,
        string root
    )
    {
        LocalSource local;
        try
        {
            local = new LocalSource(source, root);
        }
        catch (Exception ex) when (ex is SeikoException or JsonException or IOException)
        {
            return (false, null, false, [ex.Message]);
        }

        var catalogPresent = false;
        try
        {
            catalogPresent = local.Catalog is not null;
        }
        catch (Exception)
        {
            // A catalog failure is a warning, not an unreachable location.
        }

        return (true, local.Index.Sei?.Count, catalogPresent, []);
    }
}

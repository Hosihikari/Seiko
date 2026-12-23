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
                var outcome = offline
                    ? ProbeOffline(uri, storePath)
                    : ProbeOnline(source, uri, proxy, session, storePath);
                locations.Add(ToLocation(Urls.Redact(uri), outcome));
            }
        }
        else
        {
            var outcome = ProbeLocal(source, root);
            string display;
            if (!outcome.Reachable)
            {
                display = Urls.RedactAddress(source.Index);
            }
            else
            {
                // A reachable local path is an actual configured path, so a
                // drive-relative spelling such as `C:pkg@v1/index.json` is not
                // mistaken for a malformed credential address. Its query is
                // still not part of the path.
                var query = source.Index.IndexOf('?');
                display = query < 0 ? source.Index : source.Index[..query];
            }

            locations.Add(ToLocation(display, outcome));
        }

        var selectedIndex = locations.FindIndex(location => location.Reachable);
        if (selectedIndex >= 0)
        {
            var selected = locations[selectedIndex];
            var marked = locations
                .Select((location, index) => location with { Selected = index == selectedIndex })
                .ToList();
            return new SourceStatus(
                source.Id,
                true,
                selected.SeiCount,
                selected.CatalogPresent,
                CollectProblems(marked, selectedIndex),
                selected.Url,
                marked
            );
        }

        return new SourceStatus(
            source.Id,
            false,
            null,
            false,
            CollectProblems(locations, selectedIndex: -1),
            null,
            locations
        );
    }

    private static SourceLocationStatus ToLocation(string url, ProbeOutcome outcome) =>
        new(
            url,
            outcome.Reachable,
            false,
            outcome.SeiCount,
            outcome.CatalogPresent,
            outcome.Problems
        );

    private static List<string> CollectProblems(
        IReadOnlyList<SourceLocationStatus> locations,
        int selectedIndex
    )
    {
        var problems =
            selectedIndex >= 0
                ? new List<string>(locations[selectedIndex].Problems)
                : [];
        for (var i = 0; i < locations.Count; i++)
        {
            if (i == selectedIndex)
            {
                continue;
            }

            var location = locations[i];
            if (location.Problems.Count == 0)
            {
                if (selectedIndex < 0)
                {
                    problems.Add($"{location.Url}: unreachable");
                }

                continue;
            }

            foreach (var problem in location.Problems)
            {
                problems.Add($"{location.Url}: {problem}");
            }
        }

        return problems;
    }

    private sealed record ProbeOutcome(
        bool Reachable,
        int? SeiCount,
        bool CatalogPresent,
        List<string> Problems
    );

    private static ProbeOutcome ProbeOnline(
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
        catch (Exception ex) when (SourceUrls.IsLocationFailure(ex))
        {
            return new ProbeOutcome(false, null, false, [ex.Message]);
        }

        using (probe)
        {
            return new ProbeOutcome(
                true,
                probe.Index.Sei?.Count,
                TryReadCatalog(() => probe.Catalog),
                []
            );
        }
    }

    private static ProbeOutcome ProbeOffline(Uri uri, string? storePath)
    {
        var index = SourceUrls.TryReadCachedRoot(storePath, uri);
        if (index is null)
        {
            return new ProbeOutcome(
                false,
                null,
                false,
                ["offline: index metadata is not cached or invalid"]
            );
        }

        return new ProbeOutcome(
            true,
            index.Sei?.Count,
            TryReadCatalog(() =>
                storePath is null
                    ? null
                    : CatalogFile.TryRead(
                        MetadataCache.PathFor(
                            storePath,
                            new Uri(new Uri(uri, "."), CatalogFile.FileName).AbsoluteUri
                        )
                    )
            ),
            []
        );
    }

    private static ProbeOutcome ProbeLocal(SourceConfig source, string root)
    {
        LocalSource local;
        try
        {
            local = new LocalSource(source, root);
        }
        catch (Exception ex) when (SourceUrls.IsLocationFailure(ex))
        {
            return new ProbeOutcome(false, null, false, [ex.Message]);
        }

        return new ProbeOutcome(
            true,
            local.Index.Sei?.Count,
            TryReadCatalog(() => local.Catalog),
            []
        );
    }

    private static bool TryReadCatalog(Func<SeiCatalog?> read)
    {
        try
        {
            return read() is not null;
        }
        catch (Exception)
        {
            // A catalog failure is a warning, not an unreachable location.
            return false;
        }
    }
}

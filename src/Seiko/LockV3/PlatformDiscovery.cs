namespace Seiko.LockV3;

// Platform discovery shared by the full auto-coverage solve and the offline
// no-deploy precheck: both must derive the same concrete RID set from the
// declarations, the old lock, origin selectors/manifests and candidate
// metadata. The caller supplies sources already wrapped for its own metadata
// view.
internal static class PlatformDiscovery
{
    public static List<string> DiscoverRids(
        IReadOnlyList<SeiSpec> specs,
        SeikoLock? existingLock,
        bool regenerate,
        IReadOnlyList<ISeiSource> indexSources,
        IReadOnlyList<OriginSpec> origins,
        string root,
        string? storeRoot,
        ResolutionBudget budget,
        OriginFileCache originFiles
    )
    {
        var originNames = origins.Select(spec => spec.Name).ToHashSet(StringComparer.Ordinal);
        var names = new Queue<string>();
        var seenNames = new HashSet<string>(StringComparer.Ordinal);
        var rids = new SortedSet<string>(StringComparer.Ordinal);

        void AddName(string? name)
        {
            if (name is not null && SeiName.IsValid(name) && seenNames.Add(name))
            {
                names.Enqueue(name);
            }
        }

        void AddRid(string? value)
        {
            if (RidIdentity.IsWildcard(value))
            {
                return;
            }

            var normalized = value!.Trim().ToLowerInvariant();
            if (normalized.Length > 0)
            {
                rids.Add(normalized);
            }
        }

        // Only dependencies pull another package into the graph. The other
        // three relations constrain packages that are already introduced by a
        // direct declaration or a dependency; reading their targets here would
        // make discovery depend on unrelated metadata.
        void AddDependencyNames(IEnumerable<SeiDependency>? relations)
        {
            foreach (var relation in relations ?? [])
            {
                if (relation is not null)
                {
                    AddName(relation.Name);
                }
            }
        }

        foreach (var spec in specs)
        {
            AddName(spec.Name);
        }

        if (!regenerate && existingLock is not null)
        {
            SeedLockRids(existingLock, AddRid);
        }

        if (origins.Count > 0)
        {
            var discovery = new OriginSource(
                origins,
                root,
                ResolutionTarget.Other,
                storeRoot,
                originFiles,
                existingLock
            );
            discovery.Discover(null, AddRid, name => AddName(name));
        }

        while (names.Count > 0)
        {
            var name = names.Dequeue();
            if (originNames.Contains(name))
            {
                // The origin declaration answers this name before any
                // configured source; OriginSource.Discover scanned every
                // declared manifest already.
                continue;
            }

            SeiIndex? index = null;
            foreach (var source in indexSources)
            {
                index = source.GetSei(name);
                if (index is not null)
                {
                    break;
                }
            }

            if (index is null)
            {
                continue;
            }

            foreach (var version in index.Versions ?? [])
            {
                if (version is null)
                {
                    continue;
                }

                AddDependencyNames(version.Dependencies);
                foreach (var artifact in version.Artifacts ?? [])
                {
                    if (artifact is null)
                    {
                        continue;
                    }

                    AddRid(artifact.Rid);
                    AddDependencyNames(artifact.Dependencies);
                    foreach (var group in artifact.DependencyGroups ?? [])
                    {
                        if (group is null)
                        {
                            continue;
                        }

                        AddDependencyNames(group.Dependencies);
                    }
                }
            }
        }

        budget.EnsureDiscoveredRids(rids.Count);
        return rids.ToList();
    }

    public static void SeedLockRids(SeikoLock existingLock, Action<string?> addRid)
    {
        if (existingLock.Target is { } target)
        {
            foreach (var rid in target.Rids)
            {
                addRid(rid);
            }
        }

        if (existingLock.Coverage is { } coverage)
        {
            foreach (var rid in coverage.Supported)
            {
                addRid(rid);
            }

            foreach (var rid in coverage.Unsupported)
            {
                addRid(rid);
            }
        }

        foreach (var package in existingLock.Sei ?? [])
        {
            foreach (var artifact in package.Artifacts ?? [])
            {
                addRid(artifact.Rid);
                if (artifact.When is { } when)
                {
                    foreach (var rid in when.Rids)
                    {
                        addRid(rid);
                    }
                }
            }
        }
    }
}

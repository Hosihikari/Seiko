using NuGet.Versioning;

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
        OriginFileCache originFiles,
        bool allowPrerelease = false,
        IReadOnlySet<string>? updateNames = null,
        bool allowCritical = false
    )
    {
        var originNames = origins.Select(spec => spec.Name).ToHashSet(StringComparer.Ordinal);
        var requirements = new Queue<(string Name, VersionRange Range)>();
        var seenRequirements = new HashSet<string>(StringComparer.Ordinal);
        var expandedVersions = new HashSet<string>(StringComparer.Ordinal);
        var directRanges = new Dictionary<string, VersionRange>(StringComparer.Ordinal);
        var rids = new SortedSet<string>(StringComparer.Ordinal);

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

        void AddRequirement(string? name, string? version)
        {
            if (name is null || !SeiName.IsValid(name) || originNames.Contains(name))
            {
                return;
            }

            var range = ParseRange(version, name);
            if (seenRequirements.Add(name + "\u001f" + range.ToString()))
            {
                requirements.Enqueue((name, range));
            }
        }

        foreach (var spec in specs)
        {
            AddRequirement(spec.Name, spec.Version);
            if (SeiName.IsValid(spec.Name) && !originNames.Contains(spec.Name))
            {
                directRanges[spec.Name] = ParseRange(spec.Version, spec.Name);
            }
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
            discovery.Discover(
                null,
                AddRid,
                dependency => AddRequirement(dependency.Name, dependency.Version)
            );
        }

        var lockedVersions = LockedVersions(existingLock, updateNames);

        // Incremental discovery: only versions that can take part in the
        // current constraints contribute RIDs, dependency groups and further
        // dependency requirements. Versions excluded by a range (or retired)
        // are never expanded, so unreachable historical metadata is not read.
        while (requirements.Count > 0)
        {
            var requirement = requirements.Dequeue();
            if (originNames.Contains(requirement.Name))
            {
                // Origin declarations answer this name before any configured
                // source; OriginSource.Discover already scanned their manifests.
                continue;
            }

            SeiIndex? index = null;
            foreach (var source in indexSources)
            {
                index = source.GetSei(requirement.Name);
                if (index is not null)
                {
                    break;
                }
            }

            if (index is null)
            {
                continue;
            }

            // A direct declaration holds on every branch, so later wider
            // transitive requirements cannot re-admit versions it excludes.
            // Transitive requirements remain per branching requirement; ranges
            // from mutually exclusive branches are not intersected.
            VersionRange? directRange =
                directRanges.TryGetValue(requirement.Name, out var declared)
                    ? declared
                    : null;
            var rangeAllowsPrerelease =
                allowPrerelease
                || Resolver.RangeAllowsPrerelease(requirement.Range)
                || (
                    directRange is not null
                    && Resolver.RangeAllowsPrerelease(directRange)
                );
            var locked = lockedVersions.TryGetValue(requirement.Name, out var versions)
                ? versions
                : null;
            foreach (var entry in index.Versions ?? [])
            {
                if (entry is null || !NuGetVersion.TryParse(entry.Version, out var version))
                {
                    continue;
                }

                if (entry.ProbeUnknown || index.ProbeShadowed)
                {
                    // Offline placeholders have invented versions, so no
                    // admission check applies; see Resolver.Candidates.
                }
                else
                {
                    if (
                        !requirement.Range.Satisfies(version)
                        || (directRange is not null && !directRange.Satisfies(version))
                    )
                    {
                        continue;
                    }

                    if (version.IsPrerelease && !rangeAllowsPrerelease)
                    {
                        continue;
                    }

                    if (
                        entry.Yanked
                        && !(locked is not null && locked.Contains(version))
                    )
                    {
                        continue;
                    }

                    if (Retirement.IsCritical(entry) && !allowCritical)
                    {
                        continue;
                    }
                }

                if (
                    !expandedVersions.Add(
                        requirement.Name
                            + "\u001f"
                            + version.ToNormalizedString()
                    )
                )
                {
                    continue;
                }

                AddVersionMetadata(entry, AddRid, AddRequirement);
            }
        }

        budget.EnsureDiscoveredRids(rids.Count);
        return rids.ToList();
    }

    // Only dependencies introduce packages; prerequisites, optional peers and
    // conflicts constrain packages that are already in the graph.
    private static void AddVersionMetadata(
        SeiVersionEntry version,
        Action<string?> addRid,
        Action<string?, string?> addRequirement
    )
    {
        foreach (var dependency in version.Dependencies ?? [])
        {
            if (dependency is not null)
            {
                addRequirement(dependency.Name, dependency.Version);
            }
        }

        foreach (var artifact in version.Artifacts ?? [])
        {
            if (artifact is null)
            {
                continue;
            }

            addRid(artifact.Rid);
            foreach (var dependency in artifact.Dependencies ?? [])
            {
                if (dependency is not null)
                {
                    addRequirement(dependency.Name, dependency.Version);
                }
            }

            foreach (var group in artifact.DependencyGroups ?? [])
            {
                if (group is null)
                {
                    continue;
                }

                foreach (var dependency in group.Dependencies ?? [])
                {
                    if (dependency is not null)
                    {
                        addRequirement(dependency.Name, dependency.Version);
                    }
                }
            }
        }
    }

    private static Dictionary<string, HashSet<NuGetVersion>> LockedVersions(
        SeikoLock? existingLock,
        IReadOnlySet<string>? updateNames
    )
    {
        var locked = new Dictionary<string, HashSet<NuGetVersion>>(StringComparer.Ordinal);
        if (existingLock is null)
        {
            return locked;
        }

        foreach (var package in existingLock.Sei ?? [])
        {
            if (
                package is null
                || updateNames?.Contains(package.Name) == true
                || !NuGetVersion.TryParse(package.Version, out var version)
            )
            {
                continue;
            }

            if (!locked.TryGetValue(package.Name, out var versions))
            {
                versions = [];
                locked[package.Name] = versions;
            }

            versions.Add(version);
        }

        return locked;
    }

    private static VersionRange ParseRange(string? text, string name)
    {
        if (string.IsNullOrWhiteSpace(text) || text.Trim() == "*")
        {
            return VersionRange.All;
        }

        if (!VersionRange.TryParse(text, out var range))
        {
            throw new SeikoException($"invalid version range '{text}' for {name}", "resolve");
        }

        return range;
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

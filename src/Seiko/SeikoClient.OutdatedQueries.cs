using NuGet.Versioning;
using V3 = Seiko.LockV3;

namespace Seiko;

public sealed partial class SeikoClient
{
    public OutdatedResult OutdatedForPlatform(
        string root,
        string? rid = null,
        string? proxy = null,
        bool allowPrerelease = false,
        bool offline = false,
        string? storeRoot = null
    )
    {
        root = Path.GetFullPath(root);
        var lockFile = ReadLockV3(root);
        var snapshot = PlatformViews.ReadInstalledSnapshot(root);
        if (lockFile is null)
        {
            var fallbackRid = rid ?? QueryRid(root);
            return new OutdatedResult(
                PlatformViews.SingleContext(null, fallbackRid, snapshot.Rid),
                [],
                []
            );
        }

        var config = ConfigLoader.Load(root);
        var platformRid = NormalizeQueryRid(rid ?? TargetRid(config));
        var context = PlatformViews.SingleContext(lockFile, platformRid, snapshot.Rid);
        var diagnostics = new List<QueryDiagnostic>();
        if (PlatformViews.IsOutsideTarget(lockFile, platformRid))
        {
            diagnostics.Add(
                new QueryDiagnostic(
                    "platform-uncovered",
                    $"platform '{platformRid}' is outside lock target (target.rids: {string.Join(", ", lockFile.Target!.Rids)})"
                )
            );
            return new OutdatedResult(context, [], diagnostics);
        }

        var slice = lockFile.Slice(V3.ResolutionTarget.Concrete(platformRid));
        if (!slice.Supported)
        {
            diagnostics.Add(
                new QueryDiagnostic(
                    "platform-unsupported",
                    $"the lock has no solution for platform '{platformRid}'"
                )
            );
            return new OutdatedResult(context, [], diagnostics);
        }

        if (slice.Packages.Count == 0)
        {
            return new OutdatedResult(context, [], diagnostics);
        }

        var storePath = Path.GetFullPath(storeRoot ?? DefaultStorePath());
        using var session = new DownloadSession(
            DownloadSession.DefaultJobs,
            CancellationToken.None
        );
        var sources = LoadSources(config, root, proxy, session, storePath, offline, platformRid);
        using var sourceScope = new SourceScope(sources);
        var packages = OutdatedForSlice(
            config,
            sources,
            lockFile,
            slice,
            V3.ResolutionTarget.Concrete(platformRid),
            allowPrerelease
        );
        return new OutdatedResult(context, packages, diagnostics);
    }

    public OutdatedAllResult OutdatedAllPlatforms(
        string root,
        string? proxy = null,
        bool allowPrerelease = false,
        bool offline = false,
        string? storeRoot = null
    )
    {
        root = Path.GetFullPath(root);
        var lockFile = ReadLockV3(root);
        var targets = new List<OutdatedTarget>();
        var other = new OutdatedOther([]);
        if (lockFile is null)
        {
            return new OutdatedAllResult(PlatformViews.AllContext(null), targets, other, []);
        }

        var config = ConfigLoader.Load(root);
        var classes = PlatformViews.Classes(lockFile);
        var storePath = Path.GetFullPath(storeRoot ?? DefaultStorePath());
        using var session = new DownloadSession(
            DownloadSession.DefaultJobs,
            CancellationToken.None
        );
        var needsSources = classes.Any(platform =>
            platform.Supported && platform.Slice.Packages.Count > 0
        );
        if (!needsSources)
        {
            return new OutdatedAllResult(PlatformViews.AllContext(lockFile), targets, other, []);
        }

        // Configured sources are shared across platforms; origin entries are
        // target-specific, so each class gets its own OriginSource selecting
        // by that class' resolved RID (Other uses the wildcard selector).
        var baseSources = new List<ISeiSource>(config.Sources.Count);
        try
        {
            foreach (var sourceConfig in config.Sources)
            {
                baseSources.Add(CreateSource(sourceConfig, root, proxy, session, storePath, offline));
            }

            foreach (var platform in classes)
            {
                List<OutdatedSei> packages = [];
                if (platform.Supported && platform.Slice.Packages.Count > 0)
                {
                    var classSources = new List<ISeiSource>(
                        baseSources.Count + (config.Origin.Count > 0 ? 1 : 0)
                    );
                    if (config.Origin.Count > 0)
                    {
                        var sourceRid = platform.Target.IsOther ? "*" : platform.Target.Rid!;
                        classSources.Add(
                            new OriginSource(config.Origin, root, sourceRid, storePath)
                        );
                    }

                    classSources.AddRange(baseSources);
                    packages = OutdatedForSlice(
                        config,
                        classSources,
                        lockFile,
                        platform.Slice,
                        platform.Target,
                        allowPrerelease
                    );
                }

                if (platform.Target.IsOther)
                {
                    other = new OutdatedOther(packages);
                }
                else
                {
                    targets.Add(new OutdatedTarget(platform.Label, packages));
                }
            }
        }
        finally
        {
            foreach (var source in baseSources)
            {
                (source as IDisposable)?.Dispose();
            }
        }

        return new OutdatedAllResult(PlatformViews.AllContext(lockFile), targets, other, []);
    }

    private static bool ArtifactAppliesToTarget(string? artifactRid, V3.ResolutionTarget target) =>
        target.IsOther
            ? RidIdentity.IsWildcard(artifactRid)
            : RidIdentity.Matches(artifactRid, target.Rid!);

    private static string NormalizeQueryRid(string rid)
    {
        try
        {
            return V3.LockText.NormalizeConcreteRid(rid, "rid");
        }
        catch (SeikoException ex)
        {
            throw new SeikoException(ex.Message, "usage", ex);
        }
    }

    private static List<OutdatedSei> OutdatedForSlice(
        SeikoConfig config,
        IReadOnlyList<ISeiSource> sources,
        V3.SeikoLock fullLock,
        V3.LockSlice slice,
        V3.ResolutionTarget target,
        bool allowPrerelease
    )
    {
        var resolverRid = target.IsOther ? "*" : target.Rid!;
        var ridLabel = target.IsOther ? PlatformViews.OtherLabel : target.Rid!;
        var lockFile = LockV3Projection.FromSlice(fullLock, slice, resolverRid);
        var rangeTexts = config
            .Sei.GroupBy(spec => spec.Name, StringComparer.Ordinal)
            .ToDictionary(
                group => group.Key,
                group => group.Select(spec => spec.Version).ToList(),
                StringComparer.Ordinal
            );
        var relations =
            new List<(LockedSei Owner, SeiDependency Edge, string Relation, bool Exclusion)>();
        foreach (var owner in lockFile.Sei)
        {
            foreach (var (edge, relation, exclusion) in LockedRelations(owner))
            {
                relations.Add((owner, edge, relation, exclusion));
            }
        }

        var result = new List<OutdatedSei>();
        foreach (var locked in lockFile.Sei.OrderBy(sei => sei.Name, StringComparer.Ordinal))
        {
            SeiIndex? index = null;
            foreach (var source in sources)
            {
                index = source.GetSei(locked.Name);
                if (index is not null)
                {
                    break;
                }
            }

            if (index is null)
            {
                continue;
            }

            var targetRelations = relations
                .Where(relation =>
                    string.Equals(relation.Edge.Name, locked.Name, StringComparison.Ordinal)
                )
                .ToList();
            var pendingRanges = new List<VersionRange>();
            var positiveRanges = new List<VersionRange>();
            var exclusions = new List<VersionRange>();
            if (rangeTexts.TryGetValue(locked.Name, out var texts))
            {
                AddRanges(pendingRanges, texts, locked.Name);
                positiveRanges.AddRange(pendingRanges);
            }

            foreach (var relation in targetRelations)
            {
                if (relation.Exclusion)
                {
                    AddRanges(
                        exclusions,
                        [relation.Edge.Version],
                        locked.Name,
                        wildcardMatchesAll: true
                    );
                    continue;
                }

                var parsed = new List<VersionRange>();
                AddRanges(parsed, [relation.Edge.Version], locked.Name);
                positiveRanges.AddRange(parsed);
                if (relation.Relation == "dependency")
                {
                    pendingRanges.AddRange(parsed);
                }
            }

            var range =
                positiveRanges.Count > 0
                    ? VersionRange.CommonSubSet(positiveRanges)
                    : VersionRange.All;

            NuGetVersion? latest = null;
            NuGetVersion? latestInRange = null;
            var allowPrereleaseHere =
                allowPrerelease || pendingRanges.Any(Resolver.RangeAllowsPrerelease);
            var candidates = new List<NuGetVersion>();
            foreach (var entry in index.Versions)
            {
                if (
                    entry.Yanked
                    || Retirement.IsCritical(entry)
                    || !NuGetVersion.TryParse(entry.Version, out var version)
                )
                {
                    continue;
                }

                if (!allowPrereleaseHere && version.IsPrerelease)
                {
                    continue;
                }

                if (latest is null || version > latest)
                {
                    latest = version;
                }

                if (
                    range.Satisfies(version)
                    && !exclusions.Any(exclusion => exclusion.Satisfies(version))
                )
                {
                    candidates.Add(version);
                    if (latestInRange is null || version > latestInRange)
                    {
                        latestInRange = version;
                    }
                }
            }

            NuGetVersion? latestInstallable = null;
            foreach (var version in candidates.OrderByDescending(candidate => candidate))
            {
                if (
                    IsInstallable(
                        config,
                        sources,
                        lockFile,
                        locked.Name,
                        version,
                        resolverRid,
                        allowPrereleaseHere
                    )
                )
                {
                    latestInstallable = version;
                    break;
                }
            }

            if (
                latest is null
                || !NuGetVersion.TryParse(locked.Version, out var current)
                || (latestInRange is not null && latestInRange > current)
                || latest > current
            )
            {
                if (latest is not null)
                {
                    var blockers = new List<OutdatedBlocker>();
                    foreach (var text in rangeTexts.GetValueOrDefault(locked.Name) ?? [])
                    {
                        blockers.Add(
                            new OutdatedBlocker("declaration", locked.Name, text, locked.Source)
                        );
                    }

                    foreach (var relation in targetRelations)
                    {
                        blockers.Add(
                            new OutdatedBlocker(
                                relation.Relation,
                                relation.Owner.Name,
                                relation.Edge.Version,
                                relation.Owner.Source
                            )
                        );
                    }

                    var latestEntry = index.Versions.FirstOrDefault(entry =>
                        NuGetVersion.TryParse(entry.Version, out var parsed)
                        && parsed.Equals(latest)
                    );
                    if (
                        latestEntry is not null
                        && latestEntry.Artifacts.All(artifact =>
                            !ArtifactAppliesToTarget(artifact.Rid, target)
                        )
                    )
                    {
                        blockers.Add(new OutdatedBlocker("rid", ridLabel, null, locked.Source));
                    }

                    result.Add(
                        new OutdatedSei(
                            locked.Name,
                            locked.Version,
                            latestInRange?.ToNormalizedString(),
                            latest.ToNormalizedString(),
                            latestInstallable?.ToNormalizedString(),
                            blockers
                        )
                    );
                }
            }
        }

        return result;
    }
}

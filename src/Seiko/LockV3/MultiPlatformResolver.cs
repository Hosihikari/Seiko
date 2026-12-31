using System.Globalization;

namespace Seiko.LockV3;

// One platform's evaluation result. Unsupported platforms have Supported =
// false, no packages, and the resolver's failure text in Problem.
public sealed class PlatformResolution
{
    public required ResolutionTarget Target { get; init; }
    public bool Supported { get; init; }
    public IReadOnlyList<ResolvedSei> Resolved { get; init; } = [];
    public IReadOnlyList<ResolvedSei> Sei => Resolved;
    public string? Problem { get; init; }
    public IReadOnlyList<string> Warnings { get; init; } = [];
}

// The complete result of one multi-platform solve: the canonical lock plus
// every platform that was evaluated (including concrete platforms folded into
// Other and unsupported platforms).
public sealed class MultiPlatformResolution
{
    public required SeikoLock Lock { get; init; }
    public IReadOnlyList<PlatformResolution> Platforms { get; init; } = [];
    public IReadOnlyList<string> Warnings { get; init; } = [];

    public PlatformResolution? Find(ResolutionTarget target) =>
        Platforms.FirstOrDefault(platform => platform.Target == target);

    public PlatformResolution? Find(string rid) =>
        RidIdentity.IsWildcard(rid)
            ? Find(ResolutionTarget.Other)
            : Find(ResolutionTarget.Concrete(rid));
}

// Solves one declaration set against one shared immutable source snapshot for
// an explicit target set or for automatic discovery. Each target keeps its own
// selector context, old-lock preferences and solver state; metadata, origin
// manifests, digests and the operation budget are shared across the run.
public sealed class MultiPlatformResolver : IDisposable
{
    private readonly IReadOnlyList<ISeiSource> _baseSources;
    private readonly IReadOnlyList<OriginSpec> _origins;
    private readonly string _root;
    private readonly string? _storeRoot;
    private readonly ResolutionBudget _budget;
    private readonly bool _ownsSources;
    private bool _disposed;

    public MultiPlatformResolver(
        SeikoConfig config,
        string root,
        DownloadSession session,
        string? proxy = null,
        string? storeRoot = null,
        bool offline = false,
        ResolutionBudget? budget = null
    )
    {
        ArgumentNullException.ThrowIfNull(config);
        ArgumentNullException.ThrowIfNull(session);
        _root = Path.GetFullPath(root);
        _origins = config.Origin.ToList();
        _storeRoot = storeRoot;
        _budget = budget ?? new ResolutionBudget();
        _ownsSources = true;
        var sources = new List<ISeiSource>(config.Sources.Count);
        try
        {
            foreach (var source in config.Sources)
            {
                sources.Add(
                    SeikoClient.CreateSource(source, _root, proxy, session, storeRoot, offline)
                );
            }
        }
        catch
        {
            foreach (var source in sources)
            {
                (source as IDisposable)?.Dispose();
            }

            throw;
        }

        _baseSources = sources;
    }

    public MultiPlatformResolver(
        IReadOnlyList<ISeiSource> sources,
        IReadOnlyList<OriginSpec> origins,
        string root,
        string? storeRoot = null,
        ResolutionBudget? budget = null
    )
    {
        ArgumentNullException.ThrowIfNull(sources);
        ArgumentNullException.ThrowIfNull(origins);
        _baseSources = sources.ToList();
        _origins = origins.ToList();
        _root = Path.GetFullPath(root);
        _storeRoot = storeRoot;
        _budget = budget ?? new ResolutionBudget();
        _ownsSources = false;
    }

    public ResolutionBudget Budget => _budget;

    public MultiPlatformResolution Resolve(
        IReadOnlyList<SeiSpec> specs,
        SeikoLock? existingLock = null,
        IReadOnlyList<string>? explicitRids = null,
        bool allowPrerelease = false,
        IReadOnlySet<string>? updateNames = null,
        bool latestInstallable = false,
        bool allowCritical = false,
        bool regenerate = false
    )
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        ArgumentNullException.ThrowIfNull(specs);
        _budget.Reset();

        var preferenceSource = regenerate ? null : existingLock;
        var baseWrappers = _baseSources
            .Select(source => new SharedMetadataSource(source, _budget))
            .ToList();
        var originFiles = new OriginFileCache(_budget);
        var originNames = _origins
            .Select(spec => spec.Name)
            .ToHashSet(StringComparer.Ordinal);

        IReadOnlyList<ISeiSource> SourcesFor(ResolutionTarget target)
        {
            var sources = new List<ISeiSource>(baseWrappers.Count + 1);
            if (_origins.Count > 0)
            {
                var origin = new OriginSource(
                    _origins,
                    _root,
                    target,
                    _storeRoot,
                    originFiles,
                    existingLock
                );
                // The shared origin file cache accounts for every manifest
                // read; the per-target index cache must not count it twice.
                sources.Add(new SharedMetadataSource(origin, _budget, countMetadata: false));
            }

            sources.AddRange(baseWrappers);
            return sources;
        }

        var warnings = new Dictionary<ResolutionTarget, List<string>>();
        TargetSolve Solve(ResolutionTarget target)
        {
            var resolver = new Resolver(
                SourcesFor(target),
                PreferenceLock(preferenceSource, target),
                target,
                allowPrerelease,
                updateNames,
                latestInstallable,
                allowCritical,
                globalBudget: _budget
            );
            try
            {
                var resolved = resolver.Resolve(specs);
                var targetWarnings = resolver.Warnings().ToList();
                warnings[target] = targetWarnings;
                return new TargetSolve(
                    new PlatformResolution
                    {
                        Target = target,
                        Supported = true,
                        Resolved = resolved,
                        Warnings = targetWarnings,
                    },
                    null
                );
            }
            catch (SeikoException ex) when (ex.IsUnsolvable)
            {
                return new TargetSolve(
                    new PlatformResolution
                    {
                        Target = target,
                        Supported = false,
                        Problem = ex.Message,
                    },
                    ex
                );
            }
        }

        SeikoLock resultLock;
        List<PlatformResolution> platforms;
        if (explicitRids is not null)
        {
            var rids = explicitRids
                .Select(rid => LockText.NormalizeConcreteRid(rid, "target.rids"))
                .Distinct(StringComparer.Ordinal)
                .OrderBy(rid => rid, StringComparer.Ordinal)
                .ToList();
            if (rids.Count == 0)
            {
                throw new SeikoException("explicit target requires at least one RID", "resolve");
            }

            platforms = [];
            var composed = new List<ComposedPlatform>();
            foreach (var rid in rids)
            {
                var target = ResolutionTarget.Concrete(rid);
                var solved = Solve(target);
                if (!solved.Platform.Supported)
                {
                    throw solved.Unsolvable
                        ?? new SeikoException(
                            $"explicit target platform '{rid}' has no solution",
                            "resolve"
                        );
                }

                platforms.Add(solved.Platform);
                composed.Add(new ComposedPlatform(target, solved.Platform.Resolved));
            }

            resultLock = LockComposer.Compose(
                specs,
                new LockTarget { Rids = rids },
                coverage: null,
                composed,
                _budget
            );
        }
        else
        {
            var discoveredRids = DiscoverRids(
                specs,
                preferenceSource,
                regenerate,
                baseWrappers,
                originFiles,
                originNames
            );

            var results = new Dictionary<ResolutionTarget, TargetSolve>();
            foreach (var rid in discoveredRids)
            {
                var target = ResolutionTarget.Concrete(rid);
                results[target] = Solve(target);
            }

            var other = Solve(ResolutionTarget.Other);
            platforms = [];
            foreach (var rid in discoveredRids)
            {
                platforms.Add(results[ResolutionTarget.Concrete(rid)].Platform);
            }

            platforms.Add(other.Platform);

            var supported = new List<string>();
            var unsupported = new List<string>();
            var composed = new List<ComposedPlatform>();
            LockCoverage? coverage;
            if (other.Platform.Supported)
            {
                var otherKey = ResultKey(other.Platform.Resolved);
                foreach (var rid in discoveredRids)
                {
                    var concrete = results[ResolutionTarget.Concrete(rid)].Platform;
                    if (concrete.Supported)
                    {
                        if (
                            string.Equals(
                                ResultKey(concrete.Resolved),
                                otherKey,
                                StringComparison.Ordinal
                            )
                        )
                        {
                            continue;
                        }

                        supported.Add(rid);
                        composed.Add(
                            new ComposedPlatform(
                                ResolutionTarget.Concrete(rid),
                                concrete.Resolved
                            )
                        );
                    }
                    else
                    {
                        unsupported.Add(rid);
                    }
                }

                if (supported.Count == 0 && unsupported.Count == 0)
                {
                    coverage = null;
                    composed = [new ComposedPlatform(ResolutionTarget.Other, other.Platform.Resolved)];
                }
                else
                {
                    coverage = new LockCoverage
                    {
                        Supported = supported,
                        Unsupported = unsupported,
                        Other = true,
                    };
                    composed.Add(new ComposedPlatform(ResolutionTarget.Other, other.Platform.Resolved));
                }
            }
            else
            {
                foreach (var rid in discoveredRids)
                {
                    var concrete = results[ResolutionTarget.Concrete(rid)].Platform;
                    if (!concrete.Supported)
                    {
                        // Both results are unsolved: no packages, so this
                        // concrete RID is equivalent to Other.
                        continue;
                    }

                    supported.Add(rid);
                    composed.Add(
                        new ComposedPlatform(ResolutionTarget.Concrete(rid), concrete.Resolved)
                    );
                }

                if (supported.Count == 0)
                {
                    var hintSource =
                        other.Unsolvable
                        ?? results
                            .Values.Select(item => item.Unsolvable)
                            .FirstOrDefault(item => item is not null);
                    throw new SeikoException(
                        $"no platform has a valid solution (Other: {other.Platform.Problem})",
                        "resolve"
                    )
                    {
                        Hint = hintSource?.Hint,
                        HintKey = hintSource?.HintKey,
                    };
                }

                coverage = new LockCoverage
                {
                    Supported = supported,
                    Unsupported = unsupported,
                    Other = false,
                };
            }

            resultLock = LockComposer.Compose(
                specs,
                target: null,
                coverage,
                composed,
                _budget
            );
        }

        var distinctWarnings = new List<string>();
        var seenWarnings = new HashSet<string>(StringComparer.Ordinal);
        foreach (var platform in platforms)
        {
            if (
                warnings.TryGetValue(platform.Target, out var targetWarnings)
                && targetWarnings is not null
            )
            {
                foreach (var warning in targetWarnings)
                {
                    if (seenWarnings.Add(warning))
                    {
                        distinctWarnings.Add(warning);
                    }
                }
            }
        }

        return new MultiPlatformResolution
        {
            Lock = resultLock,
            Platforms = platforms,
            Warnings = distinctWarnings,
        };
    }

    // Solves one platform in the same target-aware source and preference
    // context used by the full operation. `Resolve` remains the only path
    // that composes and writes a whole lock document.
    public PlatformResolution ResolvePlatform(
        IReadOnlyList<SeiSpec> specs,
        ResolutionTarget target,
        SeikoLock? existingLock = null,
        bool allowPrerelease = false,
        IReadOnlySet<string>? updateNames = null,
        bool latestInstallable = false,
        bool allowCritical = false
    )
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        ArgumentNullException.ThrowIfNull(specs);
        _budget.Reset();
        var baseWrappers = _baseSources
            .Select(source => new SharedMetadataSource(source, _budget))
            .ToList();
        var originFiles = new OriginFileCache(_budget);
        var sources = new List<ISeiSource>(baseWrappers.Count + 1);
        if (_origins.Count > 0)
        {
            sources.Add(
                new SharedMetadataSource(
                    new OriginSource(_origins, _root, target, _storeRoot, originFiles),
                    _budget,
                    countMetadata: false
                )
            );
        }

        sources.AddRange(baseWrappers);
        var resolver = new Resolver(
            sources,
            PreferenceLock(existingLock, target),
            target,
            allowPrerelease,
            updateNames,
            latestInstallable,
            allowCritical,
            globalBudget: _budget
        );
        try
        {
            var resolved = resolver.Resolve(specs);
            return new PlatformResolution
            {
                Target = target,
                Supported = true,
                Resolved = resolved,
                Warnings = resolver.Warnings().ToList(),
            };
        }
        catch (SeikoException ex) when (ex.IsUnsolvable)
        {
            return new PlatformResolution
            {
                Target = target,
                Supported = false,
                Problem = ex.Message,
            };
        }
    }

    private List<string> DiscoverRids(
        IReadOnlyList<SeiSpec> specs,
        SeikoLock? existingLock,
        bool regenerate,
        IReadOnlyList<SharedMetadataSource> baseWrappers,
        OriginFileCache originFiles,
        HashSet<string> originNames
    )
    {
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

        void AddRelationNames(IEnumerable<SeiDependency>? relations)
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

        if (_origins.Count > 0)
        {
            var discovery = new OriginSource(
                _origins,
                _root,
                ResolutionTarget.Other,
                _storeRoot,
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
            foreach (var source in baseWrappers)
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

                AddRelationNames(version.Dependencies);
                AddRelationNames(version.Prerequisites);
                AddRelationNames(version.OptionalPeers);
                AddRelationNames(version.Conflicts);
                foreach (var artifact in version.Artifacts ?? [])
                {
                    if (artifact is null)
                    {
                        continue;
                    }

                    AddRid(artifact.Rid);
                    AddRelationNames(artifact.Dependencies);
                    AddRelationNames(artifact.Prerequisites);
                    AddRelationNames(artifact.OptionalPeers);
                    AddRelationNames(artifact.Conflicts);
                    foreach (var group in artifact.DependencyGroups ?? [])
                    {
                        if (group is null)
                        {
                            continue;
                        }

                        AddRelationNames(group.Dependencies);
                        AddRelationNames(group.Prerequisites);
                        AddRelationNames(group.OptionalPeers);
                        AddRelationNames(group.Conflicts);
                    }
                }
            }
        }

        _budget.EnsureDiscoveredRids(rids.Count);
        return rids.ToList();
    }

    private static void SeedLockRids(SeikoLock existingLock, Action<string?> addRid)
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

    // The old lock's slice is this platform's preference only. A platform the
    // old lock did not cover (or covered as unsupported) starts fresh.
    private static Seiko.SeikoLock? PreferenceLock(SeikoLock? existingLock, ResolutionTarget target)
    {
        if (existingLock is null)
        {
            return null;
        }

        if (existingLock.Target is { } targetRange)
        {
            if (
                target.IsOther
                || !targetRange.Rids.Any(rid =>
                    LockText.RidEquivalent(rid, target.Rid)
                )
            )
            {
                return null;
            }
        }

        var slice = existingLock.Slice(target);
        if (!slice.Supported)
        {
            return null;
        }

        var preference = new Seiko.SeikoLock
        {
            SchemaVersion = Seiko.SeikoLock.CurrentSchemaVersion,
            Target = new PlatformInfo { Rid = target.IsOther ? "" : target.Rid! },
        };
        foreach (var package in slice.Packages)
        {
            preference.Sei.Add(
                new Seiko.LockedSei
                {
                    Name = package.Name,
                    Version = package.Version,
                    Source = package.Source,
                    OriginPath = package.Artifact.OriginPath,
                    Dependencies = package.Package.Dependencies.ToList(),
                    Prerequisites = package.Package.Prerequisites.ToList(),
                    OptionalPeers = package.Package.OptionalPeers.ToList(),
                    Conflicts = package.Package.Conflicts.ToList(),
                    Artifact = new Seiko.LockedArtifact
                    {
                        Sha256 = package.Artifact.Sha256,
                        Rid = package.Artifact.Rid,
                        Group = package.Artifact.Group,
                        Dependencies = package.Artifact.Dependencies.ToList(),
                        Prerequisites = package.Artifact.Prerequisites.ToList(),
                        OptionalPeers = package.Artifact.OptionalPeers.ToList(),
                        Conflicts = package.Artifact.Conflicts.ToList(),
                    },
                }
            );
        }

        return preference;
    }

    // Full decision equivalence for coverage normalization (§4.4): package
    // set, versions, sources, original artifact conditions and digests, origin
    // paths, selected groups, and both relation layers.
    private static string ResultKey(IReadOnlyList<ResolvedSei> resolved) =>
        string.Join(
            "\n",
            resolved
                .OrderBy(sei => sei.Name, StringComparer.Ordinal)
                .Select(sei =>
                    string.Join(
                        "\u001f",
                        sei.Name,
                        LockComposer.NormalizedVersion(sei),
                        sei.Source.Id,
                        LockComposer.RelationsKey(
                            sei.Entry.Dependencies,
                            $"{sei.Name}.dependencies"
                        ),
                        LockComposer.RelationsKey(
                            sei.Entry.Prerequisites,
                            $"{sei.Name}.prerequisites"
                        ),
                        LockComposer.RelationsKey(
                            sei.Entry.OptionalPeers,
                            $"{sei.Name}.optionalPeers"
                        ),
                        LockComposer.RelationsKey(
                            sei.Entry.Conflicts,
                            $"{sei.Name}.conflicts"
                        ),
                        LockComposer.NormalizedArtifactRid(sei.Artifact.Rid) ?? "",
                        LockComposer.NormalizedSha(sei),
                        sei.GroupIndex?.ToString(CultureInfo.InvariantCulture) ?? "",
                        LockComposer.OriginPath(sei) ?? "",
                        LockComposer.RelationsKey(
                            DependencyGroups.Dependencies(sei.Artifact, sei.GroupIndex),
                            $"{sei.Name}.artifact.dependencies"
                        ),
                        LockComposer.RelationsKey(
                            DependencyGroups.Prerequisites(sei.Artifact, sei.GroupIndex),
                            $"{sei.Name}.artifact.prerequisites"
                        ),
                        LockComposer.RelationsKey(
                            DependencyGroups.OptionalPeers(sei.Artifact, sei.GroupIndex),
                            $"{sei.Name}.artifact.optionalPeers"
                        ),
                        LockComposer.RelationsKey(
                            DependencyGroups.Conflicts(sei.Artifact, sei.GroupIndex),
                            $"{sei.Name}.artifact.conflicts"
                        )
                    )
                )
        );

    private sealed record TargetSolve(PlatformResolution Platform, SeikoException? Unsolvable);

    public void Dispose()
    {
        if (_disposed)
        {
            return;
        }

        _disposed = true;
        if (!_ownsSources)
        {
            return;
        }

        foreach (var source in _baseSources)
        {
            (source as IDisposable)?.Dispose();
        }
    }
}

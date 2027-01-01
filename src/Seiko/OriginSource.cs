using System.Text.Json;
using Seiko.LockV3;
using V3 = Seiko.LockV3;

namespace Seiko;

// Every origin declaration, presented to the resolver as one source that
// answers before anything configured (ADR-0044). Each name is a degenerate
// index: one version, one artifact per matching selector. All entries share
// the reserved `origin` id, so the lock tells them apart by `originPath`.
internal sealed class OriginSource : ISeiSource
{
    private const string OneManifest = "artifact must have exactly one root sei.json";

    private readonly Dictionary<string, OriginSpec> _specs;
    private readonly Dictionary<string, string> _preferred = new(StringComparer.Ordinal);

    // The locked replay record, keyed by name: path, digest and the artifact
    // conditions the lock pinned. A replay builds from these instead of
    // re-choosing from the current declaration.
    private readonly Dictionary<string, LockedOrigin> _locked = new(StringComparer.Ordinal);
    private readonly ResolutionTarget _target;
    private readonly string _rid;
    private readonly OriginFileCache? _files;
    private readonly V3.SeikoLock? _lockDocument;
    private V3.SeikoLock? _rootLock;
    private bool _rootLockLoaded;

    public OriginSource(
        IEnumerable<OriginSpec> specs,
        string root,
        string rid,
        string? storeRoot = null
    )
        : this(
            specs,
            root,
            RidIdentity.IsWildcard(rid) ? ResolutionTarget.Other : ResolutionTarget.Concrete(rid),
            storeRoot,
            files: null
        ) { }

    internal OriginSource(
        IEnumerable<OriginSpec> specs,
        string root,
        ResolutionTarget target,
        string? storeRoot = null,
        OriginFileCache? files = null,
        V3.SeikoLock? lockDocument = null
    )
    {
        _specs = specs.ToDictionary(spec => spec.Name, StringComparer.Ordinal);
        Root = root;
        _target = target;
        _rid = target.IsOther ? "Other" : target.Rid!;
        StoreRoot = storeRoot;
        _files = files;
        _lockDocument = lockDocument;
    }

    public string Id => OriginPaths.SourceId;

    public string Root { get; }

    public string? StoreRoot { get; }

    public SeiCatalog? Catalog => null;

    public IndexRoot Index =>
        new() { Sei = _specs.Keys.OrderBy(name => name, StringComparer.Ordinal).ToList() };

    public SeiIndex? GetSei(string name) =>
        _specs.TryGetValue(name, out var spec) ? Build(spec) : null;

    // Used by `add` before the declaration exists; reads the name only. The
    // path may name a snapshot when the original is gone.
    public static string ReadName(
        string storedPath,
        string root,
        string? storePath = null,
        string? declaredName = null
    )
    {
        // A declaration pinned to this very path is the identity; a file name
        // can fit more than one sei, so it is never re-derived. A declaration
        // for a different path says nothing about these bytes.
        if (declaredName is not null)
        {
            return declaredName;
        }

        var path = OriginPaths.Resolve(storedPath, root);
        if (!File.Exists(path) && storePath is not null)
        {
            // Only an unknown path has to be identified from the snapshots
            // themselves.
            path = SnapshotByStem(storePath, path) ?? path;
        }

        var header = ReadManifestHeader(path);
        var manifest = header?.Manifest;
        if (manifest is null || string.IsNullOrWhiteSpace(manifest.Name))
        {
            throw new SeikoException($"{Path.GetFileName(path)}: sei.json has no name", "io");
        }

        if (!SeiName.IsValid(manifest.Name))
        {
            throw new SeikoException(
                $"{Path.GetFileName(path)}: invalid sei name '{manifest.Name}'",
                "usage"
            );
        }

        return manifest.Name;
    }

    public string ResolveArtifact(ArtifactLocation source) => source.Url;

    // Used by `--frozen` and rollback: the lock names the path, the bytes and
    // the artifact conditions, so all three are bound rather than re-read.
    public void PreferLocked(string name, LockedSei locked, bool snapshotOnMismatch = false)
    {
        var digest = Hashing.NormalizeSha256(locked.Artifact.Sha256);
        _preferred[name] = digest;
        _locked[name] = new LockedOrigin(
            locked.OriginPath!,
            digest,
            locked.Artifact,
            snapshotOnMismatch
        );
    }

    public Task DownloadAsync(
        string name,
        ArtifactLocation source,
        string directory,
        DownloadSession session,
        CancellationToken cancellationToken
    )
    {
        var destination = Path.Combine(directory, "artifact");
        // The original file is the first choice; the store snapshot only
        // covers a deleted or moved original. The caller verifies the digest
        // either way, so a rewritten file that no longer matches fails there.
        var sourcePath = File.Exists(source.Url) ? source.Url : SnapshotFor(name, source.Sha256);
        if (sourcePath is null || !File.Exists(sourcePath))
        {
            throw new SeikoException(
                $"{name}: neither the origin file nor the store snapshot for {source.Sha256} exists",
                "checksum"
            );
        }

        ArchiveLimits.EnsureInputSize(new FileInfo(sourcePath).Length);

        session.Log?.Invoke($"{name}: copying {sourcePath}");
        session.ReportDownloading(name, 0, source.Size);
        OriginSnapshot.CopyBounded(sourcePath, destination);
        session.ReportDownloading(name, source.Size, source.Size);
        return Task.CompletedTask;
    }

    private string? SnapshotFor(string name, string sha256, string? storedPath = null)
    {
        if (StoreRoot is null)
        {
            return null;
        }

        // A replay names the bytes. A live resolution may fall back to the
        // digest this root locked for the same declared path: another root
        // sharing the store must not supply this root's missing input.
        if (_preferred.TryGetValue(name, out var preferred))
        {
            return ExistingSnapshot(name, preferred);
        }

        if (sha256.Length > 0)
        {
            return ExistingSnapshot(name, sha256);
        }

        // A live resolution accepts only a binding this root can verify: the
        // lock entry for the same declared path carries the expected digest.
        // A same-name snapshot in the shared store alone does not say whose
        // declaration it came from, so falling back by uniqueness is a guess.
        if (storedPath is not null)
        {
            var expected = ExpectedSnapshotDigest(name, storedPath);
            return expected is null ? null : ExistingSnapshot(name, expected);
        }

        return null;
    }

    private string? ExistingSnapshot(string name, string digest)
    {
        if (StoreRoot is null)
        {
            return null;
        }

        // The digest must be bound to the snapshot's actual bytes before the
        // fallback reads its manifest, relations or version. Every snapshot
        // fallback path (live resolution, discovery and locked replay) goes
        // through here, so a wrong file under the expected digest name cannot
        // be accepted as the locked input (lock-format-v3 §8.3).
        var expected = Hashing.NormalizeSha256(digest);
        var exact = OriginSnapshot.SnapshotPath(StoreRoot, name, expected);
        if (!File.Exists(exact))
        {
            return null;
        }

        var actual = DigestOf(exact);
        if (!string.Equals(actual, expected, StringComparison.Ordinal))
        {
            throw new SeikoException(
                $"{name}: origin snapshot '{Path.GetFileName(exact)}' does not match its digest "
                    + $"({expected} expected, {actual} read)",
                "checksum"
            );
        }

        return exact;
    }

    private string? ExpectedSnapshotDigest(string name, string storedPath)
    {
        if (!_rootLockLoaded)
        {
            _rootLock = _lockDocument ?? V3.LockFile.Read(Path.Combine(Root, "seiko.lock"));
            _rootLockLoaded = true;
        }

        if (_rootLock is null)
        {
            return null;
        }

        // Bind by origin source, name and declared path across the whole lock:
        // another platform's artifact is still an authorized snapshot for its
        // own path when the configured RID uses a different slice.
        var candidates = _rootLock
            .Sei.Where(entry =>
                string.Equals(entry.Source, OriginPaths.SourceId, StringComparison.Ordinal)
                && string.Equals(entry.Name, name, StringComparison.Ordinal)
            )
            .SelectMany(entry => entry.Artifacts)
            .Where(artifact =>
                artifact.OriginPath is not null
                && OriginPaths.SameFile(artifact.OriginPath, storedPath, Root)
            )
            .ToList();
        if (candidates.Count == 0)
        {
            return null;
        }

        // `when` records where the artifact was selected, not where its path
        // may be read: a wildcard candidate stays bound even when the old lock
        // chose a specific origin path for this platform (lock-format-v3
        // §8.2). Bind by the full lock's origin source, name and declared path;
        // a path bound to different digests is ambiguous and must be rejected.
        var digests = candidates
            .Where(artifact => !string.IsNullOrWhiteSpace(artifact.Sha256))
            .Select(artifact => Hashing.NormalizeSha256(artifact.Sha256))
            .Distinct(StringComparer.Ordinal)
            .OrderBy(digest => digest, StringComparer.Ordinal)
            .ToList();
        if (digests.Count == 0)
        {
            return null;
        }

        if (digests.Count > 1)
        {
            throw new SeikoException(
                $"{name}: origin path '{storedPath}' has conflicting digests in the lock "
                    + $"({string.Join(", ", digests)})",
                "checksum"
            );
        }

        return digests[0];
    }

    private SeiIndex Build(OriginSpec spec)
    {
        // A replay names the file, so its path replaces whatever the current
        // declaration would pick — including when several selectors match.
        return _locked.TryGetValue(spec.Name, out var locked)
            ? BuildLocked(spec, locked)
            : BuildChosen(spec);
    }

    // A replay uses what the lock pinned: the stored path, its digest and the
    // artifact conditions of that entry. Nothing is re-chosen, but the current
    // declaration must still authorize that path for this RID.
    private SeiIndex BuildLocked(OriginSpec spec, LockedOrigin locked)
    {
        var allowed = spec
            .Paths.Select((candidate, index) => (Path: candidate, Index: index))
            .Where(item => OriginPaths.SameFile(item.Path, locked.Path, Root))
            .Where(item =>
                item.Index < spec.Selectors.Count
                && SelectorMatchesTarget(spec.Selectors[item.Index])
            )
            .ToList();
        if (allowed.Count == 0)
        {
            var declared = spec.Paths.Any(candidate =>
                OriginPaths.SameFile(candidate, locked.Path, Root)
            );
            throw new SeikoException(
                declared
                    ? $"{spec.Name}: locked origin path '{locked.Path}' has no selector matching rid '{_rid}'"
                    : $"{spec.Name}: locked origin path '{locked.Path}' is not declared",
                "resolve"
            );
        }

        var path = LockedFile(spec.Name, locked.Path, locked.Digest, locked.SnapshotOnMismatch);
        var manifest = ReadManifest(path, spec.Name);
        var artifact = manifest.Artifact!;

        // The lock records the merged artifact scope. Rebuild the entry's
        // artifact-level relations by removing the selected group's share, so
        // the resolver merges exactly the same lists again (ADR-0045).
        var selected =
            locked.Artifact.Group is { } groupIndex
            && artifact.DependencyGroups is { } groups
            && groupIndex < groups.Count
                ? groups[groupIndex]
                : null;

        // Subtracting the selected group from the lock's merged scope recovers
        // the artifact-level share used to rebuild the entry. The guard below
        // checks the merged result against the lock's recorded lists; the
        // canonical lock deduplicates relations, so both sides compare as
        // sets of (name, normalized range).
        var recovered = new ArtifactManifest
        {
            Dependencies = Without(locked.Artifact.Dependencies, selected?.Dependencies),
            Prerequisites = Without(locked.Artifact.Prerequisites, selected?.Prerequisites),
            OptionalPeers = Without(locked.Artifact.OptionalPeers, selected?.OptionalPeers),
            Conflicts = Without(locked.Artifact.Conflicts, selected?.Conflicts),
        };
        // The locked selector's own prerequisites are part of the recorded
        // artifact-level share, so they are part of the merge base on top of
        // the file's declaration. A path may carry more than one selector, and
        // the lock names only the path, so each authorized candidate is tried;
        // the one whose declared scope merges to the lock's lists is the
        // selector that was locked.
        var candidates = allowed
            .Select(item => spec.Selectors[item.Index])
            .ToList();
        OriginSelector? selector = null;
        var matched = false;
        foreach (var candidate in candidates)
        {
            var declaredPrerequisites = Merge(
                artifact.Prerequisites,
                candidate?.Prerequisites ?? []
            );
            if (
                SameRelations(
                    DependencyGroups.Merge(artifact.Dependencies, selected?.Dependencies),
                    locked.Artifact.Dependencies
                )
                && SameRelations(
                    DependencyGroups.Merge(declaredPrerequisites, selected?.Prerequisites),
                    locked.Artifact.Prerequisites
                )
                && SameRelations(
                    DependencyGroups.Merge(artifact.OptionalPeers, selected?.OptionalPeers),
                    locked.Artifact.OptionalPeers
                )
                && SameRelations(
                    DependencyGroups.Merge(artifact.Conflicts, selected?.Conflicts),
                    locked.Artifact.Conflicts
                )
            )
            {
                selector = candidate;
                matched = true;
                break;
            }
        }

        if (!matched)
        {
            throw new SeikoException(
                $"{spec.Name}: the locked dependency group does not match the file's groups "
                    + "(the file changed since it was locked)",
                "checksum"
            );
        }

        return new SeiIndex
        {
            Name = manifest.Name,
            OriginPaths = spec.Paths,
            OriginSelectors = spec.Selectors,
            FromOrigin = true,
            Versions =
            [
                new SeiVersionEntry
                {
                    Version = manifest.Version,
                    Dependencies = manifest.Dependencies,
                    Prerequisites = manifest.Prerequisites,
                    OptionalPeers = manifest.OptionalPeers,
                    Conflicts = manifest.Conflicts,
                    Artifacts =
                    [
                        new ArtifactEntry
                        {
                            Rid = locked.Artifact.Rid,
                            Prerequisites = recovered.Prerequisites,
                            // The canonical lock deduplicates relations, so
                            // the intrinsic share cannot keep a duplicate that
                            // also appears in the selected group. The file's
                            // declaration is the intrinsic share; replay merges
                            // the group back and compares as a set.
                            Dependencies = artifact.Dependencies,
                            OptionalPeers = artifact.OptionalPeers,
                            Conflicts = artifact.Conflicts,
                            Layout = artifact.Layout,
                            Modes = artifact.Modes,
                            Preserve = artifact.Preserve,
                            DependencyGroups = artifact.DependencyGroups,
                            Source = new ArtifactLocation
                            {
                                Url = path,
                                Sha256 = locked.Digest,
                                Size = SizeOf(path),
                            },
                            OriginPath = locked.Path,
                            OriginSelectorRank =
                                selector is not null && !RidIdentity.IsWildcard(selector.Rid)
                                    ? 1
                                    : 0,
                        },
                    ],
                },
            ],
        };
    }

    // The original if it is still there — verified against the lock, because a
    // warm cache would otherwise never read it — otherwise the snapshot with
    // exactly that digest (ADR-0044). Rollback restoring an authorized old
    // generation may also use that snapshot when the path now holds newer
    // bytes; frozen keeps rejecting a rewritten original.
    private string LockedFile(string name, string stored, string digest, bool snapshotOnMismatch)
    {
        var path = OriginPaths.Resolve(stored, Root);
        if (File.Exists(path))
        {
            ArchiveLimits.EnsureInputSize(new FileInfo(path).Length);
            var actual = DigestOf(path);
            if (string.Equals(actual, digest, StringComparison.Ordinal))
            {
                return path;
            }

            if (snapshotOnMismatch && ExistingSnapshot(name, digest) is { } snapshot)
            {
                return snapshot;
            }

            throw new SeikoException(
                $"{name}: the origin file changed since it was locked "
                    + $"({digest} locked, {actual} read)",
                "checksum"
            )
            {
                Hint = "rebuild under a new version, or run `sk remove` and add the file again",
                HintKey = "hint.origin-changed",
            };
        }

        if (ExistingSnapshot(name, digest) is { } existing)
        {
            return existing;
        }

        throw new SeikoException(
            $"{name}: the origin file is gone and {digest} has no snapshot",
            "checksum"
        );
    }

    private SeiIndex BuildChosen(OriginSpec spec)
    {
        var chosen = Choose(spec);
        var selected = new List<(SeiManifest Manifest, ArtifactEntry Artifact)>();
        SeiManifest? first = null;
        foreach (var (stored, selector) in chosen)
        {
            var path = DeclaredPath(spec.Name, stored);
            var manifest = ReadManifest(path, spec.Name);
            if (ExternalFiles.Count(manifest.Artifact) > 0)
            {
                throw new SeikoException(
                    $"{manifest.Name}: a local file cannot serve external files",
                    "source"
                );
            }

            if (first is null)
            {
                first = manifest;
            }
            else if (!VersionIdentity.Equivalent(first.Version, manifest.Version))
            {
                throw new SeikoException(
                    $"{spec.Name}: origin files declare different versions "
                        + $"('{first.Version}' and '{manifest.Version}')",
                    "resolve"
                );
            }

            var artifact = manifest.Artifact!;
            selected.Add(
                (
                    manifest,
                    new ArtifactEntry
                    {
                        // The selector already filtered by rid; this is the manifest's
                        // own field, so the store's index cross-check still holds.
                        Rid = artifact.Rid,
                        Prerequisites = Merge(artifact.Prerequisites, selector.Prerequisites),
                        Dependencies = artifact.Dependencies,
                        OptionalPeers = artifact.OptionalPeers,
                        Conflicts = artifact.Conflicts,
                        Layout = artifact.Layout,
                        Modes = artifact.Modes,
                        Preserve = artifact.Preserve,
                        DependencyGroups = artifact.DependencyGroups,
                        Source = new ArtifactLocation
                        {
                            Url = path,
                            Sha256 = DigestOf(path),
                            Size = SizeOf(path),
                        },
                        OriginPath = stored,
                        OriginSelectorRank =
                            RidIdentity.IsWildcard(selector.Rid) ? 0 : 1,
                    }
                )
            );
        }

        // Each manifest's version-level relations belong to its own artifact;
        // two origin files share a version node only when those relations are
        // equivalent (lock-format-v3 §5.2). Declaration order is kept within
        // each node; the resolver still ranks artifacts by selector priority.
        var versions = new List<SeiVersionEntry>();
        foreach (var (manifest, artifact) in selected)
        {
            var entry = versions.FirstOrDefault(candidate =>
                SameVersionRelations(candidate, manifest)
            );
            if (entry is null)
            {
                versions.Add(
                    new SeiVersionEntry
                    {
                        Version = manifest.Version,
                        Dependencies = manifest.Dependencies,
                        Prerequisites = manifest.Prerequisites,
                        OptionalPeers = manifest.OptionalPeers,
                        Conflicts = manifest.Conflicts,
                        Artifacts = [artifact],
                    }
                );
            }
            else
            {
                entry.Artifacts.Add(artifact);
            }
        }

        return new SeiIndex
        {
            Name = spec.Name,
            OriginPaths = spec.Paths,
            OriginSelectors = spec.Selectors,
            FromOrigin = true,
            Versions = versions,
        };
    }

    private static bool SameVersionRelations(SeiVersionEntry entry, SeiManifest manifest) =>
        SameRelations(entry.Dependencies, manifest.Dependencies)
        && SameRelations(entry.Prerequisites, manifest.Prerequisites)
        && SameRelations(entry.OptionalPeers, manifest.OptionalPeers)
        && SameRelations(entry.Conflicts, manifest.Conflicts);

    // Both sets must hold for the file to apply, so the artifact carries the
    // union and the resolver evaluates it like any other condition. A name in
    // both keeps both ranges: dropping one would silently widen the condition.
    private static bool SameRelations(
        IReadOnlyList<SeiDependency>? left,
        IReadOnlyList<SeiDependency>? right
    )
    {
        // The canonical lock stores each (name, range) once; repeated equal
        // entries in a manifest merge to the same relation.
        static List<SeiDependency> Distinct(IEnumerable<SeiDependency>? relations) =>
            (relations ?? [])
                .GroupBy(
                    item => (item.Name, RangeKey: VersionIdentity.RangeKey(item.Version))
                )
                .Select(group => group.First())
                .OrderBy(item => item.Name, StringComparer.Ordinal)
                .ThenBy(
                    item => VersionIdentity.RangeKey(item.Version),
                    StringComparer.Ordinal
                )
                .ToList();
        var a = Distinct(left);
        var b = Distinct(right);
        return a.Count == b.Count
            && a.Zip(b)
                .All(pair =>
                    string.Equals(pair.First.Name, pair.Second.Name, StringComparison.Ordinal)
                    && VersionIdentity.RangeEquivalent(
                        pair.First.Version,
                        pair.Second.Version
                    )
                );
    }

    // Multiset subtraction: each group relation removes one matching entry
    // from the merged lock lists, leaving the artifact-level share.
    private static List<SeiDependency> Without(
        List<SeiDependency> merged,
        List<SeiDependency>? scoped
    )
    {
        var result = merged
            .Select(item => new SeiDependency { Name = item.Name, Version = item.Version })
            .ToList();
        foreach (var relation in scoped ?? [])
        {
            var index = result.FindIndex(candidate =>
                string.Equals(candidate.Name, relation.Name, StringComparison.Ordinal)
                && VersionIdentity.RangeEquivalent(candidate.Version, relation.Version)
            );
            if (index >= 0)
            {
                result.RemoveAt(index);
            }
        }

        return result;
    }

    private static List<SeiDependency> Merge(
        List<SeiDependency> intrinsic,
        List<SeiDependency> fromSelector
    )
    {
        var merged = intrinsic
            .Select(item => new SeiDependency { Name = item.Name, Version = item.Version })
            .ToList();
        merged.AddRange(
            fromSelector.Select(item => new SeiDependency
            {
                Name = item.Name,
                Version = item.Version,
            })
        );
        return merged;
    }

    // Every selector whose rid matches is a candidate; the resolver's own
    // selector/artifact specificity then chooses between them, so a file whose
    // condition does not hold is never installed. Two candidates with the same
    // normalized condition leave it no way to choose (ADR-0044).
    private List<(string Path, OriginSelector Selector)> Choose(OriginSpec spec)
    {
        var matches = new List<(string Path, OriginSelector Selector)>();
        for (var i = 0; i < spec.Paths.Count; i++)
        {
            var selector = spec.Selectors[i];
            if (
                _target.IsOther
                    ? RidIdentity.IsWildcard(selector.Rid)
                    : RidIdentity.Matches(selector.Rid, _target.Rid!)
            )
            {
                matches.Add((spec.Paths[i], selector));
            }
        }

        if (matches.Count == 0)
        {
            throw new SeikoException(
                $"{spec.Name}: no origin file matches rid '{_rid}'",
                "resolve"
            )
            {
                IsUnsolvable = true,
            };
        }

        for (var i = 1; i < matches.Count; i++)
        {
            if (
                string.Equals(
                    ArtifactConditions.Key(
                        matches[0].Selector.Rid,
                        matches[0].Selector.Prerequisites
                    ),
                    ArtifactConditions.Key(
                        matches[i].Selector.Rid,
                        matches[i].Selector.Prerequisites
                    ),
                    StringComparison.Ordinal
                )
            )
            {
                throw new SeikoException(
                    $"{spec.Name}: origin paths '{matches[0].Path}' and '{matches[i].Path}' have the same condition",
                    "resolve"
                );
            }
        }

        return matches;
    }

    private bool SelectorMatchesTarget(OriginSelector selector) =>
        _target.IsOther
            ? RidIdentity.IsWildcard(selector.Rid)
            : RidIdentity.Matches(selector.Rid, _target.Rid!);

    private string DeclaredPath(string name, string stored)
    {
        var path = OriginPaths.Resolve(stored, Root);
        // Resolution reads the manifest too, so a missing original has to
        // fall back before the download stage.
        if (!File.Exists(path))
        {
            path = SnapshotFor(name, string.Empty, stored) ?? path;
        }

        if (!File.Exists(path))
        {
            var expected = ExpectedSnapshotDigest(name, stored);
            throw new SeikoException(
                $"{name}: the origin file is gone and no snapshot matches"
                    + (
                        _preferred.TryGetValue(name, out var wanted)
                            ? $"; {wanted} has no snapshot"
                        : expected is not null ? $"; {expected} has no snapshot"
                        : "; add it again"
                    ),
                "checksum"
            );
        }

        ArchiveLimits.EnsureInputSize(new FileInfo(path).Length);
        return path;
    }

    private string DigestOf(string path) =>
        _files is null ? Hashing.Sha256File(path) : _files.Digest(path);

    private long SizeOf(string path) =>
        _files is null ? new FileInfo(path).Length : _files.Size(path);

    // Discovery hooks: scan selectors and every declared origin manifest
    // reachable from this declaration, adding concrete RID conditions and
    // dependency requirements without locking the choice to one target. As in
    // the solver, only dependencies introduce a package; prerequisites,
    // optional peers and conflicts constrain packages that already exist in
    // the graph.
    internal void Discover(
        IReadOnlySet<string>? onlyNames,
        Action<string> addRid,
        Action<SeiDependency> addDependency
    )
    {
        foreach (var spec in _specs.Values.OrderBy(spec => spec.Name, StringComparer.Ordinal))
        {
            if (onlyNames is not null && !onlyNames.Contains(spec.Name))
            {
                continue;
            }

            for (var i = 0; i < spec.Paths.Count; i++)
            {
                var selector = spec.Selectors[i];
                AddConditionRid(selector.Rid, addRid);
                var path = DeclaredPath(spec.Name, spec.Paths[i]);
                var manifest = ReadManifest(path, spec.Name);
                var artifact = manifest.Artifact!;
                AddConditionRid(artifact.Rid, addRid);
                AddDependencies(manifest.Dependencies, addDependency);
                AddDependencies(artifact.Dependencies, addDependency);
                foreach (var group in artifact.DependencyGroups ?? [])
                {
                    if (group is null)
                    {
                        continue;
                    }

                    AddDependencies(group.Dependencies, addDependency);
                }
            }
        }
    }

    private static void AddConditionRid(string? rid, Action<string> addRid)
    {
        if (!RidIdentity.IsWildcard(rid))
        {
            var normalized = rid!.Trim().ToLowerInvariant();
            if (normalized.Length > 0)
            {
                addRid(normalized);
            }
        }
    }

    private static void AddDependencies(
        IEnumerable<SeiDependency>? relations,
        Action<SeiDependency> addDependency
    )
    {
        foreach (var relation in relations ?? [])
        {
            if (relation is not null && !string.IsNullOrEmpty(relation.Name))
            {
                addDependency(relation);
            }
        }
    }

    private sealed record LockedOrigin(
        string Path,
        string Digest,
        LockedArtifact Artifact,
        bool SnapshotOnMismatch
    );

    // Whether the 4-only fields were written at all. The deserialized object
    // cannot say: an explicit null reads back like an omitted field, but a 3
    // manifest that wrote it still declared it (ADR-0045).
    internal sealed record ManifestHeader(
        SeiManifest? Manifest,
        bool Preserve,
        bool DependencyGroups
    );

    private SeiManifest ReadManifest(string path, string name)
    {
        var header = (_files is null ? ReadManifestHeader(path) : _files.Header(path))
            ?? throw new SeikoException($"{Path.GetFileName(path)}: sei.json is empty", "io");
        var manifest = header.Manifest!;

        // 1 predates the artifact object; there is no migration layer for
        // local files (ADR-0044, ADR-0031).
        if (manifest.SchemaVersion is < 2 or > SeiManifest.CurrentSchemaVersion)
        {
            throw new SeikoException(
                $"{Path.GetFileName(path)}: unsupported sei.json schemaVersion {manifest.SchemaVersion}",
                "io"
            );
        }

        if (manifest.SchemaVersion < 4 && (header.Preserve || header.DependencyGroups))
        {
            throw new SeikoException(
                $"{Path.GetFileName(path)}: sei.json schemaVersion {manifest.SchemaVersion} cannot declare {ManifestFields.GatedText(header.Preserve, header.DependencyGroups)}",
                "io"
            );
        }

        if (manifest.Artifact is null)
        {
            throw new SeikoException(
                $"{Path.GetFileName(path)}: sei.json has no artifact object",
                "io"
            );
        }

        // A local file follows the same packaging rule as an index entry:
        // identically gated groups with different relations can only be told
        // apart by luck (ADR-0045).
        if (
            manifest.Artifact.DependencyGroups is { } groups
            && DependencyGroups.FindAmbiguousPair(groups) is { } ambiguous
        )
        {
            throw new SeikoException(
                $"{Path.GetFileName(path)}: dependency groups {ambiguous} and an earlier one have the same conditions but different relations",
                "usage"
            );
        }

        if (!string.Equals(manifest.Name, name, StringComparison.Ordinal))
        {
            throw new SeikoException(
                $"{Path.GetFileName(path)}: sei.json declares name '{manifest.Name}', expected '{name}'",
                "usage"
            );
        }

        if (!OriginPaths.StemMatches(path, manifest.Name))
        {
            throw new SeikoException(
                $"{Path.GetFileName(path)}: file name must start with '{manifest.Name}'",
                "usage"
            );
        }

        return manifest;
    }

    // Used only for an unknown path: every snapshot is read until one declares
    // a name the stem can belong to. A prefix match alone is not enough, since
    // `hello` is a prefix of `hello-tools`; the manifest decides, and an
    // ambiguous stem is refused rather than resolved by timestamp.
    private static string? SnapshotByStem(string storePath, string path)
    {
        var folder = OriginSnapshot.Folder(storePath);
        if (!Directory.Exists(folder))
        {
            return null;
        }

        var matches = new List<string>();
        foreach (var candidate in Directory.EnumerateFiles(folder, "*.sei"))
        {
            SeiManifest? manifest;
            try
            {
                manifest = ReadManifestHeader(candidate)?.Manifest;
            }
            catch (SeikoException)
            {
                continue;
            }

            if (manifest is null || string.IsNullOrEmpty(manifest.Name))
            {
                continue;
            }

            if (OriginPaths.StemMatches(path, manifest.Name))
            {
                matches.Add(candidate);
            }
        }

        if (matches.Count == 0)
        {
            return null;
        }

        // Two different names can both fit the stem (`hello` and `hello-tools`
        // for hello-tools-win). Picking the longer one is still a guess, so an
        // unknown path with more than one candidate is refused; snapshots of
        // the same name are not ambiguous and collapse to the newest.
        var names = matches.ToDictionary(
            candidate => candidate,
            candidate => ReadManifestHeader(candidate)!.Manifest!.Name,
            StringComparer.Ordinal
        );
        var distinct = names
            .Values.Distinct(StringComparer.Ordinal)
            .OrderBy(value => value, StringComparer.Ordinal)
            .ToList();
        if (distinct.Count > 1)
        {
            throw new SeikoException(
                $"{Path.GetFileName(path)} matches several origin names ({string.Join(", ", distinct)}); "
                    + "name the file after the sei, or add it while its declaration exists",
                "usage"
            );
        }

        var chosenName = distinct[0];
        return matches
            .Where(candidate =>
                string.Equals(names[candidate], chosenName, StringComparison.Ordinal)
            )
            .OrderByDescending(File.GetLastWriteTimeUtc)
            .First();
    }

    // Reads the root manifest entry only. The size limit applies to that entry,
    // not to the package (ADR-0024 limits the manifest read on its own).
    internal static ManifestHeader? ReadManifestHeader(string path)
    {
        ArchiveLimits.EnsureInputSize(new FileInfo(path).Length);
        var file = Path.GetFileName(path);
        using var archive = ArtifactArchive.TryOpen(path)
            ?? throw new SeikoException($"{file} is not a tar or zip archive", "io");
        var formatName = archive.FormatName;
        byte[]? bytes = null;
        var manifests = 0;
        foreach (var entry in archive.Entries)
        {
            if (entry.Kind == ArtifactEntryKind.Unsupported && archive.IsTar)
            {
                throw new SeikoException(
                    $"{file}: unsupported {formatName} entry: {entry.Name}",
                    "io"
                );
            }

            if (!entry.IsRootManifest)
            {
                continue;
            }

            manifests++;
            if (manifests > 1)
            {
                throw new SeikoException($"{file}: {OneManifest}", "io");
            }

            bytes = entry.ReadBytes(ArchiveLimits.MaxManifestBytes, formatName, file);
            if (bytes is null)
            {
                throw new SeikoException(
                    $"{file}: sei.json exceeds the {ArchiveLimits.MaxManifestBytes}-byte limit",
                    "checksum"
                );
            }
        }

        if (manifests != 1 || bytes is null)
        {
            throw new SeikoException($"{file}: {OneManifest}", "io");
        }

        try
        {
            var manifest = JsonSerializer.Deserialize(bytes, SeikoJsonContext.Default.SeiManifest);
            if (manifest is null)
            {
                return null;
            }

            var (preserve, groups) = ManifestFields.Gated(bytes);
            return new ManifestHeader(manifest, preserve, groups);
        }
        catch (JsonException ex)
        {
            throw new SeikoException($"{file}: invalid sei.json ({ex.Message})", "io");
        }
    }
}

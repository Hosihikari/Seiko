using NuGet.Versioning;

namespace Seiko.LockV3;

// One platform's complete view of a v3 lock. Unsupported platforms have
// Supported = false and no packages; callers must not write a slice back to
// the project lock.
public sealed class LockSlice
{
    private readonly IReadOnlyList<LockSlicePackage> _packages =
        LockCollections.Empty<LockSlicePackage>();

    public required ResolutionTarget Target { get; init; }
    public bool Supported { get; init; }

    public IReadOnlyList<LockSlicePackage> Packages
    {
        get => _packages;
        init => _packages = LockCollections.Freeze(value);
    }

    public IReadOnlyList<LockSlicePackage> Sei => Packages;
    public bool HasSolution => Supported;

    public LockSlicePackage? Find(string name) =>
        Packages.FirstOrDefault(package =>
            string.Equals(package.Name, name, StringComparison.Ordinal)
        );
}

public sealed class LockSlicePackage
{
    public required LockedSei Package { get; init; }
    public required LockedArtifact Artifact { get; init; }

    public string Name => Package.Name;
    public string Version => Package.Version;
    public string Source => Package.Source;

    public IReadOnlyList<SeiDependency> Dependencies => Package.Dependencies;
    public IReadOnlyList<SeiDependency> Prerequisites => Package.Prerequisites;
    public IReadOnlyList<SeiDependency> OptionalPeers => Package.OptionalPeers;
    public IReadOnlyList<SeiDependency> Conflicts => Package.Conflicts;

    public IReadOnlyList<SeiDependency> ArtifactDependencies => Artifact.Dependencies;
    public IReadOnlyList<SeiDependency> ArtifactPrerequisites => Artifact.Prerequisites;
    public IReadOnlyList<SeiDependency> ArtifactOptionalPeers => Artifact.OptionalPeers;
    public IReadOnlyList<SeiDependency> ArtifactConflicts => Artifact.Conflicts;

    public IEnumerable<SeiDependency> AllDependencies =>
        Package.Dependencies.Concat(Artifact.Dependencies);
}

internal enum SliceStatus
{
    Solved,
    Unsolvable,
    Invalid,
}

internal sealed record SliceEvaluation(
    SliceStatus Status,
    IReadOnlyList<LockSlicePackage> Packages,
    string? Problem = null
);

internal static class LockSliceBuilder
{
    public static LockSlice Slice(SeikoLock lockFile, ResolutionTarget target)
    {
        ArgumentNullException.ThrowIfNull(lockFile);
        if (target.IsOther)
        {
            return SliceOther(lockFile);
        }

        return SliceConcrete(lockFile, target.Rid!);
    }

    public static LockSlice Slice(SeikoLock lockFile, string rid)
    {
        ArgumentNullException.ThrowIfNull(lockFile);
        return SliceConcrete(lockFile, LockText.NormalizeConcreteRid(rid, "slice target"));
    }

    private static LockSlice SliceConcrete(SeikoLock lockFile, string rid)
    {
        var target = ResolutionTarget.Concrete(rid);
        if (lockFile.Target is { } explicitTarget)
        {
            if (
                !explicitTarget.Rids.Any(existing =>
                    LockText.RidEquivalent(existing, target.Rid)
                )
            )
            {
                throw LockText.Invalid($"platform '{target.Rid}' is outside lock target");
            }

            return ToSlice(target, Evaluate(lockFile, target));
        }

        if (lockFile.Coverage is { } coverage)
        {
            var requested = target;
            if (
                coverage.Unsupported.Any(existing =>
                    LockText.RidEquivalent(existing, requested.Rid)
                )
            )
            {
                return Unsupported(requested);
            }

            if (
                coverage.Supported.Any(existing =>
                    LockText.RidEquivalent(existing, requested.Rid)
                )
            )
            {
                return ToSlice(requested, Evaluate(lockFile, requested));
            }

            if (!coverage.Other)
            {
                return Unsupported(requested);
            }

            // Platforms not individually named by coverage are represented by
            // Other. Keep the caller's concrete RID in the slice context.
            return ToSlice(requested, Evaluate(lockFile, ResolutionTarget.Other));
        }

        // No target and no coverage: all concrete platforms share the
        // universal (Other) result.
        return ToSlice(target, Evaluate(lockFile, ResolutionTarget.Other));
    }

    private static LockSlice SliceOther(SeikoLock lockFile)
    {
        if (lockFile.Target is not null)
        {
            return Unsupported(ResolutionTarget.Other);
        }

        if (lockFile.Coverage is { Other: false })
        {
            return Unsupported(ResolutionTarget.Other);
        }

        return ToSlice(ResolutionTarget.Other, Evaluate(lockFile, ResolutionTarget.Other));
    }

    private static LockSlice Unsupported(ResolutionTarget target) =>
        new() { Target = target, Supported = false, Packages = [] };

    private static LockSlice ToSlice(ResolutionTarget target, SliceEvaluation evaluation)
    {
        if (evaluation.Status == SliceStatus.Invalid)
        {
            throw LockText.Invalid(evaluation.Problem ?? $"invalid slice {target}");
        }

        return new LockSlice
        {
            Target = target,
            Supported = evaluation.Status == SliceStatus.Solved,
            Packages = evaluation.Status == SliceStatus.Solved ? evaluation.Packages : [],
        };
    }

    // Whether the coverage table promises a solution for this class. An
    // unsupported concrete RID and Other when coverage.other is false are
    // excluded from condition evaluation, including omitted `when`.
    internal static bool IsSolvedTarget(SeikoLock lockFile, ResolutionTarget target)
    {
        if (lockFile.Target is { } explicitTarget)
        {
            return !target.IsOther
                && explicitTarget.Rids.Any(rid =>
                    LockText.RidEquivalent(rid, target.Rid)
                );
        }

        if (lockFile.Coverage is { } coverage)
        {
            if (target.IsOther)
            {
                return coverage.Other;
            }

            if (
                coverage.Supported.Any(rid =>
                    LockText.RidEquivalent(rid, target.Rid)
                )
            )
            {
                return true;
            }

            if (
                coverage.Unsupported.Any(rid =>
                    LockText.RidEquivalent(rid, target.Rid)
                )
            )
            {
                return false;
            }

            return coverage.Other;
        }

        return true;
    }

    public static SliceEvaluation Evaluate(SeikoLock lockFile, ResolutionTarget target)
    {
        ArgumentNullException.ThrowIfNull(lockFile);
        var targetSolved = IsSolvedTarget(lockFile, target);
        var active = new Dictionary<string, List<(LockedSei Package, LockedArtifact Artifact)>>(
            StringComparer.Ordinal
        );
        foreach (var package in lockFile.Sei ?? [])
        {
            if (package is null)
            {
                return Invalid($"{target}: null package node");
            }

            foreach (var artifact in package.Artifacts ?? [])
            {
                if (artifact is null)
                {
                    return Invalid($"{target}: null artifact in {package.Name}");
                }

                if (!LockCondition.Matches(artifact, target, targetSolved))
                {
                    continue;
                }

                if (!active.TryGetValue(package.Name, out var list))
                {
                    list = [];
                    active[package.Name] = list;
                }

                list.Add((package, artifact));
            }
        }

        foreach (var (name, matches) in active)
        {
            if (matches.Count > 1)
            {
                return Invalid(
                    $"{target}: package '{name}' has {matches.Count} active artifact variants"
                );
            }
        }

        var packages = active
            .Select(pair =>
                new LockSlicePackage
                {
                    Package = pair.Value[0].Package,
                    Artifact = pair.Value[0].Artifact,
                }
            )
            .OrderBy(package => package.Name, StringComparer.Ordinal)
            .ToList();

        var direct = new HashSet<string>(
            (lockFile.Direct ?? []).Distinct(StringComparer.Ordinal),
            StringComparer.Ordinal
        );
        foreach (var name in direct)
        {
            if (!active.ContainsKey(name))
            {
                return Unsolvable($"{target}: direct dependency '{name}' has no artifact");
            }
        }

        var byName = packages.ToDictionary(package => package.Name, StringComparer.Ordinal);
        foreach (var package in packages)
        {
            if (!TryVersion(package.Version, out _))
            {
                return Invalid($"{target}: invalid version '{package.Version}' for {package.Name}");
            }

            var failure = ValidateLayer(byName, package, package.Package, isArtifact: false);
            if (failure is not null)
            {
                return failure;
            }

            failure = ValidateLayer(byName, package, package.Package, isArtifact: true);
            if (failure is not null)
            {
                return failure;
            }
        }

        var reachable = new HashSet<string>(StringComparer.Ordinal);
        var pending = new Stack<string>(direct);
        while (pending.Count > 0)
        {
            var name = pending.Pop();
            if (!reachable.Add(name))
            {
                continue;
            }

            foreach (var dependency in byName[name].AllDependencies)
            {
                if (byName.ContainsKey(dependency.Name))
                {
                    pending.Push(dependency.Name);
                }
            }
        }

        foreach (var package in packages)
        {
            if (!reachable.Contains(package.Name))
            {
                return Invalid($"{target}: {package.Name} is not reachable from direct declarations");
            }
        }

        return new SliceEvaluation(SliceStatus.Solved, packages);
    }

    private static SliceEvaluation? ValidateLayer(
        Dictionary<string, LockSlicePackage> byName,
        LockSlicePackage owner,
        LockedSei node,
        bool isArtifact
    )
    {
        var dependencies = isArtifact ? owner.Artifact.Dependencies : node.Dependencies;
        var prerequisites = isArtifact ? owner.Artifact.Prerequisites : node.Prerequisites;
        var optionalPeers = isArtifact ? owner.Artifact.OptionalPeers : node.OptionalPeers;
        var conflicts = isArtifact ? owner.Artifact.Conflicts : node.Conflicts;
        var layer = isArtifact ? "artifact " : "";

        var failure = ValidateRelations(
            byName,
            owner,
            dependencies,
            $"{layer}dependency",
            requirePresent: true,
            conflict: false
        );
        if (failure is not null)
        {
            return failure;
        }

        failure = ValidateRelations(
            byName,
            owner,
            prerequisites,
            $"{layer}prerequisite",
            requirePresent: true,
            conflict: false
        );
        if (failure is not null)
        {
            return failure;
        }

        failure = ValidateRelations(
            byName,
            owner,
            optionalPeers,
            $"{layer}optional peer",
            requirePresent: false,
            conflict: false
        );
        if (failure is not null)
        {
            return failure;
        }

        return ValidateRelations(
            byName,
            owner,
            conflicts,
            $"{layer}conflict",
            requirePresent: false,
            conflict: true
        );
    }

    private static SliceEvaluation? ValidateRelations(
        Dictionary<string, LockSlicePackage> byName,
        LockSlicePackage owner,
        IReadOnlyList<SeiDependency>? relations,
        string kind,
        bool requirePresent,
        bool conflict
    )
    {
        if (relations is null)
        {
            return Invalid($"{owner.Name}: {kind} list is null");
        }

        foreach (var relation in relations)
        {
            if (relation is null)
            {
                return Invalid($"{owner.Name}: null {kind}");
            }

            if (string.Equals(relation.Name, owner.Name, StringComparison.Ordinal))
            {
                return Invalid($"{owner.Name}: has a self {kind}");
            }

            if (!byName.TryGetValue(relation.Name, out var target))
            {
                if (requirePresent)
                {
                    return Unsolvable(
                        $"{owner.Name} {owner.Version} has {kind} {relation.Name}, which is not active"
                    );
                }

                continue;
            }

            if (!RangeMatches(relation.Version, target.Version, out var matches, out var error))
            {
                return Invalid($"{owner.Name}: {error}");
            }

            if (conflict)
            {
                if (matches)
                {
                    return Unsolvable(
                        $"{owner.Name} {owner.Version} conflicts with {relation.Name} {target.Version}"
                    );
                }
            }
            else if (!matches)
            {
                return Unsolvable(
                    $"{owner.Name} {owner.Version} requires {kind} {relation.Name} {relation.Version}, but has {target.Version}"
                );
            }
        }

        return null;
    }

    private static bool RangeMatches(
        string? rangeText,
        string targetVersion,
        out bool matches,
        out string error
    )
    {
        matches = false;
        error = "";
        if (!TryVersion(targetVersion, out var version))
        {
            error = $"invalid locked version '{targetVersion}'";
            return false;
        }

        if (string.IsNullOrWhiteSpace(rangeText) || rangeText.Trim() == "*")
        {
            matches = true;
            return true;
        }

        if (!VersionRange.TryParse(rangeText, out var range))
        {
            error = $"invalid version range '{rangeText}'";
            return false;
        }

        matches = range.Satisfies(version);
        return true;
    }

    private static bool TryVersion(string? text, out NuGetVersion version)
    {
        if (!string.IsNullOrWhiteSpace(text) && NuGetVersion.TryParse(text.Trim(), out var parsed))
        {
            version = parsed;
            return true;
        }

        version = null!;
        return false;
    }

    private static SliceEvaluation Invalid(string problem) =>
        new(SliceStatus.Invalid, [], problem);

    private static SliceEvaluation Unsolvable(string problem) =>
        new(SliceStatus.Unsolvable, [], problem);
}

using System.Globalization;

namespace Seiko.LockV3;

internal sealed record ComposedPlatform(ResolutionTarget Target, IReadOnlyList<ResolvedSei> Resolved);

// Merges complete per-platform decisions into one lock v3 document. Nodes
// share identity only when name, normalized version, source and all four
// version-level relation sets match; artifact variants merge the same decision
// and encode only the platform classes where they were actually selected.
internal static class LockComposer
{
    public static SeikoLock Compose(
        IReadOnlyList<SeiSpec> specs,
        LockTarget? target,
        LockCoverage? coverage,
        IReadOnlyList<ComposedPlatform> platforms,
        ResolutionBudget? budget = null
    )
    {
        var direct = specs
            .Select(spec => spec.Name)
            .Distinct(StringComparer.Ordinal)
            .OrderBy(name => name, StringComparer.Ordinal)
            .ToList();
        var nodes = new Dictionary<string, NodeBuilder>(StringComparer.Ordinal);
        foreach (var platform in platforms)
        {
            foreach (var resolved in platform.Resolved)
            {
                var nodeKey = NodeKey(resolved);
                if (!nodes.TryGetValue(nodeKey, out var node))
                {
                    node = new NodeBuilder(resolved);
                    nodes[nodeKey] = node;
                }

                var artifactKey = ArtifactKey(resolved);
                if (!node.Artifacts.TryGetValue(artifactKey, out var artifact))
                {
                    artifact = new ArtifactBuilder(resolved);
                    node.Artifacts[artifactKey] = artifact;
                }

                artifact.Selected.Add(platform.Target);
            }
        }

        var packages = nodes
            .Values.OrderBy(node => node.Name, StringComparer.Ordinal)
            .ThenBy(node => LockText.VersionKey(node.Version), StringComparer.Ordinal)
            .Select(node => BuildPackage(node, platforms, coverage))
            .ToList();

        var value = new SeikoLock
        {
            Target = target,
            Coverage = coverage,
            Direct = direct,
            Sei = packages,
        };
        budget?.EnsureLockSize(
            value.Sei.Count,
            value.Sei.Sum(package => package.Artifacts.Count)
        );
        LockValidator.Validate(value);
        return value;
    }

    private static LockedSei BuildPackage(
        NodeBuilder node,
        IReadOnlyList<ComposedPlatform> platforms,
        LockCoverage? coverage
    )
    {
        var artifacts = node
            .Artifacts.Values.Select(artifact =>
                BuildArtifact(artifact, platforms, coverage)
            )
            .ToList();
        return new LockedSei
        {
            Name = node.Name,
            Version = node.Version,
            Source = node.Source,
            Dependencies = node.Dependencies,
            Prerequisites = node.Prerequisites,
            OptionalPeers = node.OptionalPeers,
            Conflicts = node.Conflicts,
            Artifacts = artifacts,
        };
    }

    private static LockedArtifact BuildArtifact(
        ArtifactBuilder artifact,
        IReadOnlyList<ComposedPlatform> platforms,
        LockCoverage? coverage
    )
    {
        var allowed = platforms
            .Select(platform => platform.Target)
            .Where(target => ConditionMatches(artifact.Rid, target))
            .ToList();
        var omit =
            artifact.Selected.Count == allowed.Count
            && allowed.All(artifact.Selected.Contains);
        if (
            coverage is not null
            && artifact.Rid is null
            && (coverage.Unsupported.Count > 0 || !coverage.Other)
        )
        {
            // An omitted wildcard condition would also activate on covered
            // platforms whose slice must stay unsolvable: concrete platforms
            // listed as unsupported, and Other when coverage.other is false.
            // Keep the chosen platform classes explicit so those slices fail
            // the way the solver classified them.
            omit = false;
        }

        LockWhen? when = null;
        if (!omit)
        {
            var selected = artifact
                .Selected.Where(target => !target.IsOther)
                .Select(target => target.Rid!)
                .OrderBy(rid => rid, StringComparer.Ordinal)
                .ToList();
            when = new LockWhen
            {
                Rids = selected,
                Other = artifact.Selected.Any(target => target.IsOther),
            };
        }

        return new LockedArtifact
        {
            Rid = artifact.Rid,
            Sha256 = artifact.Sha256,
            Group = artifact.Group,
            OriginPath = artifact.OriginPath,
            When = when,
            Dependencies = artifact.Dependencies,
            Prerequisites = artifact.Prerequisites,
            OptionalPeers = artifact.OptionalPeers,
            Conflicts = artifact.Conflicts,
        };
    }

    private static bool ConditionMatches(string? artifactRid, ResolutionTarget target)
    {
        if (artifactRid is null)
        {
            return true;
        }

        return !target.IsOther && LockText.RidEquivalent(artifactRid, target.Rid);
    }

    private static string NodeKey(ResolvedSei resolved) =>
        string.Join(
            "\u001f",
            resolved.Name,
            NormalizedVersion(resolved),
            resolved.Source.Id,
            RelationsKey(resolved.Entry.Dependencies, $"{resolved.Name}.dependencies"),
            RelationsKey(resolved.Entry.Prerequisites, $"{resolved.Name}.prerequisites"),
            RelationsKey(resolved.Entry.OptionalPeers, $"{resolved.Name}.optionalPeers"),
            RelationsKey(resolved.Entry.Conflicts, $"{resolved.Name}.conflicts")
        );

    private static string ArtifactKey(ResolvedSei resolved) =>
        string.Join(
            "\u001f",
            NormalizedArtifactRid(resolved.Artifact.Rid) ?? "",
            NormalizedSha(resolved),
            resolved.GroupIndex?.ToString(CultureInfo.InvariantCulture) ?? "",
            OriginPath(resolved) ?? "",
            RelationsKey(
                DependencyGroups.Dependencies(resolved.Artifact, resolved.GroupIndex),
                $"{resolved.Name}.artifact.dependencies"
            ),
            RelationsKey(
                DependencyGroups.Prerequisites(resolved.Artifact, resolved.GroupIndex),
                $"{resolved.Name}.artifact.prerequisites"
            ),
            RelationsKey(
                DependencyGroups.OptionalPeers(resolved.Artifact, resolved.GroupIndex),
                $"{resolved.Name}.artifact.optionalPeers"
            ),
            RelationsKey(
                DependencyGroups.Conflicts(resolved.Artifact, resolved.GroupIndex),
                $"{resolved.Name}.artifact.conflicts"
            )
        );

    internal static string NormalizedVersion(ResolvedSei resolved) =>
        LockText.NormalizeVersion(resolved.Version, $"version of {resolved.Name}");

    internal static string? NormalizedArtifactRid(string? rid) =>
        RidIdentity.IsWildcard(rid)
            ? null
            : LockText.NormalizeConcreteRid(rid, "artifact rid");

    internal static string NormalizedSha(ResolvedSei resolved)
    {
        var sha = resolved.Artifact.Source?.Sha256 ?? "";
        if (!LockText.TryNormalizeSha256(sha, out var normalized))
        {
            throw new SeikoException(
                $"{resolved.Name} artifact sha256 '{sha}' is not a SHA-256 digest",
                "checksum"
            );
        }

        return normalized;
    }

    internal static string? OriginPath(ResolvedSei resolved) =>
        string.Equals(resolved.Source.Id, OriginPaths.SourceId, StringComparison.Ordinal)
            ? resolved.Artifact.OriginPath
            : null;

    internal static string RelationsKey(
        IEnumerable<SeiDependency>? relations,
        string what
    ) => string.Join("\u001e", LockRelations.EncodeAll(relations, what));

    private sealed class NodeBuilder
    {
        public NodeBuilder(ResolvedSei resolved)
        {
            Name = resolved.Name;
            Version = NormalizedVersion(resolved);
            Source = resolved.Source.Id;
            Dependencies = LockRelations.Canonicalize(
                resolved.Entry.Dependencies,
                $"{Name}.dependencies"
            );
            Prerequisites = LockRelations.Canonicalize(
                resolved.Entry.Prerequisites,
                $"{Name}.prerequisites"
            );
            OptionalPeers = LockRelations.Canonicalize(
                resolved.Entry.OptionalPeers,
                $"{Name}.optionalPeers"
            );
            Conflicts = LockRelations.Canonicalize(
                resolved.Entry.Conflicts,
                $"{Name}.conflicts"
            );
        }

        public string Name { get; }
        public string Version { get; }
        public string Source { get; }
        public IReadOnlyList<SeiDependency> Dependencies { get; }
        public IReadOnlyList<SeiDependency> Prerequisites { get; }
        public IReadOnlyList<SeiDependency> OptionalPeers { get; }
        public IReadOnlyList<SeiDependency> Conflicts { get; }
        public Dictionary<string, ArtifactBuilder> Artifacts { get; } = new(
            StringComparer.Ordinal
        );
    }

    private sealed class ArtifactBuilder
    {
        public ArtifactBuilder(ResolvedSei resolved)
        {
            Rid = NormalizedArtifactRid(resolved.Artifact.Rid);
            Sha256 = NormalizedSha(resolved);
            Group = resolved.GroupIndex;
            OriginPath = LockComposer.OriginPath(resolved);
            Dependencies = LockRelations.Canonicalize(
                DependencyGroups.Dependencies(resolved.Artifact, resolved.GroupIndex),
                $"{resolved.Name}.artifact.dependencies"
            );
            Prerequisites = LockRelations.Canonicalize(
                DependencyGroups.Prerequisites(resolved.Artifact, resolved.GroupIndex),
                $"{resolved.Name}.artifact.prerequisites"
            );
            OptionalPeers = LockRelations.Canonicalize(
                DependencyGroups.OptionalPeers(resolved.Artifact, resolved.GroupIndex),
                $"{resolved.Name}.artifact.optionalPeers"
            );
            Conflicts = LockRelations.Canonicalize(
                DependencyGroups.Conflicts(resolved.Artifact, resolved.GroupIndex),
                $"{resolved.Name}.artifact.conflicts"
            );
        }

        public string? Rid { get; }
        public string Sha256 { get; }
        public int? Group { get; }
        public string? OriginPath { get; }
        public IReadOnlyList<SeiDependency> Dependencies { get; }
        public IReadOnlyList<SeiDependency> Prerequisites { get; }
        public IReadOnlyList<SeiDependency> OptionalPeers { get; }
        public IReadOnlyList<SeiDependency> Conflicts { get; }
        public HashSet<ResolutionTarget> Selected { get; } = [];
    }
}

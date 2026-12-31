using NuGet.Versioning;
using Seiko.LockV3;
using LegacyLock = Seiko.SeikoLock;
using V3 = Seiko.LockV3;

namespace Seiko;

// Replay and comparison for one platform of a v3 lock. Static validation has
// already run when the document was read; these helpers check the current
// declaration and solver result against the selected slice.
internal static class LockV3Replay
{
    public static LegacyLock SliceLock(V3.SeikoLock lockFile, string rid)
    {
        var slice = lockFile.Slice(ResolutionTarget.Concrete(rid));
        return LockV3Projection.FromSlice(lockFile, slice, rid);
    }

    public static bool DirectDeclarationsSatisfied(
        V3.SeikoLock lockFile,
        IReadOnlyList<SeiSpec> specs
    )
    {
        var declared = specs
            .Select(spec => spec.Name)
            .Distinct(StringComparer.Ordinal)
            .OrderBy(name => name, StringComparer.Ordinal)
            .ToList();
        var direct = (lockFile.Direct ?? [])
            .Distinct(StringComparer.Ordinal)
            .OrderBy(name => name, StringComparer.Ordinal)
            .ToList();
        if (!declared.SequenceEqual(direct, StringComparer.Ordinal))
        {
            return false;
        }

        foreach (var slice in SolvedSlices(lockFile))
        {
            if (!slice.Supported)
            {
                return false;
            }

            foreach (var spec in specs)
            {
                var package = slice.Find(spec.Name);
                if (package is null || !RangeSatisfies(spec.Version, package.Version))
                {
                    return false;
                }
            }
        }

        return true;
    }

    public static IReadOnlyList<LockSlice> SolvedSlices(V3.SeikoLock lockFile)
    {
        var slices = new List<LockSlice>();
        if (lockFile.Target is { } target)
        {
            foreach (var rid in target.Rids)
            {
                slices.Add(lockFile.Slice(ResolutionTarget.Concrete(rid)));
            }

            return slices;
        }

        if (lockFile.Coverage is { } coverage)
        {
            foreach (var rid in coverage.Supported)
            {
                slices.Add(lockFile.Slice(ResolutionTarget.Concrete(rid)));
            }

            if (coverage.Other)
            {
                slices.Add(lockFile.Slice(ResolutionTarget.Other));
            }

            return slices;
        }

        slices.Add(lockFile.Slice(ResolutionTarget.Other));
        return slices;
    }

    // Returns the first substantive difference, or null when the freshly
    // solved current platform has exactly the locked decision.
    public static string? ComparePlatform(
        V3.SeikoLock existing,
        ResolutionTarget target,
        PlatformResolution current,
        IReadOnlyList<SeiSpec> specs
    )
    {
        var label = target.IsOther ? "Other" : target.Rid!;
        var declared = specs
            .Select(spec => spec.Name)
            .Distinct(StringComparer.Ordinal)
            .OrderBy(name => name, StringComparer.Ordinal)
            .ToList();
        var direct = (existing.Direct ?? [])
            .Distinct(StringComparer.Ordinal)
            .OrderBy(name => name, StringComparer.Ordinal)
            .ToList();
        if (!declared.SequenceEqual(direct, StringComparer.Ordinal))
        {
            return "direct declarations changed";
        }

        var slice =
            target.IsOther
                ? existing.Slice(ResolutionTarget.Other)
                : existing.Slice(target);
        if (!slice.Supported && !current.Supported)
        {
            return null;
        }

        if (!slice.Supported)
        {
            return $"platform '{label}' is now solvable";
        }

        if (!current.Supported)
        {
            var reason = string.IsNullOrWhiteSpace(current.Problem)
                ? ""
                : $" ({current.Problem})";
            return $"platform '{label}' is no longer solvable{reason}";
        }

        var lockedByName = slice.Packages.ToDictionary(
            package => package.Name,
            StringComparer.Ordinal
        );
        var resolvedByName = current.Resolved.ToDictionary(
            sei => sei.Name,
            StringComparer.Ordinal
        );
        if (lockedByName.Count != resolvedByName.Count)
        {
            return $"package count {lockedByName.Count} -> {resolvedByName.Count}";
        }

        foreach (
            var name in lockedByName
                .Keys.Union(resolvedByName.Keys)
                .OrderBy(item => item, StringComparer.Ordinal)
        )
        {
            if (!lockedByName.TryGetValue(name, out var package))
            {
                return $"{name} added";
            }

            if (!resolvedByName.TryGetValue(name, out var sei))
            {
                return $"{name} removed";
            }

            if (!VersionIdentity.Equivalent(package.Version, sei.Version))
            {
                return $"{name} differs";
            }

            if (!string.Equals(package.Source, sei.Source.Id, StringComparison.Ordinal))
            {
                return $"{name} differs";
            }

            if (!string.Equals(
                LockComposer.RelationsKey(
                    package.Package.Dependencies,
                    $"{name}.dependencies"
                ),
                LockComposer.RelationsKey(sei.Entry.Dependencies, $"{name}.dependencies"),
                StringComparison.Ordinal
            )
                || !string.Equals(
                    LockComposer.RelationsKey(
                        package.Package.Prerequisites,
                        $"{name}.prerequisites"
                    ),
                    LockComposer.RelationsKey(sei.Entry.Prerequisites, $"{name}.prerequisites"),
                    StringComparison.Ordinal
                )
                || !string.Equals(
                    LockComposer.RelationsKey(
                        package.Package.OptionalPeers,
                        $"{name}.optionalPeers"
                    ),
                    LockComposer.RelationsKey(
                        sei.Entry.OptionalPeers,
                        $"{name}.optionalPeers"
                    ),
                    StringComparison.Ordinal
                )
                || !string.Equals(
                    LockComposer.RelationsKey(
                        package.Package.Conflicts,
                        $"{name}.conflicts"
                    ),
                    LockComposer.RelationsKey(sei.Entry.Conflicts, $"{name}.conflicts"),
                    StringComparison.Ordinal
                )
            )
            {
                return $"{name} differs";
            }

            if (!string.Equals(
                LockComposer.NormalizedArtifactRid(package.Artifact.Rid) ?? "",
                LockComposer.NormalizedArtifactRid(sei.Artifact.Rid) ?? "",
                StringComparison.Ordinal
            )
                || !string.Equals(
                    package.Artifact.Sha256,
                    LockComposer.NormalizedSha(sei),
                    StringComparison.Ordinal
                )
                || package.Artifact.Group != sei.GroupIndex
                || !string.Equals(
                    package.Artifact.OriginPath ?? "",
                    LockComposer.OriginPath(sei) ?? "",
                    StringComparison.Ordinal
                )
                || !string.Equals(
                    LockComposer.RelationsKey(
                        package.Artifact.Dependencies,
                        $"{name}.artifact.dependencies"
                    ),
                    LockComposer.RelationsKey(
                        DependencyGroups.Dependencies(sei.Artifact, sei.GroupIndex),
                        $"{name}.artifact.dependencies"
                    ),
                    StringComparison.Ordinal
                )
                || !string.Equals(
                    LockComposer.RelationsKey(
                        package.Artifact.Prerequisites,
                        $"{name}.artifact.prerequisites"
                    ),
                    LockComposer.RelationsKey(
                        DependencyGroups.Prerequisites(sei.Artifact, sei.GroupIndex),
                        $"{name}.artifact.prerequisites"
                    ),
                    StringComparison.Ordinal
                )
                || !string.Equals(
                    LockComposer.RelationsKey(
                        package.Artifact.OptionalPeers,
                        $"{name}.artifact.optionalPeers"
                    ),
                    LockComposer.RelationsKey(
                        DependencyGroups.OptionalPeers(sei.Artifact, sei.GroupIndex),
                        $"{name}.artifact.optionalPeers"
                    ),
                    StringComparison.Ordinal
                )
                || !string.Equals(
                    LockComposer.RelationsKey(
                        package.Artifact.Conflicts,
                        $"{name}.artifact.conflicts"
                    ),
                    LockComposer.RelationsKey(
                        DependencyGroups.Conflicts(sei.Artifact, sei.GroupIndex),
                        $"{name}.artifact.conflicts"
                    ),
                    StringComparison.Ordinal
                )
            )
            {
                return $"{name} differs";
            }

            if (sei.Direct != direct.Contains(name))
            {
                return $"{name} differs";
            }
        }

        return null;
    }

    private static bool RangeSatisfies(string? rangeText, string versionText)
    {
        if (string.IsNullOrWhiteSpace(rangeText) || rangeText.Trim() == "*")
        {
            return true;
        }

        return VersionRange.TryParse(rangeText, out var range)
            && NuGetVersion.TryParse(versionText, out var version)
            && range.Satisfies(version);
    }
}

using System.Text;
using Seiko.LockV3;
using V3 = Seiko.LockV3;

namespace Seiko;

// Semantic comparison between two fully validated v3 locks. Coverage
// classification that folds an equal platform into Other (or names a new
// unsupported platform that was already implicitly unsupported) is not a
// substantive lock change.
internal static class LockDiff
{
    public static IReadOnlyList<string> SubstantiveChanges(
        V3.SeikoLock oldLock,
        V3.SeikoLock newLock
    )
    {
        var changes = new List<string>();
        var oldDirect = DirectSet(oldLock);
        var newDirect = DirectSet(newLock);
        if (!oldDirect.SetEquals(newDirect))
        {
            changes.Add("direct declarations changed");
        }

        foreach (var rid in UnionRids(oldLock, newLock))
        {
            var target = ResolutionTarget.Concrete(rid);
            var oldSupport = Support(oldLock, target);
            var newSupport = Support(newLock, target);
            if (oldSupport != newSupport)
            {
                changes.Add(
                    $"platform '{rid}' support changed: {SupportLabel(oldSupport)} -> {SupportLabel(newSupport)}"
                );
                continue;
            }

            if (oldSupport != true)
            {
                continue;
            }

            var oldKey = SliceKey(oldLock, target);
            var newKey = SliceKey(newLock, target);
            if (!string.Equals(oldKey, newKey, StringComparison.Ordinal))
            {
                changes.Add(SliceDifference(rid, oldLock, newLock, target));
            }
        }

        var oldOther = Support(oldLock, ResolutionTarget.Other);
        var newOther = Support(newLock, ResolutionTarget.Other);
        if (oldOther != newOther)
        {
            changes.Add(
                $"Other support changed: {SupportLabel(oldOther)} -> {SupportLabel(newOther)}"
            );
        }
        else if (
            oldOther == true
            && !string.Equals(
                SliceKey(oldLock, ResolutionTarget.Other),
                SliceKey(newLock, ResolutionTarget.Other),
                StringComparison.Ordinal
            )
        )
        {
            changes.Add(SliceDifference("Other", oldLock, newLock, ResolutionTarget.Other));
        }

        return changes;
    }

    public static IReadOnlyList<string> DescribeChanges(
        V3.SeikoLock? oldLock,
        V3.SeikoLock newLock
    )
    {
        if (oldLock is null)
        {
            return [$"create lock ({ScopeSummary(newLock)})"];
        }

        var changes = SubstantiveChanges(oldLock, newLock).ToList();
        var oldScope = ScopeSummary(oldLock);
        var newScope = ScopeSummary(newLock);
        if (!string.Equals(oldScope, newScope, StringComparison.Ordinal))
        {
            changes.Add($"scope: {oldScope} -> {newScope}");
        }

        if (
            changes.Count == 0
            && !string.Equals(
                V3.LockFile.Serialize(oldLock),
                V3.LockFile.Serialize(newLock),
                StringComparison.Ordinal
            )
        )
        {
            changes.Add("lock representation changed");
        }

        return changes;
    }

    public static void EnsureNoCoverageLoss(
        V3.SeikoLock oldLock,
        V3.SeikoLock newLock,
        MultiPlatformResolution? resolution
    )
    {
        var losses = new List<string>();
        foreach (var rid in UnionRids(oldLock, newLock))
        {
            var target = ResolutionTarget.Concrete(rid);
            if (
                Support(oldLock, target) == true
                && Support(newLock, target) != true
            )
            {
                var reason =
                    resolution?.Find(target)?.Problem
                    ?? LockSliceBuilder.Evaluate(newLock, target).Problem;
                losses.Add(
                    $"platform '{rid}' was solvable"
                        + (string.IsNullOrWhiteSpace(reason) ? "" : $" ({reason})")
                );
            }
        }

        var oldOther = Support(oldLock, ResolutionTarget.Other);
        var newOther = Support(newLock, ResolutionTarget.Other);
        if (oldOther == true && newOther != true)
        {
            var reason =
                resolution?.Find(ResolutionTarget.Other)?.Problem
                ?? LockSliceBuilder.Evaluate(newLock, ResolutionTarget.Other).Problem;
            losses.Add(
                "Other was solvable"
                    + (string.IsNullOrWhiteSpace(reason) ? "" : $" ({reason})")
            );
        }

        if (losses.Count > 0)
        {
            throw new SeikoException(
                "coverage would shrink: previously supported "
                    + string.Join("; ", losses),
                "resolve"
            );
        }
    }

    internal static SortedSet<string> UnionRids(V3.SeikoLock? left, V3.SeikoLock? right)
    {
        var rids = new SortedSet<string>(StringComparer.Ordinal);
        void Add(V3.SeikoLock lockFile)
        {
            if (lockFile.Target is { } target)
            {
                foreach (var rid in target.Rids)
                {
                    AddRid(rid);
                }
            }

            if (lockFile.Coverage is { } coverage)
            {
                foreach (var rid in coverage.Supported.Concat(coverage.Unsupported))
                {
                    AddRid(rid);
                }
            }

            foreach (var package in lockFile.Sei)
            {
                foreach (var artifact in package.Artifacts)
                {
                    AddRid(artifact.Rid);
                    if (artifact.When is { } when)
                    {
                        foreach (var rid in when.Rids)
                        {
                            AddRid(rid);
                        }
                    }
                }
            }
        }

        void AddRid(string? value)
        {
            if (!LockText.RidEquivalent(value, "*") && !string.IsNullOrWhiteSpace(value))
            {
                rids.Add(value.Trim().ToLowerInvariant());
            }
        }

        if (left is not null)
        {
            Add(left);
        }

        if (right is not null)
        {
            Add(right);
        }

        return rids;
    }

    private static HashSet<string> DirectSet(V3.SeikoLock lockFile) =>
        new(lockFile.Direct, StringComparer.Ordinal);

    private static bool? Support(V3.SeikoLock lockFile, ResolutionTarget target)
    {
        if (
            !target.IsOther
            && lockFile.Target is { } explicitTarget
            && !explicitTarget.Rids.Any(rid =>
                LockText.RidEquivalent(rid, target.Rid)
            )
        )
        {
            return null;
        }

        try
        {
            return lockFile.Slice(target).Supported;
        }
        catch (SeikoException ex) when (ex.Code == "lock")
        {
            return false;
        }
    }

    private static string SupportLabel(bool? support) =>
        support switch
        {
            true => "solved",
            false => "unsupported",
            null => "uncovered",
        };

    // Complete artifact identity shared by substantive comparison and the
    // structured preview: digest, original RID condition, selected dependency
    // group and local origin path. The origin path is part of the identity
    // because frozen replay and snapshot binding read that declared file.
    internal readonly record struct ArtifactIdentity(
        string Sha256,
        string Rid,
        int? Group,
        string OriginPath
    )
    {
        public static ArtifactIdentity Of(V3.LockSlicePackage package) =>
            new(
                package.Artifact.Sha256,
                LockComposer.NormalizedArtifactRid(package.Artifact.Rid) ?? "",
                package.Artifact.Group,
                package.Artifact.OriginPath ?? ""
            );

        public bool ShaRidOrGroupDiffers(ArtifactIdentity other) =>
            !string.Equals(Sha256, other.Sha256, StringComparison.Ordinal)
            || !string.Equals(Rid, other.Rid, StringComparison.Ordinal)
            || Group != other.Group;

        public bool OriginPathDiffers(ArtifactIdentity other) =>
            !string.Equals(OriginPath, other.OriginPath, StringComparison.Ordinal);
    }

    // Canonical relation identity of one slice package: all four version-level
    // and all four artifact-level relation lists. Shared with the structured
    // preview so both diffs agree on whether a package's relations changed.
    internal static bool RelationsEqual(
        V3.LockSlicePackage left,
        V3.LockSlicePackage right
    ) =>
        string.Equals(
            V3.LockComposer.RelationsKey(left.Package.Dependencies, $"{left.Name}.dependencies"),
            V3.LockComposer.RelationsKey(right.Package.Dependencies, $"{right.Name}.dependencies"),
            StringComparison.Ordinal
        )
        && string.Equals(
            V3.LockComposer.RelationsKey(left.Package.Prerequisites, $"{left.Name}.prerequisites"),
            V3.LockComposer.RelationsKey(right.Package.Prerequisites, $"{right.Name}.prerequisites"),
            StringComparison.Ordinal
        )
        && string.Equals(
            V3.LockComposer.RelationsKey(left.Package.OptionalPeers, $"{left.Name}.optionalPeers"),
            V3.LockComposer.RelationsKey(right.Package.OptionalPeers, $"{right.Name}.optionalPeers"),
            StringComparison.Ordinal
        )
        && string.Equals(
            V3.LockComposer.RelationsKey(left.Package.Conflicts, $"{left.Name}.conflicts"),
            V3.LockComposer.RelationsKey(right.Package.Conflicts, $"{right.Name}.conflicts"),
            StringComparison.Ordinal
        )
        && string.Equals(
            V3.LockComposer.RelationsKey(
                left.Artifact.Dependencies,
                $"{left.Name}.artifact.dependencies"
            ),
            V3.LockComposer.RelationsKey(
                right.Artifact.Dependencies,
                $"{right.Name}.artifact.dependencies"
            ),
            StringComparison.Ordinal
        )
        && string.Equals(
            V3.LockComposer.RelationsKey(
                left.Artifact.Prerequisites,
                $"{left.Name}.artifact.prerequisites"
            ),
            V3.LockComposer.RelationsKey(
                right.Artifact.Prerequisites,
                $"{right.Name}.artifact.prerequisites"
            ),
            StringComparison.Ordinal
        )
        && string.Equals(
            V3.LockComposer.RelationsKey(
                left.Artifact.OptionalPeers,
                $"{left.Name}.artifact.optionalPeers"
            ),
            V3.LockComposer.RelationsKey(
                right.Artifact.OptionalPeers,
                $"{right.Name}.artifact.optionalPeers"
            ),
            StringComparison.Ordinal
        )
        && string.Equals(
            V3.LockComposer.RelationsKey(
                left.Artifact.Conflicts,
                $"{left.Name}.artifact.conflicts"
            ),
            V3.LockComposer.RelationsKey(
                right.Artifact.Conflicts,
                $"{right.Name}.artifact.conflicts"
            ),
            StringComparison.Ordinal
        );

    private static string SliceKey(V3.SeikoLock lockFile, ResolutionTarget target)
    {
        var slice = lockFile.Slice(target);
        var builder = new StringBuilder(slice.Supported ? "solved" : "unsupported");
        var direct = DirectSet(lockFile);
        foreach (var package in slice.Packages)
        {
            var artifact = ArtifactIdentity.Of(package);
            builder
                .Append('\n')
                .Append(package.Name)
                .Append('\u001f')
                .Append(LockText.VersionKey(package.Version))
                .Append('\u001f')
                .Append(package.Source)
                .Append('\u001f')
                .Append(direct.Contains(package.Name) ? "direct" : "transitive")
                .Append('\u001f')
                .Append(
                    LockComposer.RelationsKey(
                        package.Package.Dependencies,
                        $"{package.Name}.dependencies"
                    )
                )
                .Append('\u001f')
                .Append(
                    LockComposer.RelationsKey(
                        package.Package.Prerequisites,
                        $"{package.Name}.prerequisites"
                    )
                )
                .Append('\u001f')
                .Append(
                    LockComposer.RelationsKey(
                        package.Package.OptionalPeers,
                        $"{package.Name}.optionalPeers"
                    )
                )
                .Append('\u001f')
                .Append(
                    LockComposer.RelationsKey(
                        package.Package.Conflicts,
                        $"{package.Name}.conflicts"
                    )
                )
                .Append('\u001f')
                .Append(artifact.Rid)
                .Append('\u001f')
                .Append(artifact.Sha256)
                .Append('\u001f')
                .Append(artifact.Group?.ToString() ?? "")
                .Append('\u001f')
                .Append(artifact.OriginPath)
                .Append('\u001f')
                .Append(
                    LockComposer.RelationsKey(
                        package.Artifact.Dependencies,
                        $"{package.Name}.artifact.dependencies"
                    )
                )
                .Append('\u001f')
                .Append(
                    LockComposer.RelationsKey(
                        package.Artifact.Prerequisites,
                        $"{package.Name}.artifact.prerequisites"
                    )
                )
                .Append('\u001f')
                .Append(
                    LockComposer.RelationsKey(
                        package.Artifact.OptionalPeers,
                        $"{package.Name}.artifact.optionalPeers"
                    )
                )
                .Append('\u001f')
                .Append(
                    LockComposer.RelationsKey(
                        package.Artifact.Conflicts,
                        $"{package.Name}.artifact.conflicts"
                    )
                );
        }

        return builder.ToString();
    }

    private static string SliceDifference(
        string label,
        V3.SeikoLock oldLock,
        V3.SeikoLock newLock,
        ResolutionTarget target
    )
    {
        var oldSlice = oldLock.Slice(target);
        var newSlice = newLock.Slice(target);
        var oldByName = oldSlice.Packages.ToDictionary(
            package => package.Name,
            StringComparer.Ordinal
        );
        var newByName = newSlice.Packages.ToDictionary(
            package => package.Name,
            StringComparer.Ordinal
        );
        var oldDirect = DirectSet(oldLock);
        var newDirect = DirectSet(newLock);
        var details = new List<string>();
        foreach (
            var name in oldByName
                .Keys.Union(newByName.Keys)
                .OrderBy(item => item, StringComparer.Ordinal)
        )
        {
            oldByName.TryGetValue(name, out var oldPackage);
            newByName.TryGetValue(name, out var newPackage);
            if (oldPackage is null)
            {
                details.Add($"{name} {newPackage!.Version} added");
            }
            else if (newPackage is null)
            {
                details.Add($"{name} {oldPackage.Version} removed");
            }
            else if (
                !string.Equals(oldPackage.Version, newPackage.Version, StringComparison.Ordinal)
            )
            {
                details.Add($"{name} {oldPackage.Version} -> {newPackage.Version}");
            }
            else if (
                !string.Equals(oldPackage.Source, newPackage.Source, StringComparison.Ordinal)
                || ArtifactIdentity.Of(oldPackage) != ArtifactIdentity.Of(newPackage)
            )
            {
                details.Add($"{name} differs");
            }
            else if (!RelationsEqual(oldPackage, newPackage))
            {
                details.Add($"{name} relations differ");
            }
            else if (oldDirect.Contains(name) != newDirect.Contains(name))
            {
                details.Add($"{name} direct status differs");
            }
        }

        return $"platform '{label}': "
            + (details.Count > 0 ? string.Join(", ", details) : "result changed");
    }

    internal static string ScopeSummary(V3.SeikoLock lockFile)
    {
        if (lockFile.Target is { } target)
        {
            return "target=" + string.Join(",", target.Rids);
        }

        if (lockFile.Coverage is { } coverage)
        {
            return "coverage supported=["
                + string.Join(",", coverage.Supported)
                + "] unsupported=["
                + string.Join(",", coverage.Unsupported)
                + "] other="
                + (coverage.Other ? "true" : "false");
        }

        return "universal";
    }
}

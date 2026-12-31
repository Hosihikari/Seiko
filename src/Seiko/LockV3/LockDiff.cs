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

    private static string SliceKey(V3.SeikoLock lockFile, ResolutionTarget target)
    {
        var slice = lockFile.Slice(target);
        var builder = new StringBuilder(slice.Supported ? "solved" : "unsupported");
        var direct = DirectSet(lockFile);
        foreach (var package in slice.Packages)
        {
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
                .Append(
                    LockComposer.NormalizedArtifactRid(package.Artifact.Rid) ?? ""
                )
                .Append('\u001f')
                .Append(package.Artifact.Sha256)
                .Append('\u001f')
                .Append(package.Artifact.Group?.ToString() ?? "")
                .Append('\u001f')
                .Append(package.Artifact.OriginPath ?? "")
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
                || !string.Equals(
                    oldPackage.Artifact.Sha256,
                    newPackage.Artifact.Sha256,
                    StringComparison.Ordinal
                )
                || !string.Equals(
                    LockComposer.NormalizedArtifactRid(oldPackage.Artifact.Rid) ?? "",
                    LockComposer.NormalizedArtifactRid(newPackage.Artifact.Rid) ?? "",
                    StringComparison.Ordinal
                )
                || oldPackage.Artifact.Group != newPackage.Artifact.Group
            )
            {
                details.Add($"{name} differs");
            }
            else
            {
                details.Add($"{name} relations differ");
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

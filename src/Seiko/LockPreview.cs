using V3 = Seiko.LockV3;

namespace Seiko;

// Structured preview differences for v3. Lock changes compare the complete
// lock across every platform class and the coverage scope; deployment changes
// compare the actual installed packages with the slice about to be deployed.
internal static class LockPreview
{
    public static List<PreviewChange> DiffLock(V3.SeikoLock? oldLock, V3.SeikoLock newLock)
    {
        var changes = new List<PreviewChange>();
        var oldScope = oldLock is null ? "none" : LockDiff.ScopeSummary(oldLock);
        var newScope = LockDiff.ScopeSummary(newLock);
        if (oldLock is null || !string.Equals(oldScope, newScope, StringComparison.Ordinal))
        {
            changes.Add(
                new PreviewChange(
                    "coverage",
                    null,
                    oldLock is null ? null : oldScope,
                    newScope,
                    null,
                    null,
                    Message: oldLock is null ? "lock created" : "coverage scope changed"
                )
            );
        }

        var oldClasses = PlatformViews
            .Classes(oldLock)
            .ToDictionary(item => item.Label, StringComparer.Ordinal);
        var newClasses = PlatformViews
            .Classes(newLock)
            .ToDictionary(item => item.Label, StringComparer.Ordinal);
        var labels = newClasses
            .Keys.Concat(oldClasses.Keys)
            .Distinct(StringComparer.Ordinal)
            .OrderBy(LabelOrder)
            .ThenBy(label => label, StringComparer.Ordinal)
            .ToList();
        var oldDirect = oldLock is null
            ? new HashSet<string>(StringComparer.Ordinal)
            : new HashSet<string>(oldLock.Direct ?? [], StringComparer.Ordinal);
        var newDirect = new HashSet<string>(newLock.Direct ?? [], StringComparer.Ordinal);

        foreach (var label in labels)
        {
            oldClasses.TryGetValue(label, out var oldClass);
            newClasses.TryGetValue(label, out var newClass);
            var oldPackages = PackagesByName(oldClass);
            var newPackages = PackagesByName(newClass);
            foreach (
                var name in oldPackages
                    .Keys.Union(newPackages.Keys)
                    .OrderBy(value => value, StringComparer.Ordinal)
            )
            {
                oldPackages.TryGetValue(name, out var oldPackage);
                newPackages.TryGetValue(name, out var newPackage);
                if (oldPackage is null && newPackage is not null)
                {
                    changes.Add(
                        new PreviewChange(
                            "add",
                            name,
                            null,
                            newPackage.Version,
                            newPackage.Source,
                            newPackage.Artifact.Sha256,
                            !IsOrigin(newPackage.Source),
                            label
                        )
                    );
                    continue;
                }

                if (oldPackage is not null && newPackage is null)
                {
                    changes.Add(
                        new PreviewChange(
                            "remove",
                            name,
                            oldPackage.Version,
                            null,
                            oldPackage.Source,
                            oldPackage.Artifact.Sha256,
                            !IsOrigin(oldPackage.Source),
                            label
                        )
                    );
                    continue;
                }

                if (oldPackage is null || newPackage is null)
                {
                    continue;
                }

                var reasons = new List<string>();
                if (!VersionIdentity.Equivalent(oldPackage.Version, newPackage.Version))
                {
                    reasons.Add("");
                }

                if (!string.Equals(oldPackage.Source, newPackage.Source, StringComparison.Ordinal))
                {
                    reasons.Add("source differs");
                }

                if (!string.Equals(
                        oldPackage.Artifact.Sha256,
                        newPackage.Artifact.Sha256,
                        StringComparison.OrdinalIgnoreCase
                    )
                    || !string.Equals(
                        V3.LockComposer.NormalizedArtifactRid(oldPackage.Artifact.Rid) ?? "",
                        V3.LockComposer.NormalizedArtifactRid(newPackage.Artifact.Rid) ?? "",
                        StringComparison.Ordinal
                    )
                    || oldPackage.Artifact.Group != newPackage.Artifact.Group
                )
                {
                    reasons.Add("artifact differs");
                }

                if (!RelationsEqual(oldPackage, newPackage))
                {
                    reasons.Add("relations differ");
                }

                if (oldDirect.Contains(name) != newDirect.Contains(name))
                {
                    reasons.Add("direct status differs");
                }

                if (reasons.Count == 0)
                {
                    continue;
                }

                reasons.RemoveAll(reason => reason.Length == 0);
                changes.Add(
                    new PreviewChange(
                        "update",
                        name,
                        oldPackage.Version,
                        newPackage.Version,
                        newPackage.Source,
                        newPackage.Artifact.Sha256,
                        !IsOrigin(newPackage.Source),
                        label,
                        reasons.Count == 0 ? null : string.Join("; ", reasons)
                    )
                );
            }
        }

        if (
            changes.Count == 0
            && oldLock is not null
            && !string.Equals(
                V3.LockFile.Serialize(oldLock),
                V3.LockFile.Serialize(newLock),
                StringComparison.Ordinal
            )
        )
        {
            changes.Add(
                new PreviewChange(
                    "representation",
                    null,
                    null,
                    null,
                    null,
                    null,
                    Message: "lock representation changed"
                )
            );
        }

        return changes;
    }

    public static List<PreviewChange> DiffDeployment(
        InstalledSnapshot installed,
        V3.SeikoLock proposedLock,
        string rid
    )
    {
        var label = PlatformViews.NormalizeRid(rid);
        var previous = installed.Available
            ? installed
                .Packages.ToDictionary(package => package.Name, StringComparer.Ordinal)
            : new Dictionary<string, V3.LockSlicePackage>(StringComparer.Ordinal);
        V3.LockSlice? proposed;
        try
        {
            proposed = proposedLock.Slice(V3.ResolutionTarget.Concrete(rid));
        }
        catch (SeikoException)
        {
            proposed = null;
        }

        var next = proposed is { Supported: true }
            ? proposed
                .Packages.ToDictionary(package => package.Name, StringComparer.Ordinal)
            : new Dictionary<string, V3.LockSlicePackage>(StringComparer.Ordinal);
        var changes = new List<PreviewChange>();
        foreach (
            var name in previous
                .Keys.Union(next.Keys)
                .OrderBy(value => value, StringComparer.Ordinal)
        )
        {
            previous.TryGetValue(name, out var oldPackage);
            next.TryGetValue(name, out var newPackage);
            if (oldPackage is null && newPackage is not null)
            {
                changes.Add(
                    new PreviewChange(
                        "add",
                        name,
                        null,
                        newPackage.Version,
                        newPackage.Source,
                        newPackage.Artifact.Sha256,
                        !IsOrigin(newPackage.Source),
                        label
                    )
                );
                continue;
            }

            if (oldPackage is not null && newPackage is null)
            {
                changes.Add(
                    new PreviewChange(
                        "remove",
                        name,
                        oldPackage.Version,
                        null,
                        oldPackage.Source,
                        oldPackage.Artifact.Sha256,
                        !IsOrigin(oldPackage.Source),
                        label
                    )
                );
                continue;
            }

            if (oldPackage is null || newPackage is null)
            {
                continue;
            }

            var changed =
                !VersionIdentity.Equivalent(oldPackage.Version, newPackage.Version)
                || !string.Equals(
                    oldPackage.Artifact.Sha256,
                    newPackage.Artifact.Sha256,
                    StringComparison.OrdinalIgnoreCase
                )
                || oldPackage.Artifact.Group != newPackage.Artifact.Group;
            if (changed)
            {
                changes.Add(
                    new PreviewChange(
                        "update",
                        name,
                        oldPackage.Version,
                        newPackage.Version,
                        newPackage.Source,
                        newPackage.Artifact.Sha256,
                        !IsOrigin(newPackage.Source),
                        label
                    )
                );
            }
        }

        return changes;
    }

    private static Dictionary<string, V3.LockSlicePackage> PackagesByName(
        LockPlatformClass? platform
    )
    {
        if (platform is null || !platform.Supported)
        {
            return new Dictionary<string, V3.LockSlicePackage>(StringComparer.Ordinal);
        }

        return platform
            .Slice.Packages.ToDictionary(package => package.Name, StringComparer.Ordinal);
    }

    private static bool RelationsEqual(V3.LockSlicePackage left, V3.LockSlicePackage right) =>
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
            V3.LockComposer.RelationsKey(left.Artifact.Conflicts, $"{left.Name}.artifact.conflicts"),
            V3.LockComposer.RelationsKey(right.Artifact.Conflicts, $"{right.Name}.artifact.conflicts"),
            StringComparison.Ordinal
        );

    private static bool IsOrigin(string source) =>
        string.Equals(source, OriginPaths.SourceId, StringComparison.Ordinal);

    private static int LabelOrder(string label) =>
        string.Equals(label, PlatformViews.OtherLabel, StringComparison.Ordinal) ? 1 : 0;
}

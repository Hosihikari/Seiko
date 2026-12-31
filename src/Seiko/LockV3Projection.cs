using Seiko.LockV3;
using LegacyLock = Seiko.SeikoLock;
using V3 = Seiko.LockV3;

namespace Seiko;

// Bridges the v3 on-disk lock and the single-platform view still consumed by
// deployment and read-only commands in this milestone. The v3 document stays
// the authority; this projection is only a read model for one platform.
internal static class LockV3Projection
{
    public static LegacyLock ToLegacy(V3.SeikoLock lockFile, string? preferredRid)
    {
        ArgumentNullException.ThrowIfNull(lockFile);
        var rid = ProjectedRid(lockFile, preferredRid);
        var slice =
            rid == "*"
                ? lockFile.Slice(ResolutionTarget.Other)
                : lockFile.Slice(rid);
        return FromSlice(lockFile, slice, rid);
    }

    // The platform the legacy projection actually returns for this lock and
    // preferred RID. Callers that also expose a platform context must label it
    // with this RID: explicit targets and closed coverage can fall back to a
    // different platform than the preferred one.
    public static string ProjectedRid(V3.SeikoLock lockFile, string? preferredRid)
    {
        ArgumentNullException.ThrowIfNull(lockFile);
        return ChooseRid(lockFile, preferredRid);
    }

    public static LegacyLock FromSlice(
        V3.SeikoLock lockFile,
        LockSlice slice,
        string rid
    )
    {
        var direct = new HashSet<string>(
            (lockFile.Direct ?? []).Distinct(StringComparer.Ordinal),
            StringComparer.Ordinal
        );
        var packages = slice
            .Packages.Select(package => new Seiko.LockedSei
            {
                Name = package.Name,
                Version = package.Version,
                Source = package.Source,
                OriginPath = package.Artifact.OriginPath,
                Direct = direct.Contains(package.Name),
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
                Dependencies = package.Package.Dependencies.ToList(),
                Prerequisites = package.Package.Prerequisites.ToList(),
                OptionalPeers = package.Package.OptionalPeers.ToList(),
                Conflicts = package.Package.Conflicts.ToList(),
            })
            .ToList();
        return new LegacyLock
        {
            Target = new PlatformInfo { Rid = rid },
            Sources = packages
                .Select(package => package.Source)
                .Distinct(StringComparer.Ordinal)
                .OrderBy(source => source, StringComparer.Ordinal)
                .ToList(),
            Sei = packages,
        };
    }

    public static V3.SeikoLock FromLegacy(LegacyLock lockFile)
    {
        ArgumentNullException.ThrowIfNull(lockFile);
        var rid = lockFile.Target?.Rid?.Trim();
        LockTarget? target = null;
        if (!string.IsNullOrWhiteSpace(rid) && rid != "*")
        {
            target = new LockTarget
            {
                Rids = [LockText.NormalizeConcreteRid(rid, "target.rids")],
            };
        }

        var direct = lockFile
            .Sei.Where(sei => sei.Direct)
            .Select(sei => sei.Name)
            .Distinct(StringComparer.Ordinal)
            .OrderBy(name => name, StringComparer.Ordinal)
            .ToList();
        var packages = lockFile
            .Sei.Select(sei => new V3.LockedSei
            {
                Name = sei.Name,
                Version = LockText.NormalizeVersion(sei.Version, $"version of {sei.Name}"),
                Source = sei.Source,
                Dependencies = LockRelations.Canonicalize(
                    sei.Dependencies,
                    $"{sei.Name}.dependencies"
                ),
                Prerequisites = LockRelations.Canonicalize(
                    sei.Prerequisites,
                    $"{sei.Name}.prerequisites"
                ),
                OptionalPeers = LockRelations.Canonicalize(
                    sei.OptionalPeers,
                    $"{sei.Name}.optionalPeers"
                ),
                Conflicts = LockRelations.Canonicalize(
                    sei.Conflicts,
                    $"{sei.Name}.conflicts"
                ),
                Artifacts =
                [
                    new V3.LockedArtifact
                    {
                        Rid =
                            sei.Artifact.Rid is null
                            || sei.Artifact.Rid.Trim() == "*"
                                ? null
                                : LockText.NormalizeConcreteRid(
                                    sei.Artifact.Rid,
                                    $"{sei.Name} artifact rid"
                                ),
                        Sha256 = LockText.NormalizeSha256(
                            sei.Artifact.Sha256,
                            $"{sei.Name} artifact sha256"
                        ),
                        Group = sei.Artifact.Group,
                        OriginPath = sei.OriginPath,
                        Dependencies = LockRelations.Canonicalize(
                            sei.Artifact.Dependencies,
                            $"{sei.Name}.artifact.dependencies"
                        ),
                        Prerequisites = LockRelations.Canonicalize(
                            sei.Artifact.Prerequisites,
                            $"{sei.Name}.artifact.prerequisites"
                        ),
                        OptionalPeers = LockRelations.Canonicalize(
                            sei.Artifact.OptionalPeers,
                            $"{sei.Name}.artifact.optionalPeers"
                        ),
                        Conflicts = LockRelations.Canonicalize(
                            sei.Artifact.Conflicts,
                            $"{sei.Name}.artifact.conflicts"
                        ),
                    },
                ],
            })
            .ToList();
        var value = new V3.SeikoLock
        {
            Target = target,
            Coverage = null,
            Direct = direct,
            Sei = packages,
        };
        LockValidator.Validate(value);
        return value;
    }

    private static string ChooseRid(V3.SeikoLock lockFile, string? preferredRid)
    {
        var preferred = preferredRid?.Trim();
        if (lockFile.Target is { } target)
        {
            if (
                !string.IsNullOrWhiteSpace(preferred)
                && target.Rids.Any(rid => LockText.RidEquivalent(rid, preferred))
            )
            {
                return preferred;
            }

            return target.Rids.Count > 0 ? target.Rids[0] : "*";
        }

        if (lockFile.Coverage is { } coverage)
        {
            if (!string.IsNullOrWhiteSpace(preferred))
            {
                if (
                    coverage.Supported.Any(rid => LockText.RidEquivalent(rid, preferred))
                    || coverage.Unsupported.Any(rid => LockText.RidEquivalent(rid, preferred))
                    || coverage.Other
                )
                {
                    return preferred;
                }
            }

            return coverage.Supported.FirstOrDefault()
                ?? coverage.Unsupported.FirstOrDefault()
                ?? (coverage.Other ? "*" : "*");
        }

        return string.IsNullOrWhiteSpace(preferred) ? "*" : preferred;
    }
}

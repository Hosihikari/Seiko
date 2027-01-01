namespace Seiko.LockV3;

// Full static validation of a v3 lock: field legality, coverage/condition
// scope, and every solved slice's complete dependency graph. Reading a lock
// runs this validator immediately; generation runs the same rules before an
// atomic write.
public static class LockValidator
{
    public static void Validate(SeikoLock lockFile)
    {
        ArgumentNullException.ThrowIfNull(lockFile);
        ValidateFields(lockFile);
        ValidateConditionScope(lockFile);
        ValidateSlices(lockFile);
    }

    private static void ValidateFields(SeikoLock lockFile)
    {
        if (lockFile.SchemaVersion != SeikoLock.CurrentSchemaVersion)
        {
            throw new SeikoException(
                $"unsupported lock schemaVersion {lockFile.SchemaVersion}",
                "io"
            );
        }

        if (lockFile.Target is not null && lockFile.Coverage is not null)
        {
            throw Invalid("target and coverage are mutually exclusive");
        }

        if (lockFile.Target is { } target)
        {
            var rids = ValidateRidSet(target.Rids, "target.rids");
            if (rids.Count == 0)
            {
                throw Invalid("target.rids must not be empty");
            }
        }

        if (lockFile.Coverage is { } coverage)
        {
            var supported = ValidateRidSet(coverage.Supported, "coverage.supported");
            var unsupported = ValidateRidSet(coverage.Unsupported, "coverage.unsupported");
            foreach (var rid in supported)
            {
                if (unsupported.Contains(rid))
                {
                    throw Invalid($"coverage lists '{rid}' in both supported and unsupported");
                }
            }

            if (supported.Count == 0 && !coverage.Other)
            {
                throw Invalid("coverage must contain at least one valid solution");
            }
        }

        if (lockFile.Direct is null)
        {
            throw Invalid("direct must be an array");
        }

        var directNames = new HashSet<string>(StringComparer.Ordinal);
        foreach (var name in lockFile.Direct)
        {
            if (name is null || !SeiName.IsValid(name))
            {
                throw Invalid($"direct contains invalid package name '{name}'");
            }

            if (!directNames.Add(name))
            {
                throw Invalid($"direct contains duplicate package name '{name}'");
            }
        }

        if (lockFile.Sei is null)
        {
            throw Invalid("sei must be an array");
        }

        foreach (var package in lockFile.Sei)
        {
            if (package is null)
            {
                throw Invalid("sei contains null");
            }

            ValidatePackage(package);
        }
    }

    private static void ValidatePackage(LockedSei package)
    {
        if (!SeiName.IsValid(package.Name))
        {
            throw Invalid($"invalid package name '{package.Name}'");
        }

        LockText.NormalizeVersion(package.Version, $"version of {package.Name}");
        if (string.IsNullOrWhiteSpace(package.Source))
        {
            throw Invalid($"{package.Name}: source must not be empty");
        }

        ValidateRelations(package.Dependencies, $"{package.Name} dependencies");
        ValidateRelations(package.Prerequisites, $"{package.Name} prerequisites");
        ValidateRelations(package.OptionalPeers, $"{package.Name} optionalPeers");
        ValidateRelations(package.Conflicts, $"{package.Name} conflicts");

        if (package.Artifacts is null || package.Artifacts.Count == 0)
        {
            throw Invalid($"{package.Name}: artifacts must be a non-empty array");
        }

        var isOrigin = string.Equals(package.Source, OriginPaths.SourceId, StringComparison.Ordinal);
        foreach (var artifact in package.Artifacts)
        {
            if (artifact is null)
            {
                throw Invalid($"{package.Name}: artifacts contains null");
            }

            if (artifact.Rid is not null)
            {
                var trimmed = artifact.Rid.Trim();
                if (trimmed.Length == 0)
                {
                    throw Invalid($"{package.Name}: artifact rid must not be empty");
                }

                if (trimmed != "*")
                {
                    LockText.NormalizeConcreteRid(trimmed, $"{package.Name} artifact rid");
                }
            }

            LockText.NormalizeSha256(artifact.Sha256, $"{package.Name} artifact sha256");

            if (artifact.Group is < 0)
            {
                throw Invalid($"{package.Name}: artifact group must not be negative");
            }

            if (isOrigin)
            {
                if (string.IsNullOrWhiteSpace(artifact.OriginPath))
                {
                    throw Invalid($"{package.Name}: origin artifact requires originPath");
                }

                LockText.EnsureStoredOriginPath(
                    artifact.OriginPath,
                    $"{package.Name} originPath"
                );
            }
            else if (artifact.OriginPath is not null)
            {
                throw Invalid($"{package.Name}: originPath requires source 'origin'");
            }

            if (artifact.When is { } when)
            {
                ValidateWhen(package.Name, when);
            }

            ValidateRelations(artifact.Dependencies, $"{package.Name} artifact dependencies");
            ValidateRelations(artifact.Prerequisites, $"{package.Name} artifact prerequisites");
            ValidateRelations(artifact.OptionalPeers, $"{package.Name} artifact optionalPeers");
            ValidateRelations(artifact.Conflicts, $"{package.Name} artifact conflicts");
        }
    }

    private static void ValidateWhen(string packageName, LockWhen when)
    {
        if (when.Rids is null)
        {
            throw Invalid($"{packageName}: when.rids must be an array");
        }

        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var rid in when.Rids)
        {
            var normalized = LockText.NormalizeConcreteRid(rid, $"{packageName} when.rids");
            if (!seen.Add(normalized))
            {
                throw Invalid($"{packageName}: duplicate RID '{normalized}' in when.rids");
            }
        }

        if (when.IsEmpty)
        {
            throw Invalid($"{packageName}: when condition must not be empty");
        }
    }

    private static void ValidateRelations(IEnumerable<SeiDependency>? relations, string what)
    {
        if (relations is null)
        {
            throw Invalid($"{what} must be an array");
        }

        // Canonicalize validates names, null elements and version ranges.
        LockRelations.Canonicalize(relations, what);
    }

    private static List<string> ValidateRidSet(IEnumerable<string>? rids, string what)
    {
        if (rids is null)
        {
            throw Invalid($"{what} must be an array");
        }

        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var result = new List<string>();
        foreach (var rid in rids)
        {
            var normalized = LockText.NormalizeConcreteRid(rid, what);
            if (!seen.Add(normalized))
            {
                throw Invalid($"{what} contains duplicate RID '{normalized}'");
            }

            result.Add(normalized);
        }

        return result;
    }

    private static List<ResolutionTarget> ValidateConditionScope(SeikoLock lockFile)
    {
        var explicitSolved = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var universe = new List<ResolutionTarget>();
        if (lockFile.Target is { } target)
        {
            foreach (var rid in target.Rids)
            {
                var normalized = LockText.NormalizeConcreteRid(rid, "target.rids");
                explicitSolved.Add(normalized);
                universe.Add(ResolutionTarget.Concrete(normalized));
            }
        }
        else if (lockFile.Coverage is { } coverage)
        {
            foreach (var rid in coverage.Supported)
            {
                var normalized = LockText.NormalizeConcreteRid(rid, "coverage.supported");
                explicitSolved.Add(normalized);
                universe.Add(ResolutionTarget.Concrete(normalized));
            }

            foreach (var rid in coverage.Unsupported)
            {
                var normalized = LockText.NormalizeConcreteRid(rid, "coverage.unsupported");
                universe.Add(ResolutionTarget.Concrete(normalized));
            }

            universe.Add(ResolutionTarget.Other);
        }
        else
        {
            universe.Add(ResolutionTarget.Other);
        }

        var otherSolved =
            lockFile.Target is null
            && (lockFile.Coverage is null || lockFile.Coverage.Other);

        foreach (var package in lockFile.Sei)
        {
            foreach (var artifact in package.Artifacts)
            {
                if (artifact.When is { } when)
                {
                    if (when.Other && !otherSolved)
                    {
                        throw Invalid(
                            $"{package.Name}: when.other references an unsupported Other platform"
                        );
                    }

                    foreach (var rid in when.Rids)
                    {
                        var normalized = LockText.NormalizeConcreteRid(
                            rid,
                            $"{package.Name} when.rids"
                        );
                        if (!explicitSolved.Contains(normalized))
                        {
                            throw Invalid(
                                $"{package.Name}: when.rid '{normalized}' is unsolved or outside covered platforms"
                            );
                        }
                    }
                }

                if (
                    !universe.Any(target =>
                        LockCondition.Matches(
                            artifact,
                            target,
                            LockSliceBuilder.IsSolvedTarget(lockFile, target)
                        )
                    )
                )
                {
                    throw Invalid($"{package.Name}: artifact condition matches no covered platform");
                }
            }
        }

        return universe;
    }

    private static void ValidateSlices(SeikoLock lockFile)
    {
        if (lockFile.Target is { } target)
        {
            foreach (var rid in target.Rids)
            {
                RequireSolved(lockFile, ResolutionTarget.Concrete(rid), "explicit target");
            }

            return;
        }

        if (lockFile.Coverage is not { } coverage)
        {
            RequireSolved(lockFile, ResolutionTarget.Other, "universal lock");
            return;
        }

        foreach (var rid in coverage.Supported)
        {
            RequireSolved(lockFile, ResolutionTarget.Concrete(rid), "coverage.supported");
        }

        foreach (var rid in coverage.Unsupported)
        {
            var evaluation = LockSliceBuilder.Evaluate(
                lockFile,
                ResolutionTarget.Concrete(rid)
            );
            if (evaluation.Status == SliceStatus.Invalid)
            {
                throw Invalid(evaluation.Problem ?? $"invalid slice {rid}");
            }

            if (evaluation.Status == SliceStatus.Solved)
            {
                throw Invalid(
                    $"coverage.unsupported platform '{rid}' has a complete solution"
                );
            }
        }

        var other = LockSliceBuilder.Evaluate(lockFile, ResolutionTarget.Other);
        if (other.Status == SliceStatus.Invalid)
        {
            throw Invalid(other.Problem ?? "invalid Other slice");
        }

        if (coverage.Other && other.Status != SliceStatus.Solved)
        {
            throw Invalid(other.Problem ?? "coverage.other is unsupported by the lock graph");
        }

        if (!coverage.Other && other.Status == SliceStatus.Solved)
        {
            throw Invalid("coverage.other is false but Other has a complete solution");
        }
    }

    private static void RequireSolved(
        SeikoLock lockFile,
        ResolutionTarget target,
        string context
    )
    {
        var evaluation = LockSliceBuilder.Evaluate(lockFile, target);
        if (evaluation.Status != SliceStatus.Solved)
        {
            throw Invalid(evaluation.Problem ?? $"{context} slice {target} is not solved");
        }
    }

    private static SeikoException Invalid(string message) => LockText.Invalid(message);
}

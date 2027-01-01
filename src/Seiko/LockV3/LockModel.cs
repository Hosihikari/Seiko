namespace Seiko.LockV3;

// The full v3 lock document. It is immutable after validation; generation and
// replay use LockSlice for one platform and never write a slice back to disk.
public sealed class SeikoLock
{
    public const int CurrentSchemaVersion = 3;

    public int SchemaVersion { get; init; } = CurrentSchemaVersion;
    public LockTarget? Target { get; init; }
    public LockCoverage? Coverage { get; init; }
    public IReadOnlyList<string> Direct { get; init; } = [];
    public IReadOnlyList<LockedSei> Sei { get; init; } = [];

    public LockSlice Slice(string rid) => LockSliceBuilder.Slice(this, rid);

    public LockSlice Slice(ResolutionTarget target) => LockSliceBuilder.Slice(this, target);
}

public sealed class LockTarget
{
    public IReadOnlyList<string> Rids { get; init; } = [];
}

public sealed class LockCoverage
{
    public IReadOnlyList<string> Supported { get; init; } = [];
    public IReadOnlyList<string> Unsupported { get; init; } = [];
    public bool Other { get; init; }
}

public sealed class LockedSei
{
    public string Name { get; init; } = "";
    public string Version { get; init; } = "";
    public string Source { get; init; } = "";
    public IReadOnlyList<SeiDependency> Dependencies { get; init; } = [];
    public IReadOnlyList<SeiDependency> Prerequisites { get; init; } = [];
    public IReadOnlyList<SeiDependency> OptionalPeers { get; init; } = [];
    public IReadOnlyList<SeiDependency> Conflicts { get; init; } = [];
    public IReadOnlyList<LockedArtifact> Artifacts { get; init; } = [];
}

public sealed class LockedArtifact
{
    public string? Rid { get; init; }
    public string Sha256 { get; init; } = "";
    public int? Group { get; init; }
    public string? OriginPath { get; init; }
    public LockWhen? When { get; init; }
    public IReadOnlyList<SeiDependency> Dependencies { get; init; } = [];
    public IReadOnlyList<SeiDependency> Prerequisites { get; init; } = [];
    public IReadOnlyList<SeiDependency> OptionalPeers { get; init; } = [];
    public IReadOnlyList<SeiDependency> Conflicts { get; init; } = [];
}

public sealed class LockWhen
{
    public IReadOnlyList<string> Rids { get; init; } = [];
    public bool Other { get; init; }

    public bool IsEmpty => Rids.Count == 0 && !Other;
}

internal static class LockCondition
{
    // Step 3 and 4 of §5.5: the artifact's original rid condition and its
    // `when` condition both have to admit the target class. A class excluded
    // by the coverage table (`targetSolved` false) is not a solved platform,
    // so neither an omitted `when` nor an explicit condition activates there.
    public static bool Matches(
        LockedArtifact artifact,
        ResolutionTarget target,
        bool targetSolved = true
    )
    {
        if (!targetSolved)
        {
            return false;
        }

        if (
            artifact.Rid is not null
            && !string.Equals(artifact.Rid.Trim(), "*", StringComparison.Ordinal)
        )
        {
            if (target.IsOther)
            {
                return false;
            }

            if (!LockText.RidEquivalent(artifact.Rid, target.Rid))
            {
                return false;
            }
        }

        if (artifact.When is null)
        {
            return true;
        }

        if (target.IsOther)
        {
            return artifact.When.Other;
        }

        return artifact.When.Rids.Any(rid => LockText.RidEquivalent(rid, target.Rid));
    }
}

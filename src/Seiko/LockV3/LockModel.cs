namespace Seiko.LockV3;

// The full v3 lock document. It is deeply immutable after construction:
// nested values are init-only and every collection is a copied persistent
// read-only array. Generation and replay use LockSlice for one platform and
// never write a slice back to disk.
public sealed class SeikoLock
{
    public const int CurrentSchemaVersion = 3;

    private readonly IReadOnlyList<string> _direct = LockCollections.Empty<string>();
    private readonly IReadOnlyList<LockedSei> _sei = LockCollections.Empty<LockedSei>();

    public int SchemaVersion { get; init; } = CurrentSchemaVersion;
    public LockTarget? Target { get; init; }
    public LockCoverage? Coverage { get; init; }

    public IReadOnlyList<string> Direct
    {
        get => _direct;
        init => _direct = LockCollections.Freeze(value);
    }

    public IReadOnlyList<LockedSei> Sei
    {
        get => _sei;
        init => _sei = LockCollections.Freeze(value);
    }

    public LockSlice Slice(string rid) => LockSliceBuilder.Slice(this, rid);

    public LockSlice Slice(ResolutionTarget target) => LockSliceBuilder.Slice(this, target);
}

public sealed class LockTarget
{
    private readonly IReadOnlyList<string> _rids = LockCollections.Empty<string>();

    public IReadOnlyList<string> Rids
    {
        get => _rids;
        init => _rids = LockCollections.Freeze(value);
    }
}

public sealed class LockCoverage
{
    private readonly IReadOnlyList<string> _supported = LockCollections.Empty<string>();
    private readonly IReadOnlyList<string> _unsupported = LockCollections.Empty<string>();

    public IReadOnlyList<string> Supported
    {
        get => _supported;
        init => _supported = LockCollections.Freeze(value);
    }

    public IReadOnlyList<string> Unsupported
    {
        get => _unsupported;
        init => _unsupported = LockCollections.Freeze(value);
    }

    public bool Other { get; init; }
}

public sealed class LockedSei
{
    private readonly IReadOnlyList<SeiDependency> _dependencies =
        LockCollections.Empty<SeiDependency>();
    private readonly IReadOnlyList<SeiDependency> _prerequisites =
        LockCollections.Empty<SeiDependency>();
    private readonly IReadOnlyList<SeiDependency> _optionalPeers =
        LockCollections.Empty<SeiDependency>();
    private readonly IReadOnlyList<SeiDependency> _conflicts =
        LockCollections.Empty<SeiDependency>();
    private readonly IReadOnlyList<LockedArtifact> _artifacts =
        LockCollections.Empty<LockedArtifact>();

    public string Name { get; init; } = "";
    public string Version { get; init; } = "";
    public string Source { get; init; } = "";

    public IReadOnlyList<SeiDependency> Dependencies
    {
        get => _dependencies;
        init => _dependencies = LockCollections.Freeze(value);
    }

    public IReadOnlyList<SeiDependency> Prerequisites
    {
        get => _prerequisites;
        init => _prerequisites = LockCollections.Freeze(value);
    }

    public IReadOnlyList<SeiDependency> OptionalPeers
    {
        get => _optionalPeers;
        init => _optionalPeers = LockCollections.Freeze(value);
    }

    public IReadOnlyList<SeiDependency> Conflicts
    {
        get => _conflicts;
        init => _conflicts = LockCollections.Freeze(value);
    }

    public IReadOnlyList<LockedArtifact> Artifacts
    {
        get => _artifacts;
        init => _artifacts = LockCollections.Freeze(value);
    }
}

public sealed class LockedArtifact
{
    private readonly IReadOnlyList<SeiDependency> _dependencies =
        LockCollections.Empty<SeiDependency>();
    private readonly IReadOnlyList<SeiDependency> _prerequisites =
        LockCollections.Empty<SeiDependency>();
    private readonly IReadOnlyList<SeiDependency> _optionalPeers =
        LockCollections.Empty<SeiDependency>();
    private readonly IReadOnlyList<SeiDependency> _conflicts =
        LockCollections.Empty<SeiDependency>();

    public string? Rid { get; init; }
    public string Sha256 { get; init; } = "";
    public int? Group { get; init; }
    public string? OriginPath { get; init; }
    public LockWhen? When { get; init; }

    public IReadOnlyList<SeiDependency> Dependencies
    {
        get => _dependencies;
        init => _dependencies = LockCollections.Freeze(value);
    }

    public IReadOnlyList<SeiDependency> Prerequisites
    {
        get => _prerequisites;
        init => _prerequisites = LockCollections.Freeze(value);
    }

    public IReadOnlyList<SeiDependency> OptionalPeers
    {
        get => _optionalPeers;
        init => _optionalPeers = LockCollections.Freeze(value);
    }

    public IReadOnlyList<SeiDependency> Conflicts
    {
        get => _conflicts;
        init => _conflicts = LockCollections.Freeze(value);
    }
}

public sealed class LockWhen
{
    private readonly IReadOnlyList<string> _rids = LockCollections.Empty<string>();

    public IReadOnlyList<string> Rids
    {
        get => _rids;
        init => _rids = LockCollections.Freeze(value);
    }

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

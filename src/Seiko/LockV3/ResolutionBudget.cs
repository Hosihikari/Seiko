namespace Seiko.LockV3;

// Operation-wide limits for a multi-platform solve. Each platform keeps the
// existing single-platform search budget; this budget additionally bounds the
// cumulative work, metadata reads, discovered concrete RIDs and final lock
// size. Exhaustion is an operation failure, never an unsupported platform.
public sealed class ResolutionBudget
{
    public const long DefaultMaxDiscoveredRids = 256;
    public const long DefaultMaxMetadataReads = 10_000;
    public const long DefaultMaxMetadataBytes = 256L * 1024 * 1024;
    public const long DefaultMaxSearchWork = 20_000_000;
    public const long DefaultMaxLockNodes = 100_000;
    public const long DefaultMaxLockArtifacts = 500_000;

    public ResolutionBudget(
        long maxDiscoveredRids = DefaultMaxDiscoveredRids,
        long maxMetadataReads = DefaultMaxMetadataReads,
        long maxMetadataBytes = DefaultMaxMetadataBytes,
        long maxSearchWork = DefaultMaxSearchWork,
        long maxLockNodes = DefaultMaxLockNodes,
        long maxLockArtifacts = DefaultMaxLockArtifacts
    )
    {
        MaxDiscoveredRids = RequirePositive(maxDiscoveredRids, nameof(maxDiscoveredRids));
        MaxMetadataReads = RequirePositive(maxMetadataReads, nameof(maxMetadataReads));
        MaxMetadataBytes = RequirePositive(maxMetadataBytes, nameof(maxMetadataBytes));
        MaxSearchWork = RequirePositive(maxSearchWork, nameof(maxSearchWork));
        MaxLockNodes = RequirePositive(maxLockNodes, nameof(maxLockNodes));
        MaxLockArtifacts = RequirePositive(maxLockArtifacts, nameof(maxLockArtifacts));
    }

    public long MaxDiscoveredRids { get; }
    public long MaxMetadataReads { get; }
    public long MaxMetadataBytes { get; }
    public long MaxSearchWork { get; }
    public long MaxLockNodes { get; }
    public long MaxLockArtifacts { get; }

    public long DiscoveredRids { get; private set; }
    public long MetadataReads { get; private set; }
    public long MetadataBytes { get; private set; }
    public long SearchWork { get; private set; }
    public long LockNodes { get; private set; }
    public long LockArtifacts { get; private set; }

    public void Reset()
    {
        DiscoveredRids = 0;
        MetadataReads = 0;
        MetadataBytes = 0;
        SearchWork = 0;
        LockNodes = 0;
        LockArtifacts = 0;
    }

    internal void EnsureDiscoveredRids(int count)
    {
        DiscoveredRids = count;
        if (count > MaxDiscoveredRids)
        {
            throw Exceeded("discovered RIDs", count, MaxDiscoveredRids);
        }
    }

    internal void ConsumeMetadata(long bytes)
    {
        MetadataReads++;
        if (MetadataReads > MaxMetadataReads)
        {
            throw Exceeded("metadata reads", MetadataReads, MaxMetadataReads);
        }

        var next =
            bytes > 0 && MetadataBytes > long.MaxValue - bytes
                ? long.MaxValue
                : MetadataBytes + Math.Max(0, bytes);
        MetadataBytes = next;
        if (MetadataBytes > MaxMetadataBytes)
        {
            throw Exceeded("metadata bytes", MetadataBytes, MaxMetadataBytes);
        }
    }

    internal bool TryConsumeSearch()
    {
        SearchWork =
            SearchWork == long.MaxValue ? long.MaxValue : SearchWork + 1;
        if (SearchWork > MaxSearchWork)
        {
            throw Exceeded("search work", SearchWork, MaxSearchWork);
        }

        return true;
    }

    internal void EnsureLockSize(int nodes, int artifacts)
    {
        LockNodes = nodes;
        LockArtifacts = artifacts;
        if (nodes > MaxLockNodes)
        {
            throw Exceeded("lock nodes", nodes, MaxLockNodes);
        }

        if (artifacts > MaxLockArtifacts)
        {
            throw Exceeded("lock artifact variants", artifacts, MaxLockArtifacts);
        }
    }

    private static long RequirePositive(long value, string name)
    {
        if (value <= 0)
        {
            throw new ArgumentOutOfRangeException(name, value, "must be positive");
        }

        return value;
    }

    private static SeikoException Exceeded(string what, long used, long max) =>
        new($"resolution budget exceeded for {what} ({used} > {max})", "resolve");
}

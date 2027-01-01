namespace Seiko.LockV3;

// One command's immutable view of its sources and its cumulative operation
// budget. Current-platform probes, full-platform solves and pre-resolves share
// this object; it is initialized once when the command's sources are opened
// and never reset between phases.
internal sealed class ResolutionOperation
{
    private readonly Dictionary<ISeiSource, SharedMetadataSource> _baseWrappers =
        new(ReferenceEqualityComparer.Instance);
    private readonly Dictionary<ResolutionTarget, SharedMetadataSource> _originWrappers = new();
    private readonly HashSet<SharedMetadataSource> _ownedWrappers =
        new(ReferenceEqualityComparer.Instance);

    public ResolutionOperation(ResolutionBudget? budget = null)
    {
        Budget = budget ?? new ResolutionBudget();
        Budget.Reset();
        OriginFiles = new OriginFileCache(Budget);
    }

    public ResolutionBudget Budget { get; }

    public OriginFileCache OriginFiles { get; }

    public IReadOnlyList<ISeiSource> WrapAll(IEnumerable<ISeiSource> sources)
    {
        var wrapped = new List<ISeiSource>();
        foreach (var source in sources)
        {
            wrapped.Add(Wrap(source));
        }

        return wrapped;
    }

    public ISeiSource Wrap(ISeiSource source)
    {
        if (source is SharedMetadataSource shared && _ownedWrappers.Contains(shared))
        {
            return shared;
        }

        if (!_baseWrappers.TryGetValue(source, out var wrapper))
        {
            wrapper = new SharedMetadataSource(source, Budget);
            _baseWrappers[source] = wrapper;
            _ownedWrappers.Add(wrapper);
        }

        return wrapper;
    }

    public ISeiSource Origin(
        IReadOnlyList<OriginSpec> origins,
        string root,
        ResolutionTarget target,
        string? storeRoot,
        SeikoLock? existingLock = null
    )
    {
        if (!_originWrappers.TryGetValue(target, out var wrapper))
        {
            var origin = new OriginSource(
                origins,
                root,
                target,
                storeRoot,
                OriginFiles,
                existingLock
            );
            // Origin manifests are accounted for by OriginFiles; only the
            // per-target index cache belongs to this wrapper.
            wrapper = new SharedMetadataSource(origin, Budget, countMetadata: false);
            _originWrappers[target] = wrapper;
            _ownedWrappers.Add(wrapper);
        }

        return wrapper;
    }
}

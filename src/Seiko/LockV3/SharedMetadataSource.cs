using System.Text.Json;

namespace Seiko.LockV3;

// One operation's immutable view of a source. Each source/name is read at most
// once: a missing index is cached as null, while an exception from the
// underlying source is never cached as "not found".
internal sealed class SharedMetadataSource : ISeiSource, ISourceWrapper
{
    private readonly ISeiSource _inner;
    private readonly ResolutionBudget? _budget;
    private readonly Dictionary<string, SeiIndex?> _cache = new(StringComparer.Ordinal);

    public SharedMetadataSource(
        ISeiSource inner,
        ResolutionBudget? budget,
        bool countMetadata = true
    )
    {
        _inner = inner;
        _budget = budget;
        CountMetadata = countMetadata;
    }

    public bool CountMetadata { get; }

    public ISeiSource InnerSource => _inner;

    public string Id => _inner.Id;

    public IndexRoot Index => _inner.Index;

    public SeiCatalog? Catalog => _inner.Catalog;

    public SeiIndex? GetSei(string name)
    {
        if (_cache.TryGetValue(name, out var cached))
        {
            return cached;
        }

        var index = _inner.GetSei(name);
        if (_budget is not null && CountMetadata)
        {
            var bytes = 0L;
            if (index is not null)
            {
                try
                {
                    bytes = JsonSerializer
                        .SerializeToUtf8Bytes(index, SeikoJsonContext.Default.SeiIndex)
                        .Length;
                }
                catch (NotSupportedException)
                {
                    bytes = 0;
                }
            }

            _budget.ConsumeMetadata(bytes);
        }

        _cache[name] = index;
        return index;
    }

    public string ResolveArtifact(ArtifactLocation source) => _inner.ResolveArtifact(source);

    public Task DownloadAsync(
        string name,
        ArtifactLocation source,
        string directory,
        DownloadSession session,
        CancellationToken cancellationToken
    ) => _inner.DownloadAsync(name, source, directory, session, cancellationToken);

    internal IEnumerable<KeyValuePair<string, SeiIndex?>> CachedEntries => _cache;
}

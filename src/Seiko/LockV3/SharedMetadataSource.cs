using System.Text.Json;

namespace Seiko.LockV3;

// The answer of a probe read: the real metadata when present, or an indication
// that an offline HTTP cache had no answer (distinct from a recorded absence).
// `Unreadable` keeps the bare-token disambiguation's corrupt-cache wording.
internal readonly record struct OfflineProbeRead(
    SeiIndex? Index,
    bool CacheUnknown,
    bool Unreadable = false
);

// One operation's immutable view of a source. Each source/name is read at most
// once: a missing index is cached as null, while an exception from the
// underlying source is never cached as "not found".
internal sealed class SharedMetadataSource : ISeiSource, ISourceWrapper
{
    private readonly ISeiSource _inner;
    private readonly ResolutionBudget? _budget;
    private readonly Dictionary<string, SeiIndex?> _cache = new(StringComparer.Ordinal);

    // A probe read of an uncached HTTP name has no real answer to cache; it
    // is kept apart so a later formal read still reports the source's own
    // failure instead of accepting the probe's null.
    private readonly HashSet<string> _probeMissing = new(StringComparer.Ordinal);
    private readonly HashSet<string> _probeUnreadable = new(StringComparer.Ordinal);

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
        if (_cache.TryGetValue(name, out var cached) && !_probeMissing.Contains(name))
        {
            return cached;
        }

        var index = _inner.GetSei(name);
        Consume(index);
        _cache[name] = index;
        _probeMissing.Remove(name);
        _probeUnreadable.Remove(name);
        return index;
    }

    // Reuses the operation's immutable metadata cache and budget while letting
    // an offline HTTP cache miss answer as "unknown" instead of throwing. The
    // returned index is the real source's instance; callers that need probe
    // flags must clone it rather than mutate the shared value.
    internal OfflineProbeRead GetSeiForProbe(string name)
    {
        if (_inner is UnavailableSource unavailable)
        {
            // Keep the probe's null out of the shared cache: a later formal
            // read must still reach the source and raise its own error.
            return unavailable.ReadForOfflineProbe(name);
        }

        if (_cache.TryGetValue(name, out var cached))
        {
            if (cached is not null)
            {
                return new OfflineProbeRead(cached, false);
            }

            if (_probeMissing.Contains(name))
            {
                return new OfflineProbeRead(
                    null,
                    true,
                    _probeUnreadable.Contains(name)
                );
            }

            return new OfflineProbeRead(null, false);
        }

        if (_inner is HttpSource http)
        {
            var read = http.ReadForOfflineProbe(name);
            Consume(read.Index);
            _cache[name] = read.Index;
            if (read.CacheUnknown)
            {
                _probeMissing.Add(name);
                if (read.Unreadable)
                {
                    _probeUnreadable.Add(name);
                }
            }

            return read;
        }

        var index = _inner.GetSei(name);
        Consume(index);
        _cache[name] = index;
        return new OfflineProbeRead(index, false);
    }

    private void Consume(SeiIndex? index)
    {
        if (_budget is null || !CountMetadata)
        {
            return;
        }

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

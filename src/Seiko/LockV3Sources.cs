using Seiko.LockV3;

namespace Seiko;

// Opens the configured sources once for one lock/sync operation. Sources live
// across the current-platform probe and the full-platform re-solve so HTTP
// metadata is not read twice; origins are created per target by
// MultiPlatformResolver.
internal sealed class LockSourceSet : IDisposable
{
    private readonly List<ISeiSource> _baseSources;
    private readonly bool _ownsSources;
    private readonly ResolutionOperation _operation;
    private bool _disposed;

    private LockSourceSet(
        List<ISeiSource> baseSources,
        IReadOnlyList<OriginSpec> origins,
        string root,
        string storeRoot,
        bool ownsSources,
        ResolutionOperation operation
    )
    {
        _baseSources = baseSources;
        Origins = origins;
        Root = root;
        StoreRoot = storeRoot;
        _ownsSources = ownsSources;
        _operation = operation;
    }

    public IReadOnlyList<OriginSpec> Origins { get; }
    public string Root { get; }
    public string StoreRoot { get; }

    public static LockSourceSet Open(
        SeikoConfig config,
        string root,
        string? proxy,
        DownloadSession session,
        string storePath,
        bool offline,
        bool forbidRemoteMetadata,
        SourceScope? preloaded = null
    )
    {
        if (preloaded is not null)
        {
            var operation = preloaded.Operation ?? new ResolutionOperation();
            var reused = new List<ISeiSource>();
            foreach (var source in preloaded.Sources.Where(source => !SourceInterop.IsOrigin(source)))
            {
                // Use the same operation-wide metadata view the pre-check read
                // from; the remote-cache ban wraps it so a cached remote answer
                // still cannot satisfy an offline lock write.
                var shared = operation.Wrap(source);
                reused.Add(
                    forbidRemoteMetadata && SourceInterop.IsHttp(source)
                        ? new NoRemoteMetadataSource(shared)
                        : shared
                );
            }

            return new LockSourceSet(
                reused,
                config.Origin.ToList(),
                root,
                storePath,
                ownsSources: false,
                operation
            );
        }

        var sources = new List<ISeiSource>(config.Sources.Count);
        try
        {
            foreach (var source in config.Sources)
            {
                var built = SeikoClient.CreateSource(
                    source,
                    root,
                    proxy,
                    session,
                    storePath,
                    offline
                );
                if (forbidRemoteMetadata && SourceUrls.IsHttp(source.Index))
                {
                    built = new NoRemoteMetadataSource(built);
                }

                sources.Add(built);
            }
        }
        catch
        {
            foreach (var source in sources)
            {
                (source as IDisposable)?.Dispose();
            }

            throw;
        }

        return new LockSourceSet(
            sources,
            config.Origin.ToList(),
            root,
            storePath,
            ownsSources: true,
            new ResolutionOperation()
        );
    }

    public MultiPlatformResolver NewResolver(ResolutionBudget? budget = null) =>
        budget is null
            ? new(_baseSources, Origins, Root, StoreRoot, _operation)
            : new(_baseSources, Origins, Root, StoreRoot, budget);

    public void Dispose()
    {
        if (_disposed)
        {
            return;
        }

        _disposed = true;
        if (!_ownsSources)
        {
            return;
        }

        foreach (var source in _baseSources)
        {
            (source as IDisposable)?.Dispose();
        }
    }

    private sealed class NoRemoteMetadataSource : ISeiSource, ISourceWrapper, IDisposable
    {
        private readonly ISeiSource _inner;

        public NoRemoteMetadataSource(ISeiSource inner)
        {
            _inner = inner;
        }

        public string Id => _inner.Id;
        public ISeiSource InnerSource => _inner;
        public IndexRoot Index => _inner.Index;
        public SeiCatalog? Catalog => _inner.Catalog;

        public SeiIndex? GetSei(string name)
        {
            SeiIndex? index;
            try
            {
                index = _inner.GetSei(name);
            }
            catch (SeikoException ex) when (ex.Code is "source" or "io")
            {
                throw new SeikoException(
                    $"offline: lock update cannot use remote cached metadata from source '{Id}' ({ex.Message})",
                    "source",
                    ex
                )
                {
                    Hint = "run the command once online, or configure only local sources and origin files",
                    HintKey = "hint.offline-lock-local",
                };
            }

            // Any read of a configured remote source needs its cached
            // metadata to answer, even when the answer is a recorded absence.
            throw new SeikoException(
                $"offline: lock update cannot use remote metadata from source '{Id}' for {name}; only local sources and origin files are allowed while offline",
                "source"
            )
            {
                Hint = "run the command once online, or configure only local sources and origin files",
                HintKey = "hint.offline-lock-local",
            };
        }

        public string ResolveArtifact(ArtifactLocation source) =>
            _inner.ResolveArtifact(source);

        public Task DownloadAsync(
            string name,
            ArtifactLocation source,
            string directory,
            DownloadSession session,
            CancellationToken cancellationToken
        ) => _inner.DownloadAsync(name, source, directory, session, cancellationToken);

        public void Dispose() => (_inner as IDisposable)?.Dispose();
    }
}

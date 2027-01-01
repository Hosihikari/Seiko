namespace Seiko;

// A configured source whose index could not be opened for an offline probe.
// It keeps its configured position and reports its stored failure only when
// the solve or a required source check actually reads it; an untouched source
// must not block a pure-local write.
internal sealed class UnavailableSource : ISeiSource
{
    public UnavailableSource(SourceConfig config, SeikoException failure)
    {
        Id = config.Id;
        IsHttp = SourceUrls.IsHttp(config.Index);
        Failure = failure;
    }

    public string Id { get; }
    public bool IsHttp { get; }
    public SeikoException Failure { get; }
    public bool Touched { get; private set; }
    public IndexRoot Index => new();
    public SeiCatalog? Catalog => null;

    public SeiIndex? GetSei(string name)
    {
        Touched = true;
        throw Failure;
    }

    // Offline probes keep walking the rest of the graph to collect every gap
    // and failure; a real read must not mistake the unavailable source for an
    // absent package.
    internal LockV3.OfflineProbeRead ReadForOfflineProbe(string name)
    {
        Touched = true;
        return new LockV3.OfflineProbeRead(null, false);
    }

    public string ResolveArtifact(ArtifactLocation source) => source.Url;

    public Task DownloadAsync(
        string name,
        ArtifactLocation source,
        string directory,
        DownloadSession session,
        CancellationToken cancellationToken
    )
    {
        Touched = true;
        return Task.CompletedTask;
    }

    public static SeikoException Convert(SourceConfig source, Exception ex) =>
        ex as SeikoException
        ?? new SeikoException(
            $"source '{source.Id}': invalid index ({ex.Message})",
            "source",
            ex
        );

    public static IReadOnlyList<SeikoException> TouchedFailures(
        IEnumerable<ISeiSource> sources
    )
    {
        var failures = new List<SeikoException>();
        var seen = new HashSet<UnavailableSource>(ReferenceEqualityComparer.Instance);
        foreach (var source in sources)
        {
            if (
                SourceInterop.Unwrap(source) is UnavailableSource { Touched: true } unavailable
                && seen.Add(unavailable)
            )
            {
                failures.Add(unavailable.Failure);
            }
        }

        return failures;
    }
}

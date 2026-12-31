using System.Text.Json;
using Seiko.LockV3;

namespace Seiko;

// Immutable per-operation cache of local origin manifests, sizes and digests.
// Every RID uses its own selector context, but the bytes behind an origin path
// are read and hashed once for the whole multi-platform operation.
internal sealed class OriginFileCache
{
    private readonly Dictionary<string, OriginSource.ManifestHeader?> _headers = new(
        StringComparer.Ordinal
    );
    private readonly Dictionary<string, string> _digests = new(StringComparer.Ordinal);
    private readonly Dictionary<string, long> _sizes = new(StringComparer.Ordinal);
    private readonly ResolutionBudget? _budget;

    // Lets a test observe the operation's caches instead of timing file
    // reads; the shared cache keeps each file's reads at most once per
    // operation.
    internal static AsyncLocal<Action<OriginFileCache>?> CreatedForTests { get; } = new();

    public OriginFileCache(ResolutionBudget? budget = null)
    {
        _budget = budget;
        CreatedForTests.Value?.Invoke(this);
    }

    public long ManifestReads { get; private set; }
    public long DigestReads { get; private set; }

    public OriginSource.ManifestHeader? Header(string path)
    {
        if (_headers.TryGetValue(path, out var cached))
        {
            return cached;
        }

        var header = OriginSource.ReadManifestHeader(path);
        ManifestReads++;
        var bytes = 0L;
        if (header?.Manifest is { } manifest)
        {
            try
            {
                bytes = JsonSerializer
                    .SerializeToUtf8Bytes(manifest, SeikoJsonContext.Default.SeiManifest)
                    .Length;
            }
            catch (NotSupportedException)
            {
                bytes = 0;
            }
        }

        _budget?.ConsumeMetadata(bytes);
        _headers[path] = header;
        return header;
    }

    public string Digest(string path)
    {
        if (_digests.TryGetValue(path, out var cached))
        {
            return cached;
        }

        var digest = Hashing.Sha256File(path);
        DigestReads++;
        _digests[path] = digest;
        return digest;
    }

    public long Size(string path)
    {
        if (_sizes.TryGetValue(path, out var cached))
        {
            return cached;
        }

        var size = new FileInfo(path).Length;
        _sizes[path] = size;
        return size;
    }
}

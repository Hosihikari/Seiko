using System.Text.Json;

namespace Seiko;

public sealed class LocalSource : ISeiSource
{
    public SourceConfig Config { get; }
    public string Id => Config.Id;
    public string IndexPath { get; }
    public string BaseDirectory { get; }
    public IndexRoot Index { get; }
    private SeiCatalog? _catalog;

    public LocalSource(SourceConfig config, string root)
    {
        Config = config;
        IndexPath = ResolvePath(config.Index, root);
        BaseDirectory = Path.GetDirectoryName(IndexPath) ?? root;

        if (!File.Exists(IndexPath))
        {
            throw SeikoException.FromParts(
                $"source '{config.Id}': index not found: {config.Index}",
                $"source '{config.Id}': index not found: {DisplayPath(config.Index, IndexPath)}",
                "source"
            );
        }

        Index = JsonSerializer.Deserialize(
            File.ReadAllBytes(IndexPath),
            SeikoJsonContext.Default.IndexRoot
        ) ?? throw new SeikoException($"source '{config.Id}': invalid index", "source");

        if (Index.SchemaVersion != IndexRoot.CurrentSchemaVersion)
        {
            throw new SeikoException(
                $"source '{config.Id}': unsupported index schemaVersion {Index.SchemaVersion}",
                "source"
            );
        }
    }

    public SeiIndex? GetSei(string name)
    {
        if (!SeiName.IsValid(name))
        {
            throw new SeikoException($"source '{Config.Id}': invalid sei name '{name}'", "source");
        }

        var path = Path.Combine(BaseDirectory, "sei", name + ".json");
        if (!File.Exists(path))
        {
            return null;
        }

        SeiIndex? sei;
        try
        {
            sei = JsonSerializer.Deserialize(
                File.ReadAllBytes(path),
                SeikoJsonContext.Default.SeiIndex
            );
        }
        catch (JsonException ex)
        {
            // Normalized here, at the file boundary: callers only ever deal
            // with SeikoException, and the source and name stay in the text.
            throw new SeikoException(
                $"source '{Config.Id}': invalid sei index for {name} ({ex.Message})",
                "source",
                ex
            );
        }

        if (sei is null)
        {
            throw new SeikoException(
                $"source '{Config.Id}': invalid sei index for {name}",
                "source"
            );
        }

        if (sei.SchemaVersion != SeiIndex.CurrentSchemaVersion)
        {
            throw new SeikoException(
                $"source '{Config.Id}': unsupported sei schemaVersion {sei.SchemaVersion} for {name}",
                "source"
            );
        }

        if (!string.Equals(sei.Name, name, StringComparison.Ordinal))
        {
            throw new SeikoException(
                $"source '{Config.Id}': sei file for {name} declares name '{sei.Name}'",
                "source"
            );
        }

        return IndexOverlay.Apply(sei);
    }

    // A local index may or may not ship a catalog; read it once, lazily.
    public SeiCatalog? Catalog =>
        _catalog ??= CatalogFile.TryRead(Path.Combine(BaseDirectory, CatalogFile.FileName));

    public string ResolveArtifact(ArtifactLocation source) => ResolveArtifactPath(source);

    public async Task DownloadAsync(
        string name,
        ArtifactLocation source,
        string directory,
        DownloadSession session,
        CancellationToken cancellationToken
    )
    {
        var sourcePath = ResolveArtifactPath(source);
        var destination = Path.Combine(directory, "artifact");
        var statePath = Path.Combine(directory, "meta.json");
        var sourceInfo = new FileInfo(sourcePath);
        var size = sourceInfo.Length;
        if (size > ArchiveLimits.MaxTotalBytes)
        {
            throw new SeikoException(
                $"artifact is larger than the {ArchiveLimits.MaxTotalBytes}-byte limit",
                "checksum"
            );
        }

        if (source.Size > 0 && size != source.Size)
        {
            throw new SeikoException(
                $"size mismatch for {name}: expected {source.Size}, got {size}",
                "checksum"
            );
        }

        var lastModified = sourceInfo.LastWriteTimeUtc.ToString("R");
        var state = PartialArtifactStateFile.Read(statePath);
        var urlHash = Hashing.Sha256Bytes(System.Text.Encoding.UTF8.GetBytes(sourcePath));
        var reusable =
            state is not null
            && state.SchemaVersion == 2
            && string.Equals(state.UrlHash, urlHash, StringComparison.Ordinal)
            && state.Size == size
            && string.Equals(state.LastModified, lastModified, StringComparison.Ordinal);
        if (!reusable)
        {
            PartialArtifactStateFile.ClearDirectory(directory);
            state = null;
        }

        state ??= new PartialArtifactState
        {
            UrlHash = urlHash,
            Size = size,
            LastModified = lastModified,
            SegmentCount = 1,
            SegmentSize = size,
        };
        PartialArtifactStateFile.Write(statePath, state);
        var have = File.Exists(destination) ? new FileInfo(destination).Length : 0;
        if (have > size)
        {
            have = 0;
        }

        session.Log?.Invoke($"{name}: copying {sourcePath} ({size} bytes)");
        session.ReportDownloading(name, have, size);
        await using var input = new FileStream(
            sourcePath,
            FileMode.Open,
            FileAccess.Read,
            FileShare.Read,
            bufferSize: 81920,
            useAsync: true
        );
        input.Position = have;
        await using var output = new FileStream(
            destination,
            FileMode.OpenOrCreate,
            FileAccess.Write,
            FileShare.None,
            bufferSize: 81920,
            useAsync: true
        );
        output.SetLength(have);
        output.Position = have;
        var buffer = new byte[81920];
        while (true)
        {
            var read = await input.ReadAsync(buffer, cancellationToken).ConfigureAwait(false);
            if (read == 0)
            {
                break;
            }

            await output
                .WriteAsync(buffer.AsMemory(0, read), cancellationToken)
                .ConfigureAwait(false);
            have += read;
            if (have > ArchiveLimits.MaxTotalBytes)
            {
                throw new SeikoException(
                    $"artifact is larger than the {ArchiveLimits.MaxTotalBytes}-byte limit",
                    "checksum"
                );
            }

            session.ReportDownloading(name, have, size);
        }
    }

    public string ResolveArtifactPath(ArtifactLocation source)
    {
        if (
            Uri.TryCreate(source.Url, UriKind.Absolute, out var remote)
            && (remote.Scheme == Uri.UriSchemeHttp || remote.Scheme == Uri.UriSchemeHttps)
        )
        {
            throw new SeikoException(
                $"source '{Config.Id}': http artifacts are not supported in this slice: {source.Url}",
                "source"
            );
        }

        if (source.Url.StartsWith("file:", StringComparison.OrdinalIgnoreCase))
        {
            return new Uri(source.Url).LocalPath;
        }

        return Path.GetFullPath(Path.Combine(BaseDirectory, source.Url));
    }

    internal static string DisplayPath(string configured, string resolved)
    {
        var redacted = Urls.RedactAddress(configured);
        return string.Equals(redacted, configured.Trim(), StringComparison.Ordinal)
            ? resolved
            : redacted;
    }

    internal static string ResolvePath(string value, string root)
    {
        var path =
            value.StartsWith("file:", StringComparison.OrdinalIgnoreCase) ? new Uri(value).LocalPath
            : Path.IsPathRooted(value) ? value
            : Path.GetFullPath(Path.Combine(root, value));

        // A source may name its directory (design §7); the index file inside
        // it is then implied. A configured file path keeps working unchanged.
        if (
            Directory.Exists(path)
            || path.EndsWith(Path.DirectorySeparatorChar)
            || path.EndsWith(Path.AltDirectorySeparatorChar)
        )
        {
            return Path.GetFullPath(Path.Combine(path, IndexRoot.FileName));
        }

        return path;
    }
}

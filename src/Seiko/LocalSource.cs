namespace Seiko;

public sealed class LocalSource : ISeiSource
{
    public SourceConfig Config { get; }
    public string Id => Config.Id;
    public string IndexPath { get; }
    public string BaseDirectory { get; }
    public IndexRoot Index { get; }
    private SeiCatalog? _catalog;

    // Lets a test count real local metadata file reads across an operation's
    // precheck and formal phases.
    internal static AsyncLocal<Action<string>?> ReadForTests { get; } = new();

    public LocalSource(SourceConfig config, string root)
    {
        Config = config;
        IndexPath = ResolvePath(config.Index, root);
        BaseDirectory = Path.GetDirectoryName(IndexPath) ?? root;

        if (!File.Exists(IndexPath))
        {
            throw new SeikoException(
                $"source '{config.Id}': index not found: {IndexPath}",
                "source"
            );
        }

        if (
            !IndexDocument.TryParseRoot(
                File.ReadAllBytes(IndexPath),
                out var index,
                out var problem
            )
        )
        {
            throw new SeikoException($"source '{config.Id}': invalid index: {problem}", "source");
        }

        Index = index!;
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

        ReadForTests.Value?.Invoke(name);
        if (!IndexDocument.TryParseSei(File.ReadAllBytes(path), out var sei, out var problem))
        {
            throw new SeikoException(
                $"source '{Config.Id}': invalid sei index for {name}: {problem}",
                "source"
            );
        }

        if (!string.Equals(sei!.Name, name, StringComparison.Ordinal))
        {
            throw new SeikoException(
                $"source '{Config.Id}': invalid sei index for {name}: sei file declares name '{sei.Name}'",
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
        if (!sourceInfo.Exists)
        {
            throw new SeikoException(
                $"{name}: local artifact not found: {sourcePath}",
                "source"
            );
        }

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

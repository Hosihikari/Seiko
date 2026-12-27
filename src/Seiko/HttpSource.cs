using System.Net;
using System.Net.Http.Headers;
using System.Text.Json;

namespace Seiko;

public sealed class HttpSource : ISeiSource, IDisposable
{
    private const int MaxAttempts = 4;
    private const int MaxSegments = 4;
    private const long MaxMetadataBytes = 32L << 20;
    private static readonly TimeSpan ConnectTimeout = TimeSpan.FromSeconds(15);
    private static readonly TimeSpan DefaultIdleTimeout = TimeSpan.FromSeconds(30);
    private static TimeSpan IdleTimeout => IdleTimeoutOverride ?? DefaultIdleTimeout;

    // Readable by tests; production keeps the default. Ambient per execution
    // context so parallel tests cannot change each other's timeout.
    private static readonly AsyncLocal<TimeSpan?> s_idleTimeoutOverrideValue = new();
    internal static TimeSpan? IdleTimeoutOverride
    {
        get => s_idleTimeoutOverrideValue.Value;
        set => s_idleTimeoutOverrideValue.Value = value;
    }

    private readonly HttpClient _client = null!;
    private readonly Uri _baseUri = null!;
    private readonly Uri _indexUri = null!;
    private readonly HashSet<string> _tokenHosts;
    private readonly DownloadSession _session;
    private readonly Dictionary<string, SeiIndex?> _cache = new(StringComparer.Ordinal);
    private readonly HashSet<string> _unknown = new(StringComparer.Ordinal);
    private readonly string? _metadataRoot;
    private readonly bool _offline;
    private readonly bool _ownsSession;

    // In an offline probe a missing name is an answer rather than a failure:
    // the caller collects it and decides. See OfflineMetadata.Verify.
    internal bool OfflineProbe { get; private set; }
    private SeiCatalog? _catalog;

    public string Id { get; }
    public IndexRoot Index { get; }

    public void Dispose()
    {
        // A constructor exception can reach here before the client exists.
        _client?.Dispose();
        if (_ownsSession)
        {
            _session.Dispose();
        }
    }

    // The name had no cached answer: it is unknown, not absent. A recorded 404
    // stays `false`, because the cache does hold that answer.
    internal bool IsCacheUnknown(string name) => _unknown.Contains(name);

    public HttpSource(
        SourceConfig config,
        string? proxy,
        DownloadSession session,
        string? metadataRoot = null,
        bool offline = false
    )
        : this(config, proxy, session, metadataRoot, offline, handler: null) { }

    // A probe source: offline, and a missing name is an answer instead of a
    // failure. The root index is not required, since only names are read. The
    // probe creates its own session and disposes it with itself.
    internal HttpSource(SourceConfig config, string? metadataRoot)
        : this(
            config,
            null,
            new DownloadSession(1, CancellationToken.None),
            metadataRoot,
            offline: true,
            handler: null,
            ownsSession: true
        )
    {
        OfflineProbe = true;
    }

    // The handler seam lets tests observe which requests carry credentials
    // without a real TLS endpoint.
    internal HttpSource(
        SourceConfig config,
        string? proxy,
        DownloadSession session,
        string? metadataRoot,
        bool offline,
        HttpMessageHandler? handler,
        bool ownsSession = false
    )
    {
        Id = config.Id;
        _session = session;
        _metadataRoot = metadataRoot;
        _offline = offline;
        // Set before anything can fail: the instance is gone on a constructor
        // exception, so only Dispose can release what was handed in.
        _ownsSession = ownsSession;
        try
        {
            var locations = SourceUrls.HttpLocations(config);
            _client = handler is null
                ? CreateClient(proxy)
                : new HttpClient(handler) { Timeout = Timeout.InfiniteTimeSpan };
            _tokenHosts = new HashSet<string>(
                config.TokenHosts ?? [],
                StringComparer.OrdinalIgnoreCase
            );
            var selected = SelectLocation(locations);
            _indexUri = selected.Location;
            _baseUri = new Uri(_indexUri, ".");
            Index = selected.Index;
        }
        catch
        {
            // The instance never reaches the caller, so nothing else can
            // release what it already took.
            Dispose();
            throw;
        }
    }

    private static HttpClient CreateClient(string? proxy)
    {
        var handler = new SocketsHttpHandler
        {
            ConnectTimeout = ConnectTimeout,
            AutomaticDecompression = DecompressionMethods.GZip | DecompressionMethods.Deflate,
        };
        if (!string.IsNullOrWhiteSpace(proxy))
        {
            handler.Proxy = new WebProxy(proxy);
            handler.UseProxy = true;
        }

        return new HttpClient(handler) { Timeout = Timeout.InfiniteTimeSpan };
    }

    public SeiIndex? GetSei(string name) => GetSeiAsync(name).GetAwaiter().GetResult();

    private async Task<SeiIndex?> GetSeiAsync(string name)
    {
        if (!SeiName.IsValid(name))
        {
            throw new SeikoException($"source '{Id}': invalid sei name '{name}'", "source");
        }

        if (_cache.TryGetValue(name, out var cached))
        {
            return cached;
        }

        var uri = new Uri(_baseUri, $"sei/{name}.json");
        var cachePath = _metadataRoot is null
            ? null
            : MetadataCache.PathFor(_metadataRoot, uri.AbsoluteUri);
        if (_offline)
        {
            if (cachePath is not null && MetadataCache.IsMissing(cachePath))
            {
                _cache[name] = null;
                return null;
            }

            var stored = cachePath is null
                ? null
                : MetadataCache.TryRead(cachePath, SeikoJsonContext.Default.SeiIndex);
            if (stored is null)
            {
                if (OfflineProbe)
                {
                    // The probe must keep this apart from "the source does not
                    // have the name": the real offline run throws here instead
                    // of moving on to a later source.
                    _unknown.Add(name);
                    _cache[name] = null;
                    return null;
                }

                throw new SeikoException(
                    $"offline: metadata for {name} is not cached (source '{Id}')",
                    "source"
                );
            }

            ValidateSei(stored, name);
            _cache[name] = stored;
            return stored;
        }

        await _session.HttpSlots.WaitAsync(_session.CancellationToken).ConfigureAwait(false);
        try
        {
            var (status, bytes) = await SendReadBodyWithRetryAsync(
                    () => NewRequest(HttpMethod.Get, uri),
                    "source",
                    $"GET {SafeUri(uri)}",
                    _session.CancellationToken
                )
                .ConfigureAwait(false);

            if (status == HttpStatusCode.NotFound)
            {
                _cache[name] = null;
                if (cachePath is not null)
                {
                    try
                    {
                        MetadataCache.WriteMissing(cachePath);
                    }
                    catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
                    {
                        // A cache miss only costs an offline failure later.
                    }
                }

                return null;
            }

            if ((int)status is < 200 or > 299)
            {
                throw SeikoException.FromParts(
                    $"source '{Id}': HTTP {(int)status} for {uri.OriginalString}",
                    $"source '{Id}': HTTP {(int)status} for {SafeUri(uri)}",
                    "source"
                );
            }

            SeiIndex? sei;
            try
            {
                sei = JsonSerializer.Deserialize(bytes, SeikoJsonContext.Default.SeiIndex);
            }
            catch (JsonException ex)
            {
                // Normalized at the response boundary, so callers only ever
                // see SeikoException and the source and name stay in the text.
                throw new SeikoException(
                    $"source '{Id}': invalid sei index for {name} ({ex.Message})",
                    "source",
                    ex
                );
            }

            if (sei is null)
            {
                throw new SeikoException($"source '{Id}': invalid sei index for {name}", "source");
            }

            ValidateSei(sei, name);
            if (cachePath is not null)
            {
                try
                {
                    MetadataCache.Write(cachePath, sei, SeikoJsonContext.Default.SeiIndex);
                    MetadataCache.ClearMissing(cachePath);
                }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
                {
                    // A cache miss only costs an offline failure later.
                }
            }

            _cache[name] = sei;
            return sei;
        }
        finally
        {
            _session.HttpSlots.Release();
        }
    }

    private void ValidateSei(SeiIndex sei, string name)
    {
        if (
            sei.SchemaVersion != SeiIndex.CurrentSchemaVersion
            || !string.Equals(sei.Name, name, StringComparison.Ordinal)
        )
        {
            throw new SeikoException($"source '{Id}': invalid sei index for {name}", "source");
        }

        // The overlay is merged once on read; the cached copy keeps the raw
        // document so a later overlay rule change does not need a refetch.
        IndexOverlay.Apply(sei);
    }

    public string ResolveArtifact(ArtifactLocation source) =>
        new Uri(_baseUri, source.Url).AbsoluteUri;

    public async Task DownloadAsync(
        string name,
        ArtifactLocation artifact,
        string directory,
        DownloadSession session,
        CancellationToken cancellationToken
    )
    {
        var uri = ResolveArtifact(artifact);
        var statePath = Path.Combine(directory, "meta.json");
        var artifactPath = Path.Combine(directory, "artifact");
        var remote = await GetRemoteInfoAsync(uri, artifact, session, cancellationToken)
            .ConfigureAwait(false);
        var size = artifact.Size > 0 ? artifact.Size : remote.Size;
        if (size > ArchiveLimits.MaxTotalBytes)
        {
            throw new SeikoException(
                $"artifact is larger than the {ArchiveLimits.MaxTotalBytes}-byte limit",
                "download"
            );
        }

        var useChunks = size > session.ChunkThreshold && remote.AcceptRanges;
        var segmentCount = useChunks ? MaxSegments : 1;
        var segmentSize = size > 0 ? (size + segmentCount - 1) / segmentCount : 0;

        var state = PartialArtifactStateFile.Read(statePath);
        var urlHash = Hashing.Sha256Bytes(System.Text.Encoding.UTF8.GetBytes(uri));
        // Unknown total length cannot be resumed safely: there is no Range
        // end to validate and a retried GET would append a full body to the
        // existing prefix. Discard the partial state instead.
        var reusable =
            state is not null
            && state.SchemaVersion == 2
            && string.Equals(state.UrlHash, urlHash, StringComparison.Ordinal)
            && state.Size == size
            && size > 0
            && state.SegmentCount == segmentCount
            && state.SegmentSize == segmentSize
            && string.Equals(state.ETag, remote.ETag, StringComparison.Ordinal)
            && string.Equals(state.LastModified, remote.LastModified, StringComparison.Ordinal)
            && PartialArtifactStateFile.HasValidator(state);

        if (!reusable)
        {
            PartialArtifactStateFile.ClearDirectory(directory);
            state = null;
        }

        state ??= new PartialArtifactState
        {
            UrlHash = urlHash,
            Size = size,
            ETag = remote.ETag,
            LastModified = remote.LastModified,
            SegmentCount = segmentCount,
            SegmentSize = segmentSize,
        };
        PartialArtifactStateFile.Write(statePath, state);
        session.Log?.Invoke(
            $"{name}: downloading {SafeUri(new Uri(uri))} ({size} bytes, {state.SegmentCount} segment(s))"
        );

        long downloaded = 0;
        for (var i = 0; i < state.SegmentCount; i++)
        {
            var segmentPath = Path.Combine(directory, $"seg-{i}");
            if (File.Exists(segmentPath))
            {
                downloaded += new FileInfo(segmentPath).Length;
            }
        }

        session.ReportDownloading(name, downloaded, size);
        void OnRead(long bytes)
        {
            var current = Interlocked.Add(ref downloaded, bytes);
            session.ReportDownloading(name, current, size);
        }

        var segments = new Task[state.SegmentCount];
        for (var i = 0; i < segments.Length; i++)
        {
            var index = i;
            segments[i] = DownloadSegmentAsync(
                uri,
                state,
                index,
                directory,
                session,
                OnRead,
                cancellationToken
            );
        }

        await Task.WhenAll(segments).ConfigureAwait(false);
        await AssembleAsync(state, directory, artifactPath, cancellationToken)
            .ConfigureAwait(false);
    }

    private async Task<RemoteInfo> GetRemoteInfoAsync(
        string uri,
        ArtifactLocation artifact,
        DownloadSession session,
        CancellationToken cancellationToken
    )
    {
        await session.HttpSlots.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            using var response = await SendWithRetryAsync(
                    () => NewRequest(HttpMethod.Head, new Uri(uri)),
                    "download",
                    $"HEAD {SafeUri(new Uri(uri))}",
                    cancellationToken
                )
                .ConfigureAwait(false);

            if (response.StatusCode == HttpStatusCode.NotFound)
            {
                throw SeikoException.FromParts(
                    $"artifact not found: {uri}",
                    $"artifact not found: {SafeUri(new Uri(uri))}",
                    "download"
                );
            }

            if (!response.IsSuccessStatusCode)
            {
                return new RemoteInfo(0, false, null, null);
            }

            var acceptsRanges = response.Headers.AcceptRanges.Any(value =>
                string.Equals(value, "bytes", StringComparison.OrdinalIgnoreCase)
            );
            var size = response.Content.Headers.ContentLength ?? 0;
            if (artifact.Size > 0)
            {
                size = artifact.Size;
            }

            return new RemoteInfo(
                size,
                acceptsRanges,
                response.Headers.ETag?.ToString(),
                response.Content.Headers.LastModified?.ToString("R")
            );
        }
        finally
        {
            session.HttpSlots.Release();
        }
    }

    private async Task DownloadSegmentAsync(
        string uri,
        PartialArtifactState state,
        int index,
        string directory,
        DownloadSession session,
        Action<long> onRead,
        CancellationToken cancellationToken
    )
    {
        var segmentPath = Path.Combine(directory, $"seg-{index}");
        var start = index * state.SegmentSize;
        var hasRange = state.Size > 0;
        var end = hasRange ? Math.Min(start + state.SegmentSize - 1, state.Size - 1) : -1;
        var expectedLength = end >= 0 ? end - start + 1 : -1;
        var maxBytes = expectedLength >= 0 ? expectedLength : ArchiveLimits.MaxTotalBytes;

        var have = File.Exists(segmentPath) ? new FileInfo(segmentPath).Length : 0;
        if (expectedLength >= 0 && have == expectedLength)
        {
            return;
        }

        if (have > maxBytes)
        {
            File.Delete(segmentPath);
            have = 0;
        }

        // A segment download has one retry budget shared by the request, the
        // response status and the body/length check. Mixing 503 responses and
        // short bodies therefore still makes at most MaxAttempts requests.
        var currentHave = 0L;
        var currentUsesRange = false;
        try
        {
            await session.HttpSlots.WaitAsync(cancellationToken).ConfigureAwait(false);
            try
            {
                var (response, _) = await SendWithRetryCoreAsync(
                        () =>
                        {
                            cancellationToken.ThrowIfCancellationRequested();
                            currentHave = File.Exists(segmentPath)
                                ? new FileInfo(segmentPath).Length
                                : 0;
                            if (end < 0 && currentHave > 0)
                            {
                                // Without a known total length we cannot issue
                                // a Range request, so a retry must restart the
                                // segment rather than append a full body to an
                                // existing prefix.
                                File.Delete(segmentPath);
                                onRead(-currentHave);
                                currentHave = 0;
                            }

                            if (currentHave > maxBytes)
                            {
                                File.Delete(segmentPath);
                                currentHave = 0;
                            }

                            currentUsesRange =
                                end >= 0 && (state.SegmentCount > 1 || currentHave > 0);
                            return CreateRangeRequest(
                                uri,
                                state,
                                start,
                                end,
                                currentHave,
                                currentUsesRange
                            );
                        },
                        "download",
                        $"GET {SafeUri(new Uri(uri))} [{index}]",
                        async (response, token) =>
                        {
                            if (
                                response.StatusCode == HttpStatusCode.RequestedRangeNotSatisfiable
                                && expectedLength >= 0
                                && currentHave == expectedLength
                            )
                            {
                                return Array.Empty<byte>();
                            }

                            if (!response.IsSuccessStatusCode)
                            {
                                throw SeikoException.FromParts(
                                    $"HTTP {(int)response.StatusCode} for {uri}",
                                    $"HTTP {(int)response.StatusCode} for {SafeUri(new Uri(uri))}",
                                    "download",
                                    requestRetriesExhausted: true
                                );
                            }

                            if (
                                currentUsesRange
                                && response.StatusCode != HttpStatusCode.PartialContent
                            )
                            {
                                if (
                                    state.SegmentCount == 1
                                    && currentHave > 0
                                    && response.StatusCode == HttpStatusCode.OK
                                )
                                {
                                    File.Delete(segmentPath);
                                }

                                throw SeikoException.FromParts(
                                    $"server did not honor Range for {uri} (HTTP {(int)response.StatusCode})",
                                    $"server did not honor Range for {SafeUri(new Uri(uri))} (HTTP {(int)response.StatusCode})",
                                    "download"
                                );
                            }

                            await AppendBodyAsync(
                                    response,
                                    segmentPath,
                                    currentHave,
                                    maxBytes,
                                    onRead,
                                    token
                                )
                                .ConfigureAwait(false);

                            if (
                                expectedLength >= 0
                                && new FileInfo(segmentPath).Length != expectedLength
                            )
                            {
                                throw SeikoException.FromParts(
                                    $"short segment for {uri}",
                                    $"short segment for {SafeUri(new Uri(uri))}",
                                    "download"
                                );
                            }

                            return Array.Empty<byte>();
                        },
                        cancellationToken
                    )
                    .ConfigureAwait(false);
                response.Dispose();
            }
            finally
            {
                session.HttpSlots.Release();
            }
        }
        catch (SeikoException ex) when (ex.Code == "download-size")
        {
            // An overrun can leave the segment holding exactly the expected
            // length (the excess arrived in a later read). Retrying would then
            // accept that truncated prefix as a complete segment.
            if (File.Exists(segmentPath))
            {
                File.Delete(segmentPath);
            }

            throw SeikoException.FromParts(
                SeikoException.RawMessageOf(ex),
                SeikoException.DisplayMessage(ex),
                "download",
                ex
            );
        }
    }

    private HttpRequestMessage CreateRangeRequest(
        string uri,
        PartialArtifactState state,
        long start,
        long end,
        long have,
        bool usesRange
    )
    {
        var request = NewRequest(HttpMethod.Get, new Uri(uri));
        if (!usesRange)
        {
            return request;
        }

        request.Headers.Range = new RangeHeaderValue(start + have, end);
        if (have > 0)
        {
            // If-Range takes either an entity tag or an HTTP date; the string
            // overload parses only the former, so a server that sent just
            // Last-Modified threw before the request left.
            if (state.ETag is { Length: > 0 } etag)
            {
                request.Headers.IfRange = new RangeConditionHeaderValue(etag);
            }
            else if (
                state.LastModified is { Length: > 0 } modified
                && DateTimeOffset.TryParse(
                    modified,
                    System.Globalization.CultureInfo.InvariantCulture,
                    System.Globalization.DateTimeStyles.AssumeUniversal,
                    out var date
                )
            )
            {
                request.Headers.IfRange = new RangeConditionHeaderValue(date);
            }
        }

        return request;
    }

    private static async Task AppendBodyAsync(
        HttpResponseMessage response,
        string segmentPath,
        long have,
        long maxBytes,
        Action<long> onRead,
        CancellationToken cancellationToken
    )
    {
        await using var body = await OpenBodyAsync(response, cancellationToken)
            .ConfigureAwait(false);
        await using var output = new FileStream(
            segmentPath,
            FileMode.Append,
            FileAccess.Write,
            FileShare.None,
            bufferSize: 81920,
            useAsync: true
        );
        var buffer = new byte[81920];
        var written = 0L;
        while (true)
        {
            var read = await ReadBodyAsync(body, buffer, cancellationToken).ConfigureAwait(false);
            if (read == 0)
            {
                break;
            }

            if (have + written + read > maxBytes)
            {
                throw new SeikoException(
                    $"download exceeded the expected size of {maxBytes} bytes",
                    "download-size"
                );
            }

            await output
                .WriteAsync(buffer.AsMemory(0, read), cancellationToken)
                .ConfigureAwait(false);
            written += read;
            onRead(read);
        }
    }

    // Body reads happen after SendWithRetryAsync returns, so their network
    // failures need to surface as SeikoExceptions for the segment retry loop.
    // Disk write failures are left alone: retrying them would not help.
    private static async Task<Stream> OpenBodyAsync(
        HttpResponseMessage response,
        CancellationToken cancellationToken
    )
    {
        try
        {
            return await response
                .Content.ReadAsStreamAsync(cancellationToken)
                .ConfigureAwait(false);
        }
        catch (IOException ex)
        {
            throw SeikoException.FromParts(
                $"download body failed: {SeikoException.RawMessageOf(ex)}",
                $"download body failed: {SeikoException.DisplayMessage(ex)}",
                "download",
                ex
            );
        }
    }

    private static async Task<int> ReadBodyAsync(
        Stream body,
        Memory<byte> buffer,
        CancellationToken cancellationToken
    )
    {
        try
        {
            return await ReadWithTimeoutAsync(body, buffer, cancellationToken)
                .ConfigureAwait(false);
        }
        catch (IOException ex)
        {
            throw SeikoException.FromParts(
                $"download body failed: {SeikoException.RawMessageOf(ex)}",
                $"download body failed: {SeikoException.DisplayMessage(ex)}",
                "download",
                ex
            );
        }
    }

    private static async Task AssembleAsync(
        PartialArtifactState state,
        string directory,
        string artifactPath,
        CancellationToken cancellationToken
    )
    {
        if (File.Exists(artifactPath))
        {
            File.Delete(artifactPath);
        }

        await using var output = new FileStream(
            artifactPath,
            FileMode.Create,
            FileAccess.Write,
            FileShare.None,
            bufferSize: 81920,
            useAsync: true
        );
        for (var i = 0; i < state.SegmentCount; i++)
        {
            var segmentPath = Path.Combine(directory, $"seg-{i}");
            await using var input = new FileStream(
                segmentPath,
                FileMode.Open,
                FileAccess.Read,
                FileShare.Read,
                bufferSize: 81920,
                useAsync: true
            );
            await input.CopyToAsync(output, cancellationToken).ConfigureAwait(false);
        }

        await output.FlushAsync(cancellationToken).ConfigureAwait(false);
    }

    private async Task<byte[]> ReadAllBytesAsync(
        HttpResponseMessage response,
        CancellationToken cancellationToken
    )
    {
        if (response.Content.Headers.ContentLength is { } length && length > MaxMetadataBytes)
        {
            throw new SeikoException(
                $"source '{Id}': response exceeds the {MaxMetadataBytes}-byte limit",
                "source"
            );
        }

        await using var stream = await response
            .Content.ReadAsStreamAsync(cancellationToken)
            .ConfigureAwait(false);
        using var memory = new MemoryStream();
        var buffer = new byte[81920];
        while (true)
        {
            var read = await ReadWithTimeoutAsync(stream, buffer, cancellationToken)
                .ConfigureAwait(false);
            if (read == 0)
            {
                return memory.ToArray();
            }

            if (memory.Length + read > MaxMetadataBytes)
            {
                throw new SeikoException(
                    $"source '{Id}': response exceeds the {MaxMetadataBytes}-byte limit",
                    "source"
                );
            }

            memory.Write(buffer, 0, read);
        }
    }

    private static async Task<int> ReadWithTimeoutAsync(
        Stream stream,
        Memory<byte> buffer,
        CancellationToken cancellationToken
    )
    {
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        timeout.CancelAfter(IdleTimeout);
        try
        {
            return await stream.ReadAsync(buffer, timeout.Token).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
        {
            throw new SeikoException("download read timed out", "download");
        }
        catch (IOException ex)
        {
            throw SeikoException.FromParts(
                $"download body failed: {SeikoException.RawMessageOf(ex)}",
                $"download body failed: {SeikoException.DisplayMessage(ex)}",
                "download",
                ex
            );
        }
    }

    private async Task<HttpResponseMessage> SendWithRetryAsync(
        Func<HttpRequestMessage> requestFactory,
        string errorCode,
        string description,
        CancellationToken cancellationToken
    )
    {
        var (response, _) = await SendWithRetryCoreAsync(
                requestFactory,
                errorCode,
                description,
                readBody: null,
                cancellationToken
            )
            .ConfigureAwait(false);
        return response;
    }

    private async Task<(HttpStatusCode Status, byte[] Body)> SendReadBodyWithRetryAsync(
        Func<HttpRequestMessage> requestFactory,
        string errorCode,
        string description,
        CancellationToken cancellationToken
    )
    {
        var (response, body) = await SendWithRetryCoreAsync(
                requestFactory,
                errorCode,
                description,
                (response, token) =>
                    response.IsSuccessStatusCode
                        ? ReadAllBytesAsync(response, token)
                        : Task.FromResult(Array.Empty<byte>()),
                cancellationToken
            )
            .ConfigureAwait(false);
        using (response)
        {
            return (response.StatusCode, body ?? []);
        }
    }

    private async Task<(HttpResponseMessage Response, byte[]? Body)> SendWithRetryCoreAsync(
        Func<HttpRequestMessage> requestFactory,
        string errorCode,
        string description,
        Func<HttpResponseMessage, CancellationToken, Task<byte[]>>? readBody,
        CancellationToken cancellationToken
    )
    {
        for (var attempt = 1; ; attempt++)
        {
            HttpResponseMessage response;
            try
            {
                using var timeout = CancellationTokenSource.CreateLinkedTokenSource(
                    cancellationToken
                );
                timeout.CancelAfter(IdleTimeout);
                response = await _client
                    .SendAsync(
                        requestFactory(),
                        HttpCompletionOption.ResponseHeadersRead,
                        timeout.Token
                    )
                    .ConfigureAwait(false);
            }
            catch (OperationCanceledException)
                when (!cancellationToken.IsCancellationRequested && attempt < MaxAttempts)
            {
                _session.Log?.Invoke($"{description}: timed out, retrying (attempt {attempt})");
                await Task.Delay(Backoff(attempt), cancellationToken).ConfigureAwait(false);
                continue;
            }
            catch (HttpRequestException ex) when (attempt < MaxAttempts)
            {
                _session.Log?.Invoke($"{description}: {ex.Message}, retrying (attempt {attempt})");
                await Task.Delay(Backoff(attempt), cancellationToken).ConfigureAwait(false);
                continue;
            }
            catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
            {
                throw new SeikoException("request timed out", errorCode)
                {
                    RequestRetriesExhausted = true,
                };
            }
            catch (HttpRequestException ex)
            {
                throw SeikoException.FromParts(
                    SeikoException.RawMessageOf(ex),
                    SeikoException.DisplayMessage(ex),
                    errorCode,
                    ex,
                    requestRetriesExhausted: true
                );
            }

            if (IsRetryable(response.StatusCode) && attempt < MaxAttempts)
            {
                var delay = RetryDelay(response, attempt);
                _session.Log?.Invoke(
                    $"{description}: HTTP {(int)response.StatusCode}, retrying (attempt {attempt})"
                );
                response.Dispose();
                await Task.Delay(delay, cancellationToken).ConfigureAwait(false);
                continue;
            }

            if (readBody is null)
            {
                return (response, null);
            }

            try
            {
                var body = await readBody(response, cancellationToken).ConfigureAwait(false);
                return (response, body);
            }
            catch (Exception ex)
                when (IsRetryableBodyFailure(ex, cancellationToken) && attempt < MaxAttempts)
            {
                _session.Log?.Invoke($"{description}: {ex.Message}, retrying (attempt {attempt})");
                response.Dispose();
                await Task.Delay(Backoff(attempt), cancellationToken).ConfigureAwait(false);
                continue;
            }
            catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
            {
                response.Dispose();
                throw new SeikoException("request timed out", errorCode);
            }
            catch (HttpRequestException ex)
            {
                response.Dispose();
                throw SeikoException.FromParts(
                    SeikoException.RawMessageOf(ex),
                    SeikoException.DisplayMessage(ex),
                    errorCode,
                    ex
                );
            }
            catch
            {
                response.Dispose();
                throw;
            }
        }
    }

    private static bool IsRetryableBodyFailure(
        Exception exception,
        CancellationToken cancellationToken
    ) =>
        exception is not SeikoException { RequestRetriesExhausted: true }
        && (
            exception is HttpRequestException or InvalidDataException
            || (
                !cancellationToken.IsCancellationRequested
                && exception is OperationCanceledException or SeikoException { Code: "download" }
            )
        );

    private static bool IsRetryable(HttpStatusCode status) =>
        status is HttpStatusCode.RequestTimeout or HttpStatusCode.TooManyRequests
        || (int)status >= 500;

    private static TimeSpan RetryDelay(HttpResponseMessage response, int attempt)
    {
        var retryAfter = response.Headers.RetryAfter;
        if (retryAfter?.Delta is { } delta && delta > TimeSpan.Zero)
        {
            return delta > TimeSpan.FromSeconds(30) ? TimeSpan.FromSeconds(30) : delta;
        }

        if (retryAfter?.Date is { } date)
        {
            var delay = date - DateTimeOffset.UtcNow;
            if (delay > TimeSpan.Zero)
            {
                return delay > TimeSpan.FromSeconds(30) ? TimeSpan.FromSeconds(30) : delay;
            }
        }

        return Backoff(attempt);
    }

    private static TimeSpan Backoff(int attempt) =>
        TimeSpan.FromSeconds(Math.Pow(2, attempt - 1))
        + TimeSpan.FromMilliseconds(Random.Shared.Next(0, 250));

    private HttpRequestMessage NewRequest(HttpMethod method, Uri uri, Uri? location = null)
    {
        var request = new HttpRequestMessage(method, uri);
        request.Headers.TryAddWithoutValidation("User-Agent", SeikoHttp.UserAgent);
        var token = TokenFor(uri, location);
        if (token is not null)
        {
            request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", token);
        }

        return request;
    }

    // The project owns seiko.conf, so it must not be able to name an arbitrary
    // environment variable. The destination host selects the token instead;
    // an attacker's index can only receive a token the user set for that host.
    internal string? TokenFor(Uri uri) => TokenFor(uri, null);

    private string? TokenFor(Uri uri, Uri? location)
    {
        if (uri.Scheme != Uri.UriSchemeHttps)
        {
            return null;
        }

        var indexUri = location ?? _indexUri;
        var sameOrigin =
            string.Equals(uri.Scheme, indexUri.Scheme, StringComparison.OrdinalIgnoreCase)
            && string.Equals(uri.Host, indexUri.Host, StringComparison.OrdinalIgnoreCase)
            && uri.Port == indexUri.Port;
        if (!sameOrigin && !_tokenHosts.Contains(uri.Host))
        {
            return null;
        }

        var token = Environment.GetEnvironmentVariable(TokenEnvironmentName(uri.Host));
        return string.IsNullOrWhiteSpace(token) ? null : token;
    }

    internal static string TokenEnvironmentName(string host)
    {
        // Preserve ASCII letters and digits; encode every other UTF-8 byte as
        // _XX. Unlike folding punctuation to '_', this cannot make two hosts
        // such as packages.example.com and packages-example.com collide.
        var builder = new System.Text.StringBuilder("SEIKO_TOKEN_");
        foreach (var rune in host.EnumerateRunes())
        {
            if (rune.Value < 128 && char.IsAsciiLetterOrDigit((char)rune.Value))
            {
                builder.Append(char.ToUpperInvariant((char)rune.Value));
                continue;
            }

            foreach (var value in System.Text.Encoding.UTF8.GetBytes(rune.ToString()))
            {
                builder.Append('_').Append(value.ToString("X2"));
            }
        }

        return builder.ToString();
    }

    private sealed record SelectedLocation(Uri Location, IndexRoot Index);

    private SelectedLocation SelectLocation(IReadOnlyList<Uri> locations)
    {
        if (_offline)
        {
            var (location, cached) = SourceUrls.FindFirstCachedLocation(_metadataRoot, locations);
            return new SelectedLocation(location, cached ?? ReadOfflineFallbackRoot(location));
        }

        var rawFailures = new List<string>();
        var displayFailures = new List<string>();
        foreach (var uri in locations)
        {
            try
            {
                return new SelectedLocation(uri, FetchIndex(uri, uri));
            }
            catch (Exception ex) when (SourceUrls.IsLocationFailure(ex))
            {
                rawFailures.Add($"{uri.OriginalString}: {SeikoException.RawMessageOf(ex)}");
                displayFailures.Add($"{SafeUri(uri)}: {SeikoException.DisplayMessage(ex)}");
            }
        }

        throw SeikoException.FromParts(
            $"source '{Id}': unable to open index at any location: {string.Join("; ", rawFailures)}",
            $"source '{Id}': unable to open index at any location: {string.Join("; ", displayFailures)}",
            "source"
        );
    }

    // Existing offline replay could proceed from a known lock without a
    // cached root. Keep that fallback for the primary location; a cached root
    // with an unsupported schema is still an explicit source error.
    private IndexRoot ReadOfflineFallbackRoot(Uri uri)
    {
        if (_metadataRoot is null)
        {
            return new IndexRoot();
        }

        var cached = SourceUrls.TryReadCachedRoot(
            _metadataRoot,
            uri,
            out var problem,
            out var failure
        );
        if (cached is not null)
        {
            return cached;
        }

        if (failure == SourceUrls.RootParseFailure.UnsupportedSchemaVersion)
        {
            throw new SeikoException($"source '{Id}': {problem}", "source");
        }

        return new IndexRoot();
    }

    private IndexRoot FetchIndex(Uri uri, Uri location)
    {
        var cachePath = _metadataRoot is null
            ? null
            : MetadataCache.PathFor(_metadataRoot, uri.AbsoluteUri);
        var bytes = FetchBytes(uri, location);
        if (!SourceUrls.TryParseRoot(bytes, out var index, out var problem))
        {
            throw new SeikoException($"source '{Id}': invalid index: {problem}", "source");
        }

        if (cachePath is not null)
        {
            try
            {
                MetadataCache.Write(cachePath, index!, SeikoJsonContext.Default.IndexRoot);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
        }

        return index!;
    }

    // The catalog is optional and derived; any failure yields null and the
    // caller falls back to per-name reads.
    public SeiCatalog? Catalog => _catalog ??= FetchCatalog();

    private SeiCatalog? FetchCatalog()
    {
        try
        {
            var uri = new Uri(_baseUri, CatalogFile.FileName);
            var cachePath = _metadataRoot is null
                ? null
                : MetadataCache.PathFor(_metadataRoot, uri.AbsoluteUri);
            if (_offline)
            {
                return cachePath is null ? null : CatalogFile.TryRead(cachePath);
            }

            _session.HttpSlots.Wait(_session.CancellationToken);
            SeiCatalog? catalog;
            try
            {
                var (status, bytes) = SendReadBodyWithRetryAsync(
                        () => NewRequest(HttpMethod.Get, uri),
                        "source",
                        $"GET {SafeUri(uri)}",
                        _session.CancellationToken
                    )
                    .GetAwaiter()
                    .GetResult();
                if ((int)status is < 200 or > 299)
                {
                    return null;
                }

                catalog = JsonSerializer.Deserialize(bytes, SeikoJsonContext.Default.SeiCatalog);
            }
            finally
            {
                _session.HttpSlots.Release();
            }

            if (!CatalogFile.IsValid(catalog))
            {
                return null;
            }

            if (cachePath is not null)
            {
                try
                {
                    MetadataCache.Write(cachePath, catalog, SeikoJsonContext.Default.SeiCatalog);
                }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
            }

            return catalog;
        }
        catch (OperationCanceledException) when (_session.CancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception)
        {
            // The catalog is derived data: any failure falls back to per-name
            // reads and must not make a reachable source look unavailable.
            return null;
        }
    }

    private byte[] FetchBytes(Uri uri, Uri location)
    {
        _session.HttpSlots.Wait(_session.CancellationToken);
        try
        {
            var (status, body) = SendReadBodyWithRetryAsync(
                    () => NewRequest(HttpMethod.Get, uri, location),
                    "source",
                    $"GET {SafeUri(uri)}",
                    _session.CancellationToken
                )
                .GetAwaiter()
                .GetResult();
            if ((int)status is < 200 or > 299)
            {
                throw SeikoException.FromParts(
                    $"source '{Id}': HTTP {(int)status} for {uri.OriginalString}",
                    $"source '{Id}': HTTP {(int)status} for {SafeUri(uri)}",
                    "source"
                );
            }

            return body;
        }
        finally
        {
            _session.HttpSlots.Release();
        }
    }

    private static string SafeUri(Uri uri) => Urls.Redact(uri);

    private sealed record RemoteInfo(
        long Size,
        bool AcceptRanges,
        string? ETag,
        string? LastModified
    );
}

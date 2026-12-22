using System.Net;
using System.Net.Http;
using System.Security.Cryptography;
using System.Text.Json;
using Xunit;

namespace Seiko.Tests;

public sealed class DownloadTests
{
    [Fact]
    public async Task HttpSource_DownloadsLargeArtifactInRanges()
    {
        using var fixture = new Fixture();
        var data = new byte[5000];
        Random.Shared.NextBytes(data);
        var artifactDirectory = Path.Combine(fixture.SourceDirectory, "artifacts");
        Directory.CreateDirectory(artifactDirectory);
        var artifactPath = Path.Combine(artifactDirectory, "blob.bin");
        await File.WriteAllBytesAsync(artifactPath, data);
        await File.WriteAllTextAsync(
            Path.Combine(fixture.SourceDirectory, "index.json"),
            """{"schemaVersion":2,"generatedBy":"test","sei":[]}"""
        );

        using var server = new TestHttpServer(fixture.SourceDirectory);
        using var session = new DownloadSession(4, CancellationToken.None, chunkThreshold: 1024);
        using var source = new HttpSource(
            new SourceConfig { Id = "test", Index = server.BaseUrl + "index.json" },
            proxy: null,
            session
        );
        var downloadDirectory = Path.Combine(fixture.Root, "download");
        Directory.CreateDirectory(downloadDirectory);
        var sha = Convert.ToHexString(SHA256.HashData(data)).ToLowerInvariant();

        await source.DownloadAsync(
            "hello",
            new ArtifactLocation
            {
                Url = "artifacts/blob.bin",
                Sha256 = sha,
                Size = data.Length,
            },
            downloadDirectory,
            session,
            CancellationToken.None
        );

        Assert.Equal(
            data,
            await File.ReadAllBytesAsync(Path.Combine(downloadDirectory, "artifact"))
        );
        var state = JsonSerializer.Deserialize(
            await File.ReadAllBytesAsync(Path.Combine(downloadDirectory, "meta.json")),
            SeikoJsonContext.Default.PartialArtifactState
        );
        Assert.Equal(4, state!.SegmentCount);
    }

    [Fact]
    public async Task HttpSource_RejectsResponseLargerThanExpected()
    {
        using var fixture = new Fixture();
        var data = new byte[5000];
        Random.Shared.NextBytes(data);
        var artifactDirectory = Path.Combine(fixture.SourceDirectory, "artifacts");
        Directory.CreateDirectory(artifactDirectory);
        await File.WriteAllBytesAsync(Path.Combine(artifactDirectory, "blob.bin"), data);
        await File.WriteAllTextAsync(
            Path.Combine(fixture.SourceDirectory, "index.json"),
            """{"schemaVersion":2,"generatedBy":"test","sei":[]}"""
        );

        using var server = new TestHttpServer(fixture.SourceDirectory);
        using var session = new DownloadSession(4, CancellationToken.None);
        using var source = new HttpSource(
            new SourceConfig { Id = "test", Index = server.BaseUrl + "index.json" },
            proxy: null,
            session
        );
        var downloadDirectory = Path.Combine(fixture.Root, "download");
        Directory.CreateDirectory(downloadDirectory);

        var error = await Assert.ThrowsAsync<SeikoException>(() =>
            source.DownloadAsync(
                "hello",
                new ArtifactLocation
                {
                    Url = "artifacts/blob.bin",
                    Sha256 = Convert.ToHexString(SHA256.HashData(data)).ToLowerInvariant(),
                    Size = 4000,
                },
                downloadDirectory,
                session,
                CancellationToken.None
            )
        );

        Assert.Equal("download", error.Code);
        Assert.Contains("exceeded", error.Message);
    }

    [Fact]
    public async Task HttpSource_ErrorRedactsArtifactQuery()
    {
        using var fixture = new Fixture();
        await File.WriteAllTextAsync(
            Path.Combine(fixture.SourceDirectory, "index.json"),
            """{"schemaVersion":2,"generatedBy":"test","sei":[]}"""
        );
        using var server = new TestHttpServer(fixture.SourceDirectory);
        using var session = new DownloadSession(4, CancellationToken.None);
        using var source = new HttpSource(
            new SourceConfig { Id = "test", Index = server.BaseUrl + "index.json" },
            proxy: null,
            session
        );
        var downloadDirectory = Path.Combine(fixture.Root, "download");
        Directory.CreateDirectory(downloadDirectory);

        var error = await Assert.ThrowsAsync<SeikoException>(() =>
            source.DownloadAsync(
                "hello",
                new ArtifactLocation
                {
                    Url = "artifacts/missing.bin?sig=REVIEW_SENTINEL",
                    Sha256 = new string('a', 64),
                    Size = 1,
                },
                downloadDirectory,
                session,
                CancellationToken.None
            )
        );

        Assert.DoesNotContain("REVIEW_SENTINEL", error.Message);
        Assert.Contains("artifacts/missing.bin", error.Message);
    }

    [Fact]
    public async Task HttpSource_RetriesTruncatedBody()
    {
        using var fixture = new Fixture();
        var data = new byte[5000];
        Random.Shared.NextBytes(data);
        var artifactDirectory = Path.Combine(fixture.SourceDirectory, "artifacts");
        Directory.CreateDirectory(artifactDirectory);
        await File.WriteAllBytesAsync(Path.Combine(artifactDirectory, "blob.bin"), data);
        await File.WriteAllTextAsync(
            Path.Combine(fixture.SourceDirectory, "index.json"),
            """{"schemaVersion":2,"generatedBy":"test","sei":[]}"""
        );

        using var server = new TestHttpServer(fixture.SourceDirectory)
        {
            TruncateBodyResponses = 1,
            TruncateBodyPath = "artifacts",
        };
        using var session = new DownloadSession(
            4,
            CancellationToken.None,
            chunkThreshold: 1_000_000
        );
        using var source = new HttpSource(
            new SourceConfig { Id = "test", Index = server.BaseUrl + "index.json" },
            proxy: null,
            session
        );
        var downloadDirectory = Path.Combine(fixture.Root, "download");
        Directory.CreateDirectory(downloadDirectory);

        await source.DownloadAsync(
            "hello",
            new ArtifactLocation
            {
                Url = "artifacts/blob.bin",
                Sha256 = Convert.ToHexString(SHA256.HashData(data)).ToLowerInvariant(),
                Size = data.Length,
            },
            downloadDirectory,
            session,
            CancellationToken.None
        );

        Assert.Equal(
            data,
            await File.ReadAllBytesAsync(Path.Combine(downloadDirectory, "artifact"))
        );
        Assert.Equal(0, server.TruncateBodyResponses);
    }

    [Theory]
    [InlineData("")]
    [InlineData("FAIL")]
    public async Task HttpSource_RejectsPersistent503ForArtifactWithoutRetryingTwice(string errorBody)
    {
        using var fixture = new Fixture();
        using var handler = new StatusHandler(4, errorBody);
        using var session = new DownloadSession(1, CancellationToken.None);
        using var source = new HttpSource(
            new SourceConfig { Id = "test", Index = "http://example.test/index.json" },
            proxy: null,
            session,
            metadataRoot: null,
            offline: false,
            handler: handler
        );
        var downloadDirectory = Path.Combine(fixture.Root, "download");
        Directory.CreateDirectory(downloadDirectory);

        var error = await Assert.ThrowsAsync<SeikoException>(() =>
            source.DownloadAsync(
                "hello",
                new ArtifactLocation
                {
                    Url = "artifacts/blob.bin",
                    Sha256 = new string('a', 64),
                    Size = 4,
                },
                downloadDirectory,
                session,
                CancellationToken.None
            )
        );

        Assert.Equal("download", error.Code);
        Assert.Contains("503", error.Message);
        Assert.Equal(
            4,
            handler.Requests.Count(request =>
                request.Method == HttpMethod.Get && request.Path == "/artifacts/blob.bin"
            )
        );
        Assert.False(File.Exists(Path.Combine(downloadDirectory, "artifact")));
    }

    [Fact]
    public async Task HttpSource_SharesSegmentRetryBudgetBetweenStatusAndBodyFailures()
    {
        using var fixture = new Fixture();
        using var handler = new MixedStatusHandler(4);
        using var session = new DownloadSession(1, CancellationToken.None);
        using var source = new HttpSource(
            new SourceConfig { Id = "test", Index = "http://example.test/index.json" },
            proxy: null,
            session,
            metadataRoot: null,
            offline: false,
            handler: handler
        );
        var downloadDirectory = Path.Combine(fixture.Root, "download");
        Directory.CreateDirectory(downloadDirectory);

        var error = await Assert.ThrowsAsync<SeikoException>(() =>
            source.DownloadAsync(
                "hello",
                new ArtifactLocation
                {
                    Url = "artifacts/blob.bin",
                    Sha256 = new string('a', 64),
                    Size = 4,
                },
                downloadDirectory,
                session,
                CancellationToken.None
            )
        );

        Assert.Equal("download", error.Code);
        Assert.Contains("short segment", error.Message);
        Assert.Equal(
            4,
            handler.Requests.Count(request =>
                request.Method == HttpMethod.Get && request.Path == "/artifacts/blob.bin"
            )
        );
        Assert.False(File.Exists(Path.Combine(downloadDirectory, "artifact")));
    }

    [Fact]
    public async Task HttpSource_ResumesPartialDownload()
    {
        using var fixture = new Fixture();
        var data = new byte[5000];
        Random.Shared.NextBytes(data);
        var artifactDirectory = Path.Combine(fixture.SourceDirectory, "artifacts");
        Directory.CreateDirectory(artifactDirectory);
        await File.WriteAllBytesAsync(Path.Combine(artifactDirectory, "blob.bin"), data);
        await File.WriteAllTextAsync(
            Path.Combine(fixture.SourceDirectory, "index.json"),
            """{"schemaVersion":2,"generatedBy":"test","sei":[]}"""
        );

        using var server = new TestHttpServer(fixture.SourceDirectory);
        using var session = new DownloadSession(4, CancellationToken.None, chunkThreshold: 1024);
        using var source = new HttpSource(
            new SourceConfig { Id = "test", Index = server.BaseUrl + "index.json" },
            proxy: null,
            session
        );
        var downloadDirectory = Path.Combine(fixture.Root, "download");
        Directory.CreateDirectory(downloadDirectory);
        var state = new PartialArtifactState
        {
            UrlHash = Hashing.Sha256Bytes(
                System.Text.Encoding.UTF8.GetBytes(server.BaseUrl + "artifacts/blob.bin")
            ),
            Size = data.Length,
            ETag = "\"" + Convert.ToHexString(SHA256.HashData(data)) + "\"",
            SegmentCount = 4,
            SegmentSize = (data.Length + 3) / 4,
        };
        await File.WriteAllBytesAsync(
            Path.Combine(downloadDirectory, "meta.json"),
            JsonSerializer.SerializeToUtf8Bytes(
                state,
                SeikoJsonContext.Default.PartialArtifactState
            )
        );
        await File.WriteAllBytesAsync(Path.Combine(downloadDirectory, "seg-0"), data[..600]);

        await source.DownloadAsync(
            "hello",
            new ArtifactLocation
            {
                Url = "artifacts/blob.bin",
                Sha256 = Convert.ToHexString(SHA256.HashData(data)).ToLowerInvariant(),
                Size = data.Length,
            },
            downloadDirectory,
            session,
            CancellationToken.None
        );

        Assert.Equal(
            data,
            await File.ReadAllBytesAsync(Path.Combine(downloadDirectory, "artifact"))
        );
    }

    [Fact]
    public async Task HttpSource_ResumesFromALastModifiedValidator()
    {
        using var fixture = new Fixture();
        var data = new byte[5000];
        Random.Shared.NextBytes(data);
        var artifactDirectory = Path.Combine(fixture.SourceDirectory, "artifacts");
        Directory.CreateDirectory(artifactDirectory);
        await File.WriteAllBytesAsync(Path.Combine(artifactDirectory, "blob.bin"), data);
        await File.WriteAllTextAsync(
            Path.Combine(fixture.SourceDirectory, "index.json"),
            """{"schemaVersion":2,"generatedBy":"test","sei":[]}"""
        );

        // A plain static server sends Last-Modified and no ETag; If-Range must
        // then be an HTTP date, not an entity tag.
        using var server = new TestHttpServer(fixture.SourceDirectory)
        {
            LastModifiedOnlyPath = "artifacts",
        };
        using var session = new DownloadSession(4, CancellationToken.None, chunkThreshold: 1024);
        using var source = new HttpSource(
            new SourceConfig { Id = "test", Index = server.BaseUrl + "index.json" },
            proxy: null,
            session
        );
        var downloadDirectory = Path.Combine(fixture.Root, "download");
        Directory.CreateDirectory(downloadDirectory);
        var state = new PartialArtifactState
        {
            UrlHash = Hashing.Sha256Bytes(
                System.Text.Encoding.UTF8.GetBytes(server.BaseUrl + "artifacts/blob.bin")
            ),
            Size = data.Length,
            LastModified = File.GetLastWriteTimeUtc(Path.Combine(artifactDirectory, "blob.bin"))
                .ToString("R"),
            SegmentCount = 4,
            SegmentSize = (data.Length + 3) / 4,
        };
        await File.WriteAllBytesAsync(
            Path.Combine(downloadDirectory, "meta.json"),
            JsonSerializer.SerializeToUtf8Bytes(
                state,
                SeikoJsonContext.Default.PartialArtifactState
            )
        );
        await File.WriteAllBytesAsync(Path.Combine(downloadDirectory, "seg-0"), data[..600]);

        await source.DownloadAsync(
            "hello",
            new ArtifactLocation
            {
                Url = "artifacts/blob.bin",
                Sha256 = Convert.ToHexString(SHA256.HashData(data)).ToLowerInvariant(),
                Size = data.Length,
            },
            downloadDirectory,
            session,
            CancellationToken.None
        );

        Assert.Equal(
            data,
            await File.ReadAllBytesAsync(Path.Combine(downloadDirectory, "artifact"))
        );
    }

    [Fact]
    public async Task HttpSource_DoesNotResumeUnknownLengthArtifact()
    {
        using var fixture = new Fixture();
        var data = new byte[5000];
        Random.Shared.NextBytes(data);
        var artifactDirectory = Path.Combine(fixture.SourceDirectory, "artifacts");
        Directory.CreateDirectory(artifactDirectory);
        await File.WriteAllBytesAsync(Path.Combine(artifactDirectory, "blob.bin"), data);
        await File.WriteAllTextAsync(
            Path.Combine(fixture.SourceDirectory, "index.json"),
            """{"schemaVersion":2,"generatedBy":"test","sei":[]}"""
        );

        using var server = new TestHttpServer(fixture.SourceDirectory)
        {
            UnknownLengthPath = "artifacts",
        };
        using var session = new DownloadSession(4, CancellationToken.None, chunkThreshold: 1024);
        using var source = new HttpSource(
            new SourceConfig { Id = "test", Index = server.BaseUrl + "index.json" },
            proxy: null,
            session
        );
        var downloadDirectory = Path.Combine(fixture.Root, "download");
        Directory.CreateDirectory(downloadDirectory);
        var state = new PartialArtifactState
        {
            UrlHash = Hashing.Sha256Bytes(
                System.Text.Encoding.UTF8.GetBytes(server.BaseUrl + "artifacts/blob.bin")
            ),
            Size = 0,
            ETag = "\"" + Convert.ToHexString(SHA256.HashData(data)) + "\"",
            SegmentCount = 1,
            SegmentSize = 0,
        };
        await File.WriteAllBytesAsync(
            Path.Combine(downloadDirectory, "meta.json"),
            JsonSerializer.SerializeToUtf8Bytes(
                state,
                SeikoJsonContext.Default.PartialArtifactState
            )
        );
        await File.WriteAllBytesAsync(Path.Combine(downloadDirectory, "seg-0"), data[..17]);

        await source.DownloadAsync(
            "hello",
            new ArtifactLocation
            {
                Url = "artifacts/blob.bin",
                Sha256 = Convert.ToHexString(SHA256.HashData(data)).ToLowerInvariant(),
                Size = 0,
            },
            downloadDirectory,
            session,
            CancellationToken.None
        );

        Assert.Equal(
            data,
            await File.ReadAllBytesAsync(Path.Combine(downloadDirectory, "artifact"))
        );
    }

    [Fact]
    public async Task HttpSource_DiscardsStateThatStillContainsTheRawUrl()
    {
        using var fixture = new Fixture();
        var data = new byte[512];
        Random.Shared.NextBytes(data);
        var artifactDirectory = Path.Combine(fixture.SourceDirectory, "artifacts");
        Directory.CreateDirectory(artifactDirectory);
        await File.WriteAllBytesAsync(Path.Combine(artifactDirectory, "blob.bin"), data);
        await File.WriteAllTextAsync(
            Path.Combine(fixture.SourceDirectory, "index.json"),
            """{"schemaVersion":2,"generatedBy":"test","sei":[]}"""
        );

        using var server = new TestHttpServer(fixture.SourceDirectory);
        using var session = new DownloadSession(4, CancellationToken.None);
        using var source = new HttpSource(
            new SourceConfig { Id = "test", Index = server.BaseUrl + "index.json" },
            proxy: null,
            session
        );
        var downloadDirectory = Path.Combine(fixture.Root, "download");
        Directory.CreateDirectory(downloadDirectory);
        File.WriteAllText(
            Path.Combine(downloadDirectory, "meta.json"),
            $$"""
            {
              "schemaVersion": 1,
              "url": "{{server.BaseUrl}}artifacts/blob.bin?sig=SECRET",
              "size": {{data.Length}},
              "etag": "\"old\"",
              "lastModified": null,
              "segmentCount": 1,
              "segmentSize": {{data.Length}}
            }
            """
        );

        await source.DownloadAsync(
            "hello",
            new ArtifactLocation
            {
                Url = "artifacts/blob.bin",
                Sha256 = Convert.ToHexString(SHA256.HashData(data)).ToLowerInvariant(),
                Size = data.Length,
            },
            downloadDirectory,
            session,
            CancellationToken.None
        );

        Assert.Equal(
            data,
            await File.ReadAllBytesAsync(Path.Combine(downloadDirectory, "artifact"))
        );
        Assert.DoesNotContain(
            "SECRET",
            await File.ReadAllTextAsync(Path.Combine(downloadDirectory, "meta.json")),
            StringComparison.Ordinal
        );
    }

    [Fact]
    public void Sync_ReportsProgressEvents()
    {
        using var fixture = new Fixture();
        fixture.AddSei(
            "hello",
            new VersionFixture
            {
                Version = "1.0.0",
                Artifacts = [new ArtifactFixture { Files = { ["hello.txt"] = "hello" } }],
            }
        );
        fixture.WriteConfig("win-x64", new SpecFixture("hello", "[1.0.0]"));
        var events = new List<SyncProgress>();

        new SeikoClient().Sync(
            fixture.Root,
            fixture.StoreDirectory,
            progress: new InlineProgress<SyncProgress>(events.Add)
        );

        Assert.Contains(events, item => item.Phase == SyncPhase.Resolved && item.SeiTotal == 1);
        Assert.Contains(events, item =>
            item.Phase == SyncPhase.Downloading && item.Name == "hello"
        );
        Assert.Contains(events, item =>
            item.Phase == SyncPhase.Completed && item.SeiCompleted == 1
        );
        Assert.Contains(events, item => item.Phase == SyncPhase.Deploying);
    }

    [Fact]
    public void Sync_RejectsConcurrentInstallRoot()
    {
        using var fixture = new Fixture();
        fixture.AddSei(
            "hello",
            new VersionFixture { Version = "1.0.0", Artifacts = [new ArtifactFixture()] }
        );
        fixture.WriteConfig("win-x64", new SpecFixture("hello", "[1.0.0]"));
        using var held = ProcessLock.Acquire(
            Path.Combine(fixture.Root, ".seiko", "install.lock"),
            "test install root"
        );

        var error = Assert.Throws<SeikoException>(() =>
            new SeikoClient().Sync(fixture.Root, fixture.StoreDirectory)
        );

        Assert.Equal("lock", error.Code);
    }

    [Fact]
    public void DownloadSession_RejectsInvalidJobs()
    {
        var error = Assert.Throws<SeikoException>(() =>
            new DownloadSession(0, CancellationToken.None)
        );
        Assert.Equal("usage", error.Code);
    }

    [Fact]
    public void Sync_BoundsConcurrentStoreEnsuresByJobs()
    {
        using var fixture = new Fixture();
        var names = new List<string>();
        for (var i = 0; i < 8; i++)
        {
            var name = $"p{i}";
            names.Add(name);
            fixture.AddSei(
                name,
                new VersionFixture
                {
                    Version = "1.0.0",
                    Artifacts = [new ArtifactFixture { Files = { [name + ".txt"] = name } }],
                }
            );
        }

        fixture.WriteConfig("win-x64", names.Select(name => new SpecFixture(name)).ToArray());
        Store.ResetEnsureStats(fixture.StoreDirectory);

        new SeikoClient().Sync(fixture.Root, fixture.StoreDirectory, jobs: 2);

        Assert.True(
            Store.MaxActiveEnsures(fixture.StoreDirectory) <= 2,
            $"at most two store ensures may run at once, saw {Store.MaxActiveEnsures(fixture.StoreDirectory)}"
        );
        Assert.Equal(8, new SeikoClient().ReadLock(fixture.Root)!.Sei.Count);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task HttpSource_DisposesSuccessfulArtifactResponses(bool rangeRecovery)
    {
        using var fixture = new Fixture();
        using var handler = new TrackingResponseHandler(4, rangeRecovery);
        using var session = new DownloadSession(1, CancellationToken.None);
        using var source = new HttpSource(
            new SourceConfig { Id = "test", Index = "http://example.test/index.json" },
            proxy: null,
            session,
            metadataRoot: null,
            offline: false,
            handler: handler
        );
        var downloadDirectory = Path.Combine(fixture.Root, "download");
        Directory.CreateDirectory(downloadDirectory);
        var data = System.Text.Encoding.UTF8.GetBytes("DATA");

        await source.DownloadAsync(
            "hello",
            new ArtifactLocation
            {
                Url = "artifacts/blob.bin",
                Sha256 = Convert.ToHexString(SHA256.HashData(data)).ToLowerInvariant(),
                Size = data.Length,
            },
            downloadDirectory,
            session,
            CancellationToken.None
        );

        Assert.Equal(rangeRecovery ? 2 : 1, handler.ArtifactGets);
        Assert.Equal(handler.ArtifactGets, handler.Responses.Count);
        Assert.All(handler.Responses, response => Assert.True(response.Disposed));
        Assert.Equal(
            data,
            await File.ReadAllBytesAsync(Path.Combine(downloadDirectory, "artifact"))
        );
    }

    [Fact]
    public async Task HttpSource_DoesNotRetryArtifactOnDiskWriteFailure()
    {
        using var fixture = new Fixture();
        var downloadDirectory = Path.Combine(fixture.Root, "download");
        Directory.CreateDirectory(downloadDirectory);
        using var handler = new DiskLockHandler(
            4,
            Path.Combine(downloadDirectory, "seg-0")
        );
        using var session = new DownloadSession(1, CancellationToken.None);
        using var source = new HttpSource(
            new SourceConfig { Id = "test", Index = "http://example.test/index.json" },
            proxy: null,
            session,
            metadataRoot: null,
            offline: false,
            handler: handler
        );

        var error = await Record.ExceptionAsync(() =>
            source.DownloadAsync(
                "hello",
                new ArtifactLocation
                {
                    Url = "artifacts/blob.bin",
                    Sha256 = Convert.ToHexString(SHA256.HashData("DATA"u8.ToArray()))
                        .ToLowerInvariant(),
                    Size = 4,
                },
                downloadDirectory,
                session,
                CancellationToken.None
            )
        );

        Assert.IsType<IOException>(error);
        Assert.Equal(1, handler.ArtifactGets);
        Assert.Equal(1, session.HttpSlots.CurrentCount);
        Assert.All(handler.Responses, response => Assert.True(response.Disposed));
        Assert.False(File.Exists(Path.Combine(downloadDirectory, "artifact")));
    }

    private sealed class StatusHandler(int artifactSize, string errorBody) : HttpMessageHandler
    {
        public List<(HttpMethod Method, string Path)> Requests { get; } = [];

        protected override Task<HttpResponseMessage> SendAsync(
            HttpRequestMessage request,
            CancellationToken cancellationToken
        )
        {
            var path = request.RequestUri!.AbsolutePath;
            Requests.Add((request.Method, path));
            if (request.Method == HttpMethod.Head)
            {
                var head = new HttpResponseMessage(HttpStatusCode.OK)
                {
                    Content = new ByteArrayContent([]),
                };
                head.Content.Headers.ContentLength = artifactSize;
                return Task.FromResult(head);
            }

            if (path == "/index.json")
            {
                return Task.FromResult(
                    new HttpResponseMessage(HttpStatusCode.OK)
                    {
                        Content = new StringContent(
                            """{"schemaVersion":2,"generatedBy":"test","sei":[]}"""
                        ),
                    }
                );
            }

            return Task.FromResult(
                new HttpResponseMessage(HttpStatusCode.ServiceUnavailable)
                {
                    Content = new StringContent(errorBody),
                }
            );
        }
    }

    private sealed class MixedStatusHandler(int artifactSize) : HttpMessageHandler
    {
        private int _artifactRequests;

        public List<(HttpMethod Method, string Path)> Requests { get; } = [];

        protected override Task<HttpResponseMessage> SendAsync(
            HttpRequestMessage request,
            CancellationToken cancellationToken
        )
        {
            var path = request.RequestUri!.AbsolutePath;
            Requests.Add((request.Method, path));
            if (request.Method == HttpMethod.Head)
            {
                var head = new HttpResponseMessage(HttpStatusCode.OK)
                {
                    Content = new ByteArrayContent([]),
                };
                head.Content.Headers.ContentLength = artifactSize;
                return Task.FromResult(head);
            }

            if (path == "/index.json")
            {
                return Task.FromResult(
                    new HttpResponseMessage(HttpStatusCode.OK)
                    {
                        Content = new StringContent(
                            """{"schemaVersion":2,"generatedBy":"test","sei":[]}"""
                        ),
                    }
                );
            }

            _artifactRequests++;
            HttpResponseMessage response;
            if (_artifactRequests % 4 == 0)
            {
                response = new HttpResponseMessage(HttpStatusCode.OK)
                {
                    Content = new ByteArrayContent([]),
                };
            }
            else
            {
                response = new HttpResponseMessage(HttpStatusCode.ServiceUnavailable)
                {
                    Content = new StringContent("busy"),
                };
                response.Headers.RetryAfter = new System.Net.Http.Headers.RetryConditionHeaderValue(
                    TimeSpan.FromMilliseconds(10)
                );
            }

            return Task.FromResult(response);
        }
    }

    private sealed class TrackingResponse : HttpResponseMessage
    {
        public TrackingResponse(HttpStatusCode statusCode)
            : base(statusCode) { }

        public bool Disposed { get; private set; }

        protected override void Dispose(bool disposing)
        {
            Disposed = true;
            base.Dispose(disposing);
        }
    }

    private sealed class TrackingResponseHandler(int artifactSize, bool rangeRecovery)
        : HttpMessageHandler
    {
        private int _artifactRequests;

        public int ArtifactGets { get; private set; }
        public List<TrackingResponse> Responses { get; } = [];

        protected override Task<HttpResponseMessage> SendAsync(
            HttpRequestMessage request,
            CancellationToken cancellationToken
        )
        {
            var path = request.RequestUri!.AbsolutePath;
            if (request.Method == HttpMethod.Head)
            {
                var head = new HttpResponseMessage(HttpStatusCode.OK)
                {
                    Content = new ByteArrayContent([]),
                };
                head.Content.Headers.ContentLength = artifactSize;
                return Task.FromResult(head);
            }

            if (path == "/index.json")
            {
                return Task.FromResult(
                    new HttpResponseMessage(HttpStatusCode.OK)
                    {
                        Content = new StringContent(
                            """{"schemaVersion":2,"generatedBy":"test","sei":[]}"""
                        ),
                    }
                );
            }

            ArtifactGets++;
            _artifactRequests++;
            TrackingResponse response;
            if (rangeRecovery && _artifactRequests == 1)
            {
                response = new TrackingResponse(HttpStatusCode.OK)
                {
                    Content = new ByteArrayContent("DA"u8.ToArray()),
                };
            }
            else if (rangeRecovery)
            {
                response = new TrackingResponse(HttpStatusCode.PartialContent)
                {
                    Content = new ByteArrayContent("TA"u8.ToArray()),
                };
            }
            else
            {
                response = new TrackingResponse(HttpStatusCode.OK)
                {
                    Content = new ByteArrayContent("DATA"u8.ToArray()),
                };
            }

            Responses.Add(response);
            return Task.FromResult<HttpResponseMessage>(response);
        }
    }

    private sealed class DiskLockHandler(int artifactSize, string segmentPath)
        : HttpMessageHandler
    {
        private FileStream? _lock;

        public int ArtifactGets { get; private set; }
        public List<TrackingResponse> Responses { get; } = [];

        protected override Task<HttpResponseMessage> SendAsync(
            HttpRequestMessage request,
            CancellationToken cancellationToken
        )
        {
            var path = request.RequestUri!.AbsolutePath;
            if (request.Method == HttpMethod.Head)
            {
                var head = new HttpResponseMessage(HttpStatusCode.OK)
                {
                    Content = new ByteArrayContent([]),
                };
                head.Content.Headers.ContentLength = artifactSize;
                return Task.FromResult(head);
            }

            if (path == "/index.json")
            {
                return Task.FromResult(
                    new HttpResponseMessage(HttpStatusCode.OK)
                    {
                        Content = new StringContent(
                            """{"schemaVersion":2,"generatedBy":"test","sei":[]}"""
                        ),
                    }
                );
            }

            ArtifactGets++;
            _lock ??= new FileStream(
                segmentPath,
                FileMode.OpenOrCreate,
                FileAccess.ReadWrite,
                FileShare.None
            );
            var response = new TrackingResponse(HttpStatusCode.OK)
            {
                Content = new ByteArrayContent("DATA"u8.ToArray()),
            };
            Responses.Add(response);
            return Task.FromResult<HttpResponseMessage>(response);
        }

        protected override void Dispose(bool disposing)
        {
            if (disposing)
            {
                _lock?.Dispose();
            }

            base.Dispose(disposing);
        }
    }

    private sealed class InlineProgress<T>(Action<T> report) : IProgress<T>
    {
        public void Report(T value) => report(value);
    }
}

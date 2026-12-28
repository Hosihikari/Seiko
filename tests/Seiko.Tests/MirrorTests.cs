using System.Net;
using System.Net.Http;
using System.Net.Sockets;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using Hocon;
using Xunit;
using static Seiko.Tests.Fixture;
using static Seiko.Tests.TestMcp;

namespace Seiko.Tests;

public sealed class MirrorTests
{
    private static void AssertFingerprint(string token)
    {
        Assert.Equal(17, token.Length);
        Assert.Equal('*', token[0]);
        Assert.All(
            token[1..],
            character =>
                Assert.True(char.IsAsciiDigit(character) || character is >= 'a' and <= 'f')
        );
    }

    private static string AssertDriveDisplayPrefix(string displayed, string suffix)
    {
        Assert.StartsWith("C:", displayed);
        var at = displayed.IndexOf('@');
        Assert.True(at > 2, displayed);
        AssertFingerprint(displayed[2..at]);
        Assert.StartsWith(suffix, displayed[(at + 1)..]);
        return displayed[(at + 1 + suffix.Length)..];
    }

    private static Fixture HelloFixture()
    {
        var fixture = new Fixture();
        fixture.AddSei(
            "hello",
            new VersionFixture
            {
                Version = "1.0.0",
                Artifacts = [new ArtifactFixture { Files = { ["hello.txt"] = "hello" } }],
            }
        );
        fixture.WriteConfig("win-x64");
        return fixture;
    }

    private static void WriteSourcesConfig(
        Fixture fixture,
        IReadOnlyList<string> sources,
        params SpecFixture[] specs
    ) => fixture.WriteSourcesConfig(sources, "win-x64", specs);

    private static void CopyDirectory(string source, string destination)
    {
        Directory.CreateDirectory(destination);
        foreach (var file in Directory.EnumerateFiles(source, "*", SearchOption.AllDirectories))
        {
            var relative = Path.GetRelativePath(source, file);
            var target = Path.Combine(destination, relative);
            Directory.CreateDirectory(Path.GetDirectoryName(target)!);
            File.Copy(file, target);
        }
    }

    private static async Task WaitForRequestAsync(TestHttpServer server, string path)
    {
        var deadline = DateTime.UtcNow + TimeSpan.FromSeconds(10);
        while (!server.Requests.Any(request => request.Path == path))
        {
            if (DateTime.UtcNow > deadline)
            {
                throw new TimeoutException($"request {path} was not observed");
            }

            await Task.Delay(10);
        }
    }

    private static (Socket Holder, int Port) ReserveClosedPort()
    {
        var holder = new Socket(AddressFamily.InterNetwork, SocketType.Stream, ProtocolType.Tcp);
        holder.Bind(new IPEndPoint(IPAddress.Loopback, 0));
        return (holder, ((IPEndPoint)holder.LocalEndPoint!).Port);
    }

    [Fact]
    public void Config_ValidatesMirrorsAndNormalizesDuplicates()
    {
        using var fixture = new Fixture();
        fixture.WriteConfig("win-x64");

        void Load(string primary, params string[] mirrors)
        {
            WriteSourcesConfig(fixture, [SourceBlock("src", primary, mirrors)]);
            ConfigLoader.Load(fixture.Root);
        }

        var duplicatePrimaryMirror = Assert.Throws<SeikoException>(() =>
            Load("https://EXAMPLE.invalid:443/index.json", "https://example.invalid/index.json")
        );
        Assert.Equal("config", duplicatePrimaryMirror.Code);
        Assert.Contains("duplicate", duplicatePrimaryMirror.Message);

        var duplicate = Assert.Throws<SeikoException>(() =>
            Load(
                "https://a.example/index.json",
                "https://B.example/index.json",
                "HTTPS://b.example:443/index.json"
            )
        );
        Assert.Equal("config", duplicate.Code);
        Assert.Contains("duplicate", duplicate.Message);
        Assert.Contains("https://b.example/index.json", duplicate.Message);

        var userinfo = Assert.Throws<SeikoException>(() =>
            Load(
                "https://example.invalid/index.json",
                "https://user:secret@mirror.example/index.json"
            )
        );
        Assert.Equal("config", userinfo.Code);
        Assert.Contains("userinfo", userinfo.Message);
        Assert.DoesNotContain("secret", userinfo.Message);

        var fragment = Assert.Throws<SeikoException>(() =>
            Load("https://example.invalid/index.json#frag")
        );
        Assert.Equal("config", fragment.Code);

        var localMirror = Assert.Throws<SeikoException>(() =>
            Load("source/index.json", "https://mirror.example/index.json")
        );
        Assert.Equal("config", localMirror.Code);
        Assert.Contains("mirrors", localMirror.Message);

        // Declaring an empty mirrors list on a local source is still a config error.
        var localEmptyMirror = Assert.Throws<SeikoException>(() => Load("source/index.json"));
        Assert.Equal("config", localEmptyMirror.Code);
        Assert.Contains("mirrors", localEmptyMirror.Message);

        var ftpMirror = Assert.Throws<SeikoException>(() =>
            Load(
                "https://example.invalid/index.json",
                "ftp://user:pass@mirror.example/index.json?token=secret"
            )
        );
        Assert.Equal("config", ftpMirror.Code);
        Assert.DoesNotContain("user:pass", ftpMirror.Message);
        Assert.DoesNotContain("token=secret", ftpMirror.Message);
        Assert.Contains("ftp://mirror.example/index.json", ftpMirror.Message);

        // Different query and trailing slash are distinct addresses.
        Load(
            "https://example.invalid/index.json",
            "https://example.invalid/index.json?signature=1",
            "https://example.invalid/index.json/"
        );
        Assert.Equal(
            [
                "https://example.invalid/index.json?signature=1",
                "https://example.invalid/index.json/",
            ],
            Assert.Single(ConfigLoader.Load(fixture.Root).Sources).Mirrors
        );
    }

    [Fact]
    public void SourceAdd_RoundTripsMirrorsAndRejectsWithoutPartialWrite()
    {
        using var fixture = new Fixture();
        fixture.WriteConfig("win-x64");
        var client = new SeikoClient();

        client.SourceAdd(
            fixture.Root,
            "remote",
            "https://example.invalid/index.json",
            tokenHosts: ["cdn.example.invalid"],
            mirrors:
            [
                "https://mirror1.example.invalid/index.json",
                "https://mirror2.example.invalid/index.json",
            ]
        );
        var source = Assert.Single(client.ListSources(fixture.Root), item => item.Id == "remote");
        Assert.Equal(
            [
                "https://mirror1.example.invalid/index.json",
                "https://mirror2.example.invalid/index.json",
            ],
            source.Mirrors
        );
        Assert.Contains("mirrors = [", File.ReadAllText(Path.Combine(fixture.Root, "seiko.conf")));

        var before = File.ReadAllText(Path.Combine(fixture.Root, "seiko.conf"));
        var duplicate = Assert.Throws<SeikoException>(() =>
            client.SourceAdd(
                fixture.Root,
                "local",
                "https://example.invalid/index.json",
                mirrors: ["https://other.example.invalid/index.json"]
            )
        );
        Assert.Equal("config", duplicate.Code);
        Assert.Equal(before, File.ReadAllText(Path.Combine(fixture.Root, "seiko.conf")));

        var localMirrors = Assert.Throws<SeikoException>(() =>
            client.SourceAdd(
                fixture.Root,
                "bad-local",
                Path.Combine(fixture.SourceDirectory, "index.json"),
                mirrors: ["https://other.example.invalid/index.json"]
            )
        );
        Assert.Equal("config", localMirrors.Code);
        Assert.Equal(before, File.ReadAllText(Path.Combine(fixture.Root, "seiko.conf")));

        var localEmptyMirrors = Assert.Throws<SeikoException>(() =>
            client.SourceAdd(
                fixture.Root,
                "bad-local-empty",
                Path.Combine(fixture.SourceDirectory, "index.json"),
                mirrors: []
            )
        );
        Assert.Equal("config", localEmptyMirrors.Code);
        Assert.Equal(before, File.ReadAllText(Path.Combine(fixture.Root, "seiko.conf")));
    }

    [Theory]
    [InlineData("{")]
    [InlineData("{\"hello\":\"world\"}")]
    [InlineData("{\"schemaVersion\":1,\"sei\":[]}")]
    public void Sync_FallsBackToMirrorForBrokenRoot(string primaryIndex)
    {
        using var fixture = HelloFixture();
        var primaryRoot = Path.Combine(fixture.Root, "bad-primary");
        Directory.CreateDirectory(primaryRoot);
        File.WriteAllText(Path.Combine(primaryRoot, "index.json"), primaryIndex);
        using var primary = new TestHttpServer(primaryRoot);
        using var mirror = new TestHttpServer(fixture.SourceDirectory);
        WriteSourcesConfig(
            fixture,
            [SourceBlock("src", primary.BaseUrl + "index.json", [mirror.BaseUrl + "index.json"])],
            new SpecFixture("hello", "[1.0.0]")
        );

        var result = new SeikoClient().Sync(fixture.Root, fixture.StoreDirectory);

        Assert.Equal(1, result.SeiInstalled);
        Assert.Equal("hello", File.ReadAllText(Path.Combine(fixture.Root, "hello.txt")));
    }

    [Fact]
    public void Sync_FallsBackToMirrorFor404()
    {
        using var fixture = HelloFixture();
        using var server = new TestHttpServer(fixture.SourceDirectory);
        WriteSourcesConfig(
            fixture,
            [
                SourceBlock(
                    "src",
                    server.BaseUrl + "missing/index.json",
                    [server.BaseUrl + "index.json"]
                ),
            ],
            new SpecFixture("hello", "[1.0.0]")
        );

        var result = new SeikoClient().Sync(fixture.Root, fixture.StoreDirectory);

        Assert.Equal(1, result.SeiInstalled);
    }

    [Fact]
    public void Sync_FallsBackToMirrorAfterNetworkFailure()
    {
        using var fixture = HelloFixture();
        using var mirror = new TestHttpServer(fixture.SourceDirectory);
        var (portHolder, closedPort) = ReserveClosedPort();
        using var heldPort = portHolder;
        WriteSourcesConfig(
            fixture,
            [
                SourceBlock(
                    "src",
                    $"http://127.0.0.1:{closedPort}/index.json",
                    [mirror.BaseUrl + "index.json"]
                ),
            ],
            new SpecFixture("hello", "[1.0.0]")
        );

        var result = new SeikoClient().Sync(fixture.Root, fixture.StoreDirectory);

        Assert.Equal(1, result.SeiInstalled);
    }

    [Fact]
    public void Sync_TriesLocationsInDeclarationOrder()
    {
        using var fixture = HelloFixture();
        using var server = new TestHttpServer(fixture.SourceDirectory);
        WriteSourcesConfig(
            fixture,
            [
                SourceBlock(
                    "src",
                    server.BaseUrl + "missing-primary/index.json",
                    [server.BaseUrl + "missing-mirror1/index.json", server.BaseUrl + "index.json"]
                ),
            ],
            new SpecFixture("hello", "[1.0.0]")
        );

        var result = new SeikoClient().Sync(fixture.Root, fixture.StoreDirectory);

        Assert.Equal(1, result.SeiInstalled);
        Assert.Equal(
            ["/missing-primary/index.json", "/missing-mirror1/index.json", "/index.json"],
            server.Requests.Take(3).Select(request => request.Path).ToArray()
        );
    }

    [Fact]
    public void Sync_FallsBackToMirrorAfterRootReadTimeout()
    {
        using var fixture = HelloFixture();
        File.WriteAllText(
            Path.Combine(fixture.SourceDirectory, "slow.json"),
            "{\"schemaVersion\":2,\"sei\":[]}"
        );
        using var primary = new TestHttpServer(fixture.SourceDirectory)
        {
            StallBodyPath = "slow.json",
            StallDelay = TimeSpan.FromSeconds(10),
        };
        using var mirror = new TestHttpServer(fixture.SourceDirectory);
        WriteSourcesConfig(
            fixture,
            [SourceBlock("src", primary.BaseUrl + "slow.json", [mirror.BaseUrl + "index.json"])],
            new SpecFixture("hello", "[1.0.0]")
        );
        var prior = HttpSource.IdleTimeoutOverride;
        HttpSource.IdleTimeoutOverride = TimeSpan.FromMilliseconds(500);
        try
        {
            var result = new SeikoClient().Sync(fixture.Root, fixture.StoreDirectory);

            Assert.Equal(1, result.SeiInstalled);
            Assert.Contains(primary.Requests, request => request.Path == "/slow.json");
            Assert.Contains(mirror.Requests, request => request.Path == "/index.json");
        }
        finally
        {
            HttpSource.IdleTimeoutOverride = prior;
        }
    }

    [Fact]
    public void SourceStatus_ReportsTimedOutLocationAndStillProbesMirror()
    {
        using var fixture = HelloFixture();
        using var primary = new TestHttpServer(fixture.SourceDirectory)
        {
            StallBodyPath = "index.json",
            StallDelay = TimeSpan.FromSeconds(10),
        };
        using var mirror = new TestHttpServer(fixture.SourceDirectory);
        var primaryUrl = primary.BaseUrl + "index.json";
        var mirrorUrl = mirror.BaseUrl + "index.json";
        WriteSourcesConfig(fixture, [SourceBlock("src", primaryUrl, [mirrorUrl])]);
        var prior = HttpSource.IdleTimeoutOverride;
        HttpSource.IdleTimeoutOverride = TimeSpan.FromMilliseconds(500);
        try
        {
            var status = Assert.Single(
                new SeikoClient().SourceStatus(fixture.Root, storeRoot: fixture.StoreDirectory)
            );

            Assert.True(status.Reachable);
            Assert.Equal(mirrorUrl, status.Selected);
            Assert.False(status.Locations[0].Reachable);
            Assert.Contains(status.Locations[0].Problems, problem => problem.Contains("timed out"));
            Assert.True(status.Locations[1].Reachable);
            Assert.True(status.Locations[1].Selected);
            Assert.Contains(mirror.Requests, request => request.Path == "/index.json");
        }
        finally
        {
            HttpSource.IdleTimeoutOverride = prior;
        }
    }

    [Fact]
    public async Task HttpSource_TimeoutOverrideIsIsolatedPerExecutionContext()
    {
        var prior = HttpSource.IdleTimeoutOverride;
        HttpSource.IdleTimeoutOverride = TimeSpan.FromMilliseconds(50);
        try
        {
            var ready = new TaskCompletionSource(
                TaskCreationOptions.RunContinuationsAsynchronously
            );
            var changed = Task.Run(async () =>
            {
                HttpSource.IdleTimeoutOverride = TimeSpan.FromMilliseconds(123);
                ready.SetResult();
                await Task.Delay(50);
                Assert.Equal(TimeSpan.FromMilliseconds(123), HttpSource.IdleTimeoutOverride);
            });

            await ready.Task;
            Assert.Equal(TimeSpan.FromMilliseconds(50), HttpSource.IdleTimeoutOverride);
            await changed;
            Assert.Equal(TimeSpan.FromMilliseconds(50), HttpSource.IdleTimeoutOverride);
        }
        finally
        {
            HttpSource.IdleTimeoutOverride = prior;
        }
    }

    [Fact]
    public async Task HttpSource_TimeoutOverridesApplyIndependentlyToParallelRequests()
    {
        using var fixture = HelloFixture();
        File.WriteAllText(
            Path.Combine(fixture.SourceDirectory, "slow.json"),
            "{\"schemaVersion\":2,\"sei\":[]}"
        );
        using var server = new TestHttpServer(fixture.SourceDirectory)
        {
            StallBodyPath = "slow.json",
            StallDelay = TimeSpan.FromMilliseconds(600),
        };
        var config = new SourceConfig { Id = "src", Index = server.BaseUrl + "slow.json" };
        var shortReady = new TaskCompletionSource(
            TaskCreationOptions.RunContinuationsAsynchronously
        );
        var longReady = new TaskCompletionSource(
            TaskCreationOptions.RunContinuationsAsynchronously
        );
        var go = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);

        async Task<(bool Succeeded, string? Error)> FetchAsync(
            TimeSpan timeout,
            TaskCompletionSource ready
        )
        {
            var prior = HttpSource.IdleTimeoutOverride;
            HttpSource.IdleTimeoutOverride = timeout;
            try
            {
                ready.SetResult();
                await go.Task;
                try
                {
                    using var session = new DownloadSession(1, CancellationToken.None);
                    using var source = new HttpSource(
                        config,
                        proxy: null,
                        session,
                        metadataRoot: null,
                        offline: false
                    );
                    _ = source.Index;
                    return (true, null);
                }
                catch (Exception ex)
                {
                    return (false, ex.Message);
                }
            }
            finally
            {
                HttpSource.IdleTimeoutOverride = prior;
            }
        }

        var shortTask = Task.Run(() => FetchAsync(TimeSpan.FromMilliseconds(150), shortReady));
        var longTask = Task.Run(() => FetchAsync(TimeSpan.FromSeconds(3), longReady));
        await Task.WhenAll(shortReady.Task, longReady.Task);
        go.SetResult();

        var shortResult = await shortTask;
        var longResult = await longTask;

        Assert.True(longResult.Succeeded, longResult.Error);
        Assert.False(shortResult.Succeeded);
        Assert.Contains("timed out", shortResult.Error);
    }

    [Fact]
    public void SourceStatus_ProbesAllTimedOutLocationsIndependently()
    {
        using var fixture = HelloFixture();
        using var primary = new TestHttpServer(fixture.SourceDirectory)
        {
            StallBodyPath = "index.json",
            StallDelay = TimeSpan.FromSeconds(10),
        };
        using var mirror = new TestHttpServer(fixture.SourceDirectory)
        {
            StallBodyPath = "index.json",
            StallDelay = TimeSpan.FromSeconds(10),
        };
        var primaryUrl = primary.BaseUrl + "index.json";
        var mirrorUrl = mirror.BaseUrl + "index.json";
        WriteSourcesConfig(fixture, [SourceBlock("src", primaryUrl, [mirrorUrl])]);
        var prior = HttpSource.IdleTimeoutOverride;
        HttpSource.IdleTimeoutOverride = TimeSpan.FromMilliseconds(500);
        try
        {
            var watch = System.Diagnostics.Stopwatch.StartNew();
            var status = Assert.Single(
                new SeikoClient().SourceStatus(fixture.Root, storeRoot: fixture.StoreDirectory)
            );
            watch.Stop();

            Assert.False(status.Reachable);
            Assert.Null(status.Selected);
            Assert.Equal(2, status.Locations.Count);
            Assert.All(status.Locations, location =>
            {
                Assert.False(location.Reachable);
                Assert.Contains(location.Problems, problem => problem.Contains("timed out"));
            });
            Assert.True(watch.Elapsed >= TimeSpan.FromMilliseconds(800));
        }
        finally
        {
            HttpSource.IdleTimeoutOverride = prior;
        }
    }

    [Fact]
    public void HttpSource_AllLocationsFailAggregatesSanitizedUrlsAndReasons()
    {
        using var fixture = HelloFixture();
        using var server = new TestHttpServer(fixture.SourceDirectory);
        File.WriteAllText(Path.Combine(fixture.SourceDirectory, "bad-mirror.json"), "{");
        WriteSourcesConfig(
            fixture,
            [
                SourceBlock(
                    "src",
                    server.BaseUrl + "missing/index.json?token=PRIMARY_SECRET",
                    [server.BaseUrl + "bad-mirror.json?token=MIRROR_SECRET"]
                ),
            ],
            new SpecFixture("hello", "[1.0.0]")
        );

        var error = Assert.Throws<SeikoException>(() =>
            new SeikoClient().Sync(fixture.Root, fixture.StoreDirectory)
        );

        Assert.Equal("source", error.Code);
        Assert.Contains(server.BaseUrl + "missing/index.json", error.Message);
        Assert.Contains(server.BaseUrl + "bad-mirror.json", error.Message);
        Assert.Contains("404", error.Message);
        Assert.Contains("invalid index", error.Message);
        Assert.DoesNotContain("PRIMARY_SECRET", error.Message);
        Assert.DoesNotContain("MIRROR_SECRET", error.Message);
    }

    [Fact]
    public void Sync_SkipsMirrorWhenPrimaryIsHealthy()
    {
        using var fixture = HelloFixture();
        using var primary = new TestHttpServer(fixture.SourceDirectory);
        using var mirror = new TestHttpServer(fixture.SourceDirectory);
        WriteSourcesConfig(
            fixture,
            [SourceBlock("src", primary.BaseUrl + "index.json", [mirror.BaseUrl + "index.json"])],
            new SpecFixture("hello", "[1.0.0]")
        );

        var result = new SeikoClient().Sync(fixture.Root, fixture.StoreDirectory);

        Assert.Equal(1, result.SeiInstalled);
        Assert.Empty(mirror.Requests);
    }

    [Fact]
    public void HttpSource_SelectedLocationIsStickyAfterName404()
    {
        using var fixture = HelloFixture();
        var primaryRoot = Path.Combine(fixture.Root, "primary-index-only");
        Directory.CreateDirectory(primaryRoot);
        File.Copy(
            Path.Combine(fixture.SourceDirectory, "index.json"),
            Path.Combine(primaryRoot, "index.json")
        );
        using var primary = new TestHttpServer(primaryRoot);
        using var mirror = new TestHttpServer(fixture.SourceDirectory);
        WriteSourcesConfig(
            fixture,
            [SourceBlock("src", primary.BaseUrl + "index.json", [mirror.BaseUrl + "index.json"])],
            new SpecFixture("hello", "[1.0.0]")
        );

        var error = Assert.Throws<SeikoException>(() =>
            new SeikoClient().Info(fixture.Root, "hello", storeRoot: fixture.StoreDirectory)
        );

        Assert.Equal("source", error.Code);
        Assert.Contains("not found", error.Message);
        Assert.Empty(mirror.Requests);
    }

    [Fact]
    public void HttpSource_SelectedFirstMirrorIsStickyAfterName404WithAnotherMirror()
    {
        using var fixture = HelloFixture();
        var primaryRoot = Path.Combine(fixture.Root, "primary-empty");
        var mirror1Root = Path.Combine(fixture.Root, "mirror1-index-only");
        Directory.CreateDirectory(primaryRoot);
        Directory.CreateDirectory(mirror1Root);
        File.Copy(
            Path.Combine(fixture.SourceDirectory, "index.json"),
            Path.Combine(mirror1Root, "index.json")
        );
        using var primary = new TestHttpServer(primaryRoot);
        using var mirror1 = new TestHttpServer(mirror1Root);
        using var mirror2 = new TestHttpServer(fixture.SourceDirectory);
        WriteSourcesConfig(
            fixture,
            [
                SourceBlock(
                    "src",
                    primary.BaseUrl + "index.json",
                    [mirror1.BaseUrl + "index.json", mirror2.BaseUrl + "index.json"]
                ),
            ],
            new SpecFixture("hello", "[1.0.0]")
        );

        var error = Assert.Throws<SeikoException>(() =>
            new SeikoClient().Info(fixture.Root, "hello", storeRoot: fixture.StoreDirectory)
        );

        Assert.Equal("source", error.Code);
        Assert.Contains("not found", error.Message);
        Assert.Contains(mirror1.Requests, request => request.Path == "/index.json");
        Assert.Contains(mirror1.Requests, request => request.Path == "/sei/hello.json");
        Assert.Empty(mirror2.Requests);
    }

    [Fact]
    public void HttpSource_UsesMirrorHostTokenAndResolvesRelativeArtifactsAgainstIt()
    {
        const string PrimaryHost = "primary.example";
        const string MirrorHost = "mirror.example";
        var primaryVariable = HttpSource.TokenEnvironmentName(PrimaryHost);
        var mirrorVariable = HttpSource.TokenEnvironmentName(MirrorHost);
        var priorPrimary = Environment.GetEnvironmentVariable(primaryVariable);
        var priorMirror = Environment.GetEnvironmentVariable(mirrorVariable);
        Environment.SetEnvironmentVariable(primaryVariable, "primary-token");
        Environment.SetEnvironmentVariable(mirrorVariable, "mirror-token");
        try
        {
            var indexJson = JsonSerializer.SerializeToUtf8Bytes(
                new IndexRoot { Sei = ["hello"] },
                SeikoJsonContext.Default.IndexRoot
            );
            var handler = new RoutingHandler(uri =>
                uri.Host == PrimaryHost
                    ? new HttpResponseMessage(HttpStatusCode.NotFound)
                    : new HttpResponseMessage(HttpStatusCode.OK)
                    {
                        Content = new ByteArrayContent(indexJson),
                    }
            );
            using var session = new DownloadSession(1, CancellationToken.None);
            using var source = new HttpSource(
                new SourceConfig
                {
                    Id = "src",
                    Index = $"https://{PrimaryHost}/index.json",
                    Mirrors = [$"https://{MirrorHost}/index.json"],
                },
                proxy: null,
                session,
                metadataRoot: null,
                offline: false,
                handler
            );

            Assert.Equal(2, handler.Requests.Count);
            Assert.Equal("Bearer primary-token", handler.Requests[0].Authorization);
            Assert.Equal("Bearer mirror-token", handler.Requests[1].Authorization);
            Assert.Equal(
                "https://mirror.example/artifacts/hello.zip",
                source.ResolveArtifact(new ArtifactLocation { Url = "artifacts/hello.zip" })
            );
            Assert.Equal(
                "https://cdn.example/hello.zip",
                source.ResolveArtifact(
                    new ArtifactLocation { Url = "https://cdn.example/hello.zip" }
                )
            );
        }
        finally
        {
            Environment.SetEnvironmentVariable(primaryVariable, priorPrimary);
            Environment.SetEnvironmentVariable(mirrorVariable, priorMirror);
        }
    }

    [Fact]
    public void HttpSource_IsolatesTokensAcrossMultipleMirrors()
    {
        const string PrimaryHost = "primary.example";
        const string Mirror1Host = "mirror1.example";
        const string Mirror2Host = "mirror2.example";
        var primaryVariable = HttpSource.TokenEnvironmentName(PrimaryHost);
        var mirror1Variable = HttpSource.TokenEnvironmentName(Mirror1Host);
        var mirror2Variable = HttpSource.TokenEnvironmentName(Mirror2Host);
        var priorPrimary = Environment.GetEnvironmentVariable(primaryVariable);
        var priorMirror1 = Environment.GetEnvironmentVariable(mirror1Variable);
        var priorMirror2 = Environment.GetEnvironmentVariable(mirror2Variable);
        Environment.SetEnvironmentVariable(primaryVariable, "primary-token");
        Environment.SetEnvironmentVariable(mirror1Variable, "mirror1-token");
        Environment.SetEnvironmentVariable(mirror2Variable, "mirror2-token");
        try
        {
            var indexJson = JsonSerializer.SerializeToUtf8Bytes(
                new IndexRoot { Sei = ["hello"] },
                SeikoJsonContext.Default.IndexRoot
            );
            var handler = new RoutingHandler(uri =>
                uri.Host == Mirror2Host
                    ? new HttpResponseMessage(HttpStatusCode.OK)
                    {
                        Content = new ByteArrayContent(indexJson),
                    }
                    : new HttpResponseMessage(HttpStatusCode.NotFound)
            );
            using var session = new DownloadSession(1, CancellationToken.None);
            using var source = new HttpSource(
                new SourceConfig
                {
                    Id = "src",
                    Index = $"https://{PrimaryHost}/index.json",
                    Mirrors =
                    [
                        $"https://{Mirror1Host}/index.json",
                        $"https://{Mirror2Host}/index.json",
                    ],
                },
                proxy: null,
                session,
                metadataRoot: null,
                offline: false,
                handler
            );

            Assert.Equal(3, handler.Requests.Count);
            Assert.Equal("Bearer primary-token", handler.Requests[0].Authorization);
            Assert.Equal("Bearer mirror1-token", handler.Requests[1].Authorization);
            Assert.Equal("Bearer mirror2-token", handler.Requests[2].Authorization);
            Assert.Equal(
                "https://mirror2.example/artifacts/hello.zip",
                source.ResolveArtifact(new ArtifactLocation { Url = "artifacts/hello.zip" })
            );
        }
        finally
        {
            Environment.SetEnvironmentVariable(primaryVariable, priorPrimary);
            Environment.SetEnvironmentVariable(mirror1Variable, priorMirror1);
            Environment.SetEnvironmentVariable(mirror2Variable, priorMirror2);
        }
    }

    private static void CacheHelloSourceMetadata(Fixture fixture, Uri location)
    {
        var index = JsonSerializer.Deserialize(
            File.ReadAllBytes(Path.Combine(fixture.SourceDirectory, "index.json")),
            SeikoJsonContext.Default.IndexRoot
        )!;
        MetadataCache.Write(
            MetadataCache.PathFor(fixture.StoreDirectory, location.AbsoluteUri),
            index,
            SeikoJsonContext.Default.IndexRoot
        );
        var sei = JsonSerializer.Deserialize(
            File.ReadAllBytes(Path.Combine(fixture.SourceDirectory, "sei", "hello.json")),
            SeikoJsonContext.Default.SeiIndex
        )!;
        MetadataCache.Write(
            MetadataCache.PathFor(
                fixture.StoreDirectory,
                new Uri(location, "sei/hello.json").AbsoluteUri
            ),
            sei,
            SeikoJsonContext.Default.SeiIndex
        );
    }

    [Fact]
    public void Offline_SelectsFirstValidCachedRootAndReplaysFromMirror()
    {
        using var fixture = HelloFixture();
        using var server = new TestHttpServer(fixture.SourceDirectory);
        var localIndex = Path.Combine(fixture.SourceDirectory, "index.json").Replace('\\', '/');
        WriteSourcesConfig(
            fixture,
            [SourceBlock("src", localIndex)],
            new SpecFixture("hello", "[1.0.0]")
        );
        var client = new SeikoClient();
        client.Sync(fixture.Root, fixture.StoreDirectory);
        var primaryUrl = server.BaseUrl + "missing/index.json";
        var mirrorUrl = server.BaseUrl + "index.json";
        WriteSourcesConfig(
            fixture,
            [SourceBlock("src", primaryUrl, [mirrorUrl])],
            new SpecFixture("hello", "[1.0.0]")
        );
        CacheHelloSourceMetadata(fixture, new Uri(mirrorUrl));

        var info = client.Info(
            fixture.Root,
            "hello",
            offline: true,
            storeRoot: fixture.StoreDirectory
        );
        var replay = client.Sync(
            fixture.Root,
            fixture.StoreDirectory,
            mode: SyncMode.Locked,
            offline: true
        );

        Assert.Equal("hello", info.Name);
        Assert.Equal(1, replay.SeiInstalled);
        Assert.Empty(server.Requests);
    }

    [Fact]
    public void SourceStatus_OfflinePrefersValidPrimaryCacheAndMakesNoRequests()
    {
        using var fixture = HelloFixture();
        using var server = new TestHttpServer(fixture.SourceDirectory);
        var primary = new Uri(server.BaseUrl + "primary/index.json");
        var mirror = new Uri(server.BaseUrl + "mirror/index.json");
        WriteSourcesConfig(
            fixture,
            [SourceBlock("src", primary.AbsoluteUri, [mirror.AbsoluteUri])]
        );
        MetadataCache.Write(
            MetadataCache.PathFor(fixture.StoreDirectory, primary.AbsoluteUri),
            new IndexRoot { Sei = ["hello"] },
            SeikoJsonContext.Default.IndexRoot
        );
        MetadataCache.Write(
            MetadataCache.PathFor(fixture.StoreDirectory, mirror.AbsoluteUri),
            new IndexRoot { Sei = ["one", "two"] },
            SeikoJsonContext.Default.IndexRoot
        );

        var status = Assert.Single(
            new SeikoClient().SourceStatus(
                fixture.Root,
                offline: true,
                storeRoot: fixture.StoreDirectory
            )
        );

        Assert.True(status.Reachable);
        Assert.Equal(primary.AbsoluteUri, status.Selected);
        Assert.Equal(1, status.SeiCount);
        Assert.Equal(2, status.Locations.Count);
        Assert.True(status.Locations[0].Reachable);
        Assert.True(status.Locations[0].Selected);
        Assert.True(status.Locations[1].Reachable);
        Assert.False(status.Locations[1].Selected);
        Assert.Equal(2, status.Locations[1].SeiCount);
        Assert.Empty(server.Requests);
    }

    [Fact]
    public void SourceUrls_OfflineSelectionPrefersFirstValidCachedRoot()
    {
        using var fixture = new Fixture();
        var primary = new Uri("https://primary.example/index.json");
        var mirror = new Uri("https://mirror.example/index.json");
        var config = new SourceConfig
        {
            Id = "src",
            Index = primary.AbsoluteUri,
            Mirrors = [mirror.AbsoluteUri],
        };
        var primaryPath = MetadataCache.PathFor(fixture.StoreDirectory, primary.AbsoluteUri);
        var mirrorPath = MetadataCache.PathFor(fixture.StoreDirectory, mirror.AbsoluteUri);
        MetadataCache.Write(
            primaryPath,
            new IndexRoot { Sei = ["a"] },
            SeikoJsonContext.Default.IndexRoot
        );
        MetadataCache.Write(
            mirrorPath,
            new IndexRoot { Sei = ["b"] },
            SeikoJsonContext.Default.IndexRoot
        );

        Assert.Equal(primary, SourceUrls.SelectOfflineLocation(config, fixture.StoreDirectory));

        // A cached primary that is not a valid root is skipped for a valid mirror.
        File.WriteAllText(primaryPath, "{\"hello\":\"world\"}");
        Assert.Equal(mirror, SourceUrls.SelectOfflineLocation(config, fixture.StoreDirectory));

        File.Delete(mirrorPath);
        Assert.Equal(primary, SourceUrls.SelectOfflineLocation(config, fixture.StoreDirectory));
        var (location, cached) = SourceUrls.FindFirstCachedLocation(
            fixture.StoreDirectory,
            [primary, mirror]
        );
        Assert.Equal(primary, location);
        Assert.Null(cached);
    }

    [Fact]
    public void SourceStatus_ProbesAllLocationsAndSelectsFirstUsableMirror()
    {
        using var fixture = HelloFixture();
        using var server = new TestHttpServer(fixture.SourceDirectory);
        var primaryUrl = server.BaseUrl + "missing/index.json";
        var mirrorUrl = server.BaseUrl + "index.json";
        WriteSourcesConfig(fixture, [SourceBlock("src", primaryUrl, [mirrorUrl])]);

        var status = Assert.Single(
            new SeikoClient().SourceStatus(fixture.Root, storeRoot: fixture.StoreDirectory)
        );

        Assert.True(status.Reachable);
        Assert.Equal(mirrorUrl, status.Selected);
        Assert.Equal(1, status.SeiCount);
        Assert.True(status.CatalogPresent);
        Assert.Equal(2, status.Locations.Count);
        Assert.False(status.Locations[0].Reachable);
        Assert.False(status.Locations[0].Selected);
        Assert.NotEmpty(status.Locations[0].Problems);
        Assert.True(status.Locations[1].Reachable);
        Assert.True(status.Locations[1].Selected);
        Assert.Contains(status.Problems, problem => problem.Contains(primaryUrl));
        Assert.Contains(server.Requests, request => request.Path == "/index.json");
        Assert.Contains(server.Requests, request => request.Path == "/catalog.json");
    }

    [Fact]
    public void SourceStatus_ProbesHealthyPrimaryAndReportsMirrorFailureWithoutFailing()
    {
        using var fixture = HelloFixture();
        using var server = new TestHttpServer(fixture.SourceDirectory);
        var primaryUrl = server.BaseUrl + "index.json";
        var mirrorUrl = server.BaseUrl + "missing/index.json";
        WriteSourcesConfig(fixture, [SourceBlock("src", primaryUrl, [mirrorUrl])]);

        var status = Assert.Single(
            new SeikoClient().SourceStatus(fixture.Root, storeRoot: fixture.StoreDirectory)
        );

        Assert.True(status.Reachable);
        Assert.Equal(primaryUrl, status.Selected);
        Assert.Equal(2, status.Locations.Count);
        Assert.True(status.Locations[0].Selected);
        Assert.False(status.Locations[1].Reachable);
        Assert.False(status.Locations[1].Selected);
        Assert.Contains(status.Problems, problem => problem.Contains(mirrorUrl));
        Assert.Contains(server.Requests, request => request.Path == "/missing/index.json");
    }

    [Fact]
    public void SourceStatus_OfflineUsesOnlyCachePerLocation()
    {
        using var fixture = HelloFixture();
        var primary = new Uri("https://primary.example/index.json");
        var mirror = new Uri("https://mirror.example/index.json");
        WriteSourcesConfig(
            fixture,
            [SourceBlock("src", primary.AbsoluteUri, [mirror.AbsoluteUri])]
        );
        MetadataCache.Write(
            MetadataCache.PathFor(fixture.StoreDirectory, mirror.AbsoluteUri),
            new IndexRoot { Sei = ["hello"] },
            SeikoJsonContext.Default.IndexRoot
        );

        var status = Assert.Single(
            new SeikoClient().SourceStatus(
                fixture.Root,
                offline: true,
                storeRoot: fixture.StoreDirectory
            )
        );

        Assert.True(status.Reachable);
        Assert.Equal(mirror.AbsoluteUri, status.Selected);
        Assert.False(status.Locations[0].Reachable);
        Assert.True(status.Locations[1].Reachable);
        Assert.True(status.Locations[1].Selected);
    }

    [Fact]
    public void SourceStatus_SelectsMirrorWhenPrimarySchemaIsUnsupported()
    {
        using var fixture = HelloFixture();
        var primaryRoot = Path.Combine(fixture.Root, "primary-bad-schema");
        Directory.CreateDirectory(primaryRoot);
        File.WriteAllText(
            Path.Combine(primaryRoot, "index.json"),
            "{\"schemaVersion\":1,\"sei\":[]}"
        );
        using var primary = new TestHttpServer(primaryRoot);
        using var mirror = new TestHttpServer(fixture.SourceDirectory);
        var primaryUrl = primary.BaseUrl + "index.json";
        var mirrorUrl = mirror.BaseUrl + "index.json";
        WriteSourcesConfig(fixture, [SourceBlock("src", primaryUrl, [mirrorUrl])]);

        var status = Assert.Single(
            new SeikoClient().SourceStatus(fixture.Root, storeRoot: fixture.StoreDirectory)
        );

        Assert.True(status.Reachable);
        Assert.Equal(mirrorUrl, status.Selected);
        Assert.Equal(1, status.SeiCount);
        Assert.True(status.CatalogPresent);
        Assert.False(status.Locations[0].Reachable);
        Assert.True(status.Locations[1].Selected);
        Assert.Contains(status.Problems, problem =>
            problem.Contains(primaryUrl) && problem.Contains("schemaVersion")
        );

        var env = new Dictionary<string, string> { ["SEIKO_STORE"] = fixture.StoreDirectory };
        var cli = Cli.Run(["source", "status", "--root", fixture.Root, "--json"], env);
        Assert.Equal(0, cli.ExitCode);
        var row = JsonNode.Parse(cli.Stdout)!["data"]!
            .AsArray()
            .Single(item => item!["id"]!.GetValue<string>() == "src")!;
        Assert.Equal(mirrorUrl, row["selected"]!.GetValue<string>());
    }

    [Fact]
    public void Cli_SourceStatusAllLocationsFailExitsOneWithNullSelected()
    {
        using var fixture = HelloFixture();
        using var server = new TestHttpServer(fixture.SourceDirectory);
        var primaryUrl = server.BaseUrl + "missing-one/index.json";
        var mirrorUrl = server.BaseUrl + "missing-two/index.json";
        WriteSourcesConfig(fixture, [SourceBlock("src", primaryUrl, [mirrorUrl])]);
        var env = new Dictionary<string, string> { ["SEIKO_STORE"] = fixture.StoreDirectory };

        var json = Cli.Run(["source", "status", "--root", fixture.Root, "--json"], env);

        Assert.Equal(1, json.ExitCode);
        var row = JsonNode.Parse(json.Stdout)!["data"]!
            .AsArray()
            .Single(item => item!["id"]!.GetValue<string>() == "src")!
            .AsObject();
        Assert.False(row["reachable"]!.GetValue<bool>());
        Assert.True(row.ContainsKey("selected"));
        Assert.Null(row["selected"]);
        Assert.True(row.ContainsKey("seiCount"));
        Assert.Null(row["seiCount"]);
        Assert.False(row["catalogPresent"]!.GetValue<bool>());
        var locations = row["locations"]!.AsArray();
        Assert.Equal(2, locations.Count);
        Assert.All(locations, location => Assert.False(location!["reachable"]!.GetValue<bool>()));
        Assert.All(locations, location => Assert.False(location!["selected"]!.GetValue<bool>()));
        Assert.Contains(row["problems"]!.AsArray(), problem =>
            problem!.GetValue<string>().Contains(primaryUrl)
        );
        Assert.Contains(row["problems"]!.AsArray(), problem =>
            problem!.GetValue<string>().Contains(mirrorUrl)
        );

        var human = Cli.Run(["source", "status", "--root", fixture.Root], env);
        Assert.Equal(1, human.ExitCode);
        Assert.Contains(primaryUrl, human.Stdout);
        Assert.Contains(mirrorUrl, human.Stdout);
    }

    [Fact]
    public void Cli_SourceAddMirrorsListAndStatusExitZeroWhenMirrorWorks()
    {
        using var fixture = HelloFixture();
        using var server = new TestHttpServer(fixture.SourceDirectory);
        fixture.WriteConfig("win-x64");
        var primaryUrl = server.BaseUrl + "missing/index.json";
        var mirrorUrl = server.BaseUrl + "index.json";
        var env = new Dictionary<string, string> { ["SEIKO_STORE"] = fixture.StoreDirectory };

        var add = Cli.Run(
            [
                "source",
                "add",
                "src",
                primaryUrl,
                "--mirror",
                mirrorUrl,
                "--root",
                fixture.Root,
                "--json",
            ],
            env
        );
        Assert.Equal(0, add.ExitCode);
        var added = JsonNode.Parse(add.Stdout)!["data"]!
            .AsArray()
            .Single(item => item!["id"]!.GetValue<string>() == "src")!;
        Assert.Equal(mirrorUrl, added["mirrors"]![0]!.GetValue<string>());

        var list = Cli.Run(["source", "list", "--root", fixture.Root, "--json"], env);
        Assert.Equal(0, list.ExitCode);
        var listed = JsonNode.Parse(list.Stdout)!["data"]!
            .AsArray()
            .Single(item => item!["id"]!.GetValue<string>() == "src")!;
        Assert.Equal(mirrorUrl, listed["mirrors"]![0]!.GetValue<string>());
        var humanList = Cli.Run(["source", "list", "--root", fixture.Root], env);
        Assert.Equal(0, humanList.ExitCode);
        Assert.Contains("ID\tINDEX\tMIRRORS\tTOKEN HOSTS", humanList.Stdout);
        Assert.Contains(mirrorUrl, humanList.Stdout);

        var jsonStatus = Cli.Run(["source", "status", "--root", fixture.Root, "--json"], env);
        Assert.Equal(0, jsonStatus.ExitCode);
        var row = JsonNode.Parse(jsonStatus.Stdout)!["data"]!
            .AsArray()
            .Single(item => item!["id"]!.GetValue<string>() == "src")!;
        Assert.True(row["reachable"]!.GetValue<bool>());
        Assert.Equal(mirrorUrl, row["selected"]!.GetValue<string>());
        Assert.Equal(2, row["locations"]!.AsArray().Count);
        Assert.Contains(row["problems"]!.AsArray(), problem =>
            problem!.GetValue<string>().Contains(primaryUrl)
        );

        var humanStatus = Cli.Run(["source", "status", "--root", fixture.Root], env);
        Assert.Equal(0, humanStatus.ExitCode);
        Assert.Contains("* " + mirrorUrl, humanStatus.Stdout);
        Assert.Contains(primaryUrl, humanStatus.Stdout);
        Assert.Contains("unreachable", humanStatus.Stdout);
    }

    [Fact]
    public void Cli_RepeatedMirrorsRoundTripAndSourceRemoveDeletesMirrors()
    {
        using var fixture = new Fixture();
        fixture.WriteConfig("win-x64");
        var env = new Dictionary<string, string> { ["SEIKO_STORE"] = fixture.StoreDirectory };
        var mirror1 = "https://m1.example.invalid/index.json";
        var mirror2 = "https://m2.example.invalid/index.json";

        var add = Cli.Run(
            [
                "source",
                "add",
                "remote",
                "https://example.invalid/index.json",
                "--mirror",
                mirror1,
                "--mirror",
                mirror2,
                "--root",
                fixture.Root,
                "--json",
            ],
            env
        );
        Assert.Equal(0, add.ExitCode);
        var added = JsonNode.Parse(add.Stdout)!["data"]!
            .AsArray()
            .Single(item => item!["id"]!.GetValue<string>() == "remote")!;
        Assert.Equal(
            [mirror1, mirror2],
            added["mirrors"]!.AsArray().Select(node => node!.GetValue<string>()).ToArray()
        );

        var remove = Cli.Run(["source", "remove", "remote", "--root", fixture.Root, "--json"], env);
        Assert.Equal(0, remove.ExitCode);
        Assert.DoesNotContain(JsonNode.Parse(remove.Stdout)!["data"]!.AsArray(), item =>
            item!["id"]!.GetValue<string>() == "remote"
        );
        var config = File.ReadAllText(Path.Combine(fixture.Root, "seiko.conf"));
        Assert.DoesNotContain(mirror1, config);
        Assert.DoesNotContain(mirror2, config);
        Assert.Contains("local", config);
    }

    [Fact]
    public void Mcp_SourceAddListAndStatusExposeMirrorsAndLocations()
    {
        using var fixture = HelloFixture();
        using var server = new TestHttpServer(fixture.SourceDirectory);
        fixture.WriteConfig("win-x64");
        var primaryUrl = server.BaseUrl + "missing/index.json";
        var mirrorUrl = server.BaseUrl + "index.json";
        var mcp = new Seiko.McpServer.SeikoMcpServer(
            fixture.Root,
            allowMutations: true,
            defaultStore: fixture.StoreDirectory
        );

        var add = CallTool(
            mcp,
            "source_add",
            new JsonObject
            {
                ["root"] = fixture.Root,
                ["id"] = "src",
                ["index"] = primaryUrl,
                ["mirrors"] = new JsonArray(mirrorUrl),
            }
        );
        Assert.False(add["isError"]!.GetValue<bool>());
        var added = JsonNode
            .Parse(ToolText(add))!
            .AsArray()
            .Single(item => item!["id"]!.GetValue<string>() == "src")!;
        Assert.Equal(mirrorUrl, added["mirrors"]![0]!.GetValue<string>());

        var list = CallTool(mcp, "source_list", new JsonObject { ["root"] = fixture.Root });
        Assert.False(list["isError"]!.GetValue<bool>());
        var listed = JsonNode
            .Parse(ToolText(list))!
            .AsArray()
            .Single(item => item!["id"]!.GetValue<string>() == "src")!;
        Assert.Equal(mirrorUrl, Assert.Single(listed["mirrors"]!.AsArray())!.GetValue<string>());

        var status = CallTool(mcp, "source_status", new JsonObject { ["root"] = fixture.Root });
        Assert.False(status["isError"]!.GetValue<bool>());
        var row = JsonNode
            .Parse(ToolText(status))!
            .AsArray()
            .Single(item => item!["id"]!.GetValue<string>() == "src")!;
        Assert.True(row["reachable"]!.GetValue<bool>());
        Assert.Equal(mirrorUrl, row["selected"]!.GetValue<string>());
        Assert.True(row["catalogPresent"]!.GetValue<bool>());
        Assert.Equal(1, row["seiCount"]!.GetValue<int>());
        Assert.Equal(2, row["locations"]!.AsArray().Count);
        Assert.True(row["locations"]![1]!["selected"]!.GetValue<bool>());
    }

    [Theory]
    [InlineData("#prod/index.json")]
    [InlineData("pkg@v1/index.json")]
    [InlineData("@team/index.json")]
    [InlineData("pkg#1/index.json")]
    [InlineData("dir/pkg#1/index.json")]
    [InlineData("pkg@v1.2/index.json")]
    [InlineData("alice@example.org/index.json")]
    [InlineData("a@localhost/index.json")]
    public void SourceStatus_PreservesLocalPathAtAndHashCharacters(string configured)
    {
        using var fixture = new Fixture();
        var indexPath = Path.Combine(fixture.Root, configured);
        Directory.CreateDirectory(Path.GetDirectoryName(indexPath)!);
        File.WriteAllText(indexPath, "{\"schemaVersion\":2,\"sei\":[\"hello\"]}");
        WriteSourcesConfig(fixture, [SourceBlock("src", configured)]);

        var status = Assert.Single(
            new SeikoClient().SourceStatus(fixture.Root, storeRoot: fixture.StoreDirectory)
        );

        Assert.True(status.Reachable);
        Assert.Equal(configured, status.Selected);
        Assert.Equal(configured, Assert.Single(status.Locations).Url);
        Assert.Equal(1, status.SeiCount);
    }

    [Fact]
    public void SourceStatus_RedactsLocalFileUrlQuery()
    {
        using var fixture = HelloFixture();
        var fileUrl =
            new Uri(Path.Combine(fixture.SourceDirectory, "index.json")).AbsoluteUri
            + "?token=secret";
        WriteSourcesConfig(fixture, [SourceBlock("src", fileUrl)]);

        var status = Assert.Single(
            new SeikoClient().SourceStatus(fixture.Root, storeRoot: fixture.StoreDirectory)
        );

        Assert.True(status.Reachable);
        var location = Assert.Single(status.Locations);
        Assert.Equal(status.Selected, location.Url);
        Assert.DoesNotContain("token=secret", status.Selected);
        Assert.DoesNotContain("token=secret", location.Url);

        var env = new Dictionary<string, string> { ["SEIKO_STORE"] = fixture.StoreDirectory };
        var json = Cli.Run(["source", "status", "--root", fixture.Root, "--json"], env);
        Assert.Equal(0, json.ExitCode);
        Assert.DoesNotContain("token=secret", json.Stdout);
        var human = Cli.Run(["source", "status", "--root", fixture.Root], env);
        Assert.Equal(0, human.ExitCode);
        Assert.DoesNotContain("token=secret", human.Stdout);
    }

    [Fact]
    public void SourceStatus_CatalogReadFailureKeepsLocationReachable()
    {
        using var fixture = HelloFixture();
        using var server = new TestHttpServer(fixture.SourceDirectory)
        {
            TruncateBodyResponses = 4,
            TruncateBodyPath = "catalog.json",
        };
        var indexUrl = server.BaseUrl + "index.json";
        WriteSourcesConfig(fixture, [SourceBlock("src", indexUrl)]);

        var status = Assert.Single(
            new SeikoClient().SourceStatus(fixture.Root, storeRoot: fixture.StoreDirectory)
        );
        Assert.True(status.Reachable);
        Assert.Equal(indexUrl, status.Selected);
        Assert.False(status.CatalogPresent);
        Assert.Empty(status.Problems);
        Assert.Equal(0, server.TruncateBodyResponses);
        Assert.Equal(4, server.Requests.Count(request => request.Path == "/catalog.json"));

        var offline = Assert.Single(
            new SeikoClient().SourceStatus(
                fixture.Root,
                offline: true,
                storeRoot: fixture.StoreDirectory
            )
        );
        Assert.True(offline.Reachable);
        Assert.False(offline.CatalogPresent);
    }

    [Fact]
    public void SourceStatus_RetriesTruncatedRootIndexOnSameLocation()
    {
        using var fixture = HelloFixture();
        var primaryRoot = Path.Combine(fixture.Root, "primary");
        var mirrorRoot = Path.Combine(fixture.Root, "mirror");
        CopyDirectory(fixture.SourceDirectory, primaryRoot);
        CopyDirectory(fixture.SourceDirectory, mirrorRoot);
        using var primary = new TestHttpServer(primaryRoot)
        {
            TruncateBodyResponses = 1,
            TruncateBodyPath = "index.json",
        };
        using var mirror = new TestHttpServer(mirrorRoot);
        var primaryUrl = primary.BaseUrl + "index.json";
        var mirrorUrl = mirror.BaseUrl + "index.json";
        WriteSourcesConfig(fixture, [SourceBlock("src", primaryUrl, [mirrorUrl])]);

        var status = Assert.Single(
            new SeikoClient().SourceStatus(fixture.Root, storeRoot: fixture.StoreDirectory)
        );

        Assert.True(status.Reachable);
        Assert.Equal(primaryUrl, status.Selected);
        Assert.True(status.Locations[0].Selected);
        Assert.True(status.Locations[1].Reachable);
        Assert.False(status.Locations[1].Selected);
        Assert.Equal(2, primary.Requests.Count(request => request.Path == "/index.json"));
    }

    [Fact]
    public void SourceStatus_RetriesTruncatedCatalogOnSelectedLocation()
    {
        using var fixture = HelloFixture();
        using var server = new TestHttpServer(fixture.SourceDirectory)
        {
            TruncateBodyResponses = 1,
            TruncateBodyPath = "catalog.json",
        };
        var indexUrl = server.BaseUrl + "index.json";
        WriteSourcesConfig(fixture, [SourceBlock("src", indexUrl)]);

        var status = Assert.Single(
            new SeikoClient().SourceStatus(fixture.Root, storeRoot: fixture.StoreDirectory)
        );

        Assert.True(status.Reachable);
        Assert.Equal(indexUrl, status.Selected);
        Assert.True(status.CatalogPresent);
        Assert.Empty(status.Problems);
        Assert.Equal(2, server.Requests.Count(request => request.Path == "/catalog.json"));
        Assert.Equal(0, server.TruncateBodyResponses);
    }

    [Theory]
    [InlineData("missing")]
    [InlineData("invalid")]
    public void Search_StaysOnSelectedLocationWhenCatalogIsMissingOrInvalid(string catalogState)
    {
        using var fixture = HelloFixture();
        var primaryRoot = Path.Combine(fixture.Root, "primary");
        var mirrorRoot = Path.Combine(fixture.Root, "mirror");
        CopyDirectory(fixture.SourceDirectory, primaryRoot);
        CopyDirectory(fixture.SourceDirectory, mirrorRoot);
        var primaryCatalog = Path.Combine(primaryRoot, "catalog.json");
        if (catalogState == "missing")
        {
            File.Delete(primaryCatalog);
        }
        else
        {
            File.WriteAllText(primaryCatalog, "{ not json");
        }

        using var primary = new TestHttpServer(primaryRoot);
        using var mirror = new TestHttpServer(mirrorRoot);
        WriteSourcesConfig(
            fixture,
            [SourceBlock("src", primary.BaseUrl + "index.json", [mirror.BaseUrl + "index.json"])]
        );

        var results = new SeikoClient().Search(
            fixture.Root,
            "hello",
            storeRoot: fixture.StoreDirectory
        );

        Assert.Equal("hello", Assert.Single(results).Name);
        Assert.Contains(primary.Requests, request => request.Path == "/catalog.json");
        Assert.Contains(primary.Requests, request => request.Path == "/sei/hello.json");
        Assert.Empty(mirror.Requests);
    }

    [Fact]
    public void Mcp_RejectsEmptyMirrorAndMatchesCliSourceListShape()
    {
        using var fixture = HelloFixture();
        var mcp = new Seiko.McpServer.SeikoMcpServer(
            fixture.Root,
            allowMutations: true,
            defaultStore: fixture.StoreDirectory
        );

        var empty = CallTool(
            mcp,
            "source_add",
            new JsonObject
            {
                ["root"] = fixture.Root,
                ["id"] = "empty-mirror",
                ["index"] = "https://example.invalid/index.json",
                ["mirrors"] = new JsonArray(""),
            }
        );
        Assert.True(empty["isError"]!.GetValue<bool>());
        Assert.Contains("must not be empty", ToolText(empty));

        var list = CallTool(mcp, "source_list", new JsonObject { ["root"] = fixture.Root });
        Assert.False(list["isError"]!.GetValue<bool>());
        var mcpRow = JsonNode
            .Parse(ToolText(list))!
            .AsArray()
            .Single(item => item!["id"]!.GetValue<string>() == "local")!
            .AsObject();
        Assert.True(mcpRow.ContainsKey("mirrors"));
        Assert.Null(mcpRow["mirrors"]);
        Assert.True(mcpRow.ContainsKey("tokenHosts"));
        Assert.Null(mcpRow["tokenHosts"]);

        var env = new Dictionary<string, string> { ["SEIKO_STORE"] = fixture.StoreDirectory };
        var cli = Cli.Run(["source", "list", "--root", fixture.Root, "--json"], env);
        Assert.Equal(0, cli.ExitCode);
        var cliRow = JsonNode.Parse(cli.Stdout)!["data"]!
            .AsArray()
            .Single(item => item!["id"]!.GetValue<string>() == "local")!
            .AsObject();
        Assert.True(cliRow.ContainsKey("mirrors"));
        Assert.Null(cliRow["mirrors"]);
        Assert.True(cliRow.ContainsKey("tokenHosts"));
        Assert.Null(cliRow["tokenHosts"]);
    }

    [Fact]
    public void CrossSourceCheck_UsesOtherSourceMirrorAndDetectsDigestConflict()
    {
        using var fixture = HelloFixture();
        var copy = Path.Combine(fixture.Root, "copy");
        CopyDirectory(fixture.SourceDirectory, copy);
        var seiPath = Path.Combine(copy, "sei", "hello.json");
        var index = JsonSerializer.Deserialize(
            File.ReadAllBytes(seiPath),
            SeikoJsonContext.Default.SeiIndex
        )!;
        index.Versions[0].Artifacts[0].Source.Sha256 = new string('0', 64);
        File.WriteAllBytes(
            seiPath,
            JsonSerializer.SerializeToUtf8Bytes(index, SeikoJsonContext.Default.SeiIndex)
        );
        using var server = new TestHttpServer(copy);
        var localIndex = Path.Combine(fixture.SourceDirectory, "index.json").Replace('\\', '/');
        WriteSourcesConfig(
            fixture,
            [
                SourceBlock("a", localIndex),
                SourceBlock(
                    "b",
                    server.BaseUrl + "missing/index.json",
                    [server.BaseUrl + "index.json"]
                ),
            ],
            new SpecFixture("hello", "[1.0.0]")
        );

        var error = Assert.Throws<SeikoException>(() =>
            new SeikoClient().Sync(fixture.Root, fixture.StoreDirectory)
        );

        Assert.Equal("checksum", error.Code);
        Assert.Contains(server.Requests, request => request.Path == "/index.json");
        Assert.Contains(server.Requests, request => request.Path == "/sei/hello.json");
    }

    [Fact]
    public void CrossSourceCheck_FailsExplicitlyWhenOtherSourceHasNoWorkingLocation()
    {
        using var fixture = HelloFixture();
        using var server = new TestHttpServer(fixture.SourceDirectory);
        var localIndex = Path.Combine(fixture.SourceDirectory, "index.json").Replace('\\', '/');
        WriteSourcesConfig(
            fixture,
            [
                SourceBlock("a", localIndex),
                SourceBlock(
                    "b",
                    server.BaseUrl + "alpha/index.json",
                    [server.BaseUrl + "bravo/index.json"]
                ),
            ],
            new SpecFixture("hello", "[1.0.0]")
        );

        var error = Assert.Throws<SeikoException>(() =>
            new SeikoClient().Sync(fixture.Root, fixture.StoreDirectory)
        );

        Assert.Equal("source", error.Code);
        Assert.Contains("alpha/index.json", error.Message);
        Assert.Contains("bravo/index.json", error.Message);
        Assert.Contains("404", error.Message);
    }

    [Fact]
    public void Config_PreservesLeadingSpaceInLocalIndexPath()
    {
        using var fixture = HelloFixture();
        CopyDirectory(fixture.SourceDirectory, Path.Combine(fixture.Root, " dir"));
        var plain = Path.Combine(fixture.Root, "dir");
        Directory.CreateDirectory(plain);
        File.WriteAllText(Path.Combine(plain, "index.json"), "{\"schemaVersion\":2,\"sei\":[]}");
        WriteSourcesConfig(fixture, [SourceBlock("src", " dir/index.json")]);

        var status = Assert.Single(
            new SeikoClient().SourceStatus(fixture.Root, storeRoot: fixture.StoreDirectory)
        );

        Assert.True(status.Reachable);
        Assert.Equal(" dir/index.json", status.Selected);
        Assert.Equal(1, status.SeiCount);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void Config_MergesMixedCaseSourceContainersByIndex(bool uppercaseFirst)
    {
        using var fixture = new Fixture();
        const string Upper = """
            Sources = [
              { id = "x" }
            ]
            """;
        const string Lower = """
            sources = [
              { index = "http://127.0.0.1/a", mirrors = ["http://127.0.0.1/m"] },
              { id = "y", index = "http://127.0.0.1/y" }
            ]
            """;
        var containers = uppercaseFirst ? Upper + "\n" + Lower : Lower + "\n" + Upper;
        File.WriteAllText(
            Path.Combine(fixture.Root, "seiko.conf"),
            $$"""
            schemaVersion = {{SeikoConfig.CurrentSchemaVersion}}
            {{containers}}
            rid = "win-x64"
            sei = []
            """
        );

        var sources = ConfigLoader.Load(fixture.Root).Sources;

        Assert.Equal(["x", "y"], sources.Select(source => source.Id).ToArray());
        Assert.Equal(2, sources.Count);
        var x = Assert.Single(sources, source => source.Id == "x");
        Assert.Equal("http://127.0.0.1/a", x.Index);
        Assert.Equal(["http://127.0.0.1/m"], x.Mirrors);
        var y = Assert.Single(sources, source => source.Id == "y");
        Assert.Equal("http://127.0.0.1/y", y.Index);
        Assert.Null(y.Mirrors);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void Config_RejectsDuplicateFieldsAcrossMixedCaseSourceContainers(bool uppercaseFirst)
    {
        using var fixture = new Fixture();
        const string Upper = """
            Sources = [
              { id = "x", index = "http://127.0.0.1/a", mirrors = ["http://127.0.0.1/m"] }
            ]
            """;
        const string Lower = """
            sources = [
              { id = "x", index = "http://127.0.0.1/a" }
            ]
            """;
        var containers = uppercaseFirst ? Upper + "\n" + Lower : Lower + "\n" + Upper;
        File.WriteAllText(
            Path.Combine(fixture.Root, "seiko.conf"),
            $$"""
            schemaVersion = {{SeikoConfig.CurrentSchemaVersion}}
            {{containers}}
            rid = "win-x64"
            sei = []
            """
        );

        var error = Assert.Throws<SeikoException>(() => ConfigLoader.Load(fixture.Root));

        Assert.Equal("config", error.Code);
        Assert.Contains("duplicate field", error.Message);
        Assert.Contains("conflicts", error.Message);
    }

    [Theory]
    [InlineData(
        """
        mirrors = ["http://127.0.0.1/b"]
        Mirrors = []
        """
    )]
    [InlineData(
        """
        mirrors = "wrong"
        Mirrors = []
        """
    )]
    [InlineData(
        """
        tokenHosts = ["a.b"]
        TokenHosts = []
        """
    )]
    [InlineData(
        """
        id = "x"
        Id = "x"
        """
    )]
    public void Config_RejectsCaseConflictingSourceFields(string fields)
    {
        using var fixture = new Fixture();
        File.WriteAllText(
            Path.Combine(fixture.Root, "seiko.conf"),
            $$"""
            schemaVersion = {{SeikoConfig.CurrentSchemaVersion}}
            sources = [
              {
                id = "x"
                index = "http://127.0.0.1/a"
                {{fields}}
              }
            ]
            rid = "win-x64"
            sei = []
            """
        );

        var error = Assert.Throws<SeikoException>(() => ConfigLoader.Load(fixture.Root));

        Assert.Equal("config", error.Code);
        Assert.Contains("duplicate field", error.Message);
    }

    [Fact]
    public void Config_RejectsNullMirrorEntry()
    {
        using var fixture = new Fixture();
        File.WriteAllText(
            Path.Combine(fixture.Root, "seiko.conf"),
            $$"""
            schemaVersion = {{SeikoConfig.CurrentSchemaVersion}}
            sources = [ { id = "x", index = "http://127.0.0.1/a", mirrors = [null] } ]
            rid = "win-x64"
            sei = []
            """
        );

        var error = Assert.Throws<SeikoException>(() => ConfigLoader.Load(fixture.Root));

        Assert.Equal("config", error.Code);
        Assert.Contains("mirror", error.Message);
    }

    [Fact]
    public void Config_IgnoresNullTokenHostsEntries()
    {
        using var fixture = new Fixture();
        File.WriteAllText(
            Path.Combine(fixture.Root, "seiko.conf"),
            $$"""
            schemaVersion = {{SeikoConfig.CurrentSchemaVersion}}
            sources = [ { id = "x", index = "http://127.0.0.1/a", tokenHosts = [null] } ]
            rid = "win-x64"
            sei = []
            """
        );

        var source = Assert.Single(ConfigLoader.Load(fixture.Root).Sources);

        Assert.Null(source.TokenHosts);
    }

    [Fact]
    public void Config_OrdersSourceObjectKeysLikeConfigurationView()
    {
        using var fixture = new Fixture();
        File.WriteAllText(
            Path.Combine(fixture.Root, "seiko.conf"),
            $$"""
            schemaVersion = {{SeikoConfig.CurrentSchemaVersion}}
            sources = {
              z = { id = "z", index = "http://127.0.0.1/z" }
              a = { id = "a", index = "http://127.0.0.1/a" }
            }
            rid = "win-x64"
            sei = []
            """
        );

        var sources = ConfigLoader.Load(fixture.Root).Sources;

        Assert.Equal(["a", "z"], sources.Select(source => source.Id).ToArray());
    }

    [Theory]
    [InlineData("10,2,1a")]
    [InlineData("2,10,1a")]
    [InlineData("1a,10,2")]
    [InlineData("2,1a,10")]
    [InlineData("1a,2,10")]
    [InlineData("10,1a,2")]
    public void Config_OrdersMixedNumericAndTextSourceKeysConsistently(string keyOrder)
    {
        using var fixture = new Fixture();
        var entries = keyOrder
            .Split(',', StringSplitOptions.RemoveEmptyEntries)
            .Select(key =>
                $"  \"{key}\" = {{ id = \"{key}\", index = \"http://127.0.0.1/{key}\" }}"
            );
        File.WriteAllText(
            Path.Combine(fixture.Root, "seiko.conf"),
            $$"""
            schemaVersion = {{SeikoConfig.CurrentSchemaVersion}}
            sources = {
            {{string.Join("\n", entries)}}
            }
            rid = "win-x64"
            sei = []
            """
        );

        var sources = ConfigLoader.Load(fixture.Root).Sources;

        Assert.Equal(["2", "10", "1a"], sources.Select(source => source.Id).ToArray());
    }

    [Fact]
    public void Config_OrdersMixedObjectAndArraySourcesLikeConfigurationView()
    {
        using var fixture = new Fixture();
        File.WriteAllText(
            Path.Combine(fixture.Root, "seiko.conf"),
            $$"""
            schemaVersion = {{SeikoConfig.CurrentSchemaVersion}}
            sources = {
              1 = { id = "y", index = "http://127.0.0.1/y" }
            }
            Sources = [
              { id = "x", index = "http://127.0.0.1/x" }
            ]
            rid = "win-x64"
            sei = []
            """
        );

        var sources = ConfigLoader.Load(fixture.Root).Sources;

        Assert.Equal(["x", "y"], sources.Select(source => source.Id).ToArray());
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void Config_ValidatesLocalMirrorsMergedAcrossCaseContainers(bool uppercaseFirst)
    {
        using var fixture = new Fixture();
        const string Lower = """
            sources = [
              { id = "x", index = "local" }
            ]
            """;
        const string Upper = """
            Sources = [
              { Mirrors = ["http://127.0.0.1/b"] }
            ]
            """;
        var containers = uppercaseFirst ? Upper + "\n" + Lower : Lower + "\n" + Upper;
        File.WriteAllText(
            Path.Combine(fixture.Root, "seiko.conf"),
            $$"""
            schemaVersion = {{SeikoConfig.CurrentSchemaVersion}}
            {{containers}}
            rid = "win-x64"
            sei = []
            """
        );

        var error = Assert.Throws<SeikoException>(() => ConfigLoader.Load(fixture.Root));

        Assert.Equal("config", error.Code);
        Assert.Contains("mirrors", error.Message);
    }

    [Fact]
    public void SourceAdd_PreservesLeadingSpaceInLocalIndexPath()
    {
        using var fixture = new Fixture();
        fixture.WriteConfig("win-x64");
        foreach (var directoryName in new[] { " dir", "dir" })
        {
            var directory = Path.Combine(fixture.Root, directoryName);
            Directory.CreateDirectory(directory);
            File.Copy(
                Path.Combine(fixture.SourceDirectory, "index.json"),
                Path.Combine(directory, "index.json")
            );
        }
        var client = new SeikoClient();

        client.SourceAdd(fixture.Root, "spaced", " dir/index.json");

        var added = Assert.Single(client.ListSources(fixture.Root), source =>
            source.Id == "spaced"
        );
        Assert.Equal(" dir/index.json", added.Index);
    }

    [Fact]
    public void Config_TrimsPrimaryAndMirrorHttpAddresses()
    {
        using var fixture = new Fixture();
        WriteSourcesConfig(
            fixture,
            [SourceBlock("src", " http://127.0.0.1/a ", [" https://mirror.example.invalid/b "])]
        );

        var source = Assert.Single(ConfigLoader.Load(fixture.Root).Sources);

        Assert.Equal("http://127.0.0.1/a", source.Index);
        Assert.Equal(["https://mirror.example.invalid/b"], source.Mirrors);
    }

    [Theory]
    [InlineData("http://@127.0.0.1/a")]
    [InlineData(" http://u:p@127.0.0.1/a?token=SECRET")]
    public void Config_RejectsUserInfoIncludingEmptyDelimiterAndLeadingSpace(string index)
    {
        using var fixture = new Fixture();
        WriteSourcesConfig(fixture, [SourceBlock("src", index)]);

        var error = Assert.Throws<SeikoException>(() => ConfigLoader.Load(fixture.Root));

        Assert.Equal("config", error.Code);
        Assert.Contains("userinfo", error.Message);
        Assert.DoesNotContain("u:p", error.Message);
        Assert.DoesNotContain("SECRET", error.Message);
    }

    [Fact]
    public void SourceAdd_TrimsPrimaryAndRejectsUserInfoWithoutWriting()
    {
        using var fixture = new Fixture();
        fixture.WriteConfig("win-x64");
        var client = new SeikoClient();

        client.SourceAdd(fixture.Root, "remote", "  https://example.invalid/index.json  ");
        var source = Assert.Single(client.ListSources(fixture.Root), item => item.Id == "remote");
        Assert.Equal("https://example.invalid/index.json", source.Index);

        var before = File.ReadAllText(Path.Combine(fixture.Root, "seiko.conf"));
        var error = Assert.Throws<SeikoException>(() =>
            client.SourceAdd(fixture.Root, "bad", " http://u:p@127.0.0.1/a?token=SECRET")
        );

        Assert.Equal("config", error.Code);
        Assert.Contains("userinfo", error.Message);
        Assert.DoesNotContain("u:p", error.Message);
        Assert.DoesNotContain("SECRET", error.Message);
        Assert.Equal(before, File.ReadAllText(Path.Combine(fixture.Root, "seiko.conf")));
    }

    [Theory]
    [InlineData("mirrors = \"https://user:pass@127.0.0.1/b\"")]
    [InlineData("mirrors = { k = \"http://127.0.0.1/b\" }")]
    [InlineData("mirrors = [1]")]
    [InlineData("Mirrors = \"bad\"")]
    [InlineData("Mirrors = { k = \"http://127.0.0.1/b\" }")]
    public void Config_RejectsNonStringArrayMirrors(string mirrorsField)
    {
        using var fixture = new Fixture();
        File.WriteAllText(
            Path.Combine(fixture.Root, "seiko.conf"),
            $$"""
            schemaVersion = {{SeikoConfig.CurrentSchemaVersion}}
            sources = [
              { id = "src", index = "http://127.0.0.1/a", {{mirrorsField}} }
            ]
            rid = "win-x64"
            sei = []
            """
        );

        var error = Assert.Throws<SeikoException>(() => ConfigLoader.Load(fixture.Root));

        Assert.Equal("config", error.Code);
        Assert.Contains("mirrors", error.Message);
        Assert.Contains("array of strings", error.Message);
    }

    [Fact]
    public void Config_RejectsNonArrayMirrorsInObjectSources()
    {
        using var fixture = new Fixture();
        File.WriteAllText(
            Path.Combine(fixture.Root, "seiko.conf"),
            $$"""
            schemaVersion = {{SeikoConfig.CurrentSchemaVersion}}
            sources = {
              one = {
                id = "src"
                index = "http://127.0.0.1/a"
                mirrors = "bad"
              }
            }
            rid = "win-x64"
            sei = []
            """
        );

        var error = Assert.Throws<SeikoException>(() => ConfigLoader.Load(fixture.Root));

        Assert.Equal("config", error.Code);
        Assert.Contains("mirrors", error.Message);
        Assert.Contains("array of strings", error.Message);
    }

    [Theory]
    [InlineData("object")]
    [InlineData("array")]
    public void Config_RejectsMirrorsOnLocalSources(string shape)
    {
        using var fixture = new Fixture();
        var sources =
            shape == "object"
                ? """
                    sources = {
                      one = {
                        id = "local"
                        index = "source/index.json"
                        Mirrors = []
                      }
                    }
                    """
                : """
                    sources = [
                      { id = "local", index = "source/index.json", Mirrors = [] }
                    ]
                    """;
        File.WriteAllText(
            Path.Combine(fixture.Root, "seiko.conf"),
            $$"""
            schemaVersion = {{SeikoConfig.CurrentSchemaVersion}}
            {{sources}}
            rid = "win-x64"
            sei = []
            """
        );

        var error = Assert.Throws<SeikoException>(() => ConfigLoader.Load(fixture.Root));

        Assert.Equal("config", error.Code);
        Assert.Contains("mirrors", error.Message);
    }

    [Fact]
    public void Config_AcceptsTrimmedMirrorsInUppercaseField()
    {
        using var fixture = new Fixture();
        File.WriteAllText(
            Path.Combine(fixture.Root, "seiko.conf"),
            $$"""
            schemaVersion = {{SeikoConfig.CurrentSchemaVersion}}
            sources = [
              { id = "src", index = "http://127.0.0.1/a", Mirrors = [ " http://127.0.0.1/b " ] }
            ]
            rid = "win-x64"
            sei = []
            """
        );

        var source = Assert.Single(ConfigLoader.Load(fixture.Root).Sources);

        Assert.Equal(["http://127.0.0.1/b"], source.Mirrors);
    }

    [Theory]
    [InlineData("Sources", "array")]
    [InlineData("Sources", "object")]
    [InlineData("sOuRcEs", "array")]
    [InlineData("sOuRcEs", "object")]
    public void Config_AcceptsMirrorsInMixedCaseSourcesContainers(string container, string shape)
    {
        using var fixture = new Fixture();
        var sources =
            shape == "array"
                ? $$"""
                    {{container}} = [
                      { id = "src", index = "http://127.0.0.1/a", Mirrors = [ " http://127.0.0.1/b " ] }
                    ]
                    """
                : $$"""
                    {{container}} = {
                      one = {
                        id = "src"
                        index = "http://127.0.0.1/a"
                        mirrors = [ "http://127.0.0.1/b" ]
                      }
                    }
                    """;
        File.WriteAllText(
            Path.Combine(fixture.Root, "seiko.conf"),
            $$"""
            schemaVersion = {{SeikoConfig.CurrentSchemaVersion}}
            {{sources}}
            rid = "win-x64"
            sei = []
            """
        );

        var source = Assert.Single(ConfigLoader.Load(fixture.Root).Sources);

        Assert.Equal("src", source.Id);
        Assert.Equal(["http://127.0.0.1/b"], source.Mirrors);
    }

    [Fact]
    public void SourceAddAndRemove_ReloadUppercaseSourcesConfig()
    {
        using var fixture = new Fixture();
        var configPath = Path.Combine(fixture.Root, "seiko.conf");
        File.WriteAllText(
            configPath,
            """
            schemaVersion = 2
            Sources = [
              {
                id = "x"
                index = "http://127.0.0.1/a"
                Mirrors = ["http://127.0.0.1/b"]
              }
            ]
            rid = "win-x64"
            sei = []
            """
        );
        var client = new SeikoClient();
        var initial = Assert.Single(client.ListSources(fixture.Root));
        Assert.Equal(["http://127.0.0.1/b"], initial.Mirrors);

        var added = Record.Exception(() =>
            client.SourceAdd(
                fixture.Root,
                "y",
                "http://127.0.0.1/y",
                mirrors: ["http://127.0.0.1/z"]
            )
        );
        Assert.Null(added);
        var afterAdd = Record.Exception(() => client.ListSources(fixture.Root));
        Assert.Null(afterAdd);
        var sources = client.ListSources(fixture.Root);
        Assert.Equal(["x", "y"], sources.Select(source => source.Id).ToArray());
        Assert.Equal(["http://127.0.0.1/b"], sources[0].Mirrors);
        Assert.Equal(["http://127.0.0.1/z"], sources[1].Mirrors);
        var text = File.ReadAllText(configPath);
        Assert.Contains("Sources = [", text);
        Assert.DoesNotContain("sources =", text);

        var removed = Record.Exception(() => client.SourceRemove(fixture.Root, "x"));
        Assert.Null(removed);
        var afterRemove = Record.Exception(() => client.ListSources(fixture.Root));
        Assert.Null(afterRemove);
        var remaining = Assert.Single(client.ListSources(fixture.Root));
        Assert.Equal("y", remaining.Id);
        Assert.Equal(["http://127.0.0.1/z"], remaining.Mirrors);
    }

    [Theory]
    [InlineData("sources")]
    [InlineData("Sources")]
    public void SourceAdd_PreservesNestedFieldsNamedSources(string nestedKey)
    {
        using var fixture = new Fixture();
        fixture.WriteConfig("win-x64");
        var configPath = Path.Combine(fixture.Root, "seiko.conf");
        File.WriteAllText(
            configPath,
            $$"""
            schemaVersion = 2
            sources = [
              { id = "x", index = "http://127.0.0.1/a" }
            ]
            meta = {
              name = "demo"
              {{nestedKey}} = [a, b]
              deep = {
                {{nestedKey}} = "inner"
                keep = "yes"
              }
            }
            rid = "win-x64"
            sei = []
            """
        );
        var client = new SeikoClient();

        Assert.Null(
            Record.Exception(() => client.SourceAdd(fixture.Root, "y", "http://127.0.0.1/y"))
        );
        Assert.Null(Record.Exception(() => client.ListSources(fixture.Root)));
        var sources = client.ListSources(fixture.Root);
        Assert.Equal(["x", "y"], sources.Select(source => source.Id).ToArray());

        var parsed = ParseHocon(File.ReadAllText(configPath));
        Assert.Equal(
            1,
            parsed
                .AsEnumerable()
                .Count(pair =>
                    string.Equals(pair.Key, "sources", StringComparison.OrdinalIgnoreCase)
                )
        );
        var meta = TopLevelHocon(parsed, "meta");
        Assert.NotNull(meta);
        Assert.True(meta!.TryGetObject(out var metaObject));
        var name = FieldHocon(metaObject!, "name");
        Assert.NotNull(name);
        Assert.True(name!.TryGetString(out var nameText));
        Assert.Equal("demo", nameText);
        var nestedList = FieldHocon(metaObject!, nestedKey);
        Assert.NotNull(nestedList);
        Assert.True(nestedList!.TryGetArray(out var nestedItems));
        Assert.Equal(
            ["a", "b"],
            nestedItems.Select(item => item.TryGetString(out var text) ? text ?? "" : "").ToArray()
        );
        var deep = FieldHocon(metaObject!, "deep");
        Assert.NotNull(deep);
        Assert.True(deep!.TryGetObject(out var deepObject));
        var inner = FieldHocon(deepObject!, nestedKey);
        Assert.NotNull(inner);
        Assert.True(inner!.TryGetString(out var innerText));
        Assert.Equal("inner", innerText);
        var keep = FieldHocon(deepObject!, "keep");
        Assert.NotNull(keep);
        Assert.True(keep!.TryGetString(out var keepText));
        Assert.Equal("yes", keepText);
    }

    [Theory]
    [InlineData(
        "Sources: [{ id = \"x\", index = \"http://127.0.0.1/a\", Mirrors = [\"http://127.0.0.1/b\"] }]",
        true
    )]
    [InlineData(
        "\"Sources\" = [{ id = \"x\", index = \"http://127.0.0.1/a\", Mirrors = [\"http://127.0.0.1/b\"] }]",
        true
    )]
    [InlineData("Sources = { one = { id = \"x\", index = \"http://127.0.0.1/a\" } }", false)]
    [InlineData(
        "Sources = { one = { id = \"x\", index = \"http://127.0.0.1/a\", mirrors = [\"http://127.0.0.1/b\"] } }",
        true
    )]
    [InlineData(
        "Sources = {\n  one = {\n    id = \"x\"\n    index = \"http://127.0.0.1/a\"\n    mirrors = [\"http://127.0.0.1/b\"]\n  }\n}",
        true
    )]
    public void SourceAddAndRemove_RoundTripSourceContainerForms(
        string sourceField,
        bool hasMirrors
    )
    {
        using var fixture = new Fixture();
        var configPath = Path.Combine(fixture.Root, "seiko.conf");
        File.WriteAllText(
            configPath,
            $$"""
            schemaVersion = 2
            {{sourceField}}
            rid = "win-x64"
            sei = []
            """
        );
        var client = new SeikoClient();
        var initial = Assert.Single(client.ListSources(fixture.Root));
        Assert.Equal("x", initial.Id);
        Assert.Equal("http://127.0.0.1/a", initial.Index);
        Assert.Equal(hasMirrors ? ["http://127.0.0.1/b"] : null, initial.Mirrors);

        Assert.Null(
            Record.Exception(() =>
                client.SourceAdd(
                    fixture.Root,
                    "y",
                    "http://127.0.0.1/y",
                    mirrors: ["http://127.0.0.1/z"]
                )
            )
        );
        Assert.Null(Record.Exception(() => client.ListSources(fixture.Root)));
        var added = client.ListSources(fixture.Root);
        Assert.Equal(["x", "y"], added.Select(source => source.Id).ToArray());
        Assert.Equal(hasMirrors ? ["http://127.0.0.1/b"] : null, added[0].Mirrors);
        Assert.Equal(["http://127.0.0.1/z"], added[1].Mirrors);
        var addedText = File.ReadAllText(configPath);
        Assert.Equal(1, CountTopLevelFields(addedText, "sources"));

        Assert.Null(Record.Exception(() => client.SourceRemove(fixture.Root, "x")));
        Assert.Null(Record.Exception(() => client.ListSources(fixture.Root)));
        var remaining = Assert.Single(client.ListSources(fixture.Root));
        Assert.Equal("y", remaining.Id);
        Assert.Equal(["http://127.0.0.1/z"], remaining.Mirrors);
        Assert.Equal(1, CountTopLevelFields(File.ReadAllText(configPath), "sources"));
    }

    [Fact]
    public void SourceAdd_PreservesUnknownSourceFields()
    {
        using var fixture = new Fixture();
        fixture.WriteConfig("win-x64");
        var configPath = Path.Combine(fixture.Root, "seiko.conf");
        File.WriteAllText(
            configPath,
            """
            schemaVersion = 2
            sources = [
              {
                id = "x"
                index = "http://127.0.0.1/a"
                custom = "KEEP"
                extra = { note = "deep", tags = ["a", "b"] }
              }
            ]
            rid = "win-x64"
            sei = []
            """
        );
        var client = new SeikoClient();

        Assert.Null(
            Record.Exception(() => client.SourceAdd(fixture.Root, "y", "http://127.0.0.1/y"))
        );

        var parsed = ParseHocon(File.ReadAllText(configPath));
        var sourcesValue = TopLevelHocon(parsed, "sources");
        Assert.NotNull(sourcesValue);
        Assert.True(sourcesValue!.TryGetArray(out var sourceItems));
        Assert.Equal(2, sourceItems.Count);
        Assert.True(sourceItems[0].TryGetObject(out var firstSource));
        var custom = FieldHocon(firstSource!, "custom");
        Assert.NotNull(custom);
        Assert.True(custom!.TryGetString(out var customText));
        Assert.Equal("KEEP", customText);
        var extra = FieldHocon(firstSource!, "extra");
        Assert.NotNull(extra);
        Assert.True(extra!.TryGetObject(out var extraObject));
        var note = FieldHocon(extraObject!, "note");
        Assert.NotNull(note);
        Assert.True(note!.TryGetString(out var noteText));
        Assert.Equal("deep", noteText);
        var tags = FieldHocon(extraObject!, "tags");
        Assert.NotNull(tags);
        Assert.True(tags!.TryGetArray(out var tagItems));
        Assert.Equal(
            ["a", "b"],
            tagItems.Select(item => item.TryGetString(out var text) ? text ?? "" : "").ToArray()
        );
    }

    [Fact]
    public void SourceAdd_PreservesExistingSourceEntryExpressions()
    {
        using var fixture = new Fixture();
        var variable = "SK_SOURCE_PROBE_" + Guid.NewGuid().ToString("N");
        Environment.SetEnvironmentVariable(variable, "DUMMY-ONLY");
        try
        {
            var configPath = Path.Combine(fixture.Root, "seiko.conf");
            File.WriteAllText(
                configPath,
                $$"""
                schemaVersion = 2
                sourceBase = "http://127.0.0.1/a"
                sources = [{
                  id = "x"
                  index = ${sourceBase}
                  custom = ${?{{variable}}}
                }]
                rid = "win-x64"
                sei = []
                """
            );
            var client = new SeikoClient();

            Assert.Null(
                Record.Exception(() => client.SourceAdd(fixture.Root, "y", "http://127.0.0.1/y"))
            );

            var text = File.ReadAllText(configPath);
            Assert.Contains("index = ${sourceBase}", text);
            Assert.Contains("custom = ${?" + variable + "}", text);
            Assert.DoesNotContain("DUMMY-ONLY", text);
            var sources = client.ListSources(fixture.Root);
            Assert.Equal(["x", "y"], sources.Select(source => source.Id).ToArray());
            Assert.Equal("http://127.0.0.1/a", sources[0].Index);
        }
        finally
        {
            Environment.SetEnvironmentVariable(variable, null);
        }
    }

    [Fact]
    public void SourceAdd_DropsRetiredPriorityField()
    {
        using var fixture = new Fixture();
        var configPath = Path.Combine(fixture.Root, "seiko.conf");
        File.WriteAllText(
            configPath,
            """
            schemaVersion = 2
            sources = [{
              id = "x"
              index = "http://127.0.0.1/a"
              priority = 42
            }]
            rid = "win-x64"
            sei = []
            """
        );
        var client = new SeikoClient();

        Assert.Null(
            Record.Exception(() => client.SourceAdd(fixture.Root, "y", "http://127.0.0.1/y"))
        );

        var text = File.ReadAllText(configPath);
        Assert.DoesNotContain("priority", text);
        Assert.Equal(["x", "y"], client.ListSources(fixture.Root).Select(s => s.Id).ToArray());
    }

    [Fact]
    public void SourceAdd_PreservesUneditedDeclarationsAndSubstitutionsVerbatim()
    {
        using var fixture = new Fixture();
        var variable = "SK_TEST_PROBE_" + Guid.NewGuid().ToString("N");
        Environment.SetEnvironmentVariable(variable, "DUMMY-ONLY");
        try
        {
            var configPath = Path.Combine(fixture.Root, "seiko.conf");
            File.WriteAllText(
                configPath,
                $$"""
                # top comment
                schemaVersion = 2
                base = hello
                meta = {
                  # nested comment
                  url = ${base}
                  test = ${?{{variable}}}
                  optional = ${?SK_MISSING}
                }
                sources = [{ id = "x", index = "http://127.0.0.1/a" }]
                rid = "win-x64" # trailing comment
                sei = []
                """
            );
            var client = new SeikoClient();

            Assert.Null(
                Record.Exception(() => client.SourceAdd(fixture.Root, "y", "http://127.0.0.1/y"))
            );

            var text = File.ReadAllText(configPath);
            Assert.Contains("# top comment", text);
            Assert.Contains("# nested comment", text);
            Assert.Contains("base = hello", text);
            Assert.Contains("url = ${base}", text);
            Assert.Contains($"test = ${{?{variable}}}", text);
            Assert.Contains("optional = ${?SK_MISSING}", text);
            Assert.Contains("rid = \"win-x64\" # trailing comment", text);
            Assert.DoesNotContain("DUMMY-ONLY", text);
            Assert.Contains("sources = [", text);
            Assert.Equal(["x", "y"], client.ListSources(fixture.Root).Select(s => s.Id).ToArray());
        }
        finally
        {
            Environment.SetEnvironmentVariable(variable, null);
        }
    }

    [Fact]
    public void SourceAdd_PreservesFieldsMergedAcrossCaseAliasedSourceContainers()
    {
        using var fixture = new Fixture();
        var variable = "SK_MERGED_PROBE_" + Guid.NewGuid().ToString("N");
        Environment.SetEnvironmentVariable(variable, "DUMMY-ONLY");
        try
        {
            var configPath = Path.Combine(fixture.Root, "seiko.conf");
            File.WriteAllText(
                configPath,
                $$"""
                schemaVersion = 2

                sources = [{
                  id = x
                  index = "http://127.0.0.1/a"
                }]

                Sources = [{
                  mirrors = ["http://127.0.0.1/m"]
                  tokenHosts = ["cdn.local"]
                  tag = abc
                  note = ${?{{variable}}}
                }]

                rid = "win-x64"
                sei = []
                """
            );
            var client = new SeikoClient();

            var returned = client.SourceAdd(fixture.Root, "y", "http://127.0.0.1/new");
            var reloaded = client.ListSources(fixture.Root);

            AssertSameSources(returned, reloaded);
            var x = Assert.Single(reloaded, source => source.Id == "x");
            Assert.Equal(["http://127.0.0.1/m"], x.Mirrors);
            Assert.Equal(["cdn.local"], x.TokenHosts);
            var text = File.ReadAllText(configPath);
            Assert.Contains("tag = abc", text);
            Assert.Contains($"note = ${{?{variable}}}", text);
            Assert.DoesNotContain("DUMMY-ONLY", text);
        }
        finally
        {
            Environment.SetEnvironmentVariable(variable, null);
        }
    }

    [Fact]
    public void SourceAdd_ReloadsSourceSplitAcrossCaseAliasedContainers()
    {
        using var fixture = new Fixture();
        File.WriteAllText(
            Path.Combine(fixture.Root, "seiko.conf"),
            """
            schemaVersion = 2
            sources = [{ id = x }]
            Sources = [{ index = x }]
            rid = "win-x64"
            sei = []
            """
        );
        var client = new SeikoClient();

        var returned = client.SourceAdd(fixture.Root, "y", "http://127.0.0.1/new");
        var reloaded = client.ListSources(fixture.Root);

        AssertSameSources(returned, reloaded);
        Assert.Equal(["x", "y"], reloaded.Select(source => source.Id).ToArray());
    }

    [Fact]
    public void SourceAdd_DoesNotRestoreOverriddenArrayDeclarations()
    {
        using var fixture = new Fixture();
        File.WriteAllText(
            Path.Combine(fixture.Root, "seiko.conf"),
            """
            schemaVersion = 2
            sources = [{ id = y, index = "http://127.0.0.1/old" }]
            sources = [{ id = x, index = x }]
            rid = "win-x64"
            sei = []
            """
        );
        var client = new SeikoClient();

        var returned = client.SourceAdd(fixture.Root, "y", "http://127.0.0.1/new");
        var reloaded = client.ListSources(fixture.Root);

        AssertSameSources(returned, reloaded);
        Assert.Equal(
            "http://127.0.0.1/new",
            Assert.Single(reloaded, source => source.Id == "y").Index
        );
    }

    [Fact]
    public void SourceAdd_DoesNotRestoreArrayDeclarationOverriddenByObject()
    {
        using var fixture = new Fixture();
        File.WriteAllText(
            Path.Combine(fixture.Root, "seiko.conf"),
            """
            schemaVersion = 2
            sources = [{ id = x, index = "http://127.0.0.1/old" }]
            sources = { one = { id = x, index = "http://127.0.0.1/new" } }
            rid = "win-x64"
            sei = []
            """
        );
        var client = new SeikoClient();

        var returned = client.SourceAdd(fixture.Root, "z", "http://127.0.0.1/z");
        var reloaded = client.ListSources(fixture.Root);

        AssertSameSources(returned, reloaded);
        Assert.Equal(
            "http://127.0.0.1/new",
            Assert.Single(reloaded, source => source.Id == "x").Index
        );
    }

    [Theory]
    [InlineData("Sources.one.id = x\nSources.one.index = x", "Sources.one")]
    [InlineData("Sources.0.id = x\nSources.0.index = x", "Sources.0")]
    [InlineData("sources.one.id = x\nsources.one.index = x", "sources.one")]
    public void SourceAddAndRemove_ReplaceDottedSourceDeclarations(
        string declarations,
        string dottedName
    )
    {
        using var fixture = new Fixture();
        var configPath = Path.Combine(fixture.Root, "seiko.conf");
        File.WriteAllText(
            configPath,
            $$"""
            schemaVersion = 2
            {{declarations}}
            rid = "win-x64"
            sei = []
            """
        );
        var client = new SeikoClient();

        var returned = client.SourceAdd(fixture.Root, "y", "http://127.0.0.1/y");
        var reloaded = client.ListSources(fixture.Root);

        AssertSameSources(returned, reloaded);
        Assert.Equal(["x", "y"], reloaded.Select(source => source.Id).ToArray());
        Assert.DoesNotContain(dottedName, File.ReadAllText(configPath));

        var removed = client.SourceRemove(fixture.Root, "x");
        var final = client.ListSources(fixture.Root);

        Assert.Equal(["y"], removed.Select(source => source.Id).ToArray());
        AssertSameSources(removed, final);
        Assert.DoesNotContain(dottedName, File.ReadAllText(configPath));
    }

    [Fact]
    public void SourceAdd_PreservesObjectSourceExpressions()
    {
        using var fixture = new Fixture();
        var variable = "SK_OBJECT_PROBE_" + Guid.NewGuid().ToString("N");
        Environment.SetEnvironmentVariable(variable, "DUMMY-ONLY");
        try
        {
            var configPath = Path.Combine(fixture.Root, "seiko.conf");
            File.WriteAllText(
                configPath,
                $$"""
                schemaVersion = 2
                base = "http://127.0.0.1/a"
                sources = {
                  one = {
                    id = x
                    index = ${base}
                    meta = ${?{{variable}}}
                  }
                }
                rid = "win-x64"
                sei = []
                """
            );
            var client = new SeikoClient();

            var returned = client.SourceAdd(fixture.Root, "y", "http://127.0.0.1/y");
            var reloaded = client.ListSources(fixture.Root);

            AssertSameSources(returned, reloaded);
            Assert.Equal(
                "http://127.0.0.1/a",
                Assert.Single(reloaded, source => source.Id == "x").Index
            );
            var text = File.ReadAllText(configPath);
            Assert.Equal("http://127.0.0.1/a", AssertEffectiveSourceField(text, "x", "index"));
            Assert.Equal("DUMMY-ONLY", AssertEffectiveSourceField(text, "x", "meta"));
            Assert.Contains("index = ${base}", text);
            Assert.Contains($"meta = ${{?{variable}}}", text);
            Assert.DoesNotContain("DUMMY-ONLY", text);
        }
        finally
        {
            Environment.SetEnvironmentVariable(variable, null);
        }
    }

    [Fact]
    public void SourceAdd_PreservesDynamicIdSourceExpressions()
    {
        using var fixture = new Fixture();
        var variable = "SK_DYNAMIC_PROBE_" + Guid.NewGuid().ToString("N");
        Environment.SetEnvironmentVariable(variable, "DUMMY-ONLY");
        try
        {
            var configPath = Path.Combine(fixture.Root, "seiko.conf");
            File.WriteAllText(
                configPath,
                $$"""
                schemaVersion = 2
                base = x
                sources = [{
                  id = ${base}
                  index = x
                  extra = ${?{{variable}}}
                }]
                rid = "win-x64"
                sei = []
                """
            );
            var client = new SeikoClient();

            var returned = client.SourceAdd(fixture.Root, "y", "http://127.0.0.1/y");
            var reloaded = client.ListSources(fixture.Root);

            AssertSameSources(returned, reloaded);
            var text = File.ReadAllText(configPath);
            Assert.Equal("DUMMY-ONLY", AssertEffectiveSourceField(text, "x", "extra"));
            Assert.Contains("id = ${base}", text);
            Assert.Contains($"extra = ${{?{variable}}}", text);
            Assert.DoesNotContain("DUMMY-ONLY", text);
        }
        finally
        {
            Environment.SetEnvironmentVariable(variable, null);
        }
    }

    [Fact]
    public void SourceAdd_PreservesPrioritySourceExtrasWithoutPriority()
    {
        using var fixture = new Fixture();
        var variable = "SK_PRIORITY_PROBE_" + Guid.NewGuid().ToString("N");
        Environment.SetEnvironmentVariable(variable, "DUMMY-ONLY");
        try
        {
            var configPath = Path.Combine(fixture.Root, "seiko.conf");
            File.WriteAllText(
                configPath,
                $$"""
                schemaVersion = 2
                sources = [{
                  id = x
                  index = "http://127.0.0.1/a"
                  priority = 1
                  extra = ${?{{variable}}}
                }]
                rid = "win-x64"
                sei = []
                """
            );
            var client = new SeikoClient();

            var returned = client.SourceAdd(fixture.Root, "y", "http://127.0.0.1/y");
            var reloaded = client.ListSources(fixture.Root);

            AssertSameSources(returned, reloaded);
            var text = File.ReadAllText(configPath);
            Assert.Equal("DUMMY-ONLY", AssertEffectiveSourceField(text, "x", "extra"));
            Assert.DoesNotContain("priority", text);
            Assert.Contains($"extra = ${{?{variable}}}", text);
            Assert.DoesNotContain("DUMMY-ONLY", text);
        }
        finally
        {
            Environment.SetEnvironmentVariable(variable, null);
        }
    }

    [Fact]
    public void SourceAdd_PreservesObjectSourceReferencesAndPhysicalFormat()
    {
        using var fixture = new Fixture();
        var path = Path.Combine(fixture.Root, "seiko.conf");
        const string content =
            "schemaVersion = 2\r\n"
            + "sources = {\r\n"
            + "  one = {\r\n"
            + "    id = x\r\n"
            + "    index = x\r\n"
            + "    version = \"1.2\"\r\n"
            + "    rid = \"win-x64\"\r\n"
            + "  }\r\n"
            + "}\r\n"
            + "sei = [\r\n"
            + "  { name = foo, version = ${?sources.one.version} }\r\n"
            + "]\r\n"
            + "rid = ${?sources.one.rid}";
        File.WriteAllBytes(
            path,
            [0xEF, 0xBB, 0xBF, .. System.Text.Encoding.UTF8.GetBytes(content)]
        );
        var client = new SeikoClient();

        client.SourceAdd(fixture.Root, "y", "http://127.0.0.1/y");

        var bytes = File.ReadAllBytes(path);
        Assert.Equal(0xEF, bytes[0]);
        Assert.Equal(0xBB, bytes[1]);
        Assert.Equal(0xBF, bytes[2]);
        var text = File.ReadAllText(path);
        Assert.DoesNotContain("\n", text.Replace("\r\n", "", StringComparison.Ordinal));
        Assert.False(text.EndsWith('\n'));
        var config = ConfigLoader.Load(fixture.Root);
        Assert.Equal(["x", "y"], config.Sources.Select(source => source.Id).ToArray());
        Assert.Equal("1.2", Assert.Single(config.Sei).Version);
        Assert.Equal("win-x64", config.Rid);
    }

    [Fact]
    public void SourceAdd_PreservesSourceItemSubstitutionAndDynamicExtras()
    {
        using var fixture = new Fixture();
        var variable = "SK_WHOLE_ITEM_" + Guid.NewGuid().ToString("N");
        Environment.SetEnvironmentVariable(variable, "http://127.0.0.1/x?key=FAKE");
        try
        {
            var path = Path.Combine(fixture.Root, "seiko.conf");
            File.WriteAllText(
                path,
                $$"""
                schemaVersion = 2
                src = {
                  id = x
                  index = ${?{{variable}}}
                  extra = keep
                }
                sources = [${src}]
                sei = []
                """
            );
            var client = new SeikoClient();

            client.SourceAdd(fixture.Root, "y", "http://127.0.0.1/y");

            var text = File.ReadAllText(path);
            Assert.Equal("keep", AssertEffectiveSourceField(text, "x", "extra"));
            Assert.Contains("${src}", text);
            Assert.Contains("extra = keep", text);
            Assert.Contains($"${{?{variable}}}", text);
            Assert.DoesNotContain("FAKE", text);
            Environment.SetEnvironmentVariable(variable, "http://127.0.0.1/new");
            var reloaded = client.ListSources(fixture.Root);
            Assert.Equal(["x", "y"], reloaded.Select(source => source.Id).ToArray());
            Assert.Equal("http://127.0.0.1/new", reloaded[0].Index);
        }
        finally
        {
            Environment.SetEnvironmentVariable(variable, null);
        }
    }

    [Fact]
    public void SourceAdd_PreservesWholeSourceArraySubstitution()
    {
        using var fixture = new Fixture();
        var variable = "SK_WHOLE_ARRAY_" + Guid.NewGuid().ToString("N");
        Environment.SetEnvironmentVariable(variable, "http://127.0.0.1/x?key=FAKE");
        try
        {
            var path = Path.Combine(fixture.Root, "seiko.conf");
            File.WriteAllText(
                path,
                $$"""
                schemaVersion = 2
                src = [{
                  id = x
                  index = ${?{{variable}}}
                  extra = keep
                }]
                sources = ${src}
                sei = []
                """
            );
            var client = new SeikoClient();

            client.SourceAdd(fixture.Root, "y", "http://127.0.0.1/y");

            var text = File.ReadAllText(path);
            Assert.Equal("keep", AssertEffectiveSourceField(text, "x", "extra"));
            Assert.Contains("sources = ${src} [", text);
            Assert.Contains("extra = keep", text);
            Assert.DoesNotContain("FAKE", text);
            Environment.SetEnvironmentVariable(variable, "http://127.0.0.1/new");
            var reloaded = client.ListSources(fixture.Root);
            Assert.Equal(["x", "y"], reloaded.Select(source => source.Id).ToArray());
            Assert.Equal("http://127.0.0.1/new", reloaded[0].Index);
        }
        finally
        {
            Environment.SetEnvironmentVariable(variable, null);
        }
    }

    [Fact]
    public void SourceAdd_PreservesWholeSourceObjectSubstitution()
    {
        using var fixture = new Fixture();
        var variable = "SK_WHOLE_OBJECT_" + Guid.NewGuid().ToString("N");
        Environment.SetEnvironmentVariable(variable, "http://127.0.0.1/x?key=FAKE");
        try
        {
            var path = Path.Combine(fixture.Root, "seiko.conf");
            File.WriteAllText(
                path,
                $$"""
                schemaVersion = 2
                src = {
                  one = {
                    id = x
                    index = ${?{{variable}}}
                    extra = keep
                  }
                }
                sources = ${src}
                sei = []
                """
            );
            var client = new SeikoClient();

            client.SourceAdd(fixture.Root, "y", "http://127.0.0.1/y");

            var text = File.ReadAllText(path);
            Assert.Equal("keep", AssertEffectiveSourceField(text, "x", "extra"));
            Assert.Contains("sources = ${src} {", text);
            Assert.Contains("extra = keep", text);
            Assert.DoesNotContain("FAKE", text);
            Environment.SetEnvironmentVariable(variable, "http://127.0.0.1/new");
            var reloaded = client.ListSources(fixture.Root);
            Assert.Equal(["x", "y"], reloaded.Select(source => source.Id).ToArray());
            Assert.Equal("http://127.0.0.1/new", reloaded[0].Index);
        }
        finally
        {
            Environment.SetEnvironmentVariable(variable, null);
        }
    }

    [Fact]
    public void SourceRemove_PreservesWholeSourceSubstitutionExpressions()
    {
        using var fixture = new Fixture();
        var variable = "SK_REMOVE_WHOLE_" + Guid.NewGuid().ToString("N");
        Environment.SetEnvironmentVariable(variable, "http://127.0.0.1/x?key=FAKE");
        try
        {
            var path = Path.Combine(fixture.Root, "seiko.conf");
            File.WriteAllText(
                path,
                $$"""
                schemaVersion = 2
                src = {
                  one = {
                    id = x
                    index = ${?{{variable}}}
                    extra = keep
                  }
                  two = {
                    id = y
                    index = "http://127.0.0.1/y"
                  }
                }
                sources = ${src}
                sei = []
                """
            );
            var client = new SeikoClient();

            client.SourceRemove(fixture.Root, "y");

            var text = File.ReadAllText(path);
            Assert.Equal("keep", AssertEffectiveSourceField(text, "x", "extra"));
            Assert.Contains($"index = ${{?{variable}}}", text);
            Assert.Contains("extra = keep", text);
            Assert.DoesNotContain("FAKE", text);
            Environment.SetEnvironmentVariable(variable, "http://127.0.0.1/new");
            var remaining = Assert.Single(client.ListSources(fixture.Root));
            Assert.Equal("x", remaining.Id);
            Assert.Equal("http://127.0.0.1/new", remaining.Index);
        }
        finally
        {
            Environment.SetEnvironmentVariable(variable, null);
        }
    }

    [Fact]
    public void SourceRemove_PreservesUppercaseSourceContainerReferences()
    {
        using var fixture = new Fixture();
        var path = Path.Combine(fixture.Root, "seiko.conf");
        File.WriteAllText(
            path,
            """
            schemaVersion = 2
            Sources = {
              one = { id = x, index = x, version = "1.2" }
              two = { id = y, index = y }
            }
            sei = [{ name = foo, version = ${?Sources.one.version} }]
            """
        );

        new SeikoClient().SourceRemove(fixture.Root, "y");

        var text = File.ReadAllText(path);
        Assert.Contains("Sources = {", text);
        Assert.Equal("1.2", Assert.Single(ConfigLoader.Load(fixture.Root).Sei).Version);
        Assert.Contains("${?Sources.one.version}", text);
    }

    [Theory]
    [InlineData("nested")]
    [InlineData("quoted")]
    [InlineData("dotted")]
    public void SourceRemove_RejectsResolvedExpressionArrayRemovalAtomically(string layout)
    {
        using var fixture = new Fixture();
        var variable = "SK_NESTED_SOURCE_" + Guid.NewGuid().ToString("N");
        Environment.SetEnvironmentVariable(variable, "http://127.0.0.1/x?key=FAKE");
        try
        {
            var path = Path.Combine(fixture.Root, "seiko.conf");
            var definition = layout switch
            {
                "nested" => $$"""
                    defs = {
                      a = [
                        { id = x, index = ${?{{variable}}}, extra = keep }
                        { id = y, index = y }
                      ]
                    }
                    sources = ${defs.a}
                    """,
                "quoted" => $$"""
                    "base.sources" = [
                      { id = x, index = ${?{{variable}}}, extra = keep }
                      { id = y, index = y }
                    ]
                    sources = ${"base.sources"}
                    """,
                _ => $$"""
                    defs.a = [
                      { id = x, index = ${?{{variable}}}, extra = keep }
                      { id = y, index = y }
                    ]
                    sources = ${defs.a}
                    """,
            };
            var original = $$"""
                schemaVersion = 2
                {{definition}}
                sei = []
                """;
            File.WriteAllText(path, original, new UTF8Encoding(true));
            var before = File.ReadAllBytes(path);

            var error = Assert.Throws<SeikoException>(() =>
                new SeikoClient().SourceRemove(fixture.Root, "y")
            );

            Assert.Equal("config", error.Code);
            Assert.Contains("defined by a referenced expression", error.Message);
            Assert.Equal(before, File.ReadAllBytes(path));
            Assert.Equal("keep", AssertEffectiveSourceField(original, "x", "extra"));
            Environment.SetEnvironmentVariable(variable, "http://127.0.0.1/new");
            var remaining = new SeikoClient().ListSources(fixture.Root);
            Assert.Equal(["x", "y"], remaining.Select(source => source.Id).ToArray());
            Assert.Equal("http://127.0.0.1/new", remaining[0].Index);
        }
        finally
        {
            Environment.SetEnvironmentVariable(variable, null);
        }
    }

    [Theory]
    [InlineData("array")]
    [InlineData("object")]
    [InlineData("nested")]
    [InlineData("quoted")]
    [InlineData("dotted")]
    public void SourceAdd_PreservesMixedExpressionAndCaseContainerDeclarations(string shape)
    {
        using var fixture = new Fixture();
        var variable = "SK_MIXED_SOURCE_" + Guid.NewGuid().ToString("N");
        Environment.SetEnvironmentVariable(variable, "http://127.0.0.1/x?key=FAKE");
        try
        {
            var path = Path.Combine(fixture.Root, "seiko.conf");
            var definition = shape switch
            {
                "array" => $$"""
                    src = [{ id = x, index = ${?{{variable}}}, extra = keep }]
                    sources = ${src}
                    Sources = { 1 = { id = y, index = y } }
                    """,
                "object" => $$"""
                    src = { one = { id = x, index = ${?{{variable}}}, extra = keep } }
                    sources = ${src}
                    Sources = { two = { id = y, index = y } }
                    """,
                "nested" => $$"""
                    defs = {
                      a = [{ id = x, index = ${?{{variable}}}, extra = keep }]
                    }
                    sources = ${defs.a}
                    Sources = { 1 = { id = y, index = y } }
                    """,
                "dotted" => $$"""
                    defs.a = [{ id = x, index = ${?{{variable}}}, extra = keep }]
                    sources = ${defs.a}
                    Sources = { 1 = { id = y, index = y } }
                    """,
                _ => $$"""
                    "base.sources" = { one = { id = x, index = ${?{{variable}}}, extra = keep } }
                    sources = ${"base.sources"}
                    Sources = { two = { id = y, index = y } }
                    """,
            };
            File.WriteAllText(
                path,
                $$"""
                schemaVersion = 2
                {{definition}}
                sei = []
                """
            );

            new SeikoClient().SourceAdd(fixture.Root, "zed", "http://127.0.0.1/zed");

            var text = File.ReadAllText(path);
            Assert.DoesNotContain("FAKE", text);
            Assert.Equal("keep", AssertEffectiveSourceField(text, "x", "extra"));
            Environment.SetEnvironmentVariable(variable, "http://127.0.0.1/new");
            var reloaded = new SeikoClient().ListSources(fixture.Root);
            Assert.Equal(["x", "y", "zed"], reloaded.Select(source => source.Id).ToArray());
            Assert.Equal("http://127.0.0.1/new", reloaded[0].Index);
        }
        finally
        {
            Environment.SetEnvironmentVariable(variable, null);
        }
    }

    [Theory]
    [InlineData("one", "added", new[] { "x", "added" })]
    [InlineData("aaa,zzz", "middle", new[] { "x", "z", "middle" })]
    [InlineData("added", "added", new[] { "x", "added" })]
    public void SourceAdd_OrdersNewObjectSourceAfterExistingSources(
        string existingKeys,
        string newId,
        string[] expectedOrder
    )
    {
        using var fixture = new Fixture();
        var path = Path.Combine(fixture.Root, "seiko.conf");
        var keys = existingKeys.Split(',');
        var declarations = string.Join(
            "\n",
            keys.Select(
                (key, index) => $"  {key} = {{ id = {(index == 0 ? "x" : "z")}, index = {index} }}"
            )
        );
        File.WriteAllText(
            path,
            $$"""
            schemaVersion = 2
            sources = {
            {{declarations}}
            }
            sei = []
            """
        );

        new SeikoClient().SourceAdd(fixture.Root, newId, "http://127.0.0.1/new");

        var reloaded = new SeikoClient().ListSources(fixture.Root);
        Assert.Equal(expectedOrder, reloaded.Select(source => source.Id).ToArray());
    }

    [Theory]
    [InlineData(",")]
    [InlineData(", ")]
    [InlineData(",\r\n")]
    public void SourceOperations_HandleConsecutiveInlineDottedDeclarations(string separator)
    {
        using var fixture = new Fixture();
        var path = Path.Combine(fixture.Root, "seiko.conf");
        var content =
            $"schemaVersion=2{separator}sources=[{{id=x,index=x}}]"
            + $"{separator}Sources.1.id=y{separator}Sources.1.index=y{separator}rid=\"win-x64\"";
        File.WriteAllText(path, content);

        var client = new SeikoClient();
        client.SourceAdd(fixture.Root, "zed", "http://127.0.0.1/zed");
        Assert.Equal(
            ["x", "y", "zed"],
            client.ListSources(fixture.Root).Select(source => source.Id).ToArray()
        );
        client.SourceRemove(fixture.Root, "y");
        Assert.Equal(
            ["x", "zed"],
            client.ListSources(fixture.Root).Select(source => source.Id).ToArray()
        );
        Assert.Equal("win-x64", ConfigLoader.Load(fixture.Root).Rid);
    }

    [Theory]
    [InlineData(",")]
    [InlineData(", ")]
    [InlineData(",\r\n")]
    public void SourceOperations_HandleConsecutiveInlineDottedDeclarationsAtEnd(string separator)
    {
        using var fixture = new Fixture();
        var path = Path.Combine(fixture.Root, "seiko.conf");
        var content =
            $"schemaVersion=2{separator}sources=[{{id=x,index=x}}]"
            + $"{separator}Sources.1.id=y{separator}Sources.1.index=y";
        File.WriteAllText(path, content);

        var client = new SeikoClient();
        client.SourceAdd(fixture.Root, "zed", "http://127.0.0.1/zed");
        Assert.Equal(
            ["x", "y", "zed"],
            client.ListSources(fixture.Root).Select(source => source.Id).ToArray()
        );
        client.SourceRemove(fixture.Root, "y");
        Assert.Equal(
            ["x", "zed"],
            client.ListSources(fixture.Root).Select(source => source.Id).ToArray()
        );
    }

    [Fact]
    public void SourceAdd_PreservesTightAppendKeyNameSemantics()
    {
        using var fixture = new Fixture();
        var path = Path.Combine(fixture.Root, "seiko.conf");
        File.WriteAllText(
            path,
            """
            schemaVersion = 2
            sources = [{
              id = x
              index = x
              tags = [a]
              tags+=b
            }]
            sei = []
            """
        );

        new SeikoClient().SourceAdd(fixture.Root, "y", "http://127.0.0.1/y");

        var text = File.ReadAllText(path);
        var source = AssertEffectiveSourceObject(text, "x");
        var tags = FieldHocon(source, "tags");
        Assert.NotNull(tags);
        Assert.True(tags!.TryGetArray(out var tagItems));
        Assert.Equal(
            ["a"],
            tagItems.Select(item => item.TryGetString(out var v) ? v ?? "" : "").ToArray()
        );
        var plus = FieldHocon(source, "tags+");
        Assert.NotNull(plus);
        Assert.True(plus!.TryGetString(out var plusText));
        Assert.Equal("b", plusText);
    }

    [Fact]
    public void SourceRemove_KeepsObjectContainerTrailingComment()
    {
        using var fixture = new Fixture();
        var path = Path.Combine(fixture.Root, "seiko.conf");
        File.WriteAllText(
            path,
            """
            schemaVersion = 2
            sources = {
              one = { id = x, index = x },
              two = { id = y, index = y }
              # tail
            }
            sei = []
            """
        );

        new SeikoClient().SourceRemove(fixture.Root, "y");

        var text = File.ReadAllText(path);
        var sourcePosition = text.IndexOf("id = x", StringComparison.Ordinal);
        var commentPosition = text.IndexOf("# tail", StringComparison.Ordinal);
        Assert.True(sourcePosition >= 0);
        Assert.True(commentPosition > sourcePosition);
        Assert.Equal("x", Assert.Single(new SeikoClient().ListSources(fixture.Root)).Id);
    }

    [Fact]
    public void SourceAddTwiceThenRemove_PreservesWholeSourceSubstitutionExpressions()
    {
        using var fixture = new Fixture();
        var variable = "SK_REMOVE_WHOLE_ADDED_" + Guid.NewGuid().ToString("N");
        Environment.SetEnvironmentVariable(variable, "http://127.0.0.1/x?key=FAKE");
        try
        {
            var path = Path.Combine(fixture.Root, "seiko.conf");
            File.WriteAllText(
                path,
                $$"""
                schemaVersion = 2
                src = [{
                  id = x
                  index = ${?{{variable}}}
                  extra = keep
                }]
                sources = ${src}
                sei = []
                """
            );
            var client = new SeikoClient();

            client.SourceAdd(fixture.Root, "y", "http://127.0.0.1/y");
            client.SourceAdd(fixture.Root, "z", "http://127.0.0.1/z");
            client.SourceRemove(fixture.Root, "z");
            client.SourceRemove(fixture.Root, "y");

            var text = File.ReadAllText(path);
            Assert.Equal("keep", AssertEffectiveSourceField(text, "x", "extra"));
            Assert.Contains($"index = ${{?{variable}}}", text);
            Assert.Contains("extra = keep", text);
            Assert.DoesNotContain("FAKE", text);
            Environment.SetEnvironmentVariable(variable, "http://127.0.0.1/new");
            var remaining = Assert.Single(client.ListSources(fixture.Root));
            Assert.Equal("x", remaining.Id);
            Assert.Equal("http://127.0.0.1/new", remaining.Index);
        }
        finally
        {
            Environment.SetEnvironmentVariable(variable, null);
        }
    }

    [Fact]
    public void SourceRemove_PreservesSourceItemSubstitutionExpressions()
    {
        using var fixture = new Fixture();
        var variable = "SK_REMOVE_ITEM_" + Guid.NewGuid().ToString("N");
        Environment.SetEnvironmentVariable(variable, "http://127.0.0.1/x?key=FAKE");
        try
        {
            var path = Path.Combine(fixture.Root, "seiko.conf");
            File.WriteAllText(
                path,
                $$"""
                schemaVersion = 2
                src = {
                  id = x
                  index = ${?{{variable}}}
                  extra = keep
                }
                sources = [${src}, { id = y, index = "http://127.0.0.1/y" }]
                sei = []
                """
            );
            var client = new SeikoClient();

            client.SourceRemove(fixture.Root, "y");

            var text = File.ReadAllText(path);
            Assert.Equal("keep", AssertEffectiveSourceField(text, "x", "extra"));
            Assert.Contains("${src}", text);
            Assert.Contains("extra = keep", text);
            Assert.DoesNotContain("FAKE", text);
            Environment.SetEnvironmentVariable(variable, "http://127.0.0.1/new");
            var remaining = Assert.Single(client.ListSources(fixture.Root));
            Assert.Equal("x", remaining.Id);
            Assert.Equal("http://127.0.0.1/new", remaining.Index);
        }
        finally
        {
            Environment.SetEnvironmentVariable(variable, null);
        }
    }

    [Fact]
    public void SourceAdd_PreservesOptionalEmptyListExpressions()
    {
        using var fixture = new Fixture();
        var mirrorVariable = "SK_EMPTY_MIRROR_" + Guid.NewGuid().ToString("N");
        var hostVariable = "SK_EMPTY_HOST_" + Guid.NewGuid().ToString("N");
        Environment.SetEnvironmentVariable(mirrorVariable, null);
        Environment.SetEnvironmentVariable(hostVariable, null);
        try
        {
            var path = Path.Combine(fixture.Root, "seiko.conf");
            File.WriteAllText(
                path,
                $$"""
                schemaVersion = 2
                sources = [{
                  id = x
                  index = "http://127.0.0.1/a"
                  mirrors = [${?{{mirrorVariable}}}]
                  tokenHosts = [${?{{hostVariable}}}]
                }]
                sei = []
                """
            );
            var client = new SeikoClient();

            client.SourceAdd(fixture.Root, "y", "http://127.0.0.1/y");

            var text = File.ReadAllText(path);
            Assert.Contains($"mirrors = [${{?{mirrorVariable}}}]", text);
            Assert.Contains($"tokenHosts = [${{?{hostVariable}}}]", text);
            Environment.SetEnvironmentVariable(mirrorVariable, "http://127.0.0.1/m");
            Environment.SetEnvironmentVariable(hostVariable, "cdn.local");
            var reloaded = client.ListSources(fixture.Root);
            var x = Assert.Single(reloaded, source => source.Id == "x");
            Assert.Equal(["http://127.0.0.1/m"], x.Mirrors);
            Assert.Equal(["cdn.local"], x.TokenHosts);
        }
        finally
        {
            Environment.SetEnvironmentVariable(mirrorVariable, null);
            Environment.SetEnvironmentVariable(hostVariable, null);
        }
    }

    [Fact]
    public void SourceAdd_PreservesAppendOperatorsInSourceFieldsAndSection()
    {
        using var fixture = new Fixture();
        var path = Path.Combine(fixture.Root, "seiko.conf");
        File.WriteAllText(
            path,
            """
            schemaVersion = 2
            sources = [{
              id = x
              index = "http://127.0.0.1/a"
              tags = [a]
              tags += b
              mirrors = ["http://127.0.0.1/b"]
              mirrors += "http://127.0.0.1/c"
            }]
            sources += {
              id = y
              index = y
              extra = second
            }
            sei = []
            """
        );
        var client = new SeikoClient();

        client.SourceAdd(fixture.Root, "z", "http://127.0.0.1/z");

        var text = File.ReadAllText(path);
        Assert.Contains("tags = [a]", text);
        Assert.Contains("tags += b", text);
        Assert.Contains("mirrors = [\"http://127.0.0.1/b\"]", text);
        Assert.Contains("mirrors += \"http://127.0.0.1/c\"", text);
        Assert.Contains("extra = second", text);
        var reloaded = client.ListSources(fixture.Root);
        Assert.Equal(["x", "y", "z"], reloaded.Select(source => source.Id).ToArray());
        Assert.Equal(["http://127.0.0.1/b", "http://127.0.0.1/c"], reloaded[0].Mirrors);
        var sourcesValue = TopLevelHocon(ParseHocon(text), "sources");
        Assert.NotNull(sourcesValue);
        Assert.True(sourcesValue!.TryGetArray(out var items));
        Assert.True(items[0].TryGetObject(out var first));
        var tags = FieldHocon(first!, "tags");
        Assert.NotNull(tags);
        Assert.True(tags!.TryGetArray(out var tagItems));
        Assert.Equal(
            ["a", "b"],
            tagItems.Select(item => item.TryGetString(out var value) ? value ?? "" : "").ToArray()
        );
        Assert.True(items[1].TryGetObject(out var second));
        var extra = FieldHocon(second!, "extra");
        Assert.NotNull(extra);
        Assert.True(extra!.TryGetString(out var extraText));
        Assert.Equal("second", extraText);
    }

    [Fact]
    public void SourceAdd_PreservesFieldAppendOperators()
    {
        using var fixture = new Fixture();
        var path = Path.Combine(fixture.Root, "seiko.conf");
        File.WriteAllText(
            path,
            """
            schemaVersion = 2
            sources = [{
              id = x
              index = "http://127.0.0.1/a"
              tags = [a]
              tags += b
              mirrors = ["http://127.0.0.1/b"]
              mirrors += "http://127.0.0.1/c"
            }]
            sei = []
            """
        );
        var client = new SeikoClient();

        client.SourceAdd(fixture.Root, "z", "http://127.0.0.1/z");

        var text = File.ReadAllText(path);
        var source = AssertEffectiveSourceObject(text, "x");
        var tags = FieldHocon(source, "tags");
        Assert.NotNull(tags);
        Assert.True(tags!.TryGetArray(out var tagItems));
        Assert.Equal(
            ["a", "b"],
            tagItems.Select(item => item.TryGetString(out var value) ? value ?? "" : "").ToArray()
        );
        var reloaded = client.ListSources(fixture.Root);
        Assert.Equal(["x", "z"], reloaded.Select(item => item.Id).ToArray());
        Assert.Equal(["http://127.0.0.1/b", "http://127.0.0.1/c"], reloaded[0].Mirrors);
        Assert.Contains("tags += b", text);
        Assert.Contains("mirrors += \"http://127.0.0.1/c\"", text);
    }

    [Fact]
    public void SourceAdd_PreservesSectionAppendOperatorAndExtras()
    {
        using var fixture = new Fixture();
        var path = Path.Combine(fixture.Root, "seiko.conf");
        File.WriteAllText(
            path,
            """
            schemaVersion = 2
            sources = [{
              id = x
              index = "http://127.0.0.1/a"
            }]
            sources += {
              id = y
              index = y
              extra = second
            }
            sei = []
            """
        );
        var client = new SeikoClient();

        client.SourceAdd(fixture.Root, "z", "http://127.0.0.1/z");

        var text = File.ReadAllText(path);
        Assert.Equal("second", AssertEffectiveSourceField(text, "y", "extra"));
        var reloaded = client.ListSources(fixture.Root);
        Assert.Equal(["x", "y", "z"], reloaded.Select(item => item.Id).ToArray());
        Assert.Contains("extra = second", text);
    }

    [Fact]
    public void SourceRemove_KeepsArrayTrailingCommentAfterRemainingSource()
    {
        using var fixture = new Fixture();
        var path = Path.Combine(fixture.Root, "seiko.conf");
        File.WriteAllText(
            path,
            """
            schemaVersion = 2
            sources = [
              { id = x, index = x },
              { id = y, index = y }
              # tail
            ]
            sei = []
            """
        );

        new SeikoClient().SourceRemove(fixture.Root, "y");

        var text = File.ReadAllText(path);
        var sourcePosition = text.IndexOf("id = x", StringComparison.Ordinal);
        var commentPosition = text.IndexOf("# tail", StringComparison.Ordinal);
        Assert.True(sourcePosition >= 0);
        Assert.True(commentPosition > sourcePosition);
        Assert.Equal("x", Assert.Single(new SeikoClient().ListSources(fixture.Root)).Id);
    }

    [Fact]
    public void ConfigSetRid_AppendsInsideRootBracedObject()
    {
        using var fixture = new Fixture();
        var configPath = Path.Combine(fixture.Root, "seiko.conf");
        File.WriteAllText(
            configPath,
            """
            {
              schemaVersion = 2
              sources = [{ id = x, index = x }]
            }
            """
        );
        var client = new SeikoClient();

        client.ConfigSet(fixture.Root, "rid", "linux-x64");

        Assert.Equal("linux-x64", client.ConfigGet(fixture.Root, "rid"));
        Assert.Contains("rid = \"linux-x64\"", File.ReadAllText(configPath));
        Assert.Equal("x", Assert.Single(client.ListSources(fixture.Root)).Id);
    }

    [Fact]
    public void SourceAdd_AppendsInsideRootBracedObject()
    {
        using var fixture = new Fixture();
        var configPath = Path.Combine(fixture.Root, "seiko.conf");
        File.WriteAllText(
            configPath,
            """
            {schemaVersion=2,sei=[]}
            """
        );
        var client = new SeikoClient();

        var returned = client.SourceAdd(fixture.Root, "y", "http://127.0.0.1/y");
        var reloaded = client.ListSources(fixture.Root);

        AssertSameSources(returned, reloaded);
        Assert.Contains("sources = [", File.ReadAllText(configPath));
    }

    [Theory]
    [InlineData("meta = [a] [b]")]
    [InlineData("meta = {a=1} {b=2}")]
    [InlineData("meta += z")]
    public void SourceAdd_AcceptsCollectionConcatenationAndAppendSyntax(string metaLine)
    {
        using var fixture = new Fixture();
        var configPath = Path.Combine(fixture.Root, "seiko.conf");
        File.WriteAllText(
            configPath,
            $$"""
            schemaVersion = 2
            sources = [{ id = "x", index = "http://127.0.0.1/a" }]
            {{metaLine}}
            rid = "win-x64"
            sei = []
            """
        );
        var client = new SeikoClient();

        var returned = client.SourceAdd(fixture.Root, "y", "http://127.0.0.1/y");
        var reloaded = client.ListSources(fixture.Root);

        AssertSameSources(returned, reloaded);
        Assert.Contains(metaLine, File.ReadAllText(configPath));
    }

    [Fact]
    public void ConfigSetRid_AllowsSubstitutedMetaReferencingRid()
    {
        using var fixture = new Fixture();
        var configPath = Path.Combine(fixture.Root, "seiko.conf");
        File.WriteAllText(
            configPath,
            """
            schemaVersion=2
            sources=[{id=x,index=x}]
            rid=win
            meta=${rid}
            sei=[]
            """
        );
        var client = new SeikoClient();

        client.ConfigSet(fixture.Root, "rid", "linux-x64");

        Assert.Equal("linux-x64", client.ConfigGet(fixture.Root, "rid"));
        Assert.Contains("meta=${rid}", File.ReadAllText(configPath));
    }

    [Theory]
    [InlineData("https://127.0.0.1/a?q=FIRST SECRETTAIL", "https://127.0.0.1/a")]
    [InlineData("https://127.0.0.1/a?q=FIRST|SECRETTAIL", "https://127.0.0.1/a")]
    [InlineData("https://127.0.0.1/a?x=PREFIX{SECRETTAIL}", "https://127.0.0.1/a")]
    [InlineData(
        "https://127.0.0.1/a?next=https://127.0.0.1/b&user=user:PASS@host",
        "https://127.0.0.1/a"
    )]
    [InlineData(
        "https://127.0.0.1/a?sig=FIRST SECRETTAIL https://127.0.0.1/b",
        "https://127.0.0.1/a"
    )]
    [InlineData("https://127.0.0.1/a?x=A SECRETTAIL foo:bar@baz", "https://127.0.0.1/a")]
    [InlineData("https://127.0.0.1/a?sig=FIRST'SECRET", "https://127.0.0.1/a")]
    [InlineData(
        "https://user:PASS@127.0.0.1/a /user:SECRET@127.0.0.1/b?key=TOKEN",
        "https://127.0.0.1/a /127.0.0.1/b"
    )]
    [InlineData("https://127.0.0.1/p@a /q:a@v/r?key=SECRET", "https://127.0.0.1/p@a%20/*eb6e41176731c9ae@v/r")]
    public void Mcp_AuditRedactsStructuredQueryTailsAndMixedAddresses(string index, string expected)
    {
        using var fixture = new Fixture();
        fixture.WriteConfig("win-x64");
        var audit = Path.Combine(fixture.Root, "audit.jsonl");
        var server = new Seiko.McpServer.SeikoMcpServer(
            fixture.Root,
            allowMutations: true,
            auditLog: audit
        );

        CallTool(
            server,
            "source_add",
            new JsonObject
            {
                ["root"] = fixture.Root,
                ["id"] = "query",
                ["index"] = index,
            }
        );
        var entry = JsonNode.Parse(File.ReadAllLines(audit)[^1])!;
        Assert.Equal(expected, entry["arguments"]!["index"]!.GetValue<string>());
        var auditText = File.ReadAllText(audit);
        Assert.DoesNotContain("PASS", auditText);
        Assert.DoesNotContain("SECRETTAIL", auditText);
        Assert.DoesNotContain("SECRET", auditText);
        Assert.DoesNotContain("TOKEN", auditText);
    }

    [Fact]
    public void Mcp_AuditRedactsEmbeddedAddressCredentialsInStructuredArguments()
    {
        using var fixture = new Fixture();
        fixture.WriteConfig("win-x64");
        var audit = Path.Combine(fixture.Root, "audit.jsonl");
        var server = new Seiko.McpServer.SeikoMcpServer(
            fixture.Root,
            allowMutations: true,
            auditLog: audit
        );
        const string input = "https://127.0.0.1/a https://ACCESSKEY@localhost/a";
        const string expected = "https://127.0.0.1/a%20https://localhost/a";

        CallTool(
            server,
            "source_add",
            new JsonObject
            {
                ["root"] = fixture.Root,
                ["id"] = "embedded",
                ["index"] = input,
                ["mirrors"] = new JsonArray(input),
                ["tokenHosts"] = new JsonArray(input),
            }
        );

        var entry = JsonNode.Parse(File.ReadAllLines(audit)[^1])!;
        Assert.Equal(expected, entry["arguments"]!["index"]!.GetValue<string>());
        Assert.Equal(expected, entry["arguments"]!["mirrors"]![0]!.GetValue<string>());
        Assert.Equal(expected, entry["arguments"]!["tokenHosts"]![0]!.GetValue<string>());
        Assert.DoesNotContain("ACCESSKEY", File.ReadAllText(audit));
    }

    [Theory]
    [InlineData("index")]
    [InlineData("mirrors")]
    [InlineData("tokenHosts")]
    public void Mcp_AuditRedactsEmbeddedCredentialsInAllStructuredAddressFields(string field)
    {
        string[] inputs =
        [
            "https://127.0.0.1/a failed user:PASS@127.0.0.1",
            "https://127.0.0.1/a //ACCESSKEY@localhost/a",
            "https://127.0.0.1/a failed u:Pass@localhost/a",
            "https://127.0.0.1/a http://ACCESSKEY@intranet/a",
            "https://127.0.0.1/a https://ACCESSKEY:p@intranet/a",
            "https://127.0.0.1/a ACCESSKEY:p@internal/a",
            "https://127.0.0.1/a https://ACCESSKEY:@[::1]/a",
            "https://127.0.0.1/a user:PASS@intranet/a/http://x/b",
        ];
        string[] expected =
        [
            "https://127.0.0.1/a%20failed%20*f690cae7c1865221@127.0.0.1",
            "https://127.0.0.1/a%20//localhost/a",
            "https://127.0.0.1/a%20failed%20u:*ebdf8cc00bc4d9ce@localhost/a",
            "https://127.0.0.1/a%20http://intranet/a",
            "https://127.0.0.1/a%20https://intranet/a",
            "https://127.0.0.1/a%20*a20d3d7464816589@internal/a",
            "https://127.0.0.1/a%20https://[::1]/a",
            "https://127.0.0.1/a%20*f690cae7c1865221@intranet/a/http://x/b",
        ];
        for (var index = 0; index < inputs.Length; index++)
        {
            using var fixture = new Fixture();
            fixture.WriteConfig("win-x64");
            var audit = Path.Combine(fixture.Root, "audit.jsonl");
            var server = new Seiko.McpServer.SeikoMcpServer(
                fixture.Root,
                allowMutations: true,
                auditLog: audit
            );
            var arguments = new JsonObject
            {
                ["root"] = fixture.Root,
                ["id"] = "embedded",
                ["index"] = field == "index" ? inputs[index] : "https://127.0.0.1/base/index.json",
            };
            if (field != "index")
            {
                arguments[field] = new JsonArray(inputs[index]);
            }

            CallTool(server, "source_add", arguments);

            var entry = JsonNode.Parse(File.ReadAllLines(audit)[^1])!;
            var audited =
                field == "index"
                    ? entry["arguments"]!["index"]!.GetValue<string>()
                    : entry["arguments"]![field]![0]!.GetValue<string>();
            Assert.Equal(expected[index], audited);
            var auditText = File.ReadAllText(audit);
            Assert.DoesNotContain("PASS", auditText);
            Assert.DoesNotContain("ACCESSKEY", auditText);
        }
    }

    [Fact]
    public void Mcp_AuditRedactsMirrorQueryTail()
    {
        using var fixture = new Fixture();
        fixture.WriteConfig("win-x64");
        var audit = Path.Combine(fixture.Root, "audit.jsonl");
        var server = new Seiko.McpServer.SeikoMcpServer(
            fixture.Root,
            allowMutations: true,
            auditLog: audit
        );

        CallTool(
            server,
            "source_add",
            new JsonObject
            {
                ["root"] = fixture.Root,
                ["id"] = "badmirror",
                ["index"] = "https://127.0.0.1/a",
                ["mirrors"] = new JsonArray("https://127.0.0.1/b?q=FIRST|SECRETTAIL"),
            }
        );
        var mirrorEntry = JsonNode.Parse(File.ReadAllLines(audit)[^1])!;
        Assert.Equal(
            "https://127.0.0.1/b",
            mirrorEntry["arguments"]!["mirrors"]![0]!.GetValue<string>()
        );
        Assert.DoesNotContain("SECRETTAIL", File.ReadAllText(audit));
    }

    [Fact]
    public void SourceStatus_KeepsSpacePathAtAndRedactsQueries()
    {
        using var fixture = new Fixture();
        const string index = "https://127.0.0.1/my folder/pkg@v1/index.json?token=FIRST SECRETTAIL";
        const string mirror = "https://127.0.0.1/my folder/mirror@v1/index.json?key=SECRET";
        const string expectedIndex = "https://127.0.0.1/my%20folder/pkg@v1/index.json";
        const string expectedMirror = "https://127.0.0.1/my%20folder/mirror@v1/index.json";
        WriteSourcesConfig(fixture, [SourceBlock("src", index, [mirror])]);

        var status = Assert.Single(
            new SeikoClient().SourceStatus(
                fixture.Root,
                offline: true,
                storeRoot: fixture.StoreDirectory
            )
        );

        Assert.Equal(
            [expectedIndex, expectedMirror],
            status.Locations.Select(location => location.Url).ToArray()
        );
        var problems = string.Join(
            "\n",
            status.Problems.Concat(status.Locations.SelectMany(location => location.Problems))
        );
        Assert.DoesNotContain("SECRETTAIL", problems);
        Assert.DoesNotContain("key=SECRET", problems);
    }

    [Fact]
    public void SourceListCli_KeepsSpacePathAtAndRedactsQueries()
    {
        using var fixture = new Fixture();
        const string index = "https://127.0.0.1/my folder/pkg@v1/index.json?token=FIRST SECRETTAIL";
        const string mirror = "https://127.0.0.1/my folder/mirror@v1/index.json?key=SECRET";
        const string expectedIndex = "https://127.0.0.1/my%20folder/pkg@v1/index.json";
        const string expectedMirror = "https://127.0.0.1/my%20folder/mirror@v1/index.json";
        WriteSourcesConfig(fixture, [SourceBlock("src", index, [mirror])]);
        var env = new Dictionary<string, string> { ["SEIKO_STORE"] = fixture.StoreDirectory };

        var cli = Cli.Run(["source", "list", "--root", fixture.Root, "--json"], env);

        Assert.Equal(0, cli.ExitCode);
        var cliItem = JsonNode.Parse(cli.Stdout)!["data"]![0]!;
        Assert.Equal(expectedIndex, cliItem["index"]!.GetValue<string>());
        Assert.Equal(expectedMirror, cliItem["mirrors"]![0]!.GetValue<string>());
        Assert.DoesNotContain("SECRETTAIL", cli.Stdout);
        Assert.DoesNotContain("key=SECRET", cli.Stdout);
    }

    [Fact]
    public void SourceListMcp_KeepsSpacePathAtAndRedactsQueries()
    {
        using var fixture = new Fixture();
        const string index = "https://127.0.0.1/my folder/pkg@v1/index.json?token=FIRST SECRETTAIL";
        const string mirror = "https://127.0.0.1/my folder/mirror@v1/index.json?key=SECRET";
        const string expectedIndex = "https://127.0.0.1/my%20folder/pkg@v1/index.json";
        const string expectedMirror = "https://127.0.0.1/my%20folder/mirror@v1/index.json";
        WriteSourcesConfig(fixture, [SourceBlock("src", index, [mirror])]);
        var audit = Path.Combine(fixture.Root, "audit.jsonl");
        var server = new Seiko.McpServer.SeikoMcpServer(
            fixture.Root,
            allowMutations: false,
            auditLog: audit
        );

        var result = CallTool(server, "source_list", new JsonObject { ["root"] = fixture.Root });

        Assert.False(result["isError"]!.GetValue<bool>());
        var mcpItem = JsonNode.Parse(ToolText(result))!.AsArray().Single()!;
        Assert.Equal(expectedIndex, mcpItem["index"]!.GetValue<string>());
        Assert.Equal(expectedMirror, mcpItem["mirrors"]![0]!.GetValue<string>());
        Assert.DoesNotContain("SECRETTAIL", File.ReadAllText(audit));
        Assert.DoesNotContain("key=SECRET", File.ReadAllText(audit));
    }

    [Fact]
    public void Mcp_AuditRedactsSpacePathIndexArgument()
    {
        using var fixture = new Fixture();
        fixture.WriteConfig("win-x64");
        var audit = Path.Combine(fixture.Root, "audit.jsonl");
        var server = new Seiko.McpServer.SeikoMcpServer(
            fixture.Root,
            allowMutations: true,
            auditLog: audit
        );

        CallTool(
            server,
            "source_add",
            new JsonObject
            {
                ["root"] = fixture.Root,
                ["id"] = "spaceindex",
                ["index"] = "https://127.0.0.1/my folder/pkg@v1/index.json?token=FIRST SECRETTAIL",
            }
        );

        var entry = JsonNode.Parse(File.ReadAllLines(audit)[^1])!;
        Assert.Equal(
            "https://127.0.0.1/my%20folder/pkg@v1/index.json",
            entry["arguments"]!["index"]!.GetValue<string>()
        );
        Assert.DoesNotContain("SECRETTAIL", File.ReadAllText(audit));
    }

    [Fact]
    public void Mcp_AuditRedactsSpacePathMirrorArgument()
    {
        using var fixture = new Fixture();
        fixture.WriteConfig("win-x64");
        var audit = Path.Combine(fixture.Root, "audit.jsonl");
        var server = new Seiko.McpServer.SeikoMcpServer(
            fixture.Root,
            allowMutations: true,
            auditLog: audit
        );

        CallTool(
            server,
            "source_add",
            new JsonObject
            {
                ["root"] = fixture.Root,
                ["id"] = "spacemirror",
                ["index"] = "https://127.0.0.1/base/index.json",
                ["mirrors"] = new JsonArray(
                    "https://127.0.0.1/my folder/pkg@v1/index.json?token=FIRST SECRETTAIL"
                ),
            }
        );

        var entry = JsonNode.Parse(File.ReadAllLines(audit)[^1])!;
        Assert.Equal(
            "https://127.0.0.1/my%20folder/pkg@v1/index.json",
            entry["arguments"]!["mirrors"]![0]!.GetValue<string>()
        );
        Assert.DoesNotContain("SECRETTAIL", File.ReadAllText(audit));
    }

    public static TheoryData<string, string> MalformedCredentialIndexCases =>
        new()
        {
            { "http://user:PASS WORD@127.0.0.1/a?sig=SEC", "http://127.0.0.1/a" },
            { "https:/user:PASS WORD@127.0.0.1/a?sig=SEC", "https:/127.0.0.1/a" },
            { "https:/user:PASS/PART/WORD@127.0.0.1/a?sig=SEC", "https:/127.0.0.1/a" },
            { "https:/user:PASS/@127.0.0.1/a?sig=SEC", "https:/127.0.0.1/a" },
            { "user:PASS WORD@127.0.0.1/a?sig=SEC", "127.0.0.1/a" },
            { "//user:PASS WORD@127.0.0.1/a?sig=SEC", "//127.0.0.1/a" },
            { "https:/user:PASS/a:b/c@127.0.0.1/q?sig=SEC", "https:/127.0.0.1/q" },
            { "https:/user:PASS/a:b/@127.0.0.1/q?sig=SEC", "https:/127.0.0.1/q" },
            { "https:/user:PASS?extra@127.0.0.1/a", "https:/127.0.0.1/a" },
            { "user:PASS#WORD@127.0.0.1/a", "127.0.0.1/a" },
            { "/prefix/user:PASS/a/b@127.0.0.1/path?sig=SEC", "/prefix/127.0.0.1/path" },
            { "/user:PASS/WORD@127.0.0.1/a", "/127.0.0.1/a" },
            { "C:/user:PASS/a/b@127.0.0.1/path?sig=SEC", "C:/127.0.0.1/path" },
            { "https:/ACCESSKEY@127.0.0.1/a?sig=SECRET", "https:/127.0.0.1/a" },
            { "//ACCESSKEY@127.0.0.1/a", "//127.0.0.1/a" },
            { "https:/user:PASS@WORD@127.0.0.1/a?sig=SECRET", "https:/127.0.0.1/a" },
            { "U:PASS@127.0.0.1/path", "U:*2f9acb02faa121bb@127.0.0.1/path" },
            { "u:PASS@intranet/a", "u:*2f9acb02faa121bb@intranet/a" },
            { "u:PASS@localhost//a", "u:*2f9acb02faa121bb@localhost//a" },
            { "c:pkg@v1/index.json", "c:*e0ce1a7f3f76d7bf@v1/index.json" },
            { "C:pkg@v1.2/index.json", "C:*e0ce1a7f3f76d7bf@v1.2/index.json" },
            { "c:pkg@foo.bar/path", "c:*e0ce1a7f3f76d7bf@foo.bar/path" },
            { "c:pkg@localhost/path", "c:*e0ce1a7f3f76d7bf@localhost/path" },
            { "c:pass@intranet/a", "c:*d74ff0ee8da3b980@intranet/a" },
            {
                "https://127.0.0.1/pkg/https://EXAMPLE.invalid:443/pkg@v1/a?sig=SEC",
                "https://127.0.0.1/pkg/https://EXAMPLE.invalid:443/pkg@v1/a"
            },
            { "u:pass@intranet/a", "u:*d74ff0ee8da3b980@intranet/a" },
            { "u:PaSs@localhost//a", "u:*7fe5c8bddc3f2042@localhost//a" },
            { "u:abc123@localhost/a", "u:*6ca13d52ca70c883@localhost/a" },
            { "file:///user:PASS@localhost/a?sig=SECRET", "file:///localhost/a" },
            { "c:PKG@foo.bar/index.json", "c:*45095df41e6342ca@foo.bar/index.json" },
            { "c:pkg@123/path", "c:*e0ce1a7f3f76d7bf@123/path" },
            {
                "https://127.0.0.1/a failed //user:PASS@127.0.0.1",
                "https://127.0.0.1/a%20failed%20//127.0.0.1"
            },
            {
                "https://127.0.0.1/a failed user:PASS@127.0.0.1",
                "https://127.0.0.1/a%20failed%20*f690cae7c1865221@127.0.0.1"
            },
            {
                "https://127.0.0.1/a //ACCESSKEY@localhost/a",
                "https://127.0.0.1/a%20//localhost/a"
            },
            {
                "https://127.0.0.1/a failed u:Pass@localhost/a",
                "https://127.0.0.1/a%20failed%20u:*ebdf8cc00bc4d9ce@localhost/a"
            },
            { "https://user:123 word@127.0.0.1/a", "https://127.0.0.1/a" },
            { "https://user:123 abc@localhost/a", "https://localhost/a" },
            { "https:/user:123 abc@localhost/a", "https:/localhost/a" },
            {
                "https://127.0.0.1/a /user:PASS@intranet/a",
                "https://127.0.0.1/a%20/*f690cae7c1865221@intranet/a"
            },
            {
                "https://127.0.0.1/a u:PASS@intranet/a",
                "https://127.0.0.1/a%20u:*2f9acb02faa121bb@intranet/a"
            },
            {
                "https://127.0.0.1/a //intranet/path/http://user:PASS@localhost/a",
                "https://127.0.0.1/a%20//intranet/path/http://localhost/a"
            },
            {
                "https://127.0.0.1/a //ACCESSKEY@x/http://user:p@localhost/a",
                "https://127.0.0.1/a%20//x/http://localhost/a"
            },
            {
                "https://127.0.0.1/a //ACCESSKEY@x/http://ACCESSKEY@localhost/a",
                "https://127.0.0.1/a%20//x/http://localhost/a"
            },
        };

    [Theory]
    [MemberData(nameof(MalformedCredentialIndexCases))]
    public void Mcp_AuditRedactsMalformedCredentialIndexArguments(string index, string expected)
    {
        using var fixture = new Fixture();
        fixture.WriteConfig("win-x64");
        var audit = Path.Combine(fixture.Root, "audit.jsonl");
        var server = new Seiko.McpServer.SeikoMcpServer(
            fixture.Root,
            allowMutations: true,
            auditLog: audit
        );

        CallTool(
            server,
            "source_add",
            new JsonObject
            {
                ["root"] = fixture.Root,
                ["id"] = "malformed",
                ["index"] = index,
            }
        );

        var entry = JsonNode.Parse(File.ReadAllLines(audit)[^1])!;
        Assert.Equal(expected, entry["arguments"]!["index"]!.GetValue<string>());
        var auditText = File.ReadAllText(audit);
        AssertNoSubstringUnless(
            auditText,
            expected,
            "PASS",
            "pass",
            "PaSs",
            "abc123",
            "WORD",
            "ACCESSKEY",
            "sig=SEC"
        );
    }

    [Theory]
    [MemberData(nameof(MalformedCredentialIndexCases))]
    public void Mcp_RedactsMalformedCredentialIndexToolText(string index, string expected)
    {
        using var fixture = new Fixture();
        fixture.WriteConfig("win-x64");
        var server = new Seiko.McpServer.SeikoMcpServer(fixture.Root, allowMutations: true);

        var result = CallTool(
            server,
            "source_add",
            new JsonObject
            {
                ["root"] = fixture.Root,
                ["id"] = "malformed",
                ["index"] = index,
            }
        );

        AssertNoSubstringUnless(
            ToolText(result),
            expected,
            "PASS",
            "pass",
            "PaSs",
            "abc123",
            "sig=SECRET"
        );
    }

    public static TheoryData<string, string> SourceRemoveIdFreeTextCases =>
        new()
        {
            { "error https://127.0.0.1/a?sig=FIRST; SECRETTAIL", "error https://127.0.0.1/a;" },
            { "error https://127.0.0.1/a?sig=FIRST, SECRETTAIL", "error https://127.0.0.1/a," },
            { "error 'https://127.0.0.1/a?sig=FIRST' SECRETTAIL'", "error 'https://127.0.0.1/a'" },
            { "error https://127.0.0.1/a?x=FIRST^SECRETTAIL", "error https://127.0.0.1/a" },
            { "failed user:PASS WORD THREE@127.0.0.1/a?sig=SEC", "failed 127.0.0.1/a" },
            { "failed //user:PASS WORD THREE@127.0.0.1/a?sig=SEC", "failed //127.0.0.1/a" },
            { "Note: @alice", "Note: @alice" },
            { "error: pkg@v1.2", "error: pkg@v1.2" },
            { "failed: @team/pkg", "failed: @team/pkg" },
            { "error user:PASS @127.0.0.1/a", "error 127.0.0.1/a" },
            { "error https:/user:PASS WORD THREE@127.0.0.1/q", "error https:/127.0.0.1/q" },
            { "error https://127.0.0.1/a?sig=FIRST; secret123", "error https://127.0.0.1/a;" },
            { "error https://127.0.0.1/a?token=xx lowercase123", "error https://127.0.0.1/a" },
            { "error https://127.0.0.1/a?token=xx lowercase", "error https://127.0.0.1/a" },
            { "error https://127.0.0.1/a?token=abc 123456", "error https://127.0.0.1/a" },
            {
                "error https://127.0.0.1/a?x=abc request timed out",
                "error https://127.0.0.1/a request timed out"
            },
            {
                "error https://127.0.0.1/a?sig=abc connection lost",
                "error https://127.0.0.1/a connection lost"
            },
            { "error https://127.0.0.1/a missing file", "error https://127.0.0.1/a missing file" },
            {
                "error https://127.0.0.1/a failed https://user:PASS@127.0.0.1/b?sig=SECRET",
                "error https://127.0.0.1/a failed https://127.0.0.1/b"
            },
            {
                "error https://127.0.0.1/a?x=abc retry https://user:PASS@127.0.0.1/b?sig=SECRET",
                "error https://127.0.0.1/a retry https://127.0.0.1/b"
            },
            {
                "error https://127.0.0.1/a?x=abc error user:PASS@127.0.0.1",
                "error https://127.0.0.1/a error *f690cae7c1865221@127.0.0.1"
            },
            {
                "error https://127.0.0.1/a failed b/c?sig=SECRET",
                "error https://127.0.0.1/a failed b/c"
            },
            { "error https:/user:PASS failed WORD@127.0.0.1/x", "error https:/127.0.0.1/x" },
            { "error https://127.0.0.1/p 123 a?sig=SECRET", "error https://127.0.0.1/p 123 a" },
            { "error u:PASS@intranet/a", "error u:*2f9acb02faa121bb@intranet/a" },
            { "error u:PASS@localhost//a", "error u:*2f9acb02faa121bb@localhost//a" },
            { "error c:pass@intranet/a", "error c:*d74ff0ee8da3b980@intranet/a" },
            { "error d:pkg@foo.bar/path", "error d:*e0ce1a7f3f76d7bf@foo.bar/path" },
            { "error https://user:123 word@127.0.0.1/a", "error https://127.0.0.1/a" },
            { "error https://user:123/ word@127.0.0.1/a", "error https://127.0.0.1/a" },
            { "error https://user:123 abc@localhost/a", "error https://localhost/a" },
            { "error https:/user:123 abc@localhost/a", "error https:/localhost/a" },
            {
                "error https://127.0.0.1/a?sig=first https://localhost/SECRET",
                "error https://127.0.0.1/a https://localhost/SECRET"
            },
            {
                "error https://127.0.0.1/a?token=xx Failed to open",
                "error https://127.0.0.1/a Failed to open"
            },
            { "error https://127.0.0.1/a b c/d?sig=SECRET", "error https://127.0.0.1/a b c/d" },
            {
                "error 'https://127.0.0.1/a?sig=FIRST' WORD SECRETTAIL'",
                "error 'https://127.0.0.1/a'"
            },
            {
                "error https://127.0.0.1/a https://user:PASS@127.0.0.1/b",
                "error https://127.0.0.1/a https://127.0.0.1/b"
            },
            {
                "error https://127.0.0.1/a?key=1 Failed to open",
                "error https://127.0.0.1/a Failed to open"
            },
            {
                "see https://127.0.0.1/a failed: timeout",
                "see https://127.0.0.1/a failed: timeout"
            },
            { "error https://127.0.0.1/a?token=123 SECRET", "error https://127.0.0.1/a" },
            { "error https://127.0.0.1/a?sig=first moreSecret", "error https://127.0.0.1/a" },
            { "error https://127.0.0.1/a?token=xx secret tail", "error https://127.0.0.1/a" },
            { "error https://127.0.0.1/a?token=xx secret done", "error https://127.0.0.1/a done" },
            {
                "error https://127.0.0.1/a beta.v1 c/d?sig=SECRET",
                "error https://127.0.0.1/a beta.v1 c/d"
            },
            { "error https:/user:PASS a.b word@127.0.0.1/x", "error https:/127.0.0.1/x" },
            { "error https://user:PASS a.b word@127.0.0.1/x", "error https://127.0.0.1/x" },
            { "error https://127.0.0.1/a?key=abc done", "error https://127.0.0.1/a done" },
            { "error https://127.0.0.1/a?x=abc HTTP 503", "error https://127.0.0.1/a HTTP 503" },
            {
                "error https://127.0.0.1/a?x=abc status: timeout",
                "error https://127.0.0.1/a status: timeout"
            },
            { "error https://127.0.0.1/a?x=abc DONE", "error https://127.0.0.1/a DONE" },
            { "error https://127.0.0.1/a?key=secret tail", "error https://127.0.0.1/a" },
            { "error https://127.0.0.1/a?x=abc Secrettail", "error https://127.0.0.1/a" },
            {
                "error https://127.0.0.1/a?x=abc ECONNRESET",
                "error https://127.0.0.1/a ECONNRESET"
            },
            {
                "error https://127.0.0.1/a?x=abc status=404",
                "error https://127.0.0.1/a status=404"
            },
            {
                "error https://127.0.0.1/a?x=abc RetryLater",
                "error https://127.0.0.1/a RetryLater"
            },
            {
                "error https://127.0.0.1/a failed //user:PASS@127.0.0.1",
                "error https://127.0.0.1/a failed //127.0.0.1"
            },
            {
                "error https://127.0.0.1/a failed user:PASS@127.0.0.1",
                "error https://127.0.0.1/a failed *f690cae7c1865221@127.0.0.1"
            },
            {
                "error https://127.0.0.1/a failed /user:PASS/WORD@127.0.0.1",
                "error https://127.0.0.1/a failed /*9013c76775d6931c@127.0.0.1"
            },
            {
                "error https://127.0.0.1/a failed u:Pass@localhost/a",
                "error https://127.0.0.1/a failed u:*ebdf8cc00bc4d9ce@localhost/a"
            },
            {
                "error https://127.0.0.1/a?token=abc https://127.0.0.1/b",
                "error https://127.0.0.1/a https://127.0.0.1/b"
            },
            {
                "error https://127.0.0.1/a?x=abc https://127.0.0.1/b https://localhost/SECRET",
                "error https://127.0.0.1/a https://127.0.0.1/b https://localhost/SECRET"
            },
            {
                "error https://127.0.0.1/a?x=abc other https://localhost/SECRET",
                "error https://127.0.0.1/a https://localhost/SECRET"
            },
            {
                "error https://127.0.0.1:8080 failed @alice",
                "error https://127.0.0.1:8080/ failed @alice"
            },
            {
                "error https://127.0.0.1:8080/ Failed to open pkg@v1.2",
                "error https://127.0.0.1:8080/ Failed to open pkg@v1.2"
            },
            {
                "error https://127.0.0.1:8080 failed https://user:PASS@localhost/b",
                "error https://127.0.0.1:8080/ failed https://localhost/b"
            },
            {
                "error https://127.0.0.1:8080 HTTP 503 retry https://127.0.0.1/a@v1",
                "error https://127.0.0.1:8080/ HTTP 503 retry https://127.0.0.1/a@v1"
            },
            { "error https://user:PASS/WORD abc@127.0.0.1/a", "error https://127.0.0.1/a" },
            { "error https://127.0.0.1/a?x=abc status=SECRETVALUE", "error https://127.0.0.1/a" },
            { "error https://127.0.0.1/a?x=abc 401 -SECRET", "error https://127.0.0.1/a" },
            { "error https://127.0.0.1/a?x=abc dns SECRET", "error https://127.0.0.1/a" },
            { "error https://intranet:8080 pkg@v1.2", "error https://intranet:8080/ pkg@v1.2" },
            {
                "error https://[::1]:8080 https://user:PASS@localhost/b",
                "error https://[::1]:8080/ https://localhost/b"
            },
            {
                "error https://127.0.0.1:8080/a http://u:p@localhost/b",
                "error https://127.0.0.1:8080/a http://localhost/b"
            },
            {
                "error https://127.0.0.1/a?x=abc,https://localhost/b",
                "error https://127.0.0.1/a,https://localhost/b"
            },
            {
                "error https://127.0.0.1/a?x=abc ,https://localhost/b.",
                "error https://127.0.0.1/a ,https://localhost/b."
            },
            {
                "error https://127.0.0.1/a?x=abc TLS handshake failed",
                "error https://127.0.0.1/a TLS handshake failed"
            },
            {
                "error https://127.0.0.1/a?x=abc network unreachable",
                "error https://127.0.0.1/a network unreachable"
            },
            { "error https://127.0.0.1/a?x=abc broken pipe", "error https://127.0.0.1/a broken pipe" },
            { "error https://127.0.0.1/a?x=abc bad gateway", "error https://127.0.0.1/a bad gateway" },
            { "error https://127.0.0.1/a?x=abc status=401 SECRET", "error https://127.0.0.1/a" },
            { "error https://127.0.0.1/a#x=abc HTTP 12345 SECRET", "error https://127.0.0.1/a" },
            { "error https://127.0.0.1/a?x=abc status SECRET", "error https://127.0.0.1/a" },
            { "error https://127.0.0.1/a?x=abc error SECRET", "error https://127.0.0.1/a" },
            { "error https://127.0.0.1/a?x=abc status: timeout SECRET", "error https://127.0.0.1/a" },
            { "error https://127.0.0.1/a?x=abc error secret", "error https://127.0.0.1/a" },
            { "error https://127.0.0.1/a?x=abc error secret tail", "error https://127.0.0.1/a" },
            { "error https://127.0.0.1/a?x=abc failure secret", "error https://127.0.0.1/a" },
            { "error https://127.0.0.1/a?x=abc timeout secret", "error https://127.0.0.1/a" },
            {
                "error https://intranet:8080 pkg@v1.2/bin?sig=SECRET",
                "error https://intranet:8080/ pkg@v1.2/bin"
            },
            {
                "error https://intranet:8080 pkg@v1.2/bin",
                "error https://intranet:8080/ pkg@v1.2/bin"
            },
            {
                "error https://[::1]:8080 (https://user:PASS@localhost/b)",
                "error https://[::1]:8080/ (https://localhost/b)"
            },
            {
                "error https://127.0.0.1/a?x=abc certificate expired",
                "error https://127.0.0.1/a certificate expired"
            },
            {
                "error https://127.0.0.1/a?x=abc host not found",
                "error https://127.0.0.1/a host not found"
            },
            {
                "error https://127.0.0.1/a?x=abc read failed",
                "error https://127.0.0.1/a read failed"
            },
            {
                "error https://127.0.0.1/a?x=abc status=401",
                "error https://127.0.0.1/a status=401"
            },
            {
                "error https://127.0.0.1/a?x=abc connection reset by peer",
                "error https://127.0.0.1/a connection reset by peer"
            },
            {
                "error https://127.0.0.1/a?x=abc SSL certificate verification failed",
                "error https://127.0.0.1/a SSL certificate verification failed"
            },
            {
                "error https://127.0.0.1/a?x=abc invalid signature",
                "error https://127.0.0.1/a invalid signature"
            },
            {
                "error https://127.0.0.1/a?x=abc failed to open",
                "error https://127.0.0.1/a failed to open"
            },
            {
                "error https://127.0.0.1/a?x=abc bad certificate chain",
                "error https://127.0.0.1/a bad certificate chain"
            },
            {
                "error https://127.0.0.1/a?x=abc disk quota exceeded",
                "error https://127.0.0.1/a disk quota exceeded"
            },
            {
                "error https://127.0.0.1/a?x=abc SECRET failed",
                "error https://127.0.0.1/a failed"
            },
            {
                "error https://127.0.0.1/a?x=abc SECRET error",
                "error https://127.0.0.1/a error"
            },
            {
                "error https://127.0.0.1/a?x=abc SECRET timeout",
                "error https://127.0.0.1/a timeout"
            },
            {
                "error https://127.0.0.1/a?x=abc SECRET expired",
                "error https://127.0.0.1/a expired"
            },
            {
                "error https://127.0.0.1/a?x=abc ABC123_X-7 denied",
                "error https://127.0.0.1/a denied"
            },
            {
                "error https://127.0.0.1/a?x=abc SeCrEt error",
                "error https://127.0.0.1/a error"
            },
            {
                "error https://127.0.0.1/a?x=abc TOKEN secret lost",
                "error https://127.0.0.1/a"
            },
            {
                "error https://127.0.0.1/a#x=abc SECRET failed",
                "error https://127.0.0.1/a failed"
            },
        };

    private static readonly string[] SourceRemoveForbiddenTokens =
    [
        "PASS",
        "WORD",
        "FIRST",
        "SECRETTAIL",
        "sig=SEC",
        "SECRET",
        "moreSecret",
        "secret",
        "ABC123_X-7",
        "SeCrEt",
        "TOKEN",
    ];

    [Theory]
    [MemberData(nameof(SourceRemoveIdFreeTextCases))]
    public void Mcp_AuditRedactsSourceRemoveIdFreeTextArgument(string id, string expected)
    {
        var (entry, _) = RunSourceRemoveAudit(id);

        Assert.Equal(expected, entry["arguments"]!["id"]!.GetValue<string>());
    }

    [Theory]
    [MemberData(nameof(SourceRemoveIdFreeTextCases))]
    public void Mcp_AuditRedactsSourceRemoveIdFreeTextAuditLog(string id, string expected)
    {
        var (entry, auditText) = RunSourceRemoveAudit(id);

        Assert.Contains("not found", auditText);
        var resultText = entry["result"]!.GetValue<string>();
        AssertJsonNoSubstringUnless(entry, expected, SourceRemoveForbiddenTokens);
        AssertNoSubstringUnless(resultText, expected, SourceRemoveForbiddenTokens);
    }

    [Theory]
    [MemberData(nameof(SourceRemoveIdFreeTextCases))]
    public void Mcp_AuditRedactsSourceRemoveIdFreeTextResult(string id, string expected)
    {
        var (entry, _) = RunSourceRemoveAudit(id);

        var resultText = entry["result"]!.GetValue<string>();
        Assert.Contains("not found", resultText);
        AssertNoSubstringUnless(resultText, expected, SourceRemoveForbiddenTokens);
    }

    private static (JsonNode Entry, string AuditText) RunSourceRemoveAudit(string id)
    {
        var (entry, auditText, _) = RunSourceRemoveAuditWithResult(id);
        return (entry, auditText);
    }

    private static (JsonNode Entry, string AuditText, string ToolText) RunSourceRemoveAuditWithResult(
        string id
    )
    {
        using var fixture = new Fixture();
        WriteSourcesConfig(fixture, [SourceBlock("src", "http://127.0.0.1/a")]);
        var audit = Path.Combine(fixture.Root, "audit.jsonl");
        var server = new Seiko.McpServer.SeikoMcpServer(
            fixture.Root,
            allowMutations: true,
            defaultStore: fixture.StoreDirectory,
            auditLog: audit
        );

        var result = CallTool(
            server,
            "source_remove",
            new JsonObject { ["root"] = fixture.Root, ["id"] = id }
        );

        return (
            JsonNode.Parse(File.ReadAllLines(audit)[^1])!,
            File.ReadAllText(audit),
            ToolText(result)
        );
    }

    [Fact]
    public void Mcp_AuditPreservesClosingQuoteAroundRedactedSourceRemoveResult()
    {
        var (entry, _) = RunSourceRemoveAudit("error https://127.0.0.1/a?x=abc SECRET");

        Assert.Equal(
            "source 'error https://127.0.0.1/a' not found",
            entry["result"]!.GetValue<string>()
        );
        Assert.Equal(
            "error https://127.0.0.1/a",
            entry["arguments"]!["id"]!.GetValue<string>()
        );

        var (reportEntry, _) = RunSourceRemoveAudit(
            "error https://intranet:8080 pkg@v1.2/bin?sig=SECRET"
        );
        Assert.Equal(
            "source 'error https://intranet:8080/ pkg@v1.2/bin' not found",
            reportEntry["result"]!.GetValue<string>()
        );
        Assert.Equal(
            "error https://intranet:8080/ pkg@v1.2/bin",
            reportEntry["arguments"]!["id"]!.GetValue<string>()
        );
    }

    [Theory]
    [InlineData("HTTP 503")]
    [InlineData("status=401")]
    [InlineData("connection reset by peer")]
    [InlineData("SSL certificate verification failed")]
    [InlineData("invalid signature")]
    [InlineData("certificate expired")]
    [InlineData("host not found")]
    [InlineData("read failed")]
    [InlineData("failed to open")]
    [InlineData("status: timeout")]
    public void Mcp_AuditPreservesQueryTailDiagnosticsInSourceRemoveArgumentsAndResult(
        string tail
    )
    {
        var id = $"error https://127.0.0.1/a?x=abc {tail}";
        var expected = $"error https://127.0.0.1/a {tail}";
        var (entry, auditText) = RunSourceRemoveAudit(id);

        Assert.Equal(expected, entry["arguments"]!["id"]!.GetValue<string>());
        Assert.Equal($"source '{expected}' not found", entry["result"]!.GetValue<string>());
        Assert.DoesNotContain("x=abc", auditText);
    }

    [Theory]
    [InlineData("error secret")]
    [InlineData("error secret tail")]
    [InlineData("failure secret")]
    [InlineData("timeout secret")]
    [InlineData("status=401 SECRET")]
    [InlineData("status SECRET")]
    [InlineData("error SECRET")]
    [InlineData("status: timeout SECRET")]
    public void Mcp_AuditHidesQueryTailSecretsConsistentlyInSourceRemoveArgumentsAndResult(
        string tail
    )
    {
        var id = $"error https://127.0.0.1/a?x=abc {tail}";
        const string expected = "error https://127.0.0.1/a";
        var (entry, auditText) = RunSourceRemoveAudit(id);

        Assert.Equal(expected, entry["arguments"]!["id"]!.GetValue<string>());
        Assert.Equal(
            $"source '{expected}' not found",
            entry["result"]!.GetValue<string>()
        );
        Assert.DoesNotContain("secret", auditText, StringComparison.OrdinalIgnoreCase);
    }

    public static TheoryData<string, string, string> EmbeddedCredentialAddressFieldCases =>
        new()
        {
            {
                "index",
                "https://127.0.0.1/a u:PASS@x/a",
                "https://127.0.0.1/a%20u:*2f9acb02faa121bb@x/a"
            },
            {
                "index",
                "https://127.0.0.1/a u:PASS@intranet:8080/a",
                "https://127.0.0.1/a%20u:*2f9acb02faa121bb@intranet:8080/a"
            },
            {
                "index",
                "https://127.0.0.1/a /user:PASS@intranet:8080/a",
                "https://127.0.0.1/a%20/*f690cae7c1865221@intranet:8080/a"
            },
            {
                "index",
                "https://127.0.0.1/a u:PASS@内部/a",
                "https://127.0.0.1/a%20u:*2f9acb02faa121bb@%E5%86%85%E9%83%A8/a"
            },
            {
                "index",
                "https://127.0.0.1/a /user:PASS@内部/a",
                "https://127.0.0.1/a%20/*f690cae7c1865221@%E5%86%85%E9%83%A8/a"
            },
            {
                "index",
                "https://127.0.0.1/a%20b/../c http://user:PASS@intranet/a",
                "https://127.0.0.1/c%20http://intranet/a"
            },
            {
                "index",
                "https://127.0.0.1/a\thttp://user:PASS@intranet/a",
                "https://127.0.0.1/a%09http://intranet/a"
            },
            {
                "index",
                "https://127.0.0.1/p https://user:!--_@intranet/a",
                "https://127.0.0.1/p%20https://intranet/a"
            },
            {
                "index",
                "https://127.0.0.1/p /q:!$@v/r",
                "https://127.0.0.1/p%20/*361b60c62d02878c@v/r"
            },
            {
                "mirrors",
                "https://127.0.0.1/a u:PASS@x/a",
                "https://127.0.0.1/a%20u:*2f9acb02faa121bb@x/a"
            },
            {
                "mirrors",
                "https://127.0.0.1/a u:PASS@intranet:8080/a",
                "https://127.0.0.1/a%20u:*2f9acb02faa121bb@intranet:8080/a"
            },
            {
                "mirrors",
                "https://127.0.0.1/a /user:PASS@intranet:8080/a",
                "https://127.0.0.1/a%20/*f690cae7c1865221@intranet:8080/a"
            },
            {
                "mirrors",
                "https://127.0.0.1/a u:PASS@内部/a",
                "https://127.0.0.1/a%20u:*2f9acb02faa121bb@%E5%86%85%E9%83%A8/a"
            },
            {
                "mirrors",
                "https://127.0.0.1/a /user:PASS@内部/a",
                "https://127.0.0.1/a%20/*f690cae7c1865221@%E5%86%85%E9%83%A8/a"
            },
            {
                "mirrors",
                "https://127.0.0.1/a%20b/../c http://user:PASS@intranet/a",
                "https://127.0.0.1/c%20http://intranet/a"
            },
            {
                "mirrors",
                "https://127.0.0.1/a\thttp://user:PASS@intranet/a",
                "https://127.0.0.1/a%09http://intranet/a"
            },
            {
                "mirrors",
                "https://127.0.0.1/p https://user:!--_@intranet/a",
                "https://127.0.0.1/p%20https://intranet/a"
            },
            {
                "mirrors",
                "https://127.0.0.1/p /q:!$@v/r",
                "https://127.0.0.1/p%20/*361b60c62d02878c@v/r"
            },
            {
                "tokenHosts",
                "https://127.0.0.1/a u:PASS@x/a",
                "https://127.0.0.1/a%20u:*2f9acb02faa121bb@x/a"
            },
            {
                "tokenHosts",
                "https://127.0.0.1/a u:PASS@intranet:8080/a",
                "https://127.0.0.1/a%20u:*2f9acb02faa121bb@intranet:8080/a"
            },
            {
                "tokenHosts",
                "https://127.0.0.1/a /user:PASS@intranet:8080/a",
                "https://127.0.0.1/a%20/*f690cae7c1865221@intranet:8080/a"
            },
            {
                "tokenHosts",
                "https://127.0.0.1/a u:PASS@内部/a",
                "https://127.0.0.1/a%20u:*2f9acb02faa121bb@%E5%86%85%E9%83%A8/a"
            },
            {
                "tokenHosts",
                "https://127.0.0.1/a /user:PASS@内部/a",
                "https://127.0.0.1/a%20/*f690cae7c1865221@%E5%86%85%E9%83%A8/a"
            },
            {
                "tokenHosts",
                "https://127.0.0.1/a%20b/../c http://user:PASS@intranet/a",
                "https://127.0.0.1/c%20http://intranet/a"
            },
            {
                "tokenHosts",
                "https://127.0.0.1/a\thttp://user:PASS@intranet/a",
                "https://127.0.0.1/a%09http://intranet/a"
            },
            {
                "tokenHosts",
                "https://127.0.0.1/p https://user:!--_@intranet/a",
                "https://127.0.0.1/p%20https://intranet/a"
            },
            {
                "tokenHosts",
                "https://127.0.0.1/p /q:!$@v/r",
                "https://127.0.0.1/p%20/*361b60c62d02878c@v/r"
            },
        };

    [Theory]
    [MemberData(nameof(EmbeddedCredentialAddressFieldCases))]
    public void Mcp_AuditRedactsEmbeddedCredentialsAcrossAddressFieldsAndResults(
        string field,
        string input,
        string expected
    )
    {
        using var fixture = new Fixture();
        fixture.WriteConfig("win-x64");
        var audit = Path.Combine(fixture.Root, "audit.jsonl");
        var server = new Seiko.McpServer.SeikoMcpServer(
            fixture.Root,
            allowMutations: true,
            auditLog: audit
        );
        var arguments = new JsonObject
        {
            ["root"] = fixture.Root,
            ["id"] = "bad",
            ["index"] = "https://example.invalid/index.json",
        };
        if (field == "index")
        {
            arguments["index"] = input;
        }
        else
        {
            arguments[field] = new JsonArray(input);
        }

        var result = CallTool(server, "source_add", arguments);

        var entry = JsonNode.Parse(File.ReadAllLines(audit)[^1])!;
        var audited = field == "index"
            ? entry["arguments"]!["index"]!.GetValue<string>()
            : entry["arguments"]![field]![0]!.GetValue<string>();
        Assert.Equal(expected, audited);
        var auditText = File.ReadAllText(audit);
        Assert.DoesNotContain("PASS", auditText);
        Assert.DoesNotContain("PASS", ToolText(result));
        foreach (var symbolSecret in new[] { "!--_", "!$" })
        {
            Assert.DoesNotContain(symbolSecret, auditText);
            Assert.DoesNotContain(symbolSecret, ToolText(result));
        }
    }

    [Theory]
    [InlineData("index")]
    [InlineData("mirrors")]
    [InlineData("tokenHosts")]
    public void Mcp_AuditStripsIndependentAddressCredentialsWithoutStableIdentifier(string field)
    {
        using var fixture = new Fixture();
        fixture.WriteConfig("win-x64");
        var audit = Path.Combine(fixture.Root, "audit.jsonl");
        var server = new Seiko.McpServer.SeikoMcpServer(
            fixture.Root,
            allowMutations: true,
            defaultStore: fixture.StoreDirectory,
            auditLog: audit
        );
        const string input = "https://127.0.0.1/p https://user:!--_@intranet/a";
        const string expected = "https://127.0.0.1/p%20https://intranet/a";
        var arguments = new JsonObject
        {
            ["root"] = fixture.Root,
            ["id"] = "cred",
            ["index"] = "https://127.0.0.1/z",
        };
        if (field == "index")
        {
            arguments["index"] = input;
        }
        else
        {
            arguments[field] = new JsonArray(input);
        }

        var result = CallTool(server, "source_add", arguments);

        var entry = JsonNode.Parse(File.ReadAllLines(audit)[^1])!;
        var audited = field == "index"
            ? entry["arguments"]!["index"]!.GetValue<string>()
            : entry["arguments"]![field]![0]!.GetValue<string>();
        Assert.Equal(expected, audited);
        var auditText = File.ReadAllText(audit);
        var toolText = ToolText(result);
        Assert.DoesNotContain("!--_", auditText);
        Assert.DoesNotContain("!--_", toolText);
        Assert.Contains("intranet/a", toolText);
        if (field == "tokenHosts")
        {
            Assert.True(result["isError"]!.GetValue<bool>());
            Assert.DoesNotContain("*", toolText);
        }
        else
        {
            Assert.False(result["isError"]!.GetValue<bool>());
            Assert.Contains(expected, toolText);
            var added = entry["result"]!.AsArray()[^1]!;
            if (field == "index")
            {
                Assert.Equal(expected, added["index"]!.GetValue<string>());
            }
            else
            {
                Assert.Equal(expected, added["mirrors"]![0]!.GetValue<string>());
            }
        }

        Assert.Contains(expected, auditText);
        Assert.DoesNotContain("*", auditText);
    }

    [Fact]
    public void CliListStatusAndMcpList_StripIndependentAddressCredentialsWithoutStableIdentifier()
    {
        using var fixture = new Fixture();
        const string input = "https://127.0.0.1/p https://user:!--_@intranet/a";
        const string expected = "https://127.0.0.1/p%20https://intranet/a";
        WriteSourcesConfig(fixture, [SourceBlock("src", input)]);
        var env = new Dictionary<string, string> { ["SEIKO_STORE"] = fixture.StoreDirectory };

        var list = Cli.Run(["source", "list", "--root", fixture.Root, "--json"], env);
        Assert.Equal(0, list.ExitCode);
        Assert.Equal(
            expected,
            JsonNode.Parse(list.Stdout)!["data"]![0]!["index"]!.GetValue<string>()
        );
        Assert.DoesNotContain("!--_", list.Stdout);
        Assert.DoesNotContain("*", list.Stdout);

        var status = Cli.Run(
            ["source", "status", "--root", fixture.Root, "--offline", "--json"],
            env
        );
        Assert.Equal(
            expected,
            JsonNode.Parse(status.Stdout)!["data"]![0]!["locations"]![0]!["url"]!
                .GetValue<string>()
        );
        Assert.DoesNotContain("!--_", status.Stdout);
        Assert.DoesNotContain("*", status.Stdout);

        var server = new Seiko.McpServer.SeikoMcpServer(
            fixture.Root,
            allowMutations: false,
            defaultStore: fixture.StoreDirectory
        );
        var mcpList = CallTool(server, "source_list", new JsonObject { ["root"] = fixture.Root });
        var mcpItem = JsonNode.Parse(ToolText(mcpList))!.AsArray().Single()!;
        Assert.Equal(expected, mcpItem["index"]!.GetValue<string>());
        Assert.DoesNotContain("!--_", ToolText(mcpList));
        Assert.DoesNotContain("*", ToolText(mcpList));
    }

    [Fact]
    public void CliAndMcp_KeepDisplayedPathDataDistinctFromSameTextRawLocation()
    {
        using var fixture = new Fixture();
        const string primary = "http://127.0.0.1/p%20q:a@v/r";
        const string mirror = "http://127.0.0.1/p%20q:*ca978112ca1bbdca@v/r";
        const string primaryDisplay = "http://127.0.0.1/p%20q:*ca978112ca1bbdca@v/r";
        WriteSourcesConfig(fixture, [SourceBlock("src", primary, [mirror])]);
        var env = new Dictionary<string, string> { ["SEIKO_STORE"] = fixture.StoreDirectory };

        var loaded = Assert.Single(new SeikoClient().ListSources(fixture.Root));
        Assert.Equal(primary, loaded.Index);
        Assert.Equal(new[] { mirror }, loaded.Mirrors);

        var cliList = Cli.Run(["source", "list", "--root", fixture.Root, "--json"], env);
        Assert.Equal(0, cliList.ExitCode);
        var listed = JsonNode.Parse(cliList.Stdout)!["data"]![0]!;
        var indexDisplay = listed["index"]!.GetValue<string>();
        var mirrorDisplay = listed["mirrors"]![0]!.GetValue<string>();
        Assert.Equal(primaryDisplay, indexDisplay);
        Assert.NotEqual(primaryDisplay, mirrorDisplay);
        Assert.NotEqual(mirror, mirrorDisplay);

        var status = Cli.Run(
            ["source", "status", "--root", fixture.Root, "--offline", "--json"],
            env
        );
        var row = JsonNode.Parse(status.Stdout)!["data"]![0]!;
        var locations = row["locations"]!.AsArray();
        Assert.Equal(2, locations.Count);
        var urls = locations.Select(location => location!["url"]!.GetValue<string>()).ToArray();
        Assert.Equal(new[] { primaryDisplay, mirrorDisplay }, urls);
        var problems = string.Join(
            "\n",
            row["problems"]!.AsArray().Select(problem => problem!.GetValue<string>())
        );
        Assert.Contains(primaryDisplay, problems);
        Assert.Contains(mirrorDisplay, problems);

        var audit = Path.Combine(fixture.Root, "audit.jsonl");
        var server = new Seiko.McpServer.SeikoMcpServer(
            fixture.Root,
            allowMutations: false,
            defaultStore: fixture.StoreDirectory,
            auditLog: audit
        );
        var mcpList = CallTool(server, "source_list", new JsonObject { ["root"] = fixture.Root });
        Assert.False(mcpList["isError"]!.GetValue<bool>());
        var mcpItem = JsonNode.Parse(ToolText(mcpList))!.AsArray().Single()!;
        Assert.Equal(primaryDisplay, mcpItem["index"]!.GetValue<string>());
        Assert.Equal(mirrorDisplay, mcpItem["mirrors"]![0]!.GetValue<string>());
        var auditEntry = JsonNode.Parse(File.ReadAllLines(audit)[^1])!;
        var audited = auditEntry["result"]!.AsArray().Single()!;
        Assert.Equal(primaryDisplay, audited["index"]!.GetValue<string>());
        Assert.Equal(mirrorDisplay, audited["mirrors"]![0]!.GetValue<string>());

        var mcpStatus = CallTool(
            server,
            "source_status",
            new JsonObject { ["root"] = fixture.Root, ["offline"] = true }
        );
        Assert.False(mcpStatus["isError"]!.GetValue<bool>());
        var mcpStatusRow = JsonNode.Parse(ToolText(mcpStatus))!.AsArray().Single()!;
        var mcpStatusUrls = mcpStatusRow["locations"]!.AsArray()
            .Select(location => location!["url"]!.GetValue<string>())
            .ToArray();
        Assert.Equal(new[] { primaryDisplay, mirrorDisplay }, mcpStatusUrls);
        var statusAuditEntry = JsonNode.Parse(File.ReadAllLines(audit)[^1])!;
        var statusAudited = statusAuditEntry["result"]!.AsArray().Single()!;
        var auditedStatusUrls = statusAudited["locations"]!.AsArray()
            .Select(location => location!["url"]!.GetValue<string>())
            .ToArray();
        Assert.Equal(new[] { primaryDisplay, mirrorDisplay }, auditedStatusUrls);
    }

    [Fact]
    public void OnlineHttpFailure_RedactsEachAggregatedLocationOnce()
    {
        using var fixture = new Fixture();
        var empty = Path.Combine(fixture.Root, "missing-source");
        Directory.CreateDirectory(empty);
        using var server = new TestHttpServer(empty);
        var primary = server.BaseUrl + "p%20q:a@v/r";
        var mirror = server.BaseUrl + "p%20q:*ca978112ca1bbdca@v/r";
        var primaryDisplay = server.BaseUrl + "p%20q:*ca978112ca1bbdca@v/r";
        var mirrorDisplay = server.BaseUrl + "p%20q:*402b142b26d3a984@v/r";
        var nextDisplay = server.BaseUrl + "p%20q:*90c4f05faf467240@v/r";
        WriteSourcesConfig(fixture, [SourceBlock("first", primary, [mirror])]);
        var env = new Dictionary<string, string> { ["SEIKO_STORE"] = fixture.StoreDirectory };

        var list = Cli.Run(["source", "list", "--root", fixture.Root, "--json"], env);
        Assert.Equal(0, list.ExitCode);
        var listed = JsonNode.Parse(list.Stdout)!["data"]![0]!;
        Assert.Equal(primaryDisplay, listed["index"]!.GetValue<string>());
        Assert.Equal(mirrorDisplay, listed["mirrors"]![0]!.GetValue<string>());

        var status = Cli.Run(["source", "status", "--root", fixture.Root, "--json"], env);
        Assert.Equal(1, status.ExitCode);
        var statusRow = JsonNode.Parse(status.Stdout)!["data"]![0]!;
        var statusUrls = statusRow["locations"]!.AsArray()
            .Select(location => location!["url"]!.GetValue<string>())
            .ToArray();
        Assert.Equal(new[] { primaryDisplay, mirrorDisplay }, statusUrls);
        var statusProblems = statusRow["problems"]!.AsArray()
            .Select(problem => problem!.GetValue<string>())
            .ToArray();
        Assert.Equal(2, statusProblems.Length);
        Assert.StartsWith(primaryDisplay + ": ", statusProblems[0]);
        Assert.Contains($"HTTP 404 for {primaryDisplay}", statusProblems[0]);
        Assert.DoesNotContain(mirrorDisplay, statusProblems[0]);
        Assert.StartsWith(mirrorDisplay + ": ", statusProblems[1]);
        Assert.Contains($"HTTP 404 for {mirrorDisplay}", statusProblems[1]);
        Assert.DoesNotContain(primaryDisplay, statusProblems[1]);
        Assert.DoesNotContain(nextDisplay, string.Join("\n", statusProblems));

        var search = Cli.Run(["search", "hello", "--root", fixture.Root, "--json"], env);
        Assert.Equal(1, search.ExitCode);
        var searchMessage = JsonNode.Parse(search.Stdout)!["error"]!["message"]!.GetValue<string>();
        Assert.Contains(
            $"{primaryDisplay}: source 'first': HTTP 404 for {primaryDisplay}",
            searchMessage
        );
        Assert.Contains(
            $"{mirrorDisplay}: source 'first': HTTP 404 for {mirrorDisplay}",
            searchMessage
        );
        Assert.DoesNotContain(nextDisplay, searchMessage);

        var audit = Path.Combine(fixture.Root, "audit.jsonl");
        var mcpServer = new Seiko.McpServer.SeikoMcpServer(
            fixture.Root,
            allowMutations: false,
            defaultStore: fixture.StoreDirectory,
            auditLog: audit
        );
        var mcpStatus = CallTool(
            mcpServer,
            "source_status",
            new JsonObject { ["root"] = fixture.Root }
        );
        Assert.False(mcpStatus["isError"]!.GetValue<bool>());
        var mcpRow = JsonNode.Parse(ToolText(mcpStatus))!.AsArray().Single()!;
        var mcpUrls = mcpRow["locations"]!.AsArray()
            .Select(location => location!["url"]!.GetValue<string>())
            .ToArray();
        Assert.Equal(new[] { primaryDisplay, mirrorDisplay }, mcpUrls);
        var mcpProblems = mcpRow["problems"]!.AsArray()
            .Select(problem => problem!.GetValue<string>())
            .ToArray();
        Assert.Equal(statusProblems, mcpProblems);
        var statusEntry = JsonNode.Parse(File.ReadAllLines(audit)[^1])!;
        var auditedRow = statusEntry["result"]!.AsArray().Single()!;
        Assert.Equal(
            mcpProblems,
            auditedRow["problems"]!.AsArray()
                .Select(problem => problem!.GetValue<string>())
                .ToArray()
        );
        Assert.Equal(
            new[] { primaryDisplay, mirrorDisplay },
            auditedRow["locations"]!.AsArray()
                .Select(location => location!["url"]!.GetValue<string>())
                .ToArray()
        );

        var mcpSearch = CallTool(
            mcpServer,
            "search",
            new JsonObject { ["root"] = fixture.Root, ["term"] = "hello" }
        );
        Assert.True(mcpSearch["isError"]!.GetValue<bool>());
        var mcpSearchMessage = ToolText(mcpSearch);
        Assert.Equal(searchMessage, mcpSearchMessage);
        var searchEntry = JsonNode.Parse(File.ReadAllLines(audit)[^1])!;
        Assert.Equal(mcpSearchMessage, searchEntry["result"]!.GetValue<string>());

        var requested = server.Requests
            .Where(request => request.Method == "GET")
            .Select(request => request.Path)
            .ToList();
        Assert.Contains("/p%20q:a@v/r", requested);
        Assert.Contains("/p%20q:*ca978112ca1bbdca@v/r", requested);
    }

    [Theory]
    [InlineData("%20")]
    [InlineData(" ")]
    public void OnlineHttpFailure_PreservesVersionedEmbeddedPathIdentityAcrossExits(string space)
    {
        using var fixture = new Fixture();
        var empty = Path.Combine(fixture.Root, "missing-versioned");
        Directory.CreateDirectory(empty);
        using var server = new TestHttpServer(empty);
        var primaryRaw = server.BaseUrl + "p" + space + "http://pkg:v1@v1.net/path";
        var mirrorRaw = server.BaseUrl + "p" + space + "http://pkg:v2@v1.net/path";
        var primaryRequest = "/p%20http://pkg:v1@v1.net/path";
        var mirrorRequest = "/p%20http://pkg:v2@v1.net/path";
        var primaryDisplay = server.BaseUrl + "p%20http://*606d737e0ed26dae@v1.net/path";
        var mirrorDisplay = server.BaseUrl + "p%20http://*933ec1c2da2de8a2@v1.net/path";
        WriteSourcesConfig(fixture, [SourceBlock("first", primaryRaw, [mirrorRaw])]);
        var env = new Dictionary<string, string> { ["SEIKO_STORE"] = fixture.StoreDirectory };

        var list = Cli.Run(["source", "list", "--root", fixture.Root, "--json"], env);
        Assert.Equal(0, list.ExitCode);
        var listed = JsonNode.Parse(list.Stdout)!["data"]![0]!;
        Assert.Equal(primaryDisplay, listed["index"]!.GetValue<string>());
        Assert.Equal(mirrorDisplay, listed["mirrors"]![0]!.GetValue<string>());

        var status = Cli.Run(["source", "status", "--root", fixture.Root, "--json"], env);
        Assert.Equal(1, status.ExitCode);
        var statusRow = JsonNode.Parse(status.Stdout)!["data"]![0]!;
        var statusUrls = statusRow["locations"]!.AsArray()
            .Select(location => location!["url"]!.GetValue<string>())
            .ToArray();
        Assert.Equal(new[] { primaryDisplay, mirrorDisplay }, statusUrls);
        var statusProblems = statusRow["problems"]!.AsArray()
            .Select(problem => problem!.GetValue<string>())
            .ToArray();
        Assert.Equal(2, statusProblems.Length);
        Assert.StartsWith(primaryDisplay + ": ", statusProblems[0]);
        Assert.Contains($"HTTP 404 for {primaryDisplay}", statusProblems[0]);
        Assert.StartsWith(mirrorDisplay + ": ", statusProblems[1]);
        Assert.Contains($"HTTP 404 for {mirrorDisplay}", statusProblems[1]);

        var search = Cli.Run(["search", "hello", "--root", fixture.Root, "--json"], env);
        Assert.Equal(1, search.ExitCode);
        var searchMessage = JsonNode.Parse(search.Stdout)!["error"]!["message"]!.GetValue<string>();
        Assert.Contains(
            $"{primaryDisplay}: source 'first': HTTP 404 for {primaryDisplay}",
            searchMessage
        );
        Assert.Contains(
            $"{mirrorDisplay}: source 'first': HTTP 404 for {mirrorDisplay}",
            searchMessage
        );

        var audit = Path.Combine(fixture.Root, "audit.jsonl");
        var mcp = new Seiko.McpServer.SeikoMcpServer(
            fixture.Root,
            allowMutations: false,
            defaultStore: fixture.StoreDirectory,
            auditLog: audit
        );
        var mcpList = CallTool(mcp, "source_list", new JsonObject { ["root"] = fixture.Root });
        Assert.False(mcpList["isError"]!.GetValue<bool>());
        var mcpListed = JsonNode.Parse(ToolText(mcpList))!.AsArray().Single()!;
        Assert.Equal(primaryDisplay, mcpListed["index"]!.GetValue<string>());
        Assert.Equal(mirrorDisplay, mcpListed["mirrors"]![0]!.GetValue<string>());
        var listAudit = JsonNode.Parse(File.ReadAllLines(audit)[^1])!["result"]!
            .AsArray()
            .Single()!;
        Assert.Equal(primaryDisplay, listAudit["index"]!.GetValue<string>());
        Assert.Equal(mirrorDisplay, listAudit["mirrors"]![0]!.GetValue<string>());

        var mcpStatus = CallTool(
            mcp,
            "source_status",
            new JsonObject { ["root"] = fixture.Root }
        );
        Assert.False(mcpStatus["isError"]!.GetValue<bool>());
        var mcpRow = JsonNode.Parse(ToolText(mcpStatus))!.AsArray().Single()!;
        var mcpUrls = mcpRow["locations"]!.AsArray()
            .Select(location => location!["url"]!.GetValue<string>())
            .ToArray();
        Assert.Equal(new[] { primaryDisplay, mirrorDisplay }, mcpUrls);
        Assert.Equal(
            statusProblems,
            mcpRow["problems"]!.AsArray()
                .Select(problem => problem!.GetValue<string>())
                .ToArray()
        );
        var statusAudit = JsonNode.Parse(File.ReadAllLines(audit)[^1])!["result"]!
            .AsArray()
            .Single()!;
        Assert.Equal(
            new[] { primaryDisplay, mirrorDisplay },
            statusAudit["locations"]!.AsArray()
                .Select(location => location!["url"]!.GetValue<string>())
                .ToArray()
        );
        Assert.Equal(
            statusProblems,
            statusAudit["problems"]!.AsArray()
                .Select(problem => problem!.GetValue<string>())
                .ToArray()
        );

        var mcpSearch = CallTool(
            mcp,
            "search",
            new JsonObject { ["root"] = fixture.Root, ["term"] = "hello" }
        );
        Assert.True(mcpSearch["isError"]!.GetValue<bool>());
        Assert.Equal(searchMessage, ToolText(mcpSearch));
        var searchAudit = JsonNode.Parse(File.ReadAllLines(audit)[^1])!;
        Assert.Equal(searchMessage, searchAudit["result"]!.GetValue<string>());

        var requested = server.Requests
            .Where(request => request.Method == "GET")
            .Select(request => request.Path)
            .ToList();
        Assert.Equal(4, requested.Count(path => path == primaryRequest));
        Assert.Equal(4, requested.Count(path => path == mirrorRequest));
        Assert.All(requested, path => Assert.StartsWith("/p", path));
    }

    [Theory]
    [InlineData("%20", "pkg:v", "pkg:x", "*d5e0d51d40e1bfa4", "*8e9241c0b298d93f", "v1.net")]
    [InlineData(" ", "pkg:v", "pkg:x", "*d5e0d51d40e1bfa4", "*8e9241c0b298d93f", "v1.net")]
    [InlineData("%20", "pkg:v", "pkg:x", "*d5e0d51d40e1bfa4", "*8e9241c0b298d93f", "internal")]
    [InlineData(" ", "pkg:v", "pkg:x", "*d5e0d51d40e1bfa4", "*8e9241c0b298d93f", "internal")]
    [InlineData("%20", "pkg:+-", "pkg:-+", "*6c08ff21d01cab59", "*602d58f5077d409e", "localhost")]
    [InlineData(" ", "pkg:+-", "pkg:-+", "*6c08ff21d01cab59", "*602d58f5077d409e", "localhost")]
    [InlineData("%20", "pkg:+-", "pkg:-+", "*6c08ff21d01cab59", "*602d58f5077d409e", "127.0.0.1")]
    [InlineData(" ", "pkg:+-", "pkg:-+", "*6c08ff21d01cab59", "*602d58f5077d409e", "127.0.0.1")]
    [InlineData("%20", "pkg:+-", "pkg:-+", "*6c08ff21d01cab59", "*602d58f5077d409e", "[::1]:8080")]
    [InlineData(" ", "pkg:+-", "pkg:-+", "*6c08ff21d01cab59", "*602d58f5077d409e", "[::1]:8080")]
    [InlineData("%20", "pkg:++", "pkg:--", "*3ed64ee2a2a01981", "*ff5dac012bf14d26", "v1.net")]
    [InlineData(" ", "pkg:++", "pkg:--", "*3ed64ee2a2a01981", "*ff5dac012bf14d26", "v1.net")]
    [InlineData("%20", "pkg:!", "pkg:~", "*731f575bdabc9c5e", "*b639b908b30dfac7", "v1.net")]
    [InlineData(" ", "pkg:!", "pkg:~", "*731f575bdabc9c5e", "*b639b908b30dfac7", "v1.net")]
    [InlineData("%20", "pkg:...", "pkg:___", "*9d0186e146b0f507", "*201a4e6fdaed2fe0", "v1.net")]
    [InlineData(" ", "pkg:...", "pkg:___", "*9d0186e146b0f507", "*201a4e6fdaed2fe0", "v1.net")]
    public void OnlineHttpStatus_PreservesVersionPathIdentityWhenPrimaryFailsAndMirrorSucceeds(
        string boundary,
        string primaryLabel,
        string mirrorLabel,
        string primaryHash,
        string mirrorHash,
        string host
    )
    {
        using var fixture = HelloFixture();
        using var server = new TestHttpServer(fixture.SourceDirectory);
        var primaryRequest = $"/p%20http://{primaryLabel}@{host}/index.json";
        var mirrorRequest = $"/p%20http://{mirrorLabel}@{host}/index.json";
        var mirrorCatalogRequest = $"/p%20http://{mirrorLabel}@{host}/catalog.json";
        server.AddPathPrefix($"/p%20http://{mirrorLabel}@{host}/");
        server.OverrideStatus(primaryRequest, 404, "Not Found");
        var primaryRaw =
            server.BaseUrl + "p" + boundary + $"http://{primaryLabel}@{host}/index.json";
        var mirrorRaw =
            server.BaseUrl + "p" + boundary + $"http://{mirrorLabel}@{host}/index.json";
        var primaryDisplay =
            server.BaseUrl + $"p%20http://{primaryHash}@{host}/index.json";
        var mirrorDisplay =
            server.BaseUrl + $"p%20http://{mirrorHash}@{host}/index.json";
        WriteSourcesConfig(fixture, [SourceBlock("first", primaryRaw, [mirrorRaw])]);
        var env = new Dictionary<string, string> { ["SEIKO_STORE"] = fixture.StoreDirectory };

        var list = Cli.Run(["source", "list", "--root", fixture.Root, "--json"], env);
        Assert.Equal(0, list.ExitCode);
        var listed = JsonNode.Parse(list.Stdout)!["data"]![0]!;
        Assert.Equal(primaryDisplay, listed["index"]!.GetValue<string>());
        Assert.Equal(mirrorDisplay, listed["mirrors"]![0]!.GetValue<string>());

        var status = Cli.Run(["source", "status", "--root", fixture.Root, "--json"], env);
        Assert.Equal(0, status.ExitCode);
        var statusRow = JsonNode.Parse(status.Stdout)!["data"]![0]!;
        Assert.True(statusRow["reachable"]!.GetValue<bool>());
        Assert.Equal(mirrorDisplay, statusRow["selected"]!.GetValue<string>());
        Assert.Equal(1, statusRow["seiCount"]!.GetValue<int>());
        Assert.True(statusRow["catalogPresent"]!.GetValue<bool>());
        var statusLocations = statusRow["locations"]!.AsArray();
        Assert.Equal(2, statusLocations.Count);
        Assert.Equal(primaryDisplay, statusLocations[0]!["url"]!.GetValue<string>());
        Assert.False(statusLocations[0]!["reachable"]!.GetValue<bool>());
        Assert.False(statusLocations[0]!["selected"]!.GetValue<bool>());
        Assert.Equal(mirrorDisplay, statusLocations[1]!["url"]!.GetValue<string>());
        Assert.True(statusLocations[1]!["reachable"]!.GetValue<bool>());
        Assert.True(statusLocations[1]!["selected"]!.GetValue<bool>());
        var statusProblems = statusRow["problems"]!.AsArray()
            .Select(problem => problem!.GetValue<string>())
            .ToArray();
        var problem = Assert.Single(statusProblems);
        Assert.StartsWith(primaryDisplay + ": ", problem);
        Assert.Contains($"HTTP 404 for {primaryDisplay}", problem);
        Assert.DoesNotContain(mirrorDisplay, problem);

        var search = Cli.Run(["search", "hello", "--root", fixture.Root, "--json"], env);
        Assert.Equal(0, search.ExitCode);
        Assert.Contains("hello", search.Stdout);

        var audit = Path.Combine(fixture.Root, "audit.jsonl");
        var mcp = new Seiko.McpServer.SeikoMcpServer(
            fixture.Root,
            allowMutations: false,
            defaultStore: fixture.StoreDirectory,
            auditLog: audit
        );
        var mcpList = CallTool(mcp, "source_list", new JsonObject { ["root"] = fixture.Root });
        Assert.False(mcpList["isError"]!.GetValue<bool>());
        var mcpListed = JsonNode.Parse(ToolText(mcpList))!.AsArray().Single()!;
        Assert.Equal(primaryDisplay, mcpListed["index"]!.GetValue<string>());
        Assert.Equal(mirrorDisplay, mcpListed["mirrors"]![0]!.GetValue<string>());
        var listAudit = JsonNode.Parse(File.ReadAllLines(audit)[^1])!["result"]!
            .AsArray()
            .Single()!;
        Assert.Equal(primaryDisplay, listAudit["index"]!.GetValue<string>());
        Assert.Equal(mirrorDisplay, listAudit["mirrors"]![0]!.GetValue<string>());

        var mcpStatus = CallTool(
            mcp,
            "source_status",
            new JsonObject { ["root"] = fixture.Root }
        );
        Assert.False(mcpStatus["isError"]!.GetValue<bool>());
        var mcpRow = JsonNode.Parse(ToolText(mcpStatus))!.AsArray().Single()!;
        Assert.True(mcpRow["reachable"]!.GetValue<bool>());
        Assert.Equal(mirrorDisplay, mcpRow["selected"]!.GetValue<string>());
        Assert.Equal(1, mcpRow["seiCount"]!.GetValue<int>());
        Assert.True(mcpRow["catalogPresent"]!.GetValue<bool>());
        Assert.Equal(
            new[] { primaryDisplay, mirrorDisplay },
            mcpRow["locations"]!.AsArray()
                .Select(location => location!["url"]!.GetValue<string>())
                .ToArray()
        );
        Assert.Equal(
            statusProblems,
            mcpRow["problems"]!.AsArray()
                .Select(problem => problem!.GetValue<string>())
                .ToArray()
        );
        var statusAudit = JsonNode.Parse(File.ReadAllLines(audit)[^1])!["result"]!
            .AsArray()
            .Single()!;
        Assert.Equal(mirrorDisplay, statusAudit["selected"]!.GetValue<string>());
        Assert.Equal(
            new[] { primaryDisplay, mirrorDisplay },
            statusAudit["locations"]!.AsArray()
                .Select(location => location!["url"]!.GetValue<string>())
                .ToArray()
        );
        Assert.Equal(
            statusProblems,
            statusAudit["problems"]!.AsArray()
                .Select(problem => problem!.GetValue<string>())
                .ToArray()
        );

        var requested = server.Requests
            .Where(request => request.Method == "GET")
            .Select(request => request.Path)
            .ToList();
        Assert.Contains(primaryRequest, requested);
        Assert.Contains(mirrorRequest, requested);
        Assert.Contains(mirrorCatalogRequest, requested);
        Assert.All(requested, path => Assert.DoesNotContain("*", path));
    }

    [Fact]
    public void ResolverAmbiguityWithProbeFailure_DisplaysEachHTTPAddressOnce()
    {
        using var fixture = new Fixture();
        using var server = new TestHttpServer(fixture.SourceDirectory);
        const string prefix = "/p%20q:a@v/r/";
        var index = server.BaseUrl + "p%20q:a@v/r/index.json";
        server.AddPathPrefix(prefix);
        var forbidden = prefix + "sei/bad.json";
        server.OverrideStatus(forbidden, 403, "Forbidden");
        fixture.AddSei(
            "ok",
            new VersionFixture
            {
                Version = "1.0.0",
                Artifacts = [new ArtifactFixture { Files = { ["ok.txt"] = "ok" } }],
            }
        );
        fixture.AddSei(
            "bad",
            new VersionFixture
            {
                Version = "1.0.0",
                Artifacts = [new ArtifactFixture { Files = { ["bad.txt"] = "bad" } }],
            }
        );
        fixture.AddSei(
            "a",
            new VersionFixture
            {
                Version = "1.0.0",
                Artifacts =
                [
                    new ArtifactFixture
                    {
                        Prerequisites = [new DepFixture("ok", "*")],
                        Files = { ["a.txt"] = "one" },
                    },
                    new ArtifactFixture
                    {
                        Prerequisites = [new DepFixture("ok", "*")],
                        Files = { ["b.txt"] = "two" },
                    },
                    new ArtifactFixture
                    {
                        Dependencies = [new DepFixture("bad", "*")],
                        Files = { ["c.txt"] = "three" },
                    },
                ],
            }
        );
        var displayOnce =
            server.BaseUrl + "p%20q:*ca978112ca1bbdca@v/r/sei/bad.json";
        var env = new Dictionary<string, string> { ["SEIKO_STORE"] = fixture.StoreDirectory };
        var audit = Path.Combine(fixture.Root, "audit.jsonl");
        var mcp = new Seiko.McpServer.SeikoMcpServer(
            fixture.Root,
            allowMutations: true,
            defaultStore: fixture.StoreDirectory,
            auditLog: audit
        );

        WriteSourcesConfig(
            fixture,
            [SourceBlock("first", index)],
            new SpecFixture("bad", "[1.0.0]")
        );
        var directCli = Cli.Run(["sync", "--root", fixture.Root, "--json"], env);
        Assert.Equal(1, directCli.ExitCode);
        var directMessage = JsonNode.Parse(directCli.Stdout)!["error"]!["message"]!
            .GetValue<string>();
        Assert.Contains($"HTTP 403 for {displayOnce}", directMessage);
        Assert.DoesNotContain("402b142b26d3a984", directMessage);

        var directMcp = CallTool(mcp, "sync", new JsonObject { ["root"] = fixture.Root });
        Assert.True(directMcp["isError"]!.GetValue<bool>());
        Assert.Equal(directMessage, ToolText(directMcp));
        var directAudit = JsonNode.Parse(File.ReadAllLines(audit)[^1])!;
        Assert.Equal(directMessage, directAudit["result"]!.GetValue<string>());

        WriteSourcesConfig(
            fixture,
            [SourceBlock("first", index)],
            new SpecFixture("a", "[1.0.0]"),
            new SpecFixture("ok", "[1.0.0]")
        );
        var cli = Cli.Run(["sync", "--root", fixture.Root, "--json"], env);
        Assert.Equal(1, cli.ExitCode);
        var message = JsonNode.Parse(cli.Stdout)!["error"]!["message"]!.GetValue<string>();
        Assert.Contains("ambiguous artifact for a 1.0.0", message);
        Assert.Contains("2 candidates match at specificity 1", message);
        Assert.Contains("also: source 'first': HTTP 403 for", message);
        Assert.Contains($"HTTP 403 for {displayOnce}", message);
        Assert.DoesNotContain("402b142b26d3a984", message);

        var mcpSync = CallTool(mcp, "sync", new JsonObject { ["root"] = fixture.Root });
        Assert.True(mcpSync["isError"]!.GetValue<bool>());
        Assert.Equal(message, ToolText(mcpSync));
        var auditEntry = JsonNode.Parse(File.ReadAllLines(audit)[^1])!;
        Assert.Equal(message, auditEntry["result"]!.GetValue<string>());

        var requested = server.Requests
            .Where(request => request.Method == "GET")
            .Select(request => request.Path)
            .ToList();
        Assert.Contains(forbidden, requested);
        Assert.All(requested, path => Assert.Contains("q:a@v", path));
    }

    public static IEnumerable<object[]> SingleLetterCredentialAddressFieldCases()
    {
        var cases = new (string Tail, string ExpectedTail)[]
        {
            ("u:PASS@x/a", "u:*2f9acb02faa121bb@x/a"),
            ("u:p@x/a", "u:*148de9c5a7a44d19@x/a"),
            ("/u:PASS@x/a", "/*4864f3345929d0c8@x/a"),
            ("/dir/u:ACCESSKEY@x/a", "/dir/*92c1d6f7b11f2987@x/a"),
            ("/u:PASS@x/a/b", "/*4864f3345929d0c8@x/a/b"),
            ("/u:PASS@x:80/a", "/*4864f3345929d0c8@x:80/a"),
            ("/u:PASS@xx/a", "/*4864f3345929d0c8@xx/a"),
        };
        foreach (var field in new[] { "index", "mirrors", "tokenHosts" })
        {
            foreach (var (tail, expectedTail) in cases)
            {
                yield return
                [
                    field,
                    "https://127.0.0.1/a " + tail,
                    "https://127.0.0.1/a%20" + expectedTail,
                ];
            }
        }
    }

    private static (JsonNode Entry, string AuditText, JsonObject Result) RunSourceAddAudit(
        string field,
        string input
    )
    {
        var fixture = new Fixture();
        fixture.WriteConfig("win-x64");
        var audit = Path.Combine(fixture.Root, "audit.jsonl");
        var server = new Seiko.McpServer.SeikoMcpServer(
            fixture.Root,
            allowMutations: true,
            defaultStore: fixture.StoreDirectory,
            auditLog: audit
        );
        var arguments = new JsonObject
        {
            ["root"] = fixture.Root,
            ["id"] = "bad",
            ["index"] = "https://example.invalid/index.json",
        };
        if (field == "index")
        {
            arguments["index"] = input;
        }
        else
        {
            arguments[field] = new JsonArray(input);
        }

        var result = CallTool(server, "source_add", arguments);
        var auditText = File.ReadAllText(audit);
        var entry = JsonNode.Parse(File.ReadAllLines(audit)[^1])!;
        return (entry, auditText, result);
    }

    [Theory]
    [MemberData(nameof(SingleLetterCredentialAddressFieldCases))]
    public void Mcp_AuditRedactsSingleLetterPathCredentialsInArguments(
        string field,
        string input,
        string expected
    )
    {
        var (entry, _, _) = RunSourceAddAudit(field, input);

        var audited = field == "index"
            ? entry["arguments"]!["index"]!.GetValue<string>()
            : entry["arguments"]![field]![0]!.GetValue<string>();
        Assert.Equal(expected, audited);
    }

    [Theory]
    [MemberData(nameof(SingleLetterCredentialAddressFieldCases))]
    public void Mcp_AuditRedactsSingleLetterPathCredentialsInOutputs(
        string field,
        string input,
        string expected
    )
    {
        var (entry, auditText, result) = RunSourceAddAudit(field, input);

        Assert.DoesNotContain("PASS", auditText);
        Assert.DoesNotContain("ACCESSKEY", auditText);
        Assert.DoesNotContain("u:p@", auditText);
        AssertJsonNoSubstringUnless(entry, expected, "PASS", "ACCESSKEY", "u:p@");
        var toolText = ToolText(result);
        Assert.DoesNotContain("PASS", toolText);
        Assert.DoesNotContain("ACCESSKEY", toolText);
        Assert.DoesNotContain("u:p@", toolText);
    }

    [Theory]
    [InlineData("index")]
    [InlineData("mirrors")]
    [InlineData("tokenHosts")]
    public void Mcp_ExhaustedPrivateUseQueryMarkersRedactEmbeddedCredentialsInArguments(
        string field
    )
    {
        var pad = string.Concat(Enumerable.Range(0xE000, 0x1900).Select(i => (char)i));
        var input = "https://127.0.0.1/a https://user:PASS@localhost/q?pad=" + pad;
        var (entry, _, _) = RunSourceAddAudit(field, input);

        var audited = field == "index"
            ? entry["arguments"]!["index"]!.GetValue<string>()
            : entry["arguments"]![field]![0]!.GetValue<string>();
        Assert.Equal("https://127.0.0.1/a%20https://localhost/q", audited);
    }

    [Theory]
    [InlineData("index")]
    [InlineData("mirrors")]
    [InlineData("tokenHosts")]
    public void Mcp_ExhaustedPrivateUseQueryMarkersRedactEmbeddedCredentialsInOutputs(
        string field
    )
    {
        var pad = string.Concat(Enumerable.Range(0xE000, 0x1900).Select(i => (char)i));
        var input = "https://127.0.0.1/a https://user:PASS@localhost/q?pad=" + pad;
        var (entry, auditText, result) = RunSourceAddAudit(field, input);

        Assert.DoesNotContain("PASS", auditText);
        Assert.DoesNotContain("user:PASS", auditText);
        AssertJsonNoSubstringUnless(
            entry,
            "https://127.0.0.1/a%20https://localhost/q",
            "PASS",
            "user:PASS"
        );
        var toolText = ToolText(result);
        Assert.DoesNotContain("PASS", toolText);
        Assert.DoesNotContain("user:PASS", toolText);
    }

    [Theory]
    [InlineData(
        "https://127.0.0.1/a%20b/../c http://user:PASS@intranet/a",
        "https://127.0.0.1/c%20http://intranet/a"
    )]
    [InlineData(
        "https://127.0.0.1/a u:PASS@intranet:8080/a",
        "https://127.0.0.1/a%20u:*2f9acb02faa121bb@intranet:8080/a"
    )]
    [InlineData(
        "https://127.0.0.1/a u:PASS@内部/a",
        "https://127.0.0.1/a%20u:*2f9acb02faa121bb@%E5%86%85%E9%83%A8/a"
    )]
    [InlineData("https://127.0.0.1/a /u:PASS@x/a", "https://127.0.0.1/a%20/*4864f3345929d0c8@x/a")]
    [InlineData(
        "https://127.0.0.1/a /dir/u:ACCESSKEY@x/a",
        "https://127.0.0.1/a%20/dir/*92c1d6f7b11f2987@x/a"
    )]
    [InlineData("https://127.0.0.1/a u:p@x/a", "https://127.0.0.1/a%20u:*148de9c5a7a44d19@x/a")]
    [InlineData("https://127.0.0.1/a /u:PASS@x/a/b", "https://127.0.0.1/a%20/*4864f3345929d0c8@x/a/b")]
    public void CliSourceListAndStatus_RedactEmbeddedCredentials(string configured, string expected)
    {
        using var fixture = new Fixture();
        WriteSourcesConfig(fixture, [SourceBlock("src", configured)]);
        var env = new Dictionary<string, string> { ["SEIKO_STORE"] = fixture.StoreDirectory };

        var list = Cli.Run(["source", "list", "--root", fixture.Root, "--json"], env);
        Assert.Equal(0, list.ExitCode);
        Assert.Equal(
            expected,
            JsonNode.Parse(list.Stdout)!["data"]![0]!["index"]!.GetValue<string>()
        );
        Assert.DoesNotContain("PASS", list.Stdout);
        Assert.DoesNotContain("ACCESSKEY", list.Stdout);
        Assert.DoesNotContain("u:p@", list.Stdout);

        var status = Cli.Run(
            ["source", "status", "--root", fixture.Root, "--offline", "--json"],
            env
        );
        Assert.Equal(
            expected,
            JsonNode.Parse(status.Stdout)!["data"]![0]!["locations"]![0]!["url"]!
                .GetValue<string>()
        );
        Assert.DoesNotContain("PASS", status.Stdout);
        Assert.DoesNotContain("ACCESSKEY", status.Stdout);
        Assert.DoesNotContain("u:p@", status.Stdout);
    }

    [WindowsFact]
    public void Mcp_SourceAdd_MasksDriveRelativeCredentialShapeRegardlessOfDirectoryExistence()
    {
        using var fixture = new Fixture();
        fixture.WriteConfig("win-x64");
        var token = "PASS" + Guid.NewGuid().ToString("N")[..8];
        var leaf = Guid.NewGuid().ToString("N")[..8];
        var relativeDirectory = Path.Combine($"{token}@localhost", leaf);
        Directory.CreateDirectory(relativeDirectory);
        try
        {
            var audit = Path.Combine(fixture.Root, "audit.jsonl");
            var server = new Seiko.McpServer.SeikoMcpServer(
                fixture.Root,
                allowMutations: true,
                auditLog: audit
            );
            foreach (var (input, hasHashTail) in new[]
            {
                ($"C:{token}@localhost//{leaf}#SECRET", true),
                ($"C:{token}@localhost//{leaf}?key=SECRET", false),
            })
            {
                CallTool(
                    server,
                    "source_add",
                    new JsonObject
                    {
                        ["root"] = fixture.Root,
                        ["id"] = "test1",
                        ["index"] = input,
                    }
                );
                var entry = JsonNode.Parse(File.ReadAllLines(audit)[^1])!;
                var displayed = entry["arguments"]!["index"]!.GetValue<string>();
                var remainder = AssertDriveDisplayPrefix(displayed, $"localhost//{leaf}");
                if (hasHashTail)
                {
                    Assert.StartsWith("#", remainder);
                    AssertFingerprint(remainder[1..]);
                }
                else
                {
                    Assert.Equal("", remainder);
                }

                Assert.Contains(displayed, entry["result"]!.GetValue<string>());
            }

            var auditText = File.ReadAllText(audit);
            Assert.DoesNotContain(token, auditText);
            Assert.DoesNotContain("SECRET", auditText);
        }
        finally
        {
            Directory.Delete(Path.Combine($"{token}@localhost"), recursive: true);
        }
    }

    [Theory]
    [InlineData(
        "https://127.0.0.1/a /user:PASS@intranet/a",
        "https://127.0.0.1/a%20/*f690cae7c1865221@intranet/a"
    )]
    [InlineData(
        "https://127.0.0.1/a u:PASS@intranet/a",
        "https://127.0.0.1/a%20u:*2f9acb02faa121bb@intranet/a"
    )]
    [InlineData(
        "https://127.0.0.1/a //intranet/path/http://user:PASS@localhost/a",
        "https://127.0.0.1/a%20//intranet/path/http://localhost/a"
    )]
    [InlineData(
        "https://127.0.0.1/a //ACCESSKEY@x/http://user:p@localhost/a",
        "https://127.0.0.1/a%20//x/http://localhost/a"
    )]
    [InlineData(
        "https://127.0.0.1/a //ACCESSKEY@x/http://ACCESSKEY@localhost/a",
        "https://127.0.0.1/a%20//x/http://localhost/a"
    )]
    public void Mcp_AuditRedactsEmbeddedCredentialsInTokenHostsArgument(
        string tokenHost,
        string expected
    )
    {
        using var fixture = new Fixture();
        fixture.WriteConfig("win-x64");
        var audit = Path.Combine(fixture.Root, "audit.jsonl");
        var server = new Seiko.McpServer.SeikoMcpServer(
            fixture.Root,
            allowMutations: true,
            auditLog: audit
        );

        CallTool(
            server,
            "source_add",
            new JsonObject
            {
                ["root"] = fixture.Root,
                ["id"] = "bad",
                ["index"] = "https://127.0.0.1/a",
                ["tokenHosts"] = new JsonArray(tokenHost),
            }
        );

        var entry = JsonNode.Parse(File.ReadAllLines(audit)[^1])!;
        Assert.Equal(expected, entry["arguments"]!["tokenHosts"]![0]!.GetValue<string>());
        Assert.DoesNotContain("PASS", File.ReadAllText(audit));
        Assert.DoesNotContain("ACCESSKEY", File.ReadAllText(audit));
    }

    [Fact]
    public void AssertNoSubstringUnless_ChecksResidualEvenWhenExpectedContainsValue()
    {
        var method = typeof(MirrorTests).GetMethod(
            "AssertNoSubstringUnless",
            System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Static
        )!;
        const string expected = "https://127.0.0.1/pkg/PASS/index.json";
        const string output =
            expected + "\nhttps://127.0.0.1/a%20/user:PASS@intranet/a";

        var error = Assert.Throws<System.Reflection.TargetInvocationException>(() =>
            method.Invoke(null, [output, expected, new[] { "PASS" }])
        );

        Assert.Contains("PASS", error.InnerException!.Message);
    }

    [Fact]
    public void AssertNoSubstringUnless_OnlySkipsOneExpectedOccurrence()
    {
        var method = typeof(MirrorTests).GetMethod(
            "AssertNoSubstringUnless",
            System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Static
        )!;
        const string expected = "https://127.0.0.1/pkg/PASS/index.json";

        var error = Assert.Throws<System.Reflection.TargetInvocationException>(() =>
            method.Invoke(null, [expected + "\n" + expected, expected, new[] { "PASS" }])
        );
        Assert.Contains("PASS", error.InnerException!.Message);
        Assert.Null(
            Record.Exception(() => method.Invoke(null, [expected, expected, new[] { "PASS" }]))
        );
    }

    [Fact]
    public void AssertJsonNoSubstringUnless_DoesNotExemptExpectedPrefixTwice()
    {
        var method = typeof(MirrorTests).GetMethod(
            "AssertJsonNoSubstringUnless",
            System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Static
        )!;
        const string expected = "https://127.0.0.1/pkg/PASS/index.json";

        var error = Assert.Throws<System.Reflection.TargetInvocationException>(() =>
            method.Invoke(
                null,
                [JsonValue.Create(expected + ": " + expected), expected, new[] { "PASS" }]
            )
        );
        Assert.Contains("PASS", error.InnerException!.Message);
        Assert.Null(
            Record.Exception(() =>
                method.Invoke(
                    null,
                    [
                        JsonValue.Create(expected + ": index not found"),
                        expected,
                        new[] { "PASS" },
                    ]
                )
            )
        );
    }

    [Theory]
    [InlineData("{0}: unexpected {0}")]
    [InlineData("{0}: {0} failed")]
    [InlineData("{0}: prefix {0} suffix")]
    public void AssertJsonNoSubstringUnless_RejectsSurroundedSecondExpected(string template)
    {
        var method = typeof(MirrorTests).GetMethod(
            "AssertJsonNoSubstringUnless",
            System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Static
        )!;
        const string expected = "https://127.0.0.1/pkg/PASS/index.json";
        var text = string.Format(System.Globalization.CultureInfo.InvariantCulture, template, expected);

        var error = Assert.Throws<System.Reflection.TargetInvocationException>(() =>
            method.Invoke(null, [JsonValue.Create(text), expected, new[] { "PASS" }])
        );

        Assert.Contains("PASS", error.InnerException!.Message);
    }

    [Fact]
    public void AssertJsonNoSubstringUnless_VisitsKeysArraysAndNestedStrings()
    {
        var method = typeof(MirrorTests).GetMethod(
            "AssertJsonNoSubstringUnless",
            System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Static
        )!;
        const string expected = "https://127.0.0.1/a";

        var keyError = Assert.Throws<System.Reflection.TargetInvocationException>(() =>
            method.Invoke(
                null,
                [
                    new JsonObject { ["PASS-key"] = "ok" },
                    expected,
                    new[] { "PASS" },
                ]
            )
        );
        Assert.Contains("PASS", keyError.InnerException!.Message);

        var arrayError = Assert.Throws<System.Reflection.TargetInvocationException>(() =>
            method.Invoke(
                null,
                [
                    new JsonObject
                    {
                        ["items"] = new JsonArray(
                            new JsonObject { ["value"] = "nested PASS" }
                        ),
                    },
                    expected,
                    new[] { "PASS" },
                ]
            )
        );
        Assert.Contains("PASS", arrayError.InnerException!.Message);
        Assert.Null(
            Record.Exception(() =>
                method.Invoke(
                    null,
                    [
                        new JsonObject
                        {
                            ["items"] = new JsonArray(
                                new JsonObject { ["value"] = "source '" + expected + "' not found" }
                            ),
                        },
                        expected,
                        new[] { "PASS" },
                    ]
                )
            )
        );
    }

    [Theory]
    [InlineData("c:PASS@127.0.0.1/a?sig=SEC", "127.0.0.1/a")]
    [InlineData("C:/user:PASS@127.0.0.1/q?key=SEC", "C:/127.0.0.1/q")]
    [InlineData("\\\\user:PASS@127.0.0.1\\a?sig=SEC", "\\\\127.0.0.1\\a")]
    [InlineData("u:PASS@127.0.0.1/a", "127.0.0.1/a")]
    [InlineData("https:/ACCESSKEY@127.0.0.1/a?sig=SECRET", "https:/127.0.0.1/a")]
    [InlineData("//ACCESSKEY@127.0.0.1/a", "//127.0.0.1/a")]
    [InlineData("https:/user:PASS@WORD@127.0.0.1/a?sig=SECRET", "https:/127.0.0.1/a")]
    [InlineData("U:PASS@127.0.0.1/path", "127.0.0.1/path")]
    [InlineData("u:PASS@intranet/a", "intranet/a")]
    [InlineData("u:PASS@localhost//a", "localhost//a")]
    [InlineData("c:pkg@v1/index.json", "v1/index.json")]
    [InlineData("C:pkg@v1.2/index.json", "v1.2/index.json")]
    [InlineData("c:pkg@foo.bar/path", "foo.bar/path")]
    [InlineData("c:pkg@localhost/path", "localhost/path")]
    [InlineData("u:pass@intranet/a", "intranet/a")]
    [InlineData("u:abc123@localhost/a", "localhost/a")]
    [InlineData("file:///user:PASS@localhost/a?sig=SECRET", "file:///localhost/a")]
    [InlineData("c:PKG@foo.bar/index.json", "foo.bar/index.json")]
    [InlineData("c:pkg@123/path", "123/path")]
    public void Config_RedactsDriveLikeMirrorErrors(string mirror, string expected)
    {
        using var fixture = new Fixture();
        WriteSourcesConfig(fixture, [SourceBlock("src", "http://127.0.0.1/a", [mirror])]);

        var error = Assert.Throws<SeikoException>(() => ConfigLoader.Load(fixture.Root));

        Assert.Equal("config", error.Code);
        Assert.Contains("invalid mirror", error.Message);
        Assert.Contains(expected, error.Message);
        Assert.DoesNotContain("PASS", error.Message);
        Assert.DoesNotContain("sig=SEC", error.Message);
        Assert.DoesNotContain("key=SEC", error.Message);
    }

    [Theory]
    [InlineData("c:PASS@127.0.0.1/a?sig=SEC", "127.0.0.1/a")]
    [InlineData("C:/user:PASS@127.0.0.1/q?key=SEC", "C:/127.0.0.1/q")]
    [InlineData("\\\\user:PASS@127.0.0.1\\a?sig=SEC", "\\\\127.0.0.1\\a")]
    [InlineData("u:PASS@127.0.0.1/a", "127.0.0.1/a")]
    [InlineData("https:/ACCESSKEY@127.0.0.1/a?sig=SECRET", "https:/127.0.0.1/a")]
    [InlineData("//ACCESSKEY@127.0.0.1/a", "//127.0.0.1/a")]
    [InlineData("https:/user:PASS@WORD@127.0.0.1/a?sig=SECRET", "https:/127.0.0.1/a")]
    [InlineData("U:PASS@127.0.0.1/path", "127.0.0.1/path")]
    [InlineData("u:PASS@intranet/a", "intranet/a")]
    [InlineData("u:PASS@localhost//a", "localhost//a")]
    [InlineData("c:pkg@v1/index.json", "v1/index.json")]
    [InlineData("C:pkg@v1.2/index.json", "v1.2/index.json")]
    [InlineData("c:pkg@foo.bar/path", "foo.bar/path")]
    [InlineData("c:pkg@localhost/path", "localhost/path")]
    [InlineData("u:pass@intranet/a", "intranet/a")]
    [InlineData("u:abc123@localhost/a", "localhost/a")]
    [InlineData("file:///user:PASS@localhost/a?sig=SECRET", "file:///localhost/a")]
    [InlineData("c:PKG@foo.bar/index.json", "foo.bar/index.json")]
    [InlineData("c:pkg@123/path", "123/path")]
    [InlineData(
        "https://127.0.0.1/a /user:PASS@intranet/a",
        "https://127.0.0.1/a%20/*f690cae7c1865221@intranet/a"
    )]
    [InlineData(
        "https://127.0.0.1/a u:PASS@intranet/a",
        "https://127.0.0.1/a%20u:*2f9acb02faa121bb@intranet/a"
    )]
    [InlineData(
        "https://127.0.0.1/a //intranet/path/http://user:PASS@localhost/a",
        "https://127.0.0.1/a%20//intranet/path/http://localhost/a"
    )]
    [InlineData(
        "https://127.0.0.1/a //ACCESSKEY@x/http://user:p@localhost/a",
        "https://127.0.0.1/a%20//x/http://localhost/a"
    )]
    [InlineData(
        "https://127.0.0.1/a //ACCESSKEY@x/http://ACCESSKEY@localhost/a",
        "https://127.0.0.1/a%20//x/http://localhost/a"
    )]
    public void Mcp_AuditRedactsDriveLikeMirrorArguments(string mirror, string expected)
    {
        using var fixture = new Fixture();
        WriteSourcesConfig(fixture, [SourceBlock("src", "http://127.0.0.1/a", [mirror])]);
        fixture.WriteConfig("win-x64");
        var audit = Path.Combine(fixture.Root, "audit.jsonl");
        var server = new Seiko.McpServer.SeikoMcpServer(
            fixture.Root,
            allowMutations: true,
            auditLog: audit
        );

        CallTool(
            server,
            "source_add",
            new JsonObject
            {
                ["root"] = fixture.Root,
                ["id"] = "bad",
                ["index"] = "https://127.0.0.1/a",
                ["mirrors"] = new JsonArray(mirror),
            }
        );

        var entry = JsonNode.Parse(File.ReadAllLines(audit)[^1])!;
        Assert.Equal(expected, entry["arguments"]!["mirrors"]![0]!.GetValue<string>());
        var auditText = File.ReadAllText(audit);
        Assert.DoesNotContain("PASS", auditText);
        Assert.DoesNotContain("ACCESSKEY", auditText);
        Assert.DoesNotContain("sig=SEC", auditText);
        Assert.DoesNotContain("key=SEC", auditText);
    }

    [Theory]
    [InlineData("c:PASS@127.0.0.1/a?sig=SEC", "c:*2f9acb02faa121bb@127.0.0.1/a")]
    [InlineData("C:/user:PASS@127.0.0.1/q?key=SEC", "C:/127.0.0.1/q")]
    public void SourceStatus_PreservesDriveRelativePrimaryAddress(string index, string expected)
    {
        using var fixture = new Fixture();
        WriteSourcesConfig(fixture, [SourceBlock("src", index)]);

        var status = Assert.Single(
            new SeikoClient().SourceStatus(
                fixture.Root,
                offline: true,
                storeRoot: fixture.StoreDirectory
            )
        );

        var location = Assert.Single(status.Locations);
        Assert.Equal(expected, location.Url);
        var problems = string.Join("\n", status.Problems.Concat(location.Problems));
        AssertNoSubstringUnless(problems, expected, "PASS", "sig=SEC", "key=SEC");
    }

    [Theory]
    [InlineData("c:PASS@127.0.0.1/a?sig=SEC", "c:*2f9acb02faa121bb@127.0.0.1/a")]
    [InlineData("C:/user:PASS@127.0.0.1/q?key=SEC", "C:/127.0.0.1/q")]
    public void ListSources_AddressPreservesDriveRelativePrimaryAddress(
        string index,
        string expected
    )
    {
        using var fixture = new Fixture();
        WriteSourcesConfig(fixture, [SourceBlock("src", index)]);

        var listed = Assert.Single(new SeikoClient().ListSources(fixture.Root));

        Assert.Equal(expected, Urls.RedactAddress(listed.Index));
    }

    [Theory]
    [InlineData("c:PASS@127.0.0.1/a?sig=SEC", "c:*2f9acb02faa121bb@127.0.0.1/a")]
    [InlineData("C:/user:PASS@127.0.0.1/q?key=SEC", "C:/127.0.0.1/q")]
    public void SourceListCli_PreservesDriveRelativePrimaryAddress(string index, string expected)
    {
        using var fixture = new Fixture();
        WriteSourcesConfig(fixture, [SourceBlock("src", index)]);
        var env = new Dictionary<string, string> { ["SEIKO_STORE"] = fixture.StoreDirectory };

        var cli = Cli.Run(["source", "list", "--root", fixture.Root, "--json"], env);

        Assert.Equal(0, cli.ExitCode);
        Assert.Equal(
            expected,
            JsonNode.Parse(cli.Stdout)!["data"]![0]!["index"]!.GetValue<string>()
        );
        AssertNoSubstringUnless(cli.Stdout, expected, "PASS", "sig=SEC", "key=SEC");
    }

    [Theory]
    [InlineData("c:PASS@127.0.0.1/a?sig=SEC", "c:*2f9acb02faa121bb@127.0.0.1/a")]
    [InlineData("C:/user:PASS@127.0.0.1/q?key=SEC", "C:/127.0.0.1/q")]
    public void SourceListMcp_PreservesDriveRelativePrimaryAddress(string index, string expected)
    {
        using var fixture = new Fixture();
        WriteSourcesConfig(fixture, [SourceBlock("src", index)]);
        var audit = Path.Combine(fixture.Root, "audit.jsonl");
        var server = new Seiko.McpServer.SeikoMcpServer(
            fixture.Root,
            allowMutations: false,
            auditLog: audit
        );

        var result = CallTool(server, "source_list", new JsonObject { ["root"] = fixture.Root });

        Assert.False(result["isError"]!.GetValue<bool>());
        var listedByMcp = JsonNode.Parse(ToolText(result))!.AsArray().Single()!;
        Assert.Equal(expected, listedByMcp["index"]!.GetValue<string>());
        var auditText = File.ReadAllText(audit);
        AssertNoSubstringUnless(auditText, expected, "PASS", "sig=SEC", "key=SEC");
    }

    [Fact]
    public void SourceStatusAndList_PreserveHttpPathContainingLibVersion()
    {
        using var fixture = new Fixture();
        const string index = "http://127.0.0.1/pkg/http://lib@v1/index.json";
        const string mirror = "http://127.0.0.1/pkg/http://v1/index.json";
        WriteSourcesConfig(fixture, [SourceBlock("src", index, [mirror])]);

        Assert.Equal(index, Urls.RedactAddress(index));
        Assert.Equal(mirror, Urls.RedactUrlAddress(mirror));
        var listed = Assert.Single(new SeikoClient().ListSources(fixture.Root));
        Assert.Equal(index, Urls.RedactAddress(listed.Index));
        Assert.Equal(mirror, Urls.RedactUrlAddress(Assert.Single(listed.Mirrors!)));

        var status = Assert.Single(
            new SeikoClient().SourceStatus(
                fixture.Root,
                offline: true,
                storeRoot: fixture.StoreDirectory
            )
        );
        var urls = status.Locations.Select(location => location.Url).ToArray();
        Assert.Contains(index, urls);
        Assert.Contains(mirror, urls);
        Assert.Equal(urls.Length, urls.Distinct(StringComparer.Ordinal).Count());
    }

    [Fact]
    public void SourceStatusAndList_PreserveDistinctLegalHttpPaths()
    {
        using var fixture = new Fixture();
        const string index = "http://127.0.0.1/pkg/http://lib:1@v1/index.json";
        string[] mirrors =
        [
            "http://127.0.0.1/pkg/http://v1/index.json",
            "http://127.0.0.1/pkg/http://lib@v1/index.json",
            "http://127.0.0.1/a%20p:q@v1/index.json",
            "http://127.0.0.1/a%20v1/index.json",
        ];
        string[] redactedMirrors =
        [
            "http://127.0.0.1/pkg/http://v1/index.json",
            "http://127.0.0.1/pkg/http://lib@v1/index.json",
            "http://127.0.0.1/a%20p:*8e35c2cd3bf6641b@v1/index.json",
            "http://127.0.0.1/a%20v1/index.json",
        ];
        WriteSourcesConfig(fixture, [SourceBlock("src", index, mirrors)]);

        var listed = Assert.Single(new SeikoClient().ListSources(fixture.Root));
        Assert.Equal(index, Urls.RedactAddress(listed.Index));
        Assert.Equal(redactedMirrors, listed.Mirrors!.Select(Urls.RedactUrlAddress).ToArray());

        var status = Assert.Single(
            new SeikoClient().SourceStatus(
                fixture.Root,
                offline: true,
                storeRoot: fixture.StoreDirectory
            )
        );
        var urls = status.Locations.Select(location => location.Url).ToArray();
        Assert.Equal([index, .. redactedMirrors], urls);
        Assert.Equal(urls.Length, urls.Distinct(StringComparer.Ordinal).Count());
    }

    [Theory]
    [InlineData(
        "http://127.0.0.1/pkg:channel/v@preview/index.json",
        "http://127.0.0.1/preview/index.json",
        "http://127.0.0.1/pkg:channel/v@preview/index.json",
        "http://127.0.0.1/preview/index.json"
    )]
    [InlineData(
        "http://127.0.0.1/pkg:channel/v@preview.org/index.json",
        "http://127.0.0.1/preview.org/index.json",
        "http://127.0.0.1/pkg:channel/v@preview.org/index.json",
        "http://127.0.0.1/preview.org/index.json"
    )]
    [InlineData(
        "http://127.0.0.1/a%20http://lib:1@v1/path",
        "http://127.0.0.1/a%20http://v1/path",
        "http://127.0.0.1/a%20http://*995f3e6ee9fe7888@v1/path",
        "http://127.0.0.1/a%20http://v1/path"
    )]
    [InlineData(
        "http://127.0.0.1/a%20http://lib:1@v1.net/path",
        "http://127.0.0.1/a%20http://v1.net/path",
        "http://127.0.0.1/a%20http://*995f3e6ee9fe7888@v1.net/path",
        "http://127.0.0.1/a%20http://v1.net/path"
    )]
    [InlineData(
        "http://127.0.0.1/pkg:channel/v@localhost/index.json",
        "http://127.0.0.1/localhost/index.json",
        "http://127.0.0.1/pkg:channel/v@localhost/index.json",
        "http://127.0.0.1/localhost/index.json"
    )]
    [InlineData(
        "http://127.0.0.1/a%20http://lib:12@v1.net/path",
        "http://127.0.0.1/a%20http://v1.net/path",
        "http://127.0.0.1/a%20http://*c63ec8b2409dc67b@v1.net/path",
        "http://127.0.0.1/a%20http://v1.net/path"
    )]
    [InlineData(
        "http://127.0.0.1/a%20http://lib:34@v1.net/path",
        "http://127.0.0.1/a%20http://v1.net/path",
        "http://127.0.0.1/a%20http://*425c759418b52e89@v1.net/path",
        "http://127.0.0.1/a%20http://v1.net/path"
    )]
    [InlineData(
        "http://127.0.0.1/pkg/https://lib@v1/index.json",
        "http://127.0.0.1/pkg/https://v1/index.json",
        "http://127.0.0.1/pkg/https://lib@v1/index.json",
        "http://127.0.0.1/pkg/https://v1/index.json"
    )]
    [InlineData(
        "http://127.0.0.1/p http://lib:12@v1.net/path",
        "http://127.0.0.1/p http://v1.net/path",
        "http://127.0.0.1/p%20http://*c63ec8b2409dc67b@v1.net/path",
        "http://127.0.0.1/p%20http://v1.net/path"
    )]
    [InlineData(
        "http://127.0.0.1/p http://lib:34@v1.net/path",
        "http://127.0.0.1/p http://v1.net/path",
        "http://127.0.0.1/p%20http://*425c759418b52e89@v1.net/path",
        "http://127.0.0.1/p%20http://v1.net/path"
    )]
    [InlineData(
        "http://127.0.0.1/p%20http://lib:12@v1.net/path",
        "http://127.0.0.1/p%20http://v1.net/path",
        "http://127.0.0.1/p%20http://*c63ec8b2409dc67b@v1.net/path",
        "http://127.0.0.1/p%20http://v1.net/path"
    )]
    [InlineData(
        "http://127.0.0.1/p%20http://lib:34@v1.net/path",
        "http://127.0.0.1/p%20http://v1.net/path",
        "http://127.0.0.1/p%20http://*425c759418b52e89@v1.net/path",
        "http://127.0.0.1/p%20http://v1.net/path"
    )]
    [InlineData(
        "http://127.0.0.1/p http://pkg:v1@v1.net/path",
        "http://127.0.0.1/p http://pkg:v2@v1.net/path",
        "http://127.0.0.1/p%20http://*606d737e0ed26dae@v1.net/path",
        "http://127.0.0.1/p%20http://*933ec1c2da2de8a2@v1.net/path"
    )]
    [InlineData(
        "http://127.0.0.1/p%20http://pkg:v1@v1.net/path",
        "http://127.0.0.1/p%20http://pkg:v2@v1.net/path",
        "http://127.0.0.1/p%20http://*606d737e0ed26dae@v1.net/path",
        "http://127.0.0.1/p%20http://*933ec1c2da2de8a2@v1.net/path"
    )]
    [InlineData(
        "http://127.0.0.1/p%20http://pkg:v@v1.net/path",
        "http://127.0.0.1/p%20http://pkg:x@v1.net/path",
        "http://127.0.0.1/p%20http://*d5e0d51d40e1bfa4@v1.net/path",
        "http://127.0.0.1/p%20http://*8e9241c0b298d93f@v1.net/path"
    )]
    [InlineData(
        "http://127.0.0.1/p http://pkg:v@v1.net/path",
        "http://127.0.0.1/p http://pkg:x@v1.net/path",
        "http://127.0.0.1/p%20http://*d5e0d51d40e1bfa4@v1.net/path",
        "http://127.0.0.1/p%20http://*8e9241c0b298d93f@v1.net/path"
    )]
    [InlineData(
        "http://127.0.0.1/p%20http://pkg:RELEASE@v1.net/path",
        "http://127.0.0.1/p%20http://pkg:RC@v1.net/path",
        "http://127.0.0.1/p%20http://*2b85496915275b2b@v1.net/path",
        "http://127.0.0.1/p%20http://*51562dd8d1725742@v1.net/path"
    )]
    [InlineData(
        "http://127.0.0.1/p http://pkg:RELEASE@v1.net/path",
        "http://127.0.0.1/p http://pkg:RC@v1.net/path",
        "http://127.0.0.1/p%20http://*2b85496915275b2b@v1.net/path",
        "http://127.0.0.1/p%20http://*51562dd8d1725742@v1.net/path"
    )]
    [InlineData(
        "http://127.0.0.1/p%20http://pkg:版本@v1.net/path",
        "http://127.0.0.1/p%20http://pkg:新版@v1.net/path",
        "http://127.0.0.1/p%20http://*d86342fb76d5f91d@v1.net/path",
        "http://127.0.0.1/p%20http://*d894df2282081dbb@v1.net/path"
    )]
    [InlineData(
        "http://127.0.0.1/p http://pkg:版本@v1.net/path",
        "http://127.0.0.1/p http://pkg:新版@v1.net/path",
        "http://127.0.0.1/p%20http://*d86342fb76d5f91d@v1.net/path",
        "http://127.0.0.1/p%20http://*d894df2282081dbb@v1.net/path"
    )]
    [InlineData(
        "http://127.0.0.1/p%20http://pkg:rc!a@v1.net/path",
        "http://127.0.0.1/p%20http://pkg:rc!b@v1.net/path",
        "http://127.0.0.1/p%20http://*6ac34a2be09be216@v1.net/path",
        "http://127.0.0.1/p%20http://*b89184fe04e35bbc@v1.net/path"
    )]
    [InlineData(
        "http://127.0.0.1/p http://pkg:rc!a@v1.net/path",
        "http://127.0.0.1/p http://pkg:rc!b@v1.net/path",
        "http://127.0.0.1/p%20http://*6ac34a2be09be216@v1.net/path",
        "http://127.0.0.1/p%20http://*b89184fe04e35bbc@v1.net/path"
    )]
    [InlineData(
        "http://127.0.0.1/p%20http://pkg:++@v1.net/path",
        "http://127.0.0.1/p%20http://pkg:--@v1.net/path",
        "http://127.0.0.1/p%20http://*3ed64ee2a2a01981@v1.net/path",
        "http://127.0.0.1/p%20http://*ff5dac012bf14d26@v1.net/path"
    )]
    [InlineData(
        "http://127.0.0.1/p http://pkg:++@v1.net/path",
        "http://127.0.0.1/p http://pkg:--@v1.net/path",
        "http://127.0.0.1/p%20http://*3ed64ee2a2a01981@v1.net/path",
        "http://127.0.0.1/p%20http://*ff5dac012bf14d26@v1.net/path"
    )]
    [InlineData(
        "http://127.0.0.1/p%20http://pkg:!@v1.net/path",
        "http://127.0.0.1/p%20http://pkg:~@v1.net/path",
        "http://127.0.0.1/p%20http://*731f575bdabc9c5e@v1.net/path",
        "http://127.0.0.1/p%20http://*b639b908b30dfac7@v1.net/path"
    )]
    [InlineData(
        "http://127.0.0.1/p http://pkg:!@v1.net/path",
        "http://127.0.0.1/p http://pkg:~@v1.net/path",
        "http://127.0.0.1/p%20http://*731f575bdabc9c5e@v1.net/path",
        "http://127.0.0.1/p%20http://*b639b908b30dfac7@v1.net/path"
    )]
    [InlineData(
        "http://127.0.0.1/p%20http://pkg:...@v1.net/path",
        "http://127.0.0.1/p%20http://pkg:___@v1.net/path",
        "http://127.0.0.1/p%20http://*9d0186e146b0f507@v1.net/path",
        "http://127.0.0.1/p%20http://*201a4e6fdaed2fe0@v1.net/path"
    )]
    [InlineData(
        "http://127.0.0.1/p http://pkg:...@v1.net/path",
        "http://127.0.0.1/p http://pkg:___@v1.net/path",
        "http://127.0.0.1/p%20http://*9d0186e146b0f507@v1.net/path",
        "http://127.0.0.1/p%20http://*201a4e6fdaed2fe0@v1.net/path"
    )]
    [InlineData(
        "http://127.0.0.1/p%20http://pkg:v@internal/path",
        "http://127.0.0.1/p%20http://pkg:x@internal/path",
        "http://127.0.0.1/p%20http://*d5e0d51d40e1bfa4@internal/path",
        "http://127.0.0.1/p%20http://*8e9241c0b298d93f@internal/path"
    )]
    [InlineData(
        "http://127.0.0.1/p http://pkg:v@internal/path",
        "http://127.0.0.1/p http://pkg:x@internal/path",
        "http://127.0.0.1/p%20http://*d5e0d51d40e1bfa4@internal/path",
        "http://127.0.0.1/p%20http://*8e9241c0b298d93f@internal/path"
    )]
    [InlineData(
        "http://127.0.0.1/p%20http://pkg:+-@localhost/path",
        "http://127.0.0.1/p%20http://pkg:-+@localhost/path",
        "http://127.0.0.1/p%20http://*6c08ff21d01cab59@localhost/path",
        "http://127.0.0.1/p%20http://*602d58f5077d409e@localhost/path"
    )]
    [InlineData(
        "http://127.0.0.1/p http://pkg:+-@localhost/path",
        "http://127.0.0.1/p http://pkg:-+@localhost/path",
        "http://127.0.0.1/p%20http://*6c08ff21d01cab59@localhost/path",
        "http://127.0.0.1/p%20http://*602d58f5077d409e@localhost/path"
    )]
    public void SourceStatusAndList_PreserveDistinctCrossSegmentAndEncodedSpacePaths(
        string index,
        string mirror,
        string redactedIndex,
        string redactedMirror
    )
    {
        using var fixture = new Fixture();
        WriteSourcesConfig(fixture, [SourceBlock("src", index, [mirror])]);

        var listed = Assert.Single(new SeikoClient().ListSources(fixture.Root));
        Assert.Equal(redactedIndex, Urls.RedactAddress(listed.Index));
        Assert.Equal(redactedMirror, Urls.RedactUrlAddress(Assert.Single(listed.Mirrors!)));

        var status = Assert.Single(
            new SeikoClient().SourceStatus(
                fixture.Root,
                offline: true,
                storeRoot: fixture.StoreDirectory
            )
        );
        var urls = status.Locations.Select(location => location.Url).ToArray();
        Assert.Equal([redactedIndex, redactedMirror], urls);
        Assert.NotEqual(urls[0], urls[1]);

        var env = new Dictionary<string, string> { ["SEIKO_STORE"] = fixture.StoreDirectory };
        var cliList = Cli.Run(["source", "list", "--root", fixture.Root, "--json"], env);
        Assert.Equal(0, cliList.ExitCode);
        var cliItem = JsonNode.Parse(cliList.Stdout)!["data"]![0]!;
        Assert.Equal(redactedIndex, cliItem["index"]!.GetValue<string>());
        Assert.Equal(redactedMirror, cliItem["mirrors"]![0]!.GetValue<string>());

        var cliStatus = Cli.Run(
            ["source", "status", "--root", fixture.Root, "--offline", "--json"],
            env
        );
        var cliUrls = JsonNode.Parse(cliStatus.Stdout)!["data"]![0]!["locations"]!
            .AsArray()
            .Select(location => location!["url"]!.GetValue<string>())
            .ToArray();
        Assert.Equal([redactedIndex, redactedMirror], cliUrls);

        var audit = Path.Combine(fixture.Root, "audit.jsonl");
        var mcp = new Seiko.McpServer.SeikoMcpServer(
            fixture.Root,
            allowMutations: false,
            defaultStore: fixture.StoreDirectory,
            auditLog: audit
        );
        var mcpList = CallTool(mcp, "source_list", new JsonObject { ["root"] = fixture.Root });
        Assert.False(mcpList["isError"]!.GetValue<bool>());
        var mcpItem = JsonNode.Parse(ToolText(mcpList))!.AsArray().Single()!;
        Assert.Equal(redactedIndex, mcpItem["index"]!.GetValue<string>());
        Assert.Equal(redactedMirror, mcpItem["mirrors"]![0]!.GetValue<string>());
        var listAudit = JsonNode.Parse(File.ReadAllLines(audit)[^1])!["result"]!
            .AsArray()
            .Single()!;
        Assert.Equal(redactedIndex, listAudit["index"]!.GetValue<string>());
        Assert.Equal(redactedMirror, listAudit["mirrors"]![0]!.GetValue<string>());

        var mcpStatus = CallTool(
            mcp,
            "source_status",
            new JsonObject { ["root"] = fixture.Root, ["offline"] = true }
        );
        Assert.False(mcpStatus["isError"]!.GetValue<bool>());
        var mcpRow = JsonNode.Parse(ToolText(mcpStatus))!.AsArray().Single()!;
        var mcpUrls = mcpRow["locations"]!.AsArray()
            .Select(location => location!["url"]!.GetValue<string>())
            .ToArray();
        Assert.Equal([redactedIndex, redactedMirror], mcpUrls);
        var statusAudit = JsonNode.Parse(File.ReadAllLines(audit)[^1])!["result"]!
            .AsArray()
            .Single()!;
        var auditUrls = statusAudit["locations"]!.AsArray()
            .Select(location => location!["url"]!.GetValue<string>())
            .ToArray();
        Assert.Equal([redactedIndex, redactedMirror], auditUrls);
    }

    [Theory]
    [InlineData("pkg//foo@bar/index.json")]
    [InlineData("pkg//foo#bar/index.json")]
    public void SourceStatus_PreservesLocalPathWithRepeatedSeparators(string configured)
    {
        using var fixture = new Fixture();
        var indexPath = Path.Combine(
            fixture.Root,
            configured.Replace(
                "//",
                Path.DirectorySeparatorChar.ToString(),
                StringComparison.Ordinal
            )
        );
        Directory.CreateDirectory(Path.GetDirectoryName(indexPath)!);
        File.WriteAllText(indexPath, "{\"schemaVersion\":2,\"sei\":[]}");
        WriteSourcesConfig(fixture, [SourceBlock("src", configured)]);

        var status = Assert.Single(
            new SeikoClient().SourceStatus(fixture.Root, storeRoot: fixture.StoreDirectory)
        );

        Assert.True(status.Reachable);
        Assert.Equal(configured, status.Selected);
        Assert.Equal(configured, Assert.Single(status.Locations).Url);
    }

    [Theory]
    [InlineData("pkg//foo@bar/index.json")]
    [InlineData("pkg//foo#bar/index.json")]
    public void SourceListCli_PreservesLocalPathWithRepeatedSeparators(string configured)
    {
        using var fixture = new Fixture();
        var indexPath = Path.Combine(
            fixture.Root,
            configured.Replace(
                "//",
                Path.DirectorySeparatorChar.ToString(),
                StringComparison.Ordinal
            )
        );
        Directory.CreateDirectory(Path.GetDirectoryName(indexPath)!);
        File.WriteAllText(indexPath, "{\"schemaVersion\":2,\"sei\":[]}");
        WriteSourcesConfig(fixture, [SourceBlock("src", configured)]);
        var env = new Dictionary<string, string> { ["SEIKO_STORE"] = fixture.StoreDirectory };

        var cli = Cli.Run(["source", "list", "--root", fixture.Root, "--json"], env);

        Assert.Equal(0, cli.ExitCode);
        Assert.Equal(
            configured,
            JsonNode.Parse(cli.Stdout)!["data"]![0]!["index"]!.GetValue<string>()
        );
    }

    public static TheoryData<string, string, string> StructuredAddressCases =>
        new()
        {
            { "user:PASS WORD@127.0.0.1/a?sig=SEC", "127.0.0.1/a", "127.0.0.1/a" },
            { "//user:PASS WORD@127.0.0.1/a?sig=SEC", "//127.0.0.1/a", "//127.0.0.1/a" },
            {
                "https:/user:PASS/a:b/c@127.0.0.1/q?key=SEC",
                "https:/127.0.0.1/q",
                "https:/127.0.0.1/q"
            },
            {
                "https:/user:PASS/a:b/@127.0.0.1/q?key=SEC",
                "https:/127.0.0.1/q",
                "https:/127.0.0.1/q"
            },
            {
                "https://127.0.0.1/p@a /q:a@v/r?key=SECRET",
                "https://127.0.0.1/p@a%20/*eb6e41176731c9ae@v/r",
                "https://127.0.0.1/p@a%20/*eb6e41176731c9ae@v/r"
            },
            {
                "https://127.0.0.1/p https://user:!--_@intranet/a",
                "https://127.0.0.1/p%20https://intranet/a",
                "https://127.0.0.1/p%20https://intranet/a"
            },
            {
                "C:log#tag,https://user:PASS@host/a",
                "C:log#tag,https://host/a",
                "C:log#tag,https://host/a"
            },
            {
                "C:log/a@b#tag;//ACCESSKEY@x/a",
                "C:log/a@b#tag;//x/a",
                "C:log/a@b#tag;//x/a"
            },
            {
                "C:first/a@v1#tag,https://user:PASS@host/a?key=SECRET",
                "C:first/a@v1#tag,https://host/a",
                "C:first/a@v1#tag,https://host/a"
            },
            {
                "C:file # u:PASS@x/a",
                "C:file # u:*2f9acb02faa121bb@x/a",
                "C:file # u:*2f9acb02faa121bb@x/a"
            },
            {
                "https://127.0.0.1/p /q:!$@v/r",
                "https://127.0.0.1/p%20/*361b60c62d02878c@v/r",
                "https://127.0.0.1/p%20/*361b60c62d02878c@v/r"
            },
            {
                "https://127.0.0.1/p q:a@v/r?key=SECRET",
                "https://127.0.0.1/p%20q:*ca978112ca1bbdca@v/r",
                "https://127.0.0.1/p%20q:*ca978112ca1bbdca@v/r"
            },
            {
                "https://127.0.0.1/p q:b@v/r?key=SECRET",
                "https://127.0.0.1/p%20q:*3e23e8160039594a@v/r",
                "https://127.0.0.1/p%20q:*3e23e8160039594a@v/r"
            },
            {
                "https://127.0.0.1/p q:c@v/r?key=SECRET",
                "https://127.0.0.1/p%20q:*2e7d2c03a9507ae2@v/r",
                "https://127.0.0.1/p%20q:*2e7d2c03a9507ae2@v/r"
            },
            {
                "https://127.0.0.1/p /q:b@v/r?key=SECRET",
                "https://127.0.0.1/p%20/*4fbde1ef38776b63@v/r",
                "https://127.0.0.1/p%20/*4fbde1ef38776b63@v/r"
            },
            {
                "https://127.0.0.1/p /q:c@v/r?key=SECRET",
                "https://127.0.0.1/p%20/*9c8d3232d7f722a3@v/r",
                "https://127.0.0.1/p%20/*9c8d3232d7f722a3@v/r"
            },
            {
                "https://127.0.0.1/p v/r",
                "https://127.0.0.1/p%20v/r",
                "https://127.0.0.1/p%20v/r"
            },
            {
                "https://127.0.0.1/p%20q:a@v/r?key=SECRET",
                "https://127.0.0.1/p%20q:*ca978112ca1bbdca@v/r",
                "https://127.0.0.1/p%20q:*ca978112ca1bbdca@v/r"
            },
            {
                "https://127.0.0.1/p /q:a@v/r?key=SECRET",
                "https://127.0.0.1/p%20/*eb6e41176731c9ae@v/r",
                "https://127.0.0.1/p%20/*eb6e41176731c9ae@v/r"
            },
            {
                "https://127.0.0.1/p /v/r",
                "https://127.0.0.1/p%20/v/r",
                "https://127.0.0.1/p%20/v/r"
            },
            {
                "https://127.0.0.1/p%20/q:a@v/r?key=SECRET",
                "https://127.0.0.1/p%20/*eb6e41176731c9ae@v/r",
                "https://127.0.0.1/p%20/*eb6e41176731c9ae@v/r"
            },
            { "https:/user:PASS?extra@127.0.0.1/a", "https:/127.0.0.1/a", "https:/127.0.0.1/a" },
            { "user:PASS#WORD@127.0.0.1/a", "127.0.0.1/a", "127.0.0.1/a" },
            {
                "/prefix/user:PASS/a/b@127.0.0.1/path?sig=SEC",
                "/prefix/127.0.0.1/path",
                "/prefix/127.0.0.1/path"
            },
            { "/user:PASS/WORD@127.0.0.1/a", "/127.0.0.1/a", "/127.0.0.1/a" },
            { "C:/user:PASS/a/b@127.0.0.1/path?sig=SEC", "C:/127.0.0.1/path", "C:/127.0.0.1/path" },
            {
                "https://127.0.0.1/a https://127.0.0.1/b",
                "https://127.0.0.1/a%20https://127.0.0.1/b",
                "https://127.0.0.1/a%20https://127.0.0.1/b"
            },
            { "\\\\user:PASS@127.0.0.1\\a?sig=SECRET", "\\\\127.0.0.1\\a", "\\\\127.0.0.1\\a" },
            { "u:PASS@127.0.0.1/a", "u:*2f9acb02faa121bb@127.0.0.1/a", "127.0.0.1/a" },
            {
                "https://127.0.0.1/a https://user:PASS@127.0.0.1/b",
                "https://127.0.0.1/a%20https://127.0.0.1/b",
                "https://127.0.0.1/a%20https://127.0.0.1/b"
            },
            {
                "https://127.0.0.1/a https://ACCESSKEY@localhost/a",
                "https://127.0.0.1/a%20https://localhost/a",
                "https://127.0.0.1/a%20https://localhost/a"
            },
            {
                "https:/ACCESSKEY@127.0.0.1/a?sig=SECRET",
                "https:/127.0.0.1/a",
                "https:/127.0.0.1/a"
            },
            { "//ACCESSKEY@127.0.0.1/a", "//127.0.0.1/a", "//127.0.0.1/a" },
            {
                "https:/user:PASS@WORD@127.0.0.1/a?sig=SECRET",
                "https:/127.0.0.1/a",
                "https:/127.0.0.1/a"
            },
            { "U:PASS@127.0.0.1/path", "U:*2f9acb02faa121bb@127.0.0.1/path", "127.0.0.1/path" },
            {
                "https://127.0.0.1/pkg/https://EXAMPLE.invalid:443/pkg@v1/a?sig=SEC",
                "https://127.0.0.1/pkg/https://EXAMPLE.invalid:443/pkg@v1/a",
                "https://127.0.0.1/pkg/https://EXAMPLE.invalid:443/pkg@v1/a"
            },
            {
                "https://127.0.0.1/pkg:channel@preview/index.json",
                "https://127.0.0.1/pkg:channel@preview/index.json",
                "https://127.0.0.1/pkg:channel@preview/index.json"
            },
            {
                "https://127.0.0.1/a:b@c/d",
                "https://127.0.0.1/a:b@c/d",
                "https://127.0.0.1/a:b@c/d"
            },
            {
                "https://127.0.0.1/a%20b:c@d/q",
                "https://127.0.0.1/a%20b:*2e7d2c03a9507ae2@d/q",
                "https://127.0.0.1/a%20b:*2e7d2c03a9507ae2@d/q"
            },
            {
                "http://127.0.0.1/pkg/http://lib:1@v1/index.json",
                "http://127.0.0.1/pkg/http://lib:1@v1/index.json",
                "http://127.0.0.1/pkg/http://lib:1@v1/index.json"
            },
            {
                "https://127.0.0.1/redirect/http://localhost:80",
                "https://127.0.0.1/redirect/http://localhost:80",
                "https://127.0.0.1/redirect/http://localhost:80"
            },
            {
                "https://127.0.0.1/redirect/http://localhost/",
                "https://127.0.0.1/redirect/http://localhost/",
                "https://127.0.0.1/redirect/http://localhost/"
            },
            {
                "https://127.0.0.1/pkg http://AbCd:80/a",
                "https://127.0.0.1/pkg%20http://AbCd:80/a",
                "https://127.0.0.1/pkg%20http://AbCd:80/a"
            },
            {
                "https://127.0.0.1/p  https://EXAMPLE.invalid:443/path",
                "https://127.0.0.1/p%20%20https://EXAMPLE.invalid:443/path",
                "https://127.0.0.1/p%20%20https://EXAMPLE.invalid:443/path"
            },
            {
                "https://127.0.0.1/p%20https://user:PASS@127.0.0.1/b",
                "https://127.0.0.1/p%20https://127.0.0.1/b",
                "https://127.0.0.1/p%20https://127.0.0.1/b"
            },
            {
                "https://127.0.0.1/a failed b/c?sig=SECRET",
                "https://127.0.0.1/a%20failed%20b/c",
                "https://127.0.0.1/a%20failed%20b/c"
            },
            {
                "https:/user:PASS failed WORD@127.0.0.1/x",
                "https:/127.0.0.1/x",
                "https:/127.0.0.1/x"
            },
            {
                "https://127.0.0.1/p 123 a?sig=SECRET",
                "https://127.0.0.1/p%20123%20a",
                "https://127.0.0.1/p%20123%20a"
            },
            { "u:pass@intranet/a", "u:*d74ff0ee8da3b980@intranet/a", "intranet/a" },
            { "u:PaSs@localhost//a", "u:*7fe5c8bddc3f2042@localhost//a", "localhost//a" },
            { "u:abc123@localhost/a", "u:*6ca13d52ca70c883@localhost/a", "localhost/a" },
            {
                "file:///user:PASS@localhost/a?sig=SECRET",
                "file:///localhost/a",
                "file:///localhost/a"
            },
            {
                "https://127.0.0.1/a failed //user:PASS@127.0.0.1",
                "https://127.0.0.1/a%20failed%20//127.0.0.1",
                "https://127.0.0.1/a%20failed%20//127.0.0.1"
            },
            {
                "https://127.0.0.1/a failed user:PASS@127.0.0.1",
                "https://127.0.0.1/a%20failed%20*f690cae7c1865221@127.0.0.1",
                "https://127.0.0.1/a%20failed%20*f690cae7c1865221@127.0.0.1"
            },
            {
                "https://127.0.0.1/a //ACCESSKEY@localhost/a",
                "https://127.0.0.1/a%20//localhost/a",
                "https://127.0.0.1/a%20//localhost/a"
            },
            {
                "https://127.0.0.1/a failed u:Pass@localhost/a",
                "https://127.0.0.1/a%20failed%20u:*ebdf8cc00bc4d9ce@localhost/a",
                "https://127.0.0.1/a%20failed%20u:*ebdf8cc00bc4d9ce@localhost/a"
            },
            {
                "http://127.0.0.1/pkg:channel/v@localhost/index.json",
                "http://127.0.0.1/pkg:channel/v@localhost/index.json",
                "http://127.0.0.1/pkg:channel/v@localhost/index.json"
            },
            {
                "http://127.0.0.1/a%20http://lib:12@v1.net/path",
                "http://127.0.0.1/a%20http://*c63ec8b2409dc67b@v1.net/path",
                "http://127.0.0.1/a%20http://*c63ec8b2409dc67b@v1.net/path"
            },
            {
                "http://127.0.0.1/a%20http://lib:34@v1.net/path",
                "http://127.0.0.1/a%20http://*425c759418b52e89@v1.net/path",
                "http://127.0.0.1/a%20http://*425c759418b52e89@v1.net/path"
            },
            {
                "http://127.0.0.1/pkg/https://lib@v1/index.json",
                "http://127.0.0.1/pkg/https://lib@v1/index.json",
                "http://127.0.0.1/pkg/https://lib@v1/index.json"
            },
        };

    public static TheoryData<string, string, string> StructuredLocalPathCases =>
        new()
        {
            { "c:pkg@v1/index.json", "c:*e0ce1a7f3f76d7bf@v1/index.json", "v1/index.json" },
            { "C:pkg@v1/index.json", "C:*e0ce1a7f3f76d7bf@v1/index.json", "v1/index.json" },
            { "C:pkg@v1.2/index.json", "C:*e0ce1a7f3f76d7bf@v1.2/index.json", "v1.2/index.json" },
            { "C:dir@localhost//a b", "C:*2b64c6d9afd8a34e@localhost//a b", "localhost//a b" },
            { "C:Dir@localhost/path", "C:*9c09272bdf8456ce@localhost/path", "localhost/path" },
            { "c:pkg@foo.bar/path", "c:*e0ce1a7f3f76d7bf@foo.bar/path", "foo.bar/path" },
            { "c:pkg@localhost/path", "c:*e0ce1a7f3f76d7bf@localhost/path", "localhost/path" },
            { "c:PKG@foo.bar/index.json", "c:*45095df41e6342ca@foo.bar/index.json", "foo.bar/index.json" },
            { "c:pkg@123/path", "c:*e0ce1a7f3f76d7bf@123/path", "123/path" },
            { "c:PKG@localhost/path", "c:*45095df41e6342ca@localhost/path", "localhost/path" },
            { "d:pkg@foo.bar/path", "d:*e0ce1a7f3f76d7bf@foo.bar/path", "foo.bar/path" },
            { "D:PKG@123/path", "D:*45095df41e6342ca@123/path", "123/path" },
            { "C:first@v1/index.json", "C:*a7937b64b8caa58f@v1/index.json", "v1/index.json" },
            { "C:second@v1/index.json", "C:*16367aacb67a4a01@v1/index.json", "v1/index.json" },
            { "C:foo@v1/index.json", "C:*2c26b46b68ffc68f@v1/index.json", "v1/index.json" },
            { "C:bar@v1/index.json", "C:*fcde2b2edba56bf4@v1/index.json", "v1/index.json" },
            {
                "C:pkg@v1/a b#prod",
                "C:*e0ce1a7f3f76d7bf@v1/a b#*6754af9632a2745e",
                "v1/a b"
            },
            {
                "C:pkg@v1/a b#test",
                "C:*e0ce1a7f3f76d7bf@v1/a b#*9f86d081884c7d65",
                "v1/a b"
            },
            {
                "C:pkg@v1/a b#prod/index.json",
                "C:*e0ce1a7f3f76d7bf@v1/a b#prod/index.json",
                "v1/a b"
            },
            { "foo//a@v1.2/#pkg", "foo//a@v1.2/#pkg", "foo//a@v1.2/" },
        };

    public static IEnumerable<object[]> StructuredLocalPathAddressCases =>
        StructuredLocalPathCases.Select(row => new object[] { row[0], row[1] });

    [Theory]
    [MemberData(nameof(StructuredLocalPathCases))]
    public void StructuredAddressLocalPaths_Helpers(
        string input,
        string addressExpected,
        string urlExpected
    )
    {
        Assert.Equal(addressExpected, Urls.RedactAddress(input));
        Assert.Equal(urlExpected, Urls.RedactUrlAddress(input));
    }

    [Theory]
    [MemberData(nameof(StructuredLocalPathAddressCases))]
    public void StructuredAddressLocalPaths_ListSources(string input, string addressExpected)
    {
        using var fixture = new Fixture();
        WriteSourcesConfig(fixture, [SourceBlock("src", input)]);

        Assert.Equal(
            addressExpected,
            Urls.RedactAddress(Assert.Single(new SeikoClient().ListSources(fixture.Root)).Index)
        );
    }

    [Theory]
    [MemberData(nameof(StructuredLocalPathAddressCases))]
    public void StructuredAddressLocalPaths_CliList(string input, string addressExpected)
    {
        using var fixture = new Fixture();
        WriteSourcesConfig(fixture, [SourceBlock("src", input)]);
        var env = new Dictionary<string, string> { ["SEIKO_STORE"] = fixture.StoreDirectory };

        var cliList = Cli.Run(["source", "list", "--root", fixture.Root, "--json"], env);
        Assert.Equal(0, cliList.ExitCode);
        Assert.Equal(
            addressExpected,
            JsonNode.Parse(cliList.Stdout)!["data"]![0]!["index"]!.GetValue<string>()
        );
    }

    [Theory]
    [MemberData(nameof(StructuredLocalPathAddressCases))]
    public void StructuredAddressLocalPaths_CliStatus(string input, string addressExpected)
    {
        using var fixture = new Fixture();
        WriteSourcesConfig(fixture, [SourceBlock("src", input)]);
        var env = new Dictionary<string, string> { ["SEIKO_STORE"] = fixture.StoreDirectory };

        var cliStatus = Cli.Run(
            ["source", "status", "--root", fixture.Root, "--offline", "--json"],
            env
        );
        Assert.Equal(
            addressExpected,
            JsonNode.Parse(cliStatus.Stdout)!["data"]![0]!["locations"]![0]![
                "url"
            ]!.GetValue<string>()
        );
    }

    [Theory]
    [MemberData(nameof(StructuredAddressCases))]
    public void StructuredAddressHelpers_RedactIndexAddress(
        string index,
        string addressExpected,
        string _
    )
    {
        Assert.Equal(addressExpected, Urls.RedactAddress(index));
    }

    [Theory]
    [MemberData(nameof(StructuredAddressCases))]
    public void StructuredAddressHelpers_RedactUrlAddress(
        string index,
        string _,
        string urlExpected
    )
    {
        Assert.Equal(urlExpected, Urls.RedactUrlAddress(index));
    }

    [Theory]
    [MemberData(nameof(StructuredAddressCases))]
    public void StructuredAddressList_RedactsAddress(string index, string expected, string _)
    {
        using var fixture = new Fixture();
        WriteSourcesConfig(fixture, [SourceBlock("src", index)]);

        var listed = Assert.Single(new SeikoClient().ListSources(fixture.Root));
        Assert.Equal(expected, Urls.RedactAddress(listed.Index));
    }

    [Theory]
    [MemberData(nameof(StructuredAddressCases))]
    public void StructuredAddressStatus_RedactsLocationsAndProblems(
        string index,
        string expected,
        string _
    )
    {
        using var fixture = new Fixture();
        WriteSourcesConfig(fixture, [SourceBlock("src", index)]);

        var status = Assert.Single(
            new SeikoClient().SourceStatus(
                fixture.Root,
                offline: true,
                storeRoot: fixture.StoreDirectory
            )
        );
        var location = Assert.Single(status.Locations);
        Assert.Equal(expected, location.Url);
        var problems = string.Join("\n", status.Problems.Concat(location.Problems));
        AssertNoRedactedSecrets(problems, expected);
    }

    [Theory]
    [MemberData(nameof(StructuredAddressCases))]
    public void StructuredAddressCli_RedactsList(string index, string expected, string _)
    {
        using var fixture = new Fixture();
        WriteSourcesConfig(fixture, [SourceBlock("src", index)]);
        var env = new Dictionary<string, string> { ["SEIKO_STORE"] = fixture.StoreDirectory };

        var cliList = Cli.Run(["source", "list", "--root", fixture.Root, "--json"], env);
        Assert.Equal(0, cliList.ExitCode);
        Assert.Equal(
            expected,
            JsonNode.Parse(cliList.Stdout)!["data"]![0]!["index"]!.GetValue<string>()
        );
        var outputs = string.Join("\n", [cliList.Stdout, cliList.Stderr]);
        AssertNoRedactedSecrets(outputs, expected);
    }

    [Theory]
    [MemberData(nameof(StructuredAddressCases))]
    public void StructuredAddressCli_RedactsStatus(string index, string expected, string _)
    {
        using var fixture = new Fixture();
        WriteSourcesConfig(fixture, [SourceBlock("src", index)]);
        var env = new Dictionary<string, string> { ["SEIKO_STORE"] = fixture.StoreDirectory };

        var cliStatus = Cli.Run(
            ["source", "status", "--root", fixture.Root, "--offline", "--json"],
            env
        );
        Assert.Equal(
            expected,
            JsonNode.Parse(cliStatus.Stdout)!["data"]![0]!["locations"]![0]![
                "url"
            ]!.GetValue<string>()
        );
        var outputs = string.Join("\n", [cliStatus.Stdout, cliStatus.Stderr]);
        AssertNoRedactedSecrets(outputs, expected);
    }

    [Theory]
    [MemberData(nameof(StructuredAddressCases))]
    public void StructuredAddressMcp_RedactsList(string index, string expected, string _)
    {
        using var fixture = new Fixture();
        WriteSourcesConfig(fixture, [SourceBlock("src", index)]);
        var server = new Seiko.McpServer.SeikoMcpServer(
            fixture.Root,
            allowMutations: false,
            defaultStore: fixture.StoreDirectory
        );

        var mcpList = CallTool(server, "source_list", new JsonObject { ["root"] = fixture.Root });
        Assert.False(mcpList["isError"]!.GetValue<bool>());
        var mcpListed = JsonNode.Parse(ToolText(mcpList))!.AsArray().Single()!;
        Assert.Equal(expected, mcpListed["index"]!.GetValue<string>());
        AssertNoRedactedSecrets(ToolText(mcpList), expected);
    }

    [Theory]
    [MemberData(nameof(StructuredAddressCases))]
    public void StructuredAddressMcp_RedactsStatus(string index, string expected, string _)
    {
        using var fixture = new Fixture();
        WriteSourcesConfig(fixture, [SourceBlock("src", index)]);
        var server = new Seiko.McpServer.SeikoMcpServer(
            fixture.Root,
            allowMutations: false,
            defaultStore: fixture.StoreDirectory
        );

        var mcpStatus = CallTool(
            server,
            "source_status",
            new JsonObject { ["root"] = fixture.Root, ["offline"] = true }
        );
        Assert.False(mcpStatus["isError"]!.GetValue<bool>());
        var mcpStatusRow = JsonNode.Parse(ToolText(mcpStatus))!.AsArray().Single()!;
        Assert.Equal(expected, mcpStatusRow["locations"]![0]!["url"]!.GetValue<string>());
        AssertNoRedactedSecrets(ToolText(mcpStatus), expected);
    }

    [Theory]
    [MemberData(nameof(StructuredAddressCases))]
    public void StructuredAddressMcp_RedactsAudit(string index, string expected, string _)
    {
        using var fixture = new Fixture();
        WriteSourcesConfig(fixture, [SourceBlock("src", index)]);
        var audit = Path.Combine(fixture.Root, "audit.jsonl");
        var server = new Seiko.McpServer.SeikoMcpServer(
            fixture.Root,
            allowMutations: false,
            defaultStore: fixture.StoreDirectory,
            auditLog: audit
        );

        CallTool(server, "source_list", new JsonObject { ["root"] = fixture.Root });
        var auditText = File.ReadAllText(audit);
        AssertNoRedactedSecrets(auditText, expected);
        var audited = JsonNode.Parse(File.ReadAllLines(audit)[^1])!;
        Assert.Equal(expected, audited["result"]![0]!["index"]!.GetValue<string>());
    }

    private static void AssertNoRedactedSecrets(string output, string expected)
    {
        foreach (var secret in new[] { "PASS", "WORD", "ACCESSKEY" })
        {
            if (!expected.Contains(secret, StringComparison.Ordinal))
            {
                Assert.DoesNotContain(secret, output);
            }
        }

        Assert.DoesNotContain("SECRET", output);
        Assert.DoesNotContain("sig=SEC", output);
        Assert.DoesNotContain("key=SEC", output);
    }

    private static void AssertNoSubstringUnless(
        string output,
        string expected,
        params string[] values
    ) => AssertNoSubstringUnlessOccurrences(output, expected, 1, values);

    private static void AssertNoSubstringUnlessOccurrences(
        string output,
        string expected,
        int allowedExpectedOccurrences,
        params string[] values
    )
    {
        var residual = output;
        for (var count = 0; count < allowedExpectedOccurrences; count++)
        {
            var index = residual.IndexOf(expected, StringComparison.Ordinal);
            if (index < 0)
            {
                break;
            }

            residual = residual.Remove(index, expected.Length);
        }

        foreach (var value in values)
        {
            Assert.DoesNotContain(value, residual);
        }
    }

    private static void AssertJsonNoSubstringUnless(
        JsonNode? node,
        string expected,
        params string[] values
    ) => AssertJsonNoSubstringUnlessOccurrences(node, expected, 1, values);

    private static void AssertJsonNoSubstringUnlessOccurrences(
        JsonNode? node,
        string expected,
        int allowedExpectedOccurrences,
        params string[] values
    )
    {
        switch (node)
        {
            case JsonObject obj:
                foreach (var pair in obj)
                {
                    AssertNoSubstringUnlessOccurrences(
                        pair.Key,
                        expected,
                        allowedExpectedOccurrences,
                        values
                    );
                    AssertJsonNoSubstringUnlessOccurrences(
                        pair.Value,
                        expected,
                        allowedExpectedOccurrences,
                        values
                    );
                }
                break;
            case JsonArray array:
                foreach (var item in array)
                {
                    AssertJsonNoSubstringUnlessOccurrences(
                        item,
                        expected,
                        allowedExpectedOccurrences,
                        values
                    );
                }
                break;
            case JsonValue value when value.TryGetValue<string>(out var text):
                AssertNoSubstringUnlessOccurrences(
                    text,
                    expected,
                    allowedExpectedOccurrences,
                    values
                );
                break;
        }
    }

    public static TheoryData<string, string> TokenHostCases =>
        new()
        {
            { "https://user:PASS@127.0.0.1/a?sig=SECRET", "https://127.0.0.1/a" },
            { "user:PASS WORD@127.0.0.1/a?sig=SECRET", "127.0.0.1/a" },
            { "//user:PASS WORD@127.0.0.1/a?sig=SECRET", "//127.0.0.1/a" },
            { "https:/user:PASS?extra@127.0.0.1/a", "https:/127.0.0.1/a" },
            { "user:PASS#WORD@127.0.0.1/a", "127.0.0.1/a" },
            { "\\\\user:PASS@127.0.0.1\\a?sig=SECRET", "\\\\127.0.0.1\\a" },
            { "u:PASS@127.0.0.1/a", "127.0.0.1/a" },
            { "https:/ACCESSKEY@127.0.0.1/a?sig=SECRET", "https:/127.0.0.1/a" },
            { "//ACCESSKEY@127.0.0.1/a", "//127.0.0.1/a" },
            { "https:/user:PASS@WORD@127.0.0.1/a?sig=SECRET", "https:/127.0.0.1/a" },
            { "U:PASS@127.0.0.1/path", "127.0.0.1/path" },
            { "u:PASS@intranet/a", "intranet/a" },
            { "u:PASS@localhost//a", "localhost//a" },
            { "c:pkg@v1/index.json", "v1/index.json" },
            { "u:pass@intranet/a", "intranet/a" },
            { "u:abc123@localhost/a", "localhost/a" },
            { "file:///user:PASS@localhost/a?sig=SECRET", "file:///localhost/a" },
            { "c:PKG@foo.bar/index.json", "foo.bar/index.json" },
            { "c:pkg@123/path", "123/path" },
        };

    [Theory]
    [MemberData(nameof(TokenHostCases))]
    public void TokenHosts_RejectCredentialBearingValuesInConfigLoad(string host, string expected)
    {
        using var fixture = new Fixture();
        WriteSourcesConfig(fixture, [SourceBlock("src", "http://127.0.0.1/a", tokenHosts: [host])]);

        var error = Assert.Throws<SeikoException>(() => ConfigLoader.Load(fixture.Root));
        Assert.Equal("config", error.Code);
        Assert.Contains("invalid token host", error.Message);
        Assert.Contains(expected, error.Message);
        Assert.DoesNotContain("PASS", error.Message);
        Assert.DoesNotContain("WORD", error.Message);
        Assert.DoesNotContain("ACCESSKEY", error.Message);
        Assert.DoesNotContain("SECRET", error.Message);
    }

    [Theory]
    [MemberData(nameof(TokenHostCases))]
    public void TokenHosts_RejectCredentialBearingValuesInCli(string host, string expected)
    {
        using var fixture = new Fixture();
        WriteSourcesConfig(fixture, [SourceBlock("src", "http://127.0.0.1/a")]);
        var env = new Dictionary<string, string> { ["SEIKO_STORE"] = fixture.StoreDirectory };

        var cli = Cli.Run(
            [
                "source",
                "add",
                "t",
                "http://127.0.0.1/z",
                "--root",
                fixture.Root,
                "--token-host",
                host,
            ],
            env
        );
        Assert.NotEqual(0, cli.ExitCode);
        Assert.Contains(expected, cli.Stderr);
        Assert.DoesNotContain("PASS", cli.Stderr);
        Assert.DoesNotContain("WORD", cli.Stderr);
        Assert.DoesNotContain("ACCESSKEY", cli.Stderr);
        Assert.DoesNotContain("SECRET", cli.Stderr);
    }

    [Theory]
    [MemberData(nameof(TokenHostCases))]
    public void TokenHosts_RejectCredentialBearingValuesInMcp(string host, string expected)
    {
        using var fixture = new Fixture();
        WriteSourcesConfig(fixture, [SourceBlock("src", "http://127.0.0.1/a")]);
        var server = new Seiko.McpServer.SeikoMcpServer(
            fixture.Root,
            allowMutations: true,
            defaultStore: fixture.StoreDirectory
        );

        var result = CallTool(
            server,
            "source_add",
            new JsonObject
            {
                ["root"] = fixture.Root,
                ["id"] = "t2",
                ["index"] = "http://127.0.0.1/z",
                ["tokenHosts"] = new JsonArray(host),
            }
        );
        Assert.True(result["isError"]!.GetValue<bool>());
        var text = ToolText(result);
        Assert.Contains(expected, text);
        Assert.DoesNotContain("PASS", text);
        Assert.DoesNotContain("WORD", text);
        Assert.DoesNotContain("ACCESSKEY", text);
        Assert.DoesNotContain("SECRET", text);
    }

    [Theory]
    [MemberData(nameof(TokenHostCases))]
    public void TokenHosts_RejectCredentialBearingValuesInMcpAudit(string host, string expected)
    {
        using var fixture = new Fixture();
        WriteSourcesConfig(fixture, [SourceBlock("src", "http://127.0.0.1/a")]);
        var audit = Path.Combine(fixture.Root, "audit.jsonl");
        var server = new Seiko.McpServer.SeikoMcpServer(
            fixture.Root,
            allowMutations: true,
            defaultStore: fixture.StoreDirectory,
            auditLog: audit
        );

        CallTool(
            server,
            "source_add",
            new JsonObject
            {
                ["root"] = fixture.Root,
                ["id"] = "t2",
                ["index"] = "http://127.0.0.1/z",
                ["tokenHosts"] = new JsonArray(host),
            }
        );
        var entry = JsonNode.Parse(File.ReadAllLines(audit)[^1])!;
        Assert.Equal(expected, entry["arguments"]!["tokenHosts"]![0]!.GetValue<string>());
        var auditText = File.ReadAllText(audit);
        Assert.DoesNotContain("PASS", auditText);
        Assert.DoesNotContain("WORD", auditText);
        Assert.DoesNotContain("ACCESSKEY", auditText);
        Assert.DoesNotContain("SECRET", auditText);
    }

    [Fact]
    public void TokenHosts_ValidHostVisibleAcrossCliAndMcpSources()
    {
        using var fixture = new Fixture();
        WriteSourcesConfig(
            fixture,
            [SourceBlock("src", "http://127.0.0.1/a", tokenHosts: ["cdn.example.invalid"])]
        );

        var listed = Assert.Single(new SeikoClient().ListSources(fixture.Root));
        Assert.Equal(["cdn.example.invalid"], listed.TokenHosts);
        var env = new Dictionary<string, string> { ["SEIKO_STORE"] = fixture.StoreDirectory };
        var cli = Cli.Run(["source", "list", "--root", fixture.Root, "--json"], env);
        Assert.Equal(0, cli.ExitCode);
        Assert.Equal(
            "cdn.example.invalid",
            JsonNode.Parse(cli.Stdout)!["data"]![0]!["tokenHosts"]![0]!.GetValue<string>()
        );
        var human = Cli.Run(["source", "list", "--root", fixture.Root], env);
        Assert.Equal(0, human.ExitCode);
        Assert.Contains("cdn.example.invalid", human.Stdout);

        var audit = Path.Combine(fixture.Root, "audit.jsonl");
        var server = new Seiko.McpServer.SeikoMcpServer(
            fixture.Root,
            allowMutations: false,
            defaultStore: fixture.StoreDirectory,
            auditLog: audit
        );
        var result = CallTool(server, "source_list", new JsonObject { ["root"] = fixture.Root });
        Assert.False(result["isError"]!.GetValue<bool>());
        var row = JsonNode.Parse(ToolText(result))!.AsArray().Single()!;
        Assert.Equal("cdn.example.invalid", row["tokenHosts"]![0]!.GetValue<string>());
        Assert.DoesNotContain("PASS", File.ReadAllText(audit));
    }

    [Theory]
    [InlineData("array-tail-add", new[] { "x", "f", "added" })]
    [InlineData("array-front-add", new[] { "f", "x", "added" })]
    [InlineData("array-middle-add", new[] { "x", "f", "y", "added" })]
    [InlineData("object-add", new[] { "x", "f", "added" })]
    [InlineData("array-tail-remove", new[] { "x", "f" })]
    [InlineData("object-remove", new[] { "x", "f" })]
    public void SourceOperations_PreserveUnmaterializedOptionalEntries(
        string scenario,
        string[] expectedOrder
    )
    {
        using var fixture = new Fixture();
        var path = Path.Combine(fixture.Root, "seiko.conf");
        var config = scenario switch
        {
            "array-tail-add" => """
                schemaVersion = 2
                sources = [
                  { id = x, index = x },
                  ${?future}
                ]
                sei = []
                """,
            "array-front-add" => """
                schemaVersion = 2
                sources = [
                  ${?future},
                  { id = x, index = x }
                ]
                sei = []
                """,
            "array-middle-add" => """
                schemaVersion = 2
                sources = [
                  { id = x, index = x },
                  ${?future},
                  { id = y, index = y }
                ]
                sei = []
                """,
            "object-add" => """
                schemaVersion = 2
                sources = {
                  one = { id = x, index = x }
                  two = ${?future}
                }
                sei = []
                """,
            "array-tail-remove" => """
                schemaVersion = 2
                sources = [
                  { id = x, index = x },
                  { id = y, index = y },
                  ${?future}
                ]
                sei = []
                """,
            _ => """
                schemaVersion = 2
                sources = {
                  one = { id = x, index = x }
                  two = { id = y, index = y }
                  three = ${?future}
                }
                sei = []
                """,
        };
        File.WriteAllText(path, config);
        var client = new SeikoClient();

        if (scenario.EndsWith("-add", StringComparison.Ordinal))
        {
            client.SourceAdd(fixture.Root, "added", "http://127.0.0.1/y");
        }
        else
        {
            client.SourceRemove(fixture.Root, "y");
        }

        var text = File.ReadAllText(path);
        Assert.Contains("${?future}", text);
        File.AppendAllText(path, "\nfuture = { id = f, index = f }\n");

        var reloaded = client.ListSources(fixture.Root);
        Assert.Equal(expectedOrder, reloaded.Select(source => source.Id).ToArray());
    }

    [Fact]
    public void SourceAdd_PreservesMixedCaseContainerFutureReferences()
    {
        using var fixture = new Fixture();
        var variable = "SK_FUTURE_REF_" + Guid.NewGuid().ToString("N");
        Environment.SetEnvironmentVariable(variable, null);
        try
        {
            var path = Path.Combine(fixture.Root, "seiko.conf");
            File.WriteAllText(
                path,
                $$"""
                schemaVersion = 2
                sources = {
                  one = { id = x, index = x }
                }
                Sources = {
                  two = {
                    id = y
                    index = y
                    version = ${?{{variable}}}
                  }
                }
                sei = [
                  { name = p, version = ${?Sources.two.version} }
                ]
                """
            );

            new SeikoClient().SourceAdd(fixture.Root, "added", "http://127.0.0.1/y");
            Environment.SetEnvironmentVariable(variable, "1.2");
            var config = ConfigLoader.Load(fixture.Root);

            Assert.Equal(["x", "y", "added"], config.Sources.Select(source => source.Id).ToArray());
            Assert.Equal("1.2", Assert.Single(config.Sei).Version);
            Assert.Contains("Sources = {", File.ReadAllText(path));
        }
        finally
        {
            Environment.SetEnvironmentVariable(variable, null);
        }
    }

    [Fact]
    public void SourceAdd_PreservesMixedShapeContainerFutureReferences()
    {
        using var fixture = new Fixture();
        var variable = "SK_MIXED_SHAPE_REF_" + Guid.NewGuid().ToString("N");
        Environment.SetEnvironmentVariable(variable, null);
        try
        {
            var path = Path.Combine(fixture.Root, "seiko.conf");
            File.WriteAllText(
                path,
                $$"""
                schemaVersion = 2
                sources = [
                  { id = x, index = x }
                ]
                Sources = {
                  two = {
                    id = y
                    index = y
                    version = ${?{{variable}}}
                  }
                }
                sei = [{ name = p, version = ${?Sources.two.version} }]
                """
            );

            Environment.SetEnvironmentVariable(variable, "1.2");
            Assert.Equal("1.2", Assert.Single(ConfigLoader.Load(fixture.Root).Sei).Version);
            Environment.SetEnvironmentVariable(variable, null);

            new SeikoClient().SourceAdd(fixture.Root, "added", "http://127.0.0.1/y");
            Environment.SetEnvironmentVariable(variable, "1.2");
            var config = ConfigLoader.Load(fixture.Root);

            Assert.Equal(["x", "y", "added"], config.Sources.Select(source => source.Id).ToArray());
            Assert.Equal("1.2", Assert.Single(config.Sei).Version);
            Assert.Contains("Sources = {", File.ReadAllText(path));
        }
        finally
        {
            Environment.SetEnvironmentVariable(variable, null);
        }
    }

    [Fact]
    public void SourceAdd_ReportsReasonWhenTopLevelFieldChanges()
    {
        using var fixture = new Fixture();
        var path = Path.Combine(fixture.Root, "seiko.conf");
        File.WriteAllText(
            path,
            """
            schemaVersion = 2
            sources = [{ id = x, index = x }]
            meta = ${sources}
            sei = []
            """
        );
        var before = File.ReadAllBytes(path);

        var error = Assert.Throws<SeikoException>(() =>
            new SeikoClient().SourceAdd(fixture.Root, "added", "http://127.0.0.1/y")
        );

        Assert.Equal("config", error.Code);
        Assert.Contains("cannot safely edit sources", error.Message);
        Assert.Contains("top-level field 'meta'", error.Message);
        Assert.Equal(before, File.ReadAllBytes(path));
    }

    [Fact]
    public void SourceAdd_ReportsReasonForMultipleReferencedSourceContainers()
    {
        using var fixture = new Fixture();
        var path = Path.Combine(fixture.Root, "seiko.conf");
        File.WriteAllText(
            path,
            """
            schemaVersion = 2
            sources = { one = { id = x, index = x } }
            Sources = { two = { id = y, index = y } }
            a = ${?sources.one.id}
            b = ${?Sources.two.id}
            sei = []
            """
        );
        var before = File.ReadAllBytes(path);

        var error = Assert.Throws<SeikoException>(() =>
            new SeikoClient().SourceAdd(fixture.Root, "added", "http://127.0.0.1/y")
        );

        Assert.Equal("config", error.Code);
        Assert.Contains("cannot safely edit sources", error.Message);
        Assert.Contains("multiple source containers", error.Message);
        Assert.Equal(before, File.ReadAllBytes(path));
    }

    [Fact]
    public void SourceRemove_KeepsTrailingCommentOnConcatenatedObjectExpression()
    {
        using var fixture = new Fixture();
        var path = Path.Combine(fixture.Root, "seiko.conf");
        File.WriteAllText(
            path,
            """
            schemaVersion = 2
            base = {
              one = { id = x, index = x }
            }
            sources = ${base} {
              two = { id = y, index = y }
              # tail
            }
            sei = []
            """
        );

        new SeikoClient().SourceRemove(fixture.Root, "y");

        var text = File.ReadAllText(path);
        Assert.Contains("# tail", text);
        Assert.Contains("${base}", text);
        File.WriteAllText(
            path,
            ReplaceFirst(text, "one = { id = x, index = x }", "one = { id = x, index = changed }")
        );
        var remaining = Assert.Single(ConfigLoader.Load(fixture.Root).Sources);
        Assert.Equal("x", remaining.Id);
        Assert.Equal("changed", remaining.Index);
    }

    [Fact]
    public void SourceAdd_PreservesFutureReferenceAfterCommentAndUnrelatedStrings()
    {
        using var fixture = new Fixture();
        var variable = "SK_COMMENT_REF_" + Guid.NewGuid().ToString("N");
        Environment.SetEnvironmentVariable(variable, null);
        try
        {
            var path = Path.Combine(fixture.Root, "seiko.conf");
            File.WriteAllText(
                path,
                $$"""
                schemaVersion = 2
                sources = {
                  one = { id = x, index = x }
                }
                Sources = {
                  two = {
                    id = y
                    index = y
                    version = ${?{{variable}}}
                  }
                }
                # ${unclosed
                note = "${sources.one} ${Sources.two}"
                sei = [{ name = p, version = ${?Sources.two.version} }]
                """
            );

            new SeikoClient().SourceAdd(fixture.Root, "added", "http://127.0.0.1/y");
            Environment.SetEnvironmentVariable(variable, "1.2");
            var config = ConfigLoader.Load(fixture.Root);

            Assert.Equal(["x", "y", "added"], config.Sources.Select(source => source.Id).ToArray());
            Assert.Equal("1.2", Assert.Single(config.Sei).Version);
            Assert.Contains("\"${sources.one} ${Sources.two}\"", File.ReadAllText(path));
        }
        finally
        {
            Environment.SetEnvironmentVariable(variable, null);
        }
    }

    [Fact]
    public void SourceAdd_DoesNotMakePreviouslyUnreachableReferenceReachable()
    {
        using var fixture = new Fixture();
        var variable = "SK_UNREACHABLE_REF_" + Guid.NewGuid().ToString("N");
        Environment.SetEnvironmentVariable(variable, null);
        try
        {
            var path = Path.Combine(fixture.Root, "seiko.conf");
            File.WriteAllText(
                path,
                $$"""
                schemaVersion = 2
                sources = {
                  one = {
                    id = x
                    index = x
                    version = ${?{{variable}}}
                  }
                }
                Sources = {
                  two = { id = y, index = y }
                }
                sei = [{ name = p, version = ${?Sources.one.version} }]
                """
            );

            Assert.Null(Assert.Single(ConfigLoader.Load(fixture.Root).Sei).Version);
            new SeikoClient().SourceAdd(fixture.Root, "added", "http://127.0.0.1/y");
            Environment.SetEnvironmentVariable(variable, "1.2");
            var config = ConfigLoader.Load(fixture.Root);

            Assert.Equal(["x", "y", "added"], config.Sources.Select(source => source.Id).ToArray());
            Assert.Null(Assert.Single(config.Sei).Version);
        }
        finally
        {
            Environment.SetEnvironmentVariable(variable, null);
        }
    }

    [Theory]
    [InlineData(true, new[] { "f", "x", "y" })]
    [InlineData(false, new[] { "x", "f", "y" })]
    public void SourceAdd_RejectsMixedOptionalCollectionAtomically(
        bool optionalFirst,
        string[] futureOrder
    )
    {
        using var fixture = new Fixture();
        var path = Path.Combine(fixture.Root, "seiko.conf");
        var original = optionalFirst
            ? """
                schemaVersion = 2
                sources = ${?future} [{ id = x, index = x }]
                Sources = { two = { id = y, index = y } }
                sei = []
                """
            : """
                schemaVersion = 2
                sources = [{ id = x, index = x }] ${?future}
                Sources = { two = { id = y, index = y } }
                sei = []
                """;
        File.WriteAllText(path, original, new UTF8Encoding(true));
        var before = File.ReadAllBytes(path);

        var error = Assert.Throws<SeikoException>(() =>
            new SeikoClient().SourceAdd(fixture.Root, "added", "http://127.0.0.1/y")
        );

        Assert.Equal("config", error.Code);
        Assert.Contains("cannot safely edit sources", error.Message);
        Assert.DoesNotContain("Index must be within", error.Message);
        Assert.Equal(before, File.ReadAllBytes(path));
        File.WriteAllText(
            path,
            ReplaceFirst(original, "sources = ", "future = [{ id = f, index = f }]\nsources = ")
        );
        Assert.Equal(
            futureOrder,
            new SeikoClient().ListSources(fixture.Root).Select(source => source.Id).ToArray()
        );
    }

    private static string ReplaceFirst(string text, string oldValue, string newValue)
    {
        var index = text.IndexOf(oldValue, StringComparison.Ordinal);
        Assert.True(index >= 0, $"'{oldValue}' was not found");
        return text[..index] + newValue + text[(index + oldValue.Length)..];
    }

    private static string MixedWholeObjectConfig(string layout, string baseIndex) =>
        $$"""
        schemaVersion = 2
        base = {
          one = { id = x, index = {{baseIndex}} }
        }
        sources = ${base}
        {{(layout == "dotted"
            ? "Sources.two.id = y\nSources.two.index = y"
            : "Sources = { two = { id = y, index = y } }")}}
        sei = []
        """;

    [Theory]
    [InlineData("literal")]
    [InlineData("dotted")]
    public void SourceAdd_PreservesMixedWholeObjectExpression(string layout)
    {
        using var fixture = new Fixture();
        var path = Path.Combine(fixture.Root, "seiko.conf");
        File.WriteAllText(path, MixedWholeObjectConfig(layout, "x"));

        new SeikoClient().SourceAdd(fixture.Root, "zed", "http://127.0.0.1/zed");

        var addedText = File.ReadAllText(path);
        Assert.Contains("${base}", addedText);
        Assert.Equal(
            ["x", "y", "zed"],
            new SeikoClient().ListSources(fixture.Root).Select(source => source.Id).ToArray()
        );

        File.WriteAllText(
            path,
            ReplaceFirst(
                addedText,
                "one = { id = x, index = x }",
                "one = { id = x, index = changed }"
            )
        );
        Assert.Equal(
            "changed",
            new SeikoClient().ListSources(fixture.Root).Single(source => source.Id == "x").Index
        );
    }

    [Theory]
    [InlineData("literal")]
    [InlineData("dotted")]
    public void SourceRemove_PreservesMixedWholeObjectExpression(string layout)
    {
        using var fixture = new Fixture();
        var path = Path.Combine(fixture.Root, "seiko.conf");
        File.WriteAllText(path, MixedWholeObjectConfig(layout, "x"));

        new SeikoClient().SourceRemove(fixture.Root, "y");

        var removedText = File.ReadAllText(path);
        Assert.Contains("${base}", removedText);
        Assert.Equal(
            ["x"],
            new SeikoClient().ListSources(fixture.Root).Select(source => source.Id).ToArray()
        );

        File.WriteAllText(
            path,
            ReplaceFirst(
                removedText,
                "one = { id = x, index = x }",
                "one = { id = x, index = changed }"
            )
        );
        Assert.Equal(
            "changed",
            new SeikoClient().ListSources(fixture.Root).Single(source => source.Id == "x").Index
        );
    }

    [Theory]
    [InlineData("add")]
    [InlineData("remove")]
    public void SourceOperations_PreserveMixedWholeArrayExpression(string operation)
    {
        using var fixture = new Fixture();
        var path = Path.Combine(fixture.Root, "seiko.conf");
        var original = """
            schemaVersion = 2
            base = [
              { id = x, index = x }
            ]
            sources = ${base}
            Sources = { two = { id = y, index = y } }
            sei = []
            """;
        File.WriteAllText(path, original);

        if (operation == "add")
        {
            new SeikoClient().SourceAdd(fixture.Root, "zed", "http://127.0.0.1/zed");
        }
        else
        {
            new SeikoClient().SourceRemove(fixture.Root, "y");
        }

        var text = File.ReadAllText(path);
        Assert.Contains("${base}", text);
        var ids = new SeikoClient().ListSources(fixture.Root).Select(source => source.Id);
        Assert.Equal(operation == "add" ? ["x", "y", "zed"] : ["x"], ids.ToArray());

        File.WriteAllText(
            path,
            ReplaceFirst(text, "{ id = x, index = x }", "{ id = x, index = changed }")
        );
        Assert.Equal(
            "changed",
            new SeikoClient().ListSources(fixture.Root).Single(source => source.Id == "x").Index
        );
    }

    [Fact]
    public void SourceRemove_PreservesHiddenOptionalMemberOfWholeObjectExpression()
    {
        using var fixture = new Fixture();
        var path = Path.Combine(fixture.Root, "seiko.conf");
        File.WriteAllText(
            path,
            """
            schemaVersion = 2
            base = {
              one = { id = x, index = x }
              two = { id = y, index = y }
              future = ${?futureSource}
            }
            sources = ${base}
            sei = []
            """
        );

        new SeikoClient().SourceRemove(fixture.Root, "x");

        var text = File.ReadAllText(path);
        Assert.Contains("${base}", text);
        Assert.Equal(
            ["y"],
            new SeikoClient().ListSources(fixture.Root).Select(source => source.Id).ToArray()
        );
        File.AppendAllText(path, "\nfutureSource = { id = z, index = z }\n");
        var reloaded = new SeikoClient().ListSources(fixture.Root);
        Assert.Equal(["z", "y"], reloaded.Select(source => source.Id).ToArray());
    }

    [Fact]
    public void SourceRemove_RejectsWholeArraySubstitutionAtomically()
    {
        using var fixture = new Fixture();
        var path = Path.Combine(fixture.Root, "seiko.conf");
        var original = """
            schemaVersion = 2
            base = [
              { id = x, index = x }
              { id = y, index = y }
            ]
            sources = ${base}
            sei = []
            """;
        File.WriteAllText(path, original, new UTF8Encoding(true));
        var before = File.ReadAllBytes(path);

        var error = Assert.Throws<SeikoException>(() =>
            new SeikoClient().SourceRemove(fixture.Root, "y")
        );

        Assert.Equal("config", error.Code);
        Assert.Contains("defined by a referenced expression", error.Message);
        Assert.Equal(before, File.ReadAllBytes(path));
        File.WriteAllText(
            path,
            ReplaceFirst(original, "{ id = x, index = x }", "{ id = x, index = changed }")
        );
        Assert.Equal(
            "changed",
            new SeikoClient().ListSources(fixture.Root).Single(source => source.Id == "x").Index
        );
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void SourceAdd_ReportsClearReasonForEvaluatedTrailingCollectionExpressions(bool optional)
    {
        using var fixture = new Fixture();
        var path = Path.Combine(fixture.Root, "seiko.conf");
        var original = optional
            ? """
                schemaVersion = 2
                future = [{ id = f, index = f }]
                sources = [
                  { id = x, index = x }
                ] ${?future}
                sei = []
                """
            : """
                schemaVersion = 2
                base = [{ id = x, index = x }]
                sources = [{ id = y, index = y }] ${base}
                sei = []
                """;
        File.WriteAllText(path, original, new UTF8Encoding(true));
        var before = File.ReadAllBytes(path);

        var error = Assert.Throws<SeikoException>(() =>
            new SeikoClient().SourceAdd(fixture.Root, "added", "http://127.0.0.1/y")
        );

        Assert.Equal("config", error.Code);
        Assert.Contains("cannot safely edit sources", error.Message);
        Assert.Contains(
            optional ? "trailing optional" : "trailing collection expression",
            error.Message
        );
        Assert.DoesNotContain("Index must be within", error.Message);
        Assert.Equal(before, File.ReadAllBytes(path));
    }

    [Fact]
    public void SourceAdd_PreservesEvaluatedOptionalCollectionAtFront()
    {
        using var fixture = new Fixture();
        var path = Path.Combine(fixture.Root, "seiko.conf");
        File.WriteAllText(
            path,
            """
            schemaVersion = 2
            future = [{ id = f, index = f }]
            sources = ${?future} [{ id = x, index = x }]
            sei = []
            """
        );

        new SeikoClient().SourceAdd(fixture.Root, "added", "http://127.0.0.1/y");

        Assert.Equal(
            ["f", "x", "added"],
            new SeikoClient().ListSources(fixture.Root).Select(source => source.Id).ToArray()
        );
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void SourceAdd_HandlesDeepOptionalReferenceReachability(bool reachableBefore)
    {
        using var fixture = new Fixture();
        var variable = "SK_DEEP_REF_" + Guid.NewGuid().ToString("N");
        Environment.SetEnvironmentVariable(variable, null);
        try
        {
            var path = Path.Combine(fixture.Root, "seiko.conf");
            var pathSegments = string.Join(".", Enumerable.Repeat("v", 18));
            var node = $"version = ${{?{variable}}}";
            for (var i = 0; i < 18; i++)
            {
                node = $"v = {{ {node} }}";
            }

            var reference = reachableBefore ? "sources" : "Sources";
            var config = reachableBefore
                ? $$"""
                    schemaVersion = 2
                    sources = {
                      one = {
                        id = x
                        index = x
                        {{node}}
                      }
                    }
                    sei = [{ name = p, version = ${?sources.one.{{pathSegments}}.version} }]
                    """
                : $$"""
                    schemaVersion = 2
                    sources = {
                      one = {
                        id = x
                        index = x
                        {{node}}
                      }
                    }
                    Sources = {
                      two = { id = y, index = y }
                    }
                    sei = [{ name = p, version = ${?Sources.one.{{pathSegments}}.version} }]
                    """;
            File.WriteAllText(path, config);
            Assert.Null(Assert.Single(ConfigLoader.Load(fixture.Root).Sei).Version);

            new SeikoClient().SourceAdd(fixture.Root, "added", "http://127.0.0.1/y");
            Environment.SetEnvironmentVariable(variable, "1.2");
            var loaded = ConfigLoader.Load(fixture.Root);

            Assert.Equal(reachableBefore ? "1.2" : null, Assert.Single(loaded.Sei).Version);
            Assert.Equal(
                reachableBefore ? ["x", "added"] : ["x", "y", "added"],
                loaded.Sources.Select(source => source.Id).ToArray()
            );
        }
        finally
        {
            Environment.SetEnvironmentVariable(variable, null);
        }
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void SourceAdd_PreservesOptionalCollectionExpressions(bool optionalFirst)
    {
        using var fixture = new Fixture();
        var path = Path.Combine(fixture.Root, "seiko.conf");
        var sources = optionalFirst
            ? "sources = ${?future} [{ id = x, index = x }]"
            : "sources = [{ id = x, index = x }] ${?future}";
        File.WriteAllText(
            path,
            $$"""
            schemaVersion = 2
            {{sources}}
            sei = []
            """
        );
        var client = new SeikoClient();

        client.SourceAdd(fixture.Root, "added", "http://127.0.0.1/y");
        Assert.Contains("${?future}", File.ReadAllText(path));
        Assert.Equal(
            ["x", "added"],
            client.ListSources(fixture.Root).Select(source => source.Id).ToArray()
        );

        File.AppendAllText(path, "\nfuture = [{ id = f, index = f }]\n");
        var reloaded = client.ListSources(fixture.Root);
        Assert.Equal(
            optionalFirst ? ["f", "x", "added"] : ["x", "added", "f"],
            reloaded.Select(source => source.Id).ToArray()
        );
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void SourceRemove_PreservesOptionalCollectionExpressions(bool optionalFirst)
    {
        using var fixture = new Fixture();
        var path = Path.Combine(fixture.Root, "seiko.conf");
        var sources = optionalFirst
            ? "sources = ${?future} [{ id = x, index = x }, { id = y, index = y }]"
            : "sources = [{ id = x, index = x }, { id = y, index = y }] ${?future}";
        File.WriteAllText(
            path,
            $$"""
            schemaVersion = 2
            {{sources}}
            sei = []
            """
        );
        var client = new SeikoClient();

        client.SourceRemove(fixture.Root, "x");
        Assert.Contains("${?future}", File.ReadAllText(path));
        Assert.Equal(["y"], client.ListSources(fixture.Root).Select(source => source.Id).ToArray());

        File.AppendAllText(path, "\nfuture = [{ id = f, index = f }]\n");
        Assert.Equal(
            optionalFirst ? ["f", "y"] : ["y", "f"],
            client.ListSources(fixture.Root).Select(source => source.Id).ToArray()
        );
    }

    [Fact]
    public void SourceAdd_IgnoresSourceReferencesInCommentsAndPlainStrings()
    {
        using var fixture = new Fixture();
        var path = Path.Combine(fixture.Root, "seiko.conf");
        File.WriteAllText(
            path,
            """
            schemaVersion = 2
            sources = { one = { id = x, index = x } }
            Sources = { two = { id = y, index = y } }
            # ${Sources.two} ${sources.one}
            note = "${sources.one} ${Sources.two}"
            sei = []
            """
        );

        new SeikoClient().SourceAdd(fixture.Root, "added", "http://127.0.0.1/y");

        Assert.Equal(
            ["x", "y", "added"],
            new SeikoClient().ListSources(fixture.Root).Select(source => source.Id).ToArray()
        );
    }

    private static void AssertSameSources(
        IReadOnlyList<SourceConfig> expected,
        IReadOnlyList<SourceConfig> actual
    )
    {
        Assert.Equal(
            expected.Select(source => source.Id).ToArray(),
            actual.Select(source => source.Id).ToArray()
        );
        for (var i = 0; i < expected.Count; i++)
        {
            Assert.Equal(expected[i].Index, actual[i].Index);
            Assert.Equal(expected[i].Mirrors, actual[i].Mirrors);
            Assert.Equal(expected[i].TokenHosts, actual[i].TokenHosts);
        }
    }

    private static int CountTopLevelFields(string text, string name) =>
        ParseHocon(text)
            .AsEnumerable()
            .Count(pair => string.Equals(pair.Key, name, StringComparison.OrdinalIgnoreCase));

    private static HoconRoot ParseHocon(string text) => HoconParser.Parse(text, null);

    private static HoconValue? TopLevelHocon(HoconRoot root, string name)
    {
        HoconValue? found = null;
        foreach (var pair in root.AsEnumerable())
        {
            if (string.Equals(pair.Key, name, StringComparison.OrdinalIgnoreCase))
            {
                found = pair.Value.Value;
            }
        }

        return found;
    }

    private static HoconValue? FieldHocon(HoconObject source, string name)
    {
        HoconValue? found = null;
        foreach (var pair in source)
        {
            if (string.Equals(pair.Key, name, StringComparison.OrdinalIgnoreCase))
            {
                found = pair.Value.Value;
            }
        }

        return found;
    }

    private static HoconObject AssertEffectiveSourceObject(string text, string sourceId)
    {
        var roots = ParseHocon(text)
            .AsEnumerable()
            .Where(pair =>
                string.Equals(pair.Key, "sources", StringComparison.OrdinalIgnoreCase)
            )
            .Select(pair => pair.Value.Value)
            .ToList();
        Assert.NotEmpty(roots);
        HoconObject? found = null;
        foreach (var sources in roots)
        {
            if (sources.TryGetArray(out var items))
            {
                foreach (var item in items)
                {
                    if (
                        item.TryGetObject(out var candidate)
                        && FieldHocon(candidate, "id") is { } idValue
                        && idValue.TryGetString(out var id)
                        && string.Equals(id, sourceId, StringComparison.Ordinal)
                    )
                    {
                        found = candidate;
                    }
                }
            }
            else if (sources.TryGetObject(out var entries))
            {
                foreach (var pair in entries)
                {
                    if (
                        pair.Value.Value.TryGetObject(out var candidate)
                        && FieldHocon(candidate, "id") is { } idValue
                        && idValue.TryGetString(out var id)
                        && string.Equals(id, sourceId, StringComparison.Ordinal)
                    )
                    {
                        found = candidate;
                    }
                }
            }
        }

        Assert.NotNull(found);
        return found!;
    }

    private static string AssertEffectiveSourceField(string text, string sourceId, string field)
    {
        var value = FieldHocon(AssertEffectiveSourceObject(text, sourceId), field);
        Assert.NotNull(value);
        Assert.True(value!.TryGetString(out var result));
        return result ?? "";
    }

    [Fact]
    public void SourceAdd_RejectsReservedOriginIdWithoutWriting()
    {
        using var fixture = new Fixture();
        fixture.WriteConfig("win-x64");
        var before = File.ReadAllText(Path.Combine(fixture.Root, "seiko.conf"));

        var error = Assert.Throws<SeikoException>(() =>
            new SeikoClient().SourceAdd(
                fixture.Root,
                "origin",
                "http://127.0.0.1/b",
                mirrors: ["http://127.0.0.1/c", "http://127.0.0.1/d"]
            )
        );

        Assert.Equal("source", error.Code);
        Assert.NotNull(error.Hint);
        Assert.Contains("rename", error.Hint, StringComparison.OrdinalIgnoreCase);
        Assert.Equal("hint.origin-reserved", error.HintKey);
        Assert.Contains("origin", error.Message);
        Assert.Contains("reserved", error.Message);
        Assert.Equal(before, File.ReadAllText(Path.Combine(fixture.Root, "seiko.conf")));
        Assert.Single(ConfigLoader.Load(fixture.Root).Sources);
    }

    [Fact]
    public void Cli_ReportsSourceErrorAndRenameHintForReservedOriginSourceId()
    {
        using var fixture = new Fixture();
        File.WriteAllText(
            Path.Combine(fixture.Root, "seiko.conf"),
            """
            schemaVersion = 2
            sources = [ { id = "origin", index = "https://example.invalid/index.json" } ]
            sei = []
            """
        );
        var env = new Dictionary<string, string> { ["SEIKO_STORE"] = fixture.StoreDirectory };

        var json = Cli.Run(["source", "list", "--root", fixture.Root, "--json"], env);
        Assert.NotEqual(0, json.ExitCode);
        var error = JsonNode.Parse(json.Stdout)!.AsObject()["error"]!.AsObject();
        Assert.Equal("source", error["code"]!.GetValue<string>());
        Assert.Contains(
            "rename",
            error["hint"]!.GetValue<string>(),
            StringComparison.OrdinalIgnoreCase
        );

        var human = Cli.Run(["source", "list", "--root", fixture.Root], env);
        Assert.NotEqual(0, human.ExitCode);
        Assert.Contains("rename the source", human.Stderr);
    }

    [Fact]
    public void SourceAdd_RedactsProtocolRelativeMirrorInValidationError()
    {
        using var fixture = new Fixture();
        fixture.WriteConfig("win-x64");

        var error = Assert.Throws<SeikoException>(() =>
            new SeikoClient().SourceAdd(
                fixture.Root,
                "remote",
                "http://127.0.0.1/b",
                mirrors: ["//user:pass@127.0.0.1/m?key=SECRET"]
            )
        );

        Assert.Equal("config", error.Code);
        Assert.DoesNotContain("user:pass", error.Message);
        Assert.DoesNotContain("key=SECRET", error.Message);
        Assert.Contains("//127.0.0.1/m", error.Message);
    }

    [Theory]
    [InlineData("mirror/index.json", "mirror/index.json")]
    [InlineData("http:///index.json", "http:///index.json")]
    [InlineData("https://mirror.example/index.json#frag", "https://mirror.example/index.json")]
    [InlineData(
        "https://mirror.example/index.json?q=SECRET#frag",
        "https://mirror.example/index.json"
    )]
    public void Config_RejectsEachInvalidMirrorBoundaryWithRedactedAddress(
        string mirror,
        string redacted
    )
    {
        using var fixture = new Fixture();
        WriteSourcesConfig(fixture, [SourceBlock("src", "http://127.0.0.1/a", [mirror])]);

        var error = Assert.Throws<SeikoException>(() => ConfigLoader.Load(fixture.Root));

        Assert.Equal("config", error.Code);
        Assert.Contains("invalid mirror", error.Message);
        Assert.Contains(redacted, error.Message);
        Assert.DoesNotContain("user:pass", error.Message);
        Assert.DoesNotContain("SECRET", error.Message);
        Assert.DoesNotContain("#frag", error.Message);
    }

    [Fact]
    public void Config_AcceptsMirrorAtAndQueryCharactersOutsideUserinfo()
    {
        using var fixture = new Fixture();
        const string Mirror = "https://mirror.example/archive/@tag/index.json?owner=me@example.com";
        WriteSourcesConfig(fixture, [SourceBlock("src", "http://127.0.0.1/a", [Mirror])]);

        var source = Assert.Single(ConfigLoader.Load(fixture.Root).Sources);

        Assert.Equal([Mirror], source.Mirrors);
    }

    [Theory]
    [InlineData("https:/user:PASS@127.0.0.1/b?key=SEC", "https:/127.0.0.1/b")]
    [InlineData("///user:PASS@127.0.0.1/b?key=SEC", "///127.0.0.1/b")]
    [InlineData("https:///user:PASS@127.0.0.1/b?key=SEC", "https:///127.0.0.1/b")]
    [InlineData("https:/user:PASS@127.0.0.1/b", "https:/127.0.0.1/b")]
    [InlineData("/user:PASS@127.0.0.1/b?key=SEC", "/127.0.0.1/b")]
    [InlineData("https//user:PASS@127.0.0.1/b?key=SEC", "https//127.0.0.1/b")]
    [InlineData("https:/\\/user:PASS@127.0.0.1/b?key=SEC", "https:/\\/127.0.0.1/b")]
    [InlineData("http:/ /user:PASS@127.0.0.1/a?sig=SEC", "http:/ /127.0.0.1/a")]
    [InlineData("https:/user:PASS/WORD@127.0.0.1/a?sig=SEC", "https:/127.0.0.1/a")]
    [InlineData("/prefix/user:PASS@127.0.0.1/b?key=SEC", "/prefix/127.0.0.1/b")]
    [InlineData("https:/user:PASS WORD@127.0.0.1/a?sig=SEC", "https:/127.0.0.1/a")]
    [InlineData("user:PASS WORD@127.0.0.1/a?sig=SEC", "127.0.0.1/a")]
    [InlineData("//user:PASS WORD@127.0.0.1/a?sig=SEC", "//127.0.0.1/a")]
    [InlineData("https:/user:PASS/a:b/c@127.0.0.1/q?key=SEC", "https:/127.0.0.1/q")]
    [InlineData("https:/user:PASS/a:b/@127.0.0.1/q?key=SEC", "https:/127.0.0.1/q")]
    [InlineData("https:/user:PASS?extra@127.0.0.1/a", "https:/127.0.0.1/a")]
    [InlineData("user:PASS#WORD@127.0.0.1/a", "127.0.0.1/a")]
    [InlineData("/prefix/user:PASS/a/b@127.0.0.1/path?sig=SEC", "/prefix/127.0.0.1/path")]
    public void Config_RedactsMalformedSchemeMirrorAddresses(string mirror, string redacted)
    {
        using var fixture = new Fixture();
        WriteSourcesConfig(fixture, [SourceBlock("src", "http://127.0.0.1/a", [mirror])]);

        var error = Assert.Throws<SeikoException>(() => ConfigLoader.Load(fixture.Root));

        Assert.Equal("config", error.Code);
        Assert.Contains(redacted, error.Message);
        Assert.DoesNotContain("PASS", error.Message);
        Assert.DoesNotContain("key=SEC", error.Message);
        Assert.DoesNotContain("sig=SEC", error.Message);
    }

    [Theory]
    [InlineData("u:pass@127.0.0.1/a?key=SECRET", "127.0.0.1/a")]
    [InlineData("127.0.0.1/a?sig=ABC", "127.0.0.1/a")]
    [InlineData("//u:pass@127.0.0.1/path://test?q=SECRET", "//127.0.0.1/path://test")]
    public void Config_RedactsSchemelessAndProtocolRelativeMirrorAddresses(
        string mirror,
        string redacted
    )
    {
        using var fixture = new Fixture();
        WriteSourcesConfig(fixture, [SourceBlock("src", "http://127.0.0.1/a", [mirror])]);

        var error = Assert.Throws<SeikoException>(() => ConfigLoader.Load(fixture.Root));

        Assert.Equal("config", error.Code);
        Assert.Contains(redacted, error.Message);
        Assert.DoesNotContain("pass", error.Message);
        Assert.DoesNotContain("SECRET", error.Message);
        Assert.DoesNotContain("ABC", error.Message);
    }

    [Theory]
    [InlineData("/user:PASS@127.0.0.1/b?key=SEC", "/user:PASS@127.0.0.1/b")]
    [InlineData("https//user:PASS@127.0.0.1/b?key=SEC", "https//127.0.0.1/b")]
    [InlineData("https:/\\/user:PASS@127.0.0.1/b?key=SEC", "https:/\\/127.0.0.1/b")]
    [InlineData("https:/user:PASS?extra@127.0.0.1/a", "https:/127.0.0.1/a")]
    [InlineData("user:PASS#WORD@127.0.0.1/a", "127.0.0.1/a")]
    public void SourceStatus_RedactsCredentialsInMalformedPrimaryAddress(
        string configured,
        string redacted
    )
    {
        using var fixture = new Fixture();
        WriteSourcesConfig(fixture, [SourceBlock("src", configured)]);

        var status = Assert.Single(
            new SeikoClient().SourceStatus(
                fixture.Root,
                offline: true,
                storeRoot: fixture.StoreDirectory
            )
        );

        var location = Assert.Single(status.Locations);
        Assert.Equal(redacted, location.Url);
        Assert.True(status.Selected is null || status.Selected == redacted);
        var expectedLocationProblem = $"source 'src': index not found: {redacted}";
        var expectedProblem = $"{redacted}: {expectedLocationProblem}";
        Assert.Equal([expectedLocationProblem], location.Problems);
        Assert.Equal([expectedProblem], status.Problems);
        var env = new Dictionary<string, string> { ["SEIKO_STORE"] = fixture.StoreDirectory };
        var json = Cli.Run(
            ["source", "status", "--root", fixture.Root, "--offline", "--json"],
            env
        );
        var jsonStatus = JsonNode.Parse(json.Stdout)!;
        var statusData = jsonStatus["data"]![0]!;
        Assert.Equal(
            redacted,
            statusData["locations"]![0]!["url"]!.GetValue<string>()
        );
        var jsonProblems = statusData["problems"]!.AsArray()
            .Select(problem => problem!.GetValue<string>())
            .ToArray();
        Assert.Equal([expectedProblem], jsonProblems);
        var jsonLocationProblems = statusData["locations"]![0]!["problems"]!.AsArray()
            .Select(problem => problem!.GetValue<string>())
            .ToArray();
        Assert.Equal([expectedLocationProblem], jsonLocationProblems);
        Assert.DoesNotContain("key=SEC", json.Stdout);
    }

    [Fact]
    public void Config_RedactsWhitespaceInsideMalformedCredential()
    {
        using var fixture = new Fixture();
        WriteSourcesConfig(
            fixture,
            [
                SourceBlock(
                    "src",
                    "http://127.0.0.1/a",
                    ["https:/user:PASS WORD@127.0.0.1/a?sig=SEC"]
                ),
            ]
        );

        var error = Assert.Throws<SeikoException>(() => ConfigLoader.Load(fixture.Root));

        Assert.Equal("config", error.Code);
        Assert.Contains("https:/127.0.0.1/a", error.Message);
        Assert.DoesNotContain("PASS", error.Message);
        Assert.DoesNotContain("WORD", error.Message);
        Assert.DoesNotContain("sig=SEC", error.Message);
    }

    [Fact]
    public void Mcp_RedactsMalformedAddressArgumentsAndSourceListResults()
    {
        using var fixture = new Fixture();
        fixture.WriteConfig("win-x64");
        var audit = Path.Combine(fixture.Root, "audit.jsonl");
        var mcp = new Seiko.McpServer.SeikoMcpServer(
            fixture.Root,
            allowMutations: true,
            auditLog: audit
        );

        var add = CallTool(
            mcp,
            "source_add",
            new JsonObject
            {
                ["root"] = fixture.Root,
                ["id"] = "bad",
                ["index"] = "https://example.invalid/index.json",
                ["mirrors"] = new JsonArray("/user:PASS@127.0.0.1/b?key=SEC"),
            }
        );
        Assert.True(add["isError"]!.GetValue<bool>());

        File.WriteAllText(
            Path.Combine(fixture.Root, "seiko.conf"),
            """
            schemaVersion = 2
            sources = [{
              id = "local"
              index = "/user:PASS@127.0.0.1/b?key=SEC"
            }]
            rid = "win-x64"
            sei = []
            """
        );
        var list = CallTool(mcp, "source_list", new JsonObject { ["root"] = fixture.Root });
        Assert.False(list["isError"]!.GetValue<bool>());
        var listed = JsonNode.Parse(ToolText(list))!.AsArray().Single()!;
        Assert.Equal("/user:PASS@127.0.0.1/b", listed["index"]!.GetValue<string>());

        var auditText = File.ReadAllText(audit);
        Assert.DoesNotContain("key=SEC", auditText);
        Assert.Contains("/127.0.0.1/b", auditText);
        Assert.Contains("/user:PASS@127.0.0.1/b", auditText);
        var audited = JsonNode.Parse(File.ReadAllLines(audit)[0])!;
        Assert.Equal("/127.0.0.1/b", audited["arguments"]!["mirrors"]![0]!.GetValue<string>());
    }

    [WindowsFact]
    public void SourceStatus_RedactsWindowsDriveRelativePathConsistently()
    {
        using var fixture = new Fixture();
        var unique = "seiko-drive-relative-" + Guid.NewGuid().ToString("N");
        var relative = $"C:pkg@v1/{unique}/index.json";
        var expected = $"C:*e0ce1a7f3f76d7bf@v1/{unique}/index.json";
        var resolved = Path.GetFullPath(relative);
        Directory.CreateDirectory(Path.GetDirectoryName(resolved)!);
        try
        {
            File.WriteAllText(resolved, "{\"schemaVersion\":2,\"sei\":[]}");
            WriteSourcesConfig(fixture, [SourceBlock("src", relative)]);

            var status = Assert.Single(
                new SeikoClient().SourceStatus(fixture.Root, storeRoot: fixture.StoreDirectory)
            );

            Assert.True(status.Reachable);
            Assert.Equal(expected, status.Selected);
            Assert.Equal(expected, Assert.Single(status.Locations).Url);
            Assert.Equal(expected, Urls.RedactAddress(relative));

            var env = new Dictionary<string, string> { ["SEIKO_STORE"] = fixture.StoreDirectory };
            var cliList = Cli.Run(["source", "list", "--root", fixture.Root, "--json"], env);
            Assert.Equal(0, cliList.ExitCode);
            Assert.Equal(
                expected,
                JsonNode.Parse(cliList.Stdout)!["data"]![0]!["index"]!.GetValue<string>()
            );
            var cliStatus = Cli.Run(
                ["source", "status", "--root", fixture.Root, "--offline", "--json"],
                env
            );
            Assert.Equal(
                expected,
                JsonNode.Parse(cliStatus.Stdout)!["data"]![0]!["locations"]![0]![
                    "url"
                ]!.GetValue<string>()
            );

            var audit = Path.Combine(fixture.Root, "audit.jsonl");
            var server = new Seiko.McpServer.SeikoMcpServer(
                fixture.Root,
                allowMutations: false,
                defaultStore: fixture.StoreDirectory,
                auditLog: audit
            );
            var mcpList = CallTool(server, "source_list", new JsonObject { ["root"] = fixture.Root });
            Assert.False(mcpList["isError"]!.GetValue<bool>());
            Assert.Equal(
                expected,
                JsonNode.Parse(ToolText(mcpList))!.AsArray().Single()!["index"]!.GetValue<string>()
            );
            var mcpStatus = CallTool(
                server,
                "source_status",
                new JsonObject { ["root"] = fixture.Root, ["offline"] = true }
            );
            Assert.False(mcpStatus["isError"]!.GetValue<bool>());
            Assert.Equal(
                expected,
                JsonNode.Parse(ToolText(mcpStatus))!.AsArray().Single()!["locations"]![0]![
                    "url"
                ]!.GetValue<string>()
            );
            var auditText = File.ReadAllText(audit);
            Assert.Contains(expected, auditText);

            File.WriteAllText(resolved, "{\"schemaVersion\":1,\"sei\":[]}");
            var invalidStatus = Assert.Single(
                new SeikoClient().SourceStatus(fixture.Root, storeRoot: fixture.StoreDirectory)
            );
            Assert.Equal(expected, Assert.Single(invalidStatus.Locations).Url);
            var invalidCliStatus = Cli.Run(
                ["source", "status", "--root", fixture.Root, "--offline", "--json"],
                env
            );
            Assert.Equal(
                expected,
                JsonNode.Parse(invalidCliStatus.Stdout)!["data"]![0]!["locations"]![0]![
                    "url"
                ]!.GetValue<string>()
            );
            var invalidMcpStatus = CallTool(
                server,
                "source_status",
                new JsonObject { ["root"] = fixture.Root, ["offline"] = true }
            );
            Assert.False(invalidMcpStatus["isError"]!.GetValue<bool>());
            Assert.Equal(
                expected,
                JsonNode.Parse(ToolText(invalidMcpStatus))!.AsArray().Single()!["locations"]![
                    0
                ]!["url"]!.GetValue<string>()
            );
            var statusAudit = JsonNode.Parse(
                File.ReadAllLines(audit)
                    .Last(line => line.Contains("source_status", StringComparison.Ordinal))
            )!;
            var auditedResult = statusAudit["result"]!;
            var auditedPayload = (
                auditedResult is JsonValue auditedResultValue
                    ? JsonNode.Parse(auditedResultValue.GetValue<string>())!
                    : auditedResult
            )
                .AsArray()
                .Single()!;
            Assert.Equal(
                expected,
                auditedPayload["locations"]![0]!["url"]!.GetValue<string>()
            );
            if (auditedPayload["selected"] is JsonValue selectedValue)
            {
                Assert.Equal(expected, selectedValue.GetValue<string>());
            }

            var auditedProblems = string.Join(
                "\n",
                auditedPayload["problems"]!
                    .AsArray()
                    .Select(node => node!.GetValue<string>())
                    .Concat(
                        auditedPayload["locations"]![0]!["problems"]!
                            .AsArray()
                            .Select(node => node!.GetValue<string>())
                    )
            );
            Assert.Contains(expected, auditedProblems);
        }
        finally
        {
            var directory = Path.GetDirectoryName(resolved)!;
            if (Directory.Exists(directory))
            {
                Directory.Delete(directory, recursive: true);
            }
        }
    }

    [Theory]
    [InlineData("ftp://u:pass@127.0.0.1/a?key=SECRET", "ftp://127.0.0.1/a")]
    [InlineData("//u:pass@127.0.0.1/a?key=SECRET", "//127.0.0.1/a")]
    [InlineData("u:pass@127.0.0.1/a?key=SECRET", "127.0.0.1/a")]
    [InlineData("127.0.0.1/a?sig=SECRET", "127.0.0.1/a")]
    public void SourceStatus_RedactsCredentialsInLocalAndInvalidAddressErrors(
        string indexPath,
        string expectedAddress
    )
    {
        using var fixture = new Fixture();
        WriteSourcesConfig(fixture, [SourceBlock("src", indexPath)]);

        var status = Assert.Single(
            new SeikoClient().SourceStatus(
                fixture.Root,
                offline: true,
                storeRoot: fixture.StoreDirectory
            )
        );

        Assert.False(status.Reachable);
        Assert.Null(status.Selected);
        var problems = string.Join(
            "\n",
            status.Problems.Concat(status.Locations.SelectMany(location => location.Problems))
        );
        Assert.Contains("index not found", problems);
        Assert.Contains(expectedAddress, problems);
        AssertNoSubstringUnless(problems, expectedAddress, "u:pass");
        Assert.DoesNotContain("key=SECRET", problems);
        Assert.DoesNotContain("sig=SECRET", problems);
    }

    [Fact]
    public void Sync_FallsBackToMirrorForCorruptCompressedRoot()
    {
        using var fixture = HelloFixture();
        using var primary = new TestHttpServer(fixture.SourceDirectory)
        {
            CorruptGzipPath = "index.json",
        };
        using var mirror = new TestHttpServer(fixture.SourceDirectory);
        WriteSourcesConfig(
            fixture,
            [SourceBlock("src", primary.BaseUrl + "index.json", [mirror.BaseUrl + "index.json"])],
            new SpecFixture("hello", "[1.0.0]")
        );

        var result = new SeikoClient().Sync(fixture.Root, fixture.StoreDirectory);

        Assert.Equal(1, result.SeiInstalled);
        Assert.Equal("hello", File.ReadAllText(Path.Combine(fixture.Root, "hello.txt")));
        Assert.Contains(primary.Requests, request => request.Path == "/index.json");
        Assert.Contains(mirror.Requests, request => request.Path == "/index.json");
    }

    [Fact]
    public void SourceStatus_ReportsCorruptCompressedRootAndSelectsMirror()
    {
        using var fixture = HelloFixture();
        using var primary = new TestHttpServer(fixture.SourceDirectory)
        {
            CorruptGzipPath = "index.json",
        };
        using var mirror = new TestHttpServer(fixture.SourceDirectory);
        var primaryUrl = primary.BaseUrl + "index.json";
        var mirrorUrl = mirror.BaseUrl + "index.json";
        WriteSourcesConfig(fixture, [SourceBlock("src", primaryUrl, [mirrorUrl])]);

        var status = Assert.Single(
            new SeikoClient().SourceStatus(fixture.Root, storeRoot: fixture.StoreDirectory)
        );

        Assert.True(status.Reachable);
        Assert.Equal(mirrorUrl, status.Selected);
        Assert.Equal(2, status.Locations.Count);
        Assert.False(status.Locations[0].Reachable);
        Assert.NotEmpty(status.Locations[0].Problems);
        Assert.True(status.Locations[1].Reachable);
        Assert.True(status.Locations[1].Selected);
        Assert.Contains(status.Problems, problem => problem.Contains(primaryUrl));
    }

    [Fact]
    public void HttpSource_AllCorruptCompressedLocationsFailWithAggregatedError()
    {
        using var fixture = HelloFixture();
        File.WriteAllText(Path.Combine(fixture.SourceDirectory, "bad-a.json"), "{}");
        File.WriteAllText(Path.Combine(fixture.SourceDirectory, "bad-b.json"), "{}");
        using var server = new TestHttpServer(fixture.SourceDirectory) { CorruptGzipPath = "bad-" };
        var primaryUrl = server.BaseUrl + "bad-a.json";
        var mirrorUrl = server.BaseUrl + "bad-b.json";
        WriteSourcesConfig(
            fixture,
            [SourceBlock("src", primaryUrl, [mirrorUrl])],
            new SpecFixture("hello", "[1.0.0]")
        );

        var error = Assert.Throws<SeikoException>(() =>
            new SeikoClient().Sync(fixture.Root, fixture.StoreDirectory)
        );

        Assert.Equal("source", error.Code);
        Assert.Contains(primaryUrl, error.Message);
        Assert.Contains(mirrorUrl, error.Message);
        Assert.Contains("unable to open index at any location", error.Message);
    }

    [Fact]
    public void OfflineSearch_FailsWhenNoLocationHasValidCachedRoot()
    {
        using var fixture = HelloFixture();
        var primary = new Uri("https://primary.example/index.json");
        var mirror = new Uri("https://mirror.example/index.json");
        WriteSourcesConfig(
            fixture,
            [SourceBlock("src", primary.AbsoluteUri, [mirror.AbsoluteUri])]
        );
        var primaryPath = MetadataCache.PathFor(fixture.StoreDirectory, primary.AbsoluteUri);
        Directory.CreateDirectory(Path.GetDirectoryName(primaryPath)!);
        File.WriteAllText(primaryPath, "{}");

        var error = Assert.Throws<SeikoException>(() =>
            new SeikoClient().Search(
                fixture.Root,
                "hello",
                offline: true,
                storeRoot: fixture.StoreDirectory
            )
        );

        Assert.Equal("source", error.Code);
        Assert.Contains("index metadata of source 'src'", error.Message);
    }

    [Fact]
    public async Task Sync_CancellationStopsLocationSelectionBeforeTryingMirror()
    {
        using var fixture = HelloFixture();
        File.WriteAllText(
            Path.Combine(fixture.SourceDirectory, "slow.json"),
            "{\"schemaVersion\":2,\"sei\":[]}"
        );
        using var primary = new TestHttpServer(fixture.SourceDirectory)
        {
            StallBodyPath = "slow.json",
            StallDelay = TimeSpan.FromSeconds(2),
        };
        using var mirror = new TestHttpServer(fixture.SourceDirectory);
        WriteSourcesConfig(
            fixture,
            [SourceBlock("src", primary.BaseUrl + "slow.json", [mirror.BaseUrl + "index.json"])],
            new SpecFixture("hello", "[1.0.0]")
        );
        using var cancellation = new CancellationTokenSource();

        var sync = Task.Run(() =>
            new SeikoClient().Sync(
                fixture.Root,
                fixture.StoreDirectory,
                cancellationToken: cancellation.Token
            )
        );
        await WaitForRequestAsync(primary, "/slow.json");
        cancellation.Cancel();

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => sync);
        Assert.DoesNotContain(mirror.Requests, request => request.Path == "/index.json");
    }

    [Fact]
    public async Task HttpSource_CancellationStopsCatalogFetch()
    {
        using var fixture = HelloFixture();
        using var server = new TestHttpServer(fixture.SourceDirectory)
        {
            StallBodyPath = "catalog.json",
            StallDelay = TimeSpan.FromSeconds(2),
        };
        using var cancellation = new CancellationTokenSource();
        using var session = new DownloadSession(1, cancellation.Token);
        using var source = new HttpSource(
            new SourceConfig { Id = "src", Index = server.BaseUrl + "index.json" },
            proxy: null,
            session,
            metadataRoot: null,
            offline: false
        );

        var catalog = Task.Run(() => source.Catalog);
        await WaitForRequestAsync(server, "/catalog.json");
        cancellation.Cancel();

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => catalog);
    }

    [Fact]
    public async Task HttpSource_CatalogWaitsForHttpSlotBeforeFetching()
    {
        using var fixture = HelloFixture();
        using var server = new TestHttpServer(fixture.SourceDirectory);
        using var cancellation = new CancellationTokenSource();
        using var session = new DownloadSession(1, cancellation.Token);
        using var source = new HttpSource(
            new SourceConfig { Id = "src", Index = server.BaseUrl + "index.json" },
            proxy: null,
            session,
            metadataRoot: null,
            offline: false
        );

        Assert.True(session.HttpSlots.Wait(TimeSpan.Zero));
        try
        {
            cancellation.CancelAfter(200);
            await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
                Task.Run(() => source.Catalog)
            );
        }
        finally
        {
            session.HttpSlots.Release();
        }

        Assert.DoesNotContain(server.Requests, request => request.Path == "/catalog.json");
    }

    [Fact]
    public void SourceAdd_CleansUpTempConfigWhenTempWriteFails()
    {
        using var fixture = new Fixture();
        fixture.WriteConfig("win-x64");
        var configPath = Path.Combine(fixture.Root, "seiko.conf");
        var before = File.ReadAllBytes(configPath);
        ConfigWriter.BeforeConfigTempWriteForTests.Value = () =>
            throw new IOException("injected temp write failure");
        try
        {
            var error = Record.Exception(() =>
                new SeikoClient().SourceAdd(
                    fixture.Root,
                    "remote",
                    "https://example.invalid/index.json"
                )
            );

            Assert.IsType<IOException>(error);
        }
        finally
        {
            ConfigWriter.BeforeConfigTempWriteForTests.Value = null;
        }

        Assert.Equal(before, File.ReadAllBytes(configPath));
        Assert.Empty(Directory.GetFiles(fixture.Root, "seiko.conf.tmp-*"));
    }

    [Fact]
    public void SourceAdd_CleansUpTempConfigWhenReplaceThrows()
    {
        using var fixture = new Fixture();
        fixture.WriteConfig("win-x64");
        var configPath = Path.Combine(fixture.Root, "seiko.conf");
        var before = File.ReadAllBytes(configPath);
        var tempCreated = false;
        ConfigWriter.BeforeConfigReplaceForTests.Value = () =>
        {
            tempCreated = Directory.GetFiles(fixture.Root, "seiko.conf.tmp-*").Length == 1;
            throw new IOException("injected replace failure");
        };
        try
        {
            var error = Record.Exception(() =>
                new SeikoClient().SourceAdd(
                    fixture.Root,
                    "remote",
                    "https://example.invalid/index.json"
                )
            );

            Assert.IsType<IOException>(error);
            Assert.True(tempCreated, "temp config was not created before replace");
        }
        finally
        {
            ConfigWriter.BeforeConfigReplaceForTests.Value = null;
        }

        Assert.Equal(before, File.ReadAllBytes(configPath));
        Assert.Empty(Directory.GetFiles(fixture.Root, "seiko.conf.tmp-*"));
    }

    [WindowsFact]
    public void SourceAdd_CleansUpTempConfigWhenReplaceFails()
    {
        using var fixture = new Fixture();
        fixture.WriteConfig("win-x64");
        var configPath = Path.Combine(fixture.Root, "seiko.conf");
        var before = File.ReadAllText(configPath);
        using (new FileStream(configPath, FileMode.Open, FileAccess.Read, FileShare.ReadWrite))
        {
            var error = Record.Exception(() =>
                new SeikoClient().SourceAdd(
                    fixture.Root,
                    "remote",
                    "https://example.invalid/index.json",
                    mirrors: ["https://mirror.example.invalid/index.json?key=SECRET"]
                )
            );
            Assert.True(error is IOException or UnauthorizedAccessException);
        }

        Assert.Equal(before, File.ReadAllText(configPath));
        Assert.Empty(Directory.GetFiles(fixture.Root, "seiko.conf.tmp-*"));
    }

    [Fact]
    public void Lock_RecordsSourceIdWithoutLocation()
    {
        using var fixture = HelloFixture();
        using var server = new TestHttpServer(fixture.SourceDirectory);
        var primaryUrl = server.BaseUrl + "missing/index.json";
        var mirrorUrl = server.BaseUrl + "index.json";
        WriteSourcesConfig(
            fixture,
            [SourceBlock("src", primaryUrl, [mirrorUrl])],
            new SpecFixture("hello", "[1.0.0]")
        );

        var result = new SeikoClient().Sync(fixture.Root, fixture.StoreDirectory);

        Assert.Equal(1, result.SeiInstalled);
        var lockPath = Path.Combine(fixture.Root, "seiko.lock.json");
        var lockText = File.ReadAllText(lockPath);
        var lockFile = LockFile.Read(lockPath)!;
        Assert.Equal(["src"], lockFile.Sources);
        Assert.Equal("src", Assert.Single(lockFile.Sei).Source);
        Assert.DoesNotContain(primaryUrl, lockText);
        Assert.DoesNotContain(mirrorUrl, lockText);
    }

    [Fact]
    public void FrozenAndLockedReplaySelectMirrorWithoutRewritingLock()
    {
        using var fixture = HelloFixture();
        var mirrorRoot = Path.Combine(fixture.Root, "mirror-copy");
        CopyDirectory(fixture.SourceDirectory, mirrorRoot);
        using var primary = new TestHttpServer(fixture.SourceDirectory);
        using var mirror = new TestHttpServer(mirrorRoot);
        var primaryUrl = primary.BaseUrl + "index.json";
        var mirrorUrl = mirror.BaseUrl + "index.json";
        WriteSourcesConfig(
            fixture,
            [SourceBlock("src", primaryUrl, [mirrorUrl])],
            new SpecFixture("hello", "[1.0.0]")
        );
        var client = new SeikoClient();
        var first = client.Sync(fixture.Root, fixture.StoreDirectory);
        Assert.Equal(1, first.SeiInstalled);
        Assert.Empty(mirror.Requests);

        var lockPath = Path.Combine(fixture.Root, "seiko.lock.json");
        var lockBytes = File.ReadAllBytes(lockPath);
        var oldTime = DateTime.UtcNow.AddMinutes(-5);
        File.SetLastWriteTimeUtc(lockPath, oldTime);
        File.Delete(Path.Combine(fixture.SourceDirectory, "index.json"));

        foreach (var mode in new[] { SyncMode.Frozen, SyncMode.Locked })
        {
            var store = Path.Combine(
                fixture.Root,
                mode == SyncMode.Frozen ? "store-frozen" : "store-locked"
            );
            var mirrorRequests = mirror.Requests.Count;
            var replay = client.Sync(fixture.Root, store, mode: mode);

            Assert.Equal(1, replay.SeiInstalled);
            Assert.True(mirror.Requests.Count > mirrorRequests);
            Assert.Contains(mirror.Requests.Skip(mirrorRequests), request =>
                request.Path.StartsWith("/artifacts/", StringComparison.Ordinal)
            );
            Assert.Equal("hello", File.ReadAllText(Path.Combine(fixture.Root, "hello.txt")));
            Assert.Equal(lockBytes, File.ReadAllBytes(lockPath));
            Assert.True(
                (File.GetLastWriteTimeUtc(lockPath) - oldTime).Duration() < TimeSpan.FromSeconds(1)
            );
        }
    }

    [Fact]
    public void FrozenAndLockedReplayRejectArtifactDigestMismatchFromMirror()
    {
        using var fixture = HelloFixture();
        var mirrorRoot = Path.Combine(fixture.Root, "mirror-copy");
        CopyDirectory(fixture.SourceDirectory, mirrorRoot);
        using var primary = new TestHttpServer(fixture.SourceDirectory);
        using var mirror = new TestHttpServer(mirrorRoot);
        var primaryUrl = primary.BaseUrl + "index.json";
        var mirrorUrl = mirror.BaseUrl + "index.json";
        WriteSourcesConfig(
            fixture,
            [SourceBlock("src", primaryUrl, [mirrorUrl])],
            new SpecFixture("hello", "[1.0.0]")
        );
        var client = new SeikoClient();
        client.Sync(fixture.Root, fixture.StoreDirectory);

        var artifact = Assert.Single(Directory.GetFiles(Path.Combine(mirrorRoot, "artifacts")));
        var bytes = File.ReadAllBytes(artifact);
        bytes[0] ^= 0xFF;
        File.WriteAllBytes(artifact, bytes);
        File.Delete(Path.Combine(fixture.SourceDirectory, "index.json"));

        foreach (var mode in new[] { SyncMode.Frozen, SyncMode.Locked })
        {
            var store = Path.Combine(
                fixture.Root,
                mode == SyncMode.Frozen ? "store-frozen" : "store-locked"
            );
            var error = Assert.Throws<SeikoException>(() =>
                client.Sync(fixture.Root, store, mode: mode)
            );
            Assert.Equal("checksum", error.Code);
        }
    }

    [Fact]
    public void Sync_DoesNotComparePrimaryAndMirrorContents()
    {
        using var fixture = HelloFixture();
        var mirrorRoot = Path.Combine(fixture.Root, "mirror-copy");
        CopyDirectory(fixture.SourceDirectory, mirrorRoot);
        File.WriteAllBytes(
            Path.Combine(mirrorRoot, "index.json"),
            JsonSerializer.SerializeToUtf8Bytes(
                new IndexRoot { Sei = [] },
                SeikoJsonContext.Default.IndexRoot
            )
        );
        using var primary = new TestHttpServer(fixture.SourceDirectory);
        using var mirror = new TestHttpServer(mirrorRoot);
        WriteSourcesConfig(
            fixture,
            [SourceBlock("src", primary.BaseUrl + "index.json", [mirror.BaseUrl + "index.json"])],
            new SpecFixture("hello", "[1.0.0]")
        );

        var result = new SeikoClient().Sync(fixture.Root, fixture.StoreDirectory);

        Assert.Equal(1, result.SeiInstalled);
        Assert.Equal("hello", File.ReadAllText(Path.Combine(fixture.Root, "hello.txt")));
        Assert.Empty(mirror.Requests);
    }

    [WindowsFact]
    public void SourceAdd_DisplaysDistinctReachableDriveRelativeDirectories()
    {
        using var fixture = new Fixture();
        fixture.WriteConfig("win-x64");
        var tag = Guid.NewGuid().ToString("N")[..12];
        var firstRelative = $"C:seiko-drive-first-{tag}/a@v1/index.json";
        var secondRelative = $"C:seiko-drive-second-{tag}/a@v1/index.json";
        var firstResolved = Path.GetFullPath(firstRelative);
        var secondResolved = Path.GetFullPath(secondRelative);
        Directory.CreateDirectory(Path.GetDirectoryName(firstResolved)!);
        Directory.CreateDirectory(Path.GetDirectoryName(secondResolved)!);
        File.WriteAllText(firstResolved, "{\"schemaVersion\":2,\"sei\":[]}");
        File.WriteAllText(secondResolved, "{\"schemaVersion\":2,\"sei\":[]}");
        try
        {
            var audit = Path.Combine(fixture.Root, "audit.jsonl");
            var server = new Seiko.McpServer.SeikoMcpServer(
                fixture.Root,
                allowMutations: true,
                defaultStore: fixture.StoreDirectory,
                auditLog: audit
            );
            foreach (var (id, index) in new[]
            {
                ("first", firstRelative),
                ("second", secondRelative),
            })
            {
                var add = CallTool(
                    server,
                    "source_add",
                    new JsonObject
                    {
                        ["root"] = fixture.Root,
                        ["id"] = id,
                        ["index"] = index,
                    }
                );
                Assert.False(add["isError"]!.GetValue<bool>());
                Assert.Contains(index, ToolText(add));
            }

            var listedRaw = new SeikoClient()
                .ListSources(fixture.Root)
                .ToDictionary(source => source.Id, source => source.Index);
            Assert.Equal(firstRelative, listedRaw["first"]);
            Assert.Equal(secondRelative, listedRaw["second"]);

            var cliList = Cli.Run(
                ["source", "list", "--root", fixture.Root, "--json"],
                new Dictionary<string, string> { ["SEIKO_STORE"] = fixture.StoreDirectory }
            );
            Assert.Equal(0, cliList.ExitCode);
            var cliListData = JsonNode.Parse(cliList.Stdout)!["data"]!.AsArray();
            Assert.Equal(
                firstRelative,
                cliListData.Single(node => node!["id"]!.GetValue<string>() == "first")!["index"]!
                    .GetValue<string>()
            );
            Assert.Equal(
                secondRelative,
                cliListData.Single(node => node!["id"]!.GetValue<string>() == "second")!["index"]!
                    .GetValue<string>()
            );

            var statuses = new SeikoClient()
                .SourceStatus(fixture.Root, storeRoot: fixture.StoreDirectory)
                .ToDictionary(status => status.Id);
            foreach (var (id, relative) in new[]
            {
                ("first", firstRelative),
                ("second", secondRelative),
            })
            {
                Assert.True(statuses[id].Reachable);
                Assert.Equal(relative, statuses[id].Selected);
                Assert.Single(
                    statuses[id].Locations,
                    location => location.Url == relative
                );
            }

            var cliStatus = Cli.Run(
                ["source", "status", "--root", fixture.Root, "--offline", "--json"],
                new Dictionary<string, string> { ["SEIKO_STORE"] = fixture.StoreDirectory }
            );
            var cliStatusUrls = JsonNode.Parse(cliStatus.Stdout)!["data"]!.AsArray()
                .SelectMany(node =>
                    node!["locations"]!.AsArray().Select(location => location!["url"]!.GetValue<string>())
                )
                .ToArray();
            Assert.Contains(firstRelative, cliStatusUrls);
            Assert.Contains(secondRelative, cliStatusUrls);

            var mcpList = CallTool(
                server,
                "source_list",
                new JsonObject { ["root"] = fixture.Root }
            );
            Assert.False(mcpList["isError"]!.GetValue<bool>());
            var mcpListData = JsonNode.Parse(ToolText(mcpList))!.AsArray();
            Assert.Equal(
                firstRelative,
                mcpListData.Single(node => node!["id"]!.GetValue<string>() == "first")!["index"]!
                    .GetValue<string>()
            );
            Assert.Equal(
                secondRelative,
                mcpListData.Single(node => node!["id"]!.GetValue<string>() == "second")!["index"]!
                    .GetValue<string>()
            );

            var mcpStatus = CallTool(
                server,
                "source_status",
                new JsonObject { ["root"] = fixture.Root, ["offline"] = true }
            );
            Assert.False(mcpStatus["isError"]!.GetValue<bool>());
            var mcpStatusUrls = JsonNode.Parse(ToolText(mcpStatus))!.AsArray()
                .SelectMany(node =>
                    node!["locations"]!.AsArray().Select(location => location!["url"]!.GetValue<string>())
                )
                .ToArray();
            Assert.Contains(firstRelative, mcpStatusUrls);
            Assert.Contains(secondRelative, mcpStatusUrls);

            var auditEntries = File.ReadAllLines(audit)
                .Select(line => JsonNode.Parse(line))
                .Where(entry => entry?["tool"]?.GetValue<string>() == "source_add")
                .Select(entry => entry!)
                .ToArray();
            Assert.Equal(
                firstRelative,
                auditEntries.Single(entry => entry["arguments"]!["id"]!.GetValue<string>() == "first")![
                    "arguments"
                ]!["index"]!.GetValue<string>()
            );
            Assert.Equal(
                secondRelative,
                auditEntries.Single(entry => entry["arguments"]!["id"]!.GetValue<string>() == "second")![
                    "arguments"
                ]!["index"]!.GetValue<string>()
            );
            var auditText = File.ReadAllText(audit);
            Assert.Contains(firstRelative, auditText);
            Assert.Contains(secondRelative, auditText);
        }
        finally
        {
            Directory.Delete(Path.GetDirectoryName(Path.GetDirectoryName(firstResolved)!)!, true);
            Directory.Delete(Path.GetDirectoryName(Path.GetDirectoryName(secondResolved)!)!, true);
        }
    }

    private sealed class RoutingHandler : HttpMessageHandler
    {
        private readonly Func<Uri, HttpResponseMessage> _respond;

        public RoutingHandler(Func<Uri, HttpResponseMessage> respond) => _respond = respond;

        public List<(Uri Uri, string? Authorization)> Requests { get; } = [];

        protected override Task<HttpResponseMessage> SendAsync(
            HttpRequestMessage request,
            CancellationToken cancellationToken
        )
        {
            Requests.Add((request.RequestUri!, request.Headers.Authorization?.ToString()));
            return Task.FromResult(_respond(request.RequestUri!));
        }
    }

    [Theory]
    [InlineData(
        "C:first/a@v1/index.json # https://user:PASS@x/a",
        "C:first/a@v1/index.json # https://x/a"
    )]
    [InlineData("C:file # https://user:PASS@x/a", "C:file # https://x/a")]
    [InlineData(
        "C:first/a@v1/index.json //ACCESSKEY@intranet/a",
        "C:first/a@v1/index.json //intranet/a"
    )]
    [InlineData("C:log#tag,https://user:PASS@host/a", "C:log#tag,https://host/a")]
    [InlineData("C:log#tag;https://user:PASS@host/a", "C:log#tag;https://host/a")]
    [InlineData("C:log#tag(https://user:PASS@host/a)", "C:log#tag(https://host/a)")]
    [InlineData("C:log#tag\"https://user:PASS@host/a\"", "C:log#tag\"https://host/a\"")]
    [InlineData(
        "C:first/a@v1#tag,https://user:PASS@host/a?key=SECRET",
        "C:first/a@v1#tag,https://host/a"
    )]
    [InlineData("C:log/a@b#tag;//ACCESSKEY@x/a", "C:log/a@b#tag;//x/a")]
    [InlineData("C:file # u:PASS@x/a", "C:file # u:*2f9acb02faa121bb@x/a")]
    public void Mcp_AuditRedactsIndependentAddressesAfterDriveRelativePath(
        string id,
        string expected
    )
    {
        var (entry, auditText) = RunSourceRemoveAudit(id);

        Assert.Equal(expected, entry["arguments"]!["id"]!.GetValue<string>());
        Assert.Equal($"source '{expected}' not found", entry["result"]!.GetValue<string>());
        Assert.DoesNotContain("PASS", auditText);
        Assert.DoesNotContain("ACCESSKEY", auditText);
        Assert.DoesNotContain("SECRET", auditText);

        var (addEntry, addAuditText, _) = RunSourceAddAudit("index", id);

        Assert.Equal(expected, addEntry["arguments"]!["index"]!.GetValue<string>());
        Assert.DoesNotContain("PASS", addAuditText);
        Assert.DoesNotContain("ACCESSKEY", addAuditText);
        Assert.DoesNotContain("SECRET", addAuditText);
    }

    [Theory]
    [InlineData("done SECRET@account", false)]
    [InlineData("failed SECRET@account", false)]
    [InlineData("timeout KEY=SECRET@account", false)]
    [InlineData("failed (SECRET@account)", false)]
    [InlineData("done SECRET@x/a", false)]
    [InlineData("error SECRET@", false)]
    [InlineData("done @KEY=SECRET", false)]
    [InlineData("done @alice:PASS", false)]
    [InlineData("done @alice/SECRET", false)]
    [InlineData("done @SECRET", false)]
    [InlineData("failed @alice", true)]
    [InlineData("done pkg@v1.2", true)]
    [InlineData("done USER@EXAMPLE.NET", true)]
    [InlineData("done alice@localhost", true)]
    [InlineData("done host:1234", true)]
    [InlineData("done SeCrEt@foo.bar", true)]
    [InlineData("done SECRET@foo.bar", true)]
    public void Mcp_AuditValidatesStructuredSuffixWordsInSourceRemove(string tail, bool preserved)
    {
        var suffix = preserved ? " " + tail : "";
        var expected = "error https://127.0.0.1/a" + suffix;
        foreach (var marker in new[] { "?x=abc ", "#x=abc " })
        {
            var (entry, auditText) = RunSourceRemoveAudit(
                $"error https://127.0.0.1/a{marker}{tail}"
            );

            Assert.Equal(expected, entry["arguments"]!["id"]!.GetValue<string>());
            Assert.Equal(
                $"source '{expected}' not found",
                entry["result"]!.GetValue<string>()
            );
            Assert.DoesNotContain("account", auditText);
            Assert.DoesNotContain("KEY=", auditText);
            Assert.DoesNotContain("x=abc", auditText);
            Assert.DoesNotContain("PASS", auditText);
            if (!preserved)
            {
                Assert.DoesNotContain("SECRET", auditText);
            }
            else if (tail == "done SECRET@foo.bar")
            {
                Assert.Contains("SECRET@foo.bar", auditText);
            }
            else
            {
                Assert.DoesNotContain("SECRET", auditText);
            }
        }
    }

    [Theory]
    [InlineData("unexpected EOF")]
    [InlineData("authentication required")]
    [InlineData("name resolution failed")]
    [InlineData("remote end closed connection")]
    [InlineData("upstream unavailable")]
    [InlineData("cannot resolve hostname")]
    [InlineData("unexpected end of stream")]
    [InlineData("access forbidden")]
    [InlineData("too many redirects")]
    [InlineData("malformed response")]
    [InlineData("operation canceled")]
    [InlineData("disk full")]
    [InlineData("Disk Full")]
    [InlineData("DISK FULL")]
    [InlineData("Disk FULL")]
    [InlineData("Connection refused (10061)")]
    [InlineData("Connection refused (ECONNREFUSED)")]
    [InlineData("File not found (0x80070002)")]
    [InlineData("Permission denied (errno 13)")]
    [InlineData("Permission denied (errno=13)")]
    [InlineData("errno=ECONNREFUSED")]
    [InlineData("Invalid argument")]
    [InlineData("Operation not permitted (EPERM)")]
    [InlineData("No such file or directory (ENOENT)")]
    [InlineData("Bad file descriptor (EBADF)")]
    [InlineData("Resource temporarily unavailable (EAGAIN)")]
    [InlineData("Broken pipe (errno 32)")]
    [InlineData("Illegal seek (ESPIPE)")]
    [InlineData("Access denied (0x80070005)")]
    [InlineData("Name or service not known (EAI_NONAME)")]
    [InlineData("Invalid argument (EINVAL)")]
    [InlineData("Access denied (HRESULT 0x80070005)")]
    [InlineData("Access denied (HRESULT: 0x80070005)")]
    [InlineData("Network error (NSURLErrorDomain -1009)")]
    [InlineData("Network error (NSURLErrorDomain 1009)")]
    [InlineData("Connection refused (WinError 10061)")]
    [InlineData("Connection refused (WinError -10061)")]
    [InlineData("File error (OSStatus -36)")]
    [InlineData("Access denied (HRESULT=0x80070005)")]
    [InlineData("Access denied (HRESULT:0x80070005)")]
    [InlineData("Network error (NSURLErrorDomain Code=-1009)")]
    [InlineData("network error (NSURLErrorDomain Code: -1009)")]
    [InlineData("Connection refused (WinError=10061)")]
    [InlineData("SSL error (OpenSSL 3.0)")]
    [InlineData("SSL error (OpenSSL 1.1.1)")]
    [InlineData("Permission denied (errno = 13)")]
    [InlineData("Permission denied (errno= 13)")]
    [InlineData("Access denied (HRESULT=-2147024891)")]
    [InlineData("Access denied (HRESULT = 0x80070005)")]
    [InlineData("Network error (NSURLErrorDomain Code = -1009)")]
    [InlineData("Connection refused (WinError = 10061)")]
    [InlineData("Win32 error code 5")]
    [InlineData("Not a directory")]
    [InlineData("Operation not supported")]
    [InlineData("I/O error")]
    [InlineData("HTTP/2 stream closed")]
    [InlineData("NO SPACE LEFT ON DEVICE")]
    [InlineData("SERVICE TEMPORARILY UNAVAILABLE")]
    [InlineData("磁盘已满，无法写入")]
    [InlineData("request entity too large")]
    [InlineData("Request Entity Too Large")]
    [InlineData("read-only file system")]
    [InlineData("Read-only file system")]
    [InlineData("Read-Only File System")]
    [InlineData("service temporarily unavailable")]
    [InlineData("Service Temporarily Unavailable")]
    [InlineData("resource busy")]
    [InlineData("no space left on device")]
    [InlineData("磁盘空间不足")]
    public void Mcp_AuditPreservesReportedDiagnosticsInSourceRemove(string tail)
    {
        var expected = $"error https://127.0.0.1/a {tail}";
        foreach (var marker in new[] { "?x=abc ", "#x=abc " })
        {
            var (entry, auditText, toolText) = RunSourceRemoveAuditWithResult(
                $"error https://127.0.0.1/a{marker}{tail}"
            );

            Assert.Equal(expected, entry["arguments"]!["id"]!.GetValue<string>());
            Assert.Equal(
                $"source '{expected}' not found",
                entry["result"]!.GetValue<string>()
            );
            Assert.Equal($"source '{expected}' not found", toolText);
            Assert.DoesNotContain("x=abc", auditText);
            Assert.DoesNotContain("x=abc", toolText);
        }
    }

    [Fact]
    public void SourceListAndStatus_ExhaustedPrivateUsePathMarkersPreserveLegalPathData()
    {
        var pad = new StringBuilder();
        for (var value = 0xE000; value <= 0xF8FF; value++)
        {
            pad.Append((char)value);
        }

        for (var value = 0; value < 64; value++)
        {
            pad.Append(char.ConvertFromUtf32(0xF0000 + 1024 * value));
        }

        var path = pad.ToString();
        var cases = new (string Input, string Expected)[]
        {
            (
                "https://127.0.0.1/" + path + "/../lib@v1/index.json next",
                "https://127.0.0.1/lib@v1/index.json%20next"
            ),
            (
                "https://127.0.0.1/" + path + "/../lib:12@v1.net/index.json next",
                "https://127.0.0.1/lib:12@v1.net/index.json%20next"
            ),
            (
                "https://127.0.0.1/" + path + "/../x%20http://lib:12@v1.net/path next",
                "https://127.0.0.1/x%20http://*c63ec8b2409dc67b@v1.net/path%20next"
            ),
        };

        foreach (var (input, expected) in cases)
        {
            using var fixture = new Fixture();
            WriteSourcesConfig(fixture, [SourceBlock("src", input)]);
            var env = new Dictionary<string, string> { ["SEIKO_STORE"] = fixture.StoreDirectory };

            var cliList = Cli.Run(["source", "list", "--root", fixture.Root, "--json"], env);
            Assert.Equal(0, cliList.ExitCode);
            Assert.Equal(
                expected,
                JsonNode.Parse(cliList.Stdout)!["data"]![0]!["index"]!.GetValue<string>()
            );
            var cliStatus = Cli.Run(
                ["source", "status", "--root", fixture.Root, "--offline", "--json"],
                env
            );
            Assert.Equal(
                expected,
                JsonNode.Parse(cliStatus.Stdout)!["data"]![0]!["locations"]![0]![
                    "url"
                ]!.GetValue<string>()
            );
            var server = new Seiko.McpServer.SeikoMcpServer(
                fixture.Root,
                allowMutations: false,
                defaultStore: fixture.StoreDirectory
            );
            var mcpList = CallTool(
                server,
                "source_list",
                new JsonObject { ["root"] = fixture.Root }
            );
            var mcpItem = JsonNode.Parse(ToolText(mcpList))!.AsArray().Single()!;
            Assert.Equal(expected, mcpItem["index"]!.GetValue<string>());
        }
    }

    [WindowsFact]
    public void SourceAdd_DisplaysDistinctFirstSegmentAtDirectoriesAndHashPath()
    {
        using var fixture = new Fixture();
        fixture.WriteConfig("win-x64");
        var tag = Guid.NewGuid().ToString("N")[..12];
        var firstDirectory = $"foo{tag}";
        var secondDirectory = $"bar{tag}";
        var hashDirectory = $"pkg{tag}";
        var firstRelative = $"C:{firstDirectory}@v1/index.json";
        var secondRelative = $"C:{secondDirectory}@v1/index.json";
        var hashRelative = $"C:{hashDirectory}@v1/a b#prod/index.json";
        var hashProdRelative = $"C:{hashDirectory}@v1/artifact#prod";
        var hashTestRelative = $"C:{hashDirectory}@v1/artifact#test";
        var firstResolved = Path.GetFullPath(firstRelative);
        var secondResolved = Path.GetFullPath(secondRelative);
        var hashResolved = Path.GetFullPath(hashRelative);
        var hashProdResolved = Path.GetFullPath(hashProdRelative);
        var hashTestResolved = Path.GetFullPath(hashTestRelative);
        Directory.CreateDirectory(Path.GetDirectoryName(firstResolved)!);
        Directory.CreateDirectory(Path.GetDirectoryName(secondResolved)!);
        Directory.CreateDirectory(Path.GetDirectoryName(hashResolved)!);
        File.WriteAllText(firstResolved, "{\"schemaVersion\":2,\"sei\":[]}");
        File.WriteAllText(secondResolved, "{\"schemaVersion\":2,\"sei\":[]}");
        File.WriteAllText(hashResolved, "{\"schemaVersion\":2,\"sei\":[]}");
        File.WriteAllText(hashProdResolved, "{\"schemaVersion\":2,\"sei\":[]}");
        File.WriteAllText(hashTestResolved, "{\"schemaVersion\":2,\"sei\":[]}");
        try
        {
            var audit = Path.Combine(fixture.Root, "audit.jsonl");
            var server = new Seiko.McpServer.SeikoMcpServer(
                fixture.Root,
                allowMutations: true,
                defaultStore: fixture.StoreDirectory,
                auditLog: audit
            );
            var displays = new Dictionary<string, string>();
            foreach (
                var (id, index) in new[]
                {
                    ("first", firstRelative),
                    ("second", secondRelative),
                    ("hash", hashRelative),
                    ("hashprod", hashProdRelative),
                    ("hashtest", hashTestRelative),
                }
            )
            {
                var add = CallTool(
                    server,
                    "source_add",
                    new JsonObject
                    {
                        ["root"] = fixture.Root,
                        ["id"] = id,
                        ["index"] = index,
                    }
                );
                Assert.False(add["isError"]!.GetValue<bool>());
                var displayed = JsonNode.Parse(ToolText(add))!.AsArray()
                    .Single(node => node!["id"]!.GetValue<string>() == id)!["index"]!
                    .GetValue<string>();
                displays[id] = displayed;
                Assert.NotEqual(index, displayed);
            }

            Assert.Equal(
                "",
                AssertDriveDisplayPrefix(displays["first"], "v1/index.json")
            );
            Assert.Equal(
                "",
                AssertDriveDisplayPrefix(displays["second"], "v1/index.json")
            );
            Assert.Equal(
                "",
                AssertDriveDisplayPrefix(displays["hash"], "v1/a b#prod/index.json")
            );
            AssertFingerprint(
                AssertDriveDisplayPrefix(displays["hashprod"], "v1/artifact#")
            );
            AssertFingerprint(
                AssertDriveDisplayPrefix(displays["hashtest"], "v1/artifact#")
            );

            var entryText = File.ReadAllText(audit);
            Assert.DoesNotContain(firstDirectory, entryText);
            Assert.DoesNotContain(secondDirectory, entryText);
            Assert.DoesNotContain(hashDirectory, entryText);
            Assert.DoesNotContain("artifact#prod", entryText);
            Assert.DoesNotContain("artifact#test", entryText);

            var statuses = new SeikoClient()
                .SourceStatus(fixture.Root, storeRoot: fixture.StoreDirectory)
                .ToDictionary(status => status.Id);
            foreach (var id in displays.Keys)
            {
                Assert.True(statuses[id].Reachable);
                Assert.Equal(displays[id], statuses[id].Selected);
                Assert.Single(statuses[id].Locations, location => location.Url == displays[id]);
            }

            Assert.NotEqual(statuses["first"].Selected, statuses["second"].Selected);
            Assert.NotEqual(statuses["hashprod"].Selected, statuses["hashtest"].Selected);

            var cliList = Cli.Run(
                ["source", "list", "--root", fixture.Root, "--json"],
                new Dictionary<string, string> { ["SEIKO_STORE"] = fixture.StoreDirectory }
            );
            Assert.Equal(0, cliList.ExitCode);
            var cliData = JsonNode.Parse(cliList.Stdout)!["data"]!.AsArray();
            foreach (var (id, displayed) in displays)
            {
                Assert.Equal(
                    displayed,
                    cliData.Single(node => node!["id"]!.GetValue<string>() == id)!["index"]!
                        .GetValue<string>()
                );
            }
        }
        finally
        {
            Directory.Delete(Path.GetDirectoryName(firstResolved)!, true);
            Directory.Delete(Path.GetDirectoryName(secondResolved)!, true);
            Directory.Delete(
                Path.GetDirectoryName(Path.GetDirectoryName(hashResolved)!)!,
                true
            );
        }
    }
}

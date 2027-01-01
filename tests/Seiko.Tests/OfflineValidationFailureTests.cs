using System.Text.Json.Nodes;
using Seiko.McpServer;
using Xunit;
using static Seiko.Tests.TestMcp;

namespace Seiko.Tests;

public sealed class OfflineValidationFailureTests
{
    private static void AddHello(Fixture fixture)
    {
        fixture.AddSei(
            "hello",
            new VersionFixture
            {
                Version = "1.0.0",
                Artifacts = [new ArtifactFixture { Files = { ["hello.txt"] = "one" } }],
            },
            new VersionFixture
            {
                Version = "2.0.0",
                Artifacts = [new ArtifactFixture { Files = { ["hello.txt"] = "two" } }],
            }
        );
    }

    private static string LockPath(Fixture fixture) =>
        Path.Combine(fixture.Root, "seiko.lock");

    private static void AddMultiPlatformDemo(Fixture fixture)
    {
        fixture.AddSei(
            "demo",
            new VersionFixture
            {
                Version = "1.0.0",
                Artifacts =
                [
                    new ArtifactFixture
                    {
                        Rid = "win-x64",
                        Files = { ["demo.txt"] = "win" },
                    },
                    new ArtifactFixture
                    {
                        Rid = "linux-x64",
                        Files = { ["demo.txt"] = "linux" },
                    },
                ],
            }
        );
    }

    [Fact]
    public void LockCheck_OfflineDifference_CarriesCacheSourceInCoreCliAndMcp()
    {
        using var fixture = new Fixture();
        using var server = new TestHttpServer(fixture.SourceDirectory);
        AddHello(fixture);
        fixture.WriteHttpConfig(
            server.BaseUrl,
            "win-x64",
            new SpecFixture("hello", "[1.0.0]")
        );
        var client = new SeikoClient();
        client.Lock(fixture.Root, fixture.StoreDirectory);
        var lockPath = LockPath(fixture);
        var before = File.ReadAllBytes(lockPath);
        fixture.WriteHttpConfig(
            server.BaseUrl,
            "win-x64",
            new SpecFixture("hello", "[2.0.0]")
        );
        var requestsBefore = server.Requests.Count;

        var error = Assert.Throws<SeikoException>(() =>
            client.Lock(fixture.Root, fixture.StoreDirectory, check: true, offline: true)
        );

        Assert.Equal("lock", error.Code);
        Assert.Contains("lock check failed", error.Message);
        Assert.Contains(SeikoClient.OfflineCacheWarning, error.Message);
        Assert.Equal(requestsBefore, server.Requests.Count);
        Assert.Equal(before, File.ReadAllBytes(lockPath));

        var (jsonOut, jsonErr, jsonExit) = Cli.Run([
            "lock",
            "--check",
            "--offline",
            "--root",
            fixture.Root,
            "--store",
            fixture.StoreDirectory,
            "--json",
            "--quiet",
        ]);

        Assert.True(jsonExit == 1, $"exit {jsonExit}\nstderr:\n{jsonErr}\nstdout:\n{jsonOut}");
        Assert.True(string.IsNullOrEmpty(jsonErr), $"stderr:\n{jsonErr}");
        var jsonError = JsonNode.Parse(jsonOut)!["error"]!.AsObject();
        Assert.Equal("lock", jsonError["code"]!.GetValue<string>());
        Assert.Contains(
            "lock check failed",
            jsonError["message"]!.GetValue<string>()
        );
        Assert.Contains(
            SeikoClient.OfflineCacheWarning,
            jsonError["message"]!.GetValue<string>()
        );

        var (_, humanErr, humanExit) = Cli.Run([
            "lock",
            "--check",
            "--offline",
            "--root",
            fixture.Root,
            "--store",
            fixture.StoreDirectory,
            "--quiet",
        ]);

        Assert.True(
            humanExit == 1,
            $"exit {humanExit}\nstderr:\n{humanErr}"
        );
        Assert.Contains("lock check failed", humanErr);
        Assert.Contains(SeikoClient.OfflineCacheWarning, humanErr);

        var mcp = new SeikoMcpServer(fixture.Root, allowMutations: true);
        var toolResult = CallTool(
            mcp,
            "lock",
            new JsonObject
            {
                ["root"] = fixture.Root,
                ["store"] = fixture.StoreDirectory,
                ["check"] = true,
                ["offline"] = true,
            }
        );

        Assert.True(toolResult["isError"]!.GetValue<bool>());
        Assert.Contains("lock check failed", ToolText(toolResult));
        Assert.Contains(SeikoClient.OfflineCacheWarning, ToolText(toolResult));
        Assert.Equal(requestsBefore, server.Requests.Count);
        Assert.Equal(before, File.ReadAllBytes(lockPath));
    }

    [Fact]
    public void SyncLocked_OfflineDifference_CarriesCacheSourceInCoreCliAndMcp()
    {
        using var fixture = new Fixture();
        using var server = new TestHttpServer(fixture.SourceDirectory);
        AddHello(fixture);
        fixture.WriteHttpConfig(
            server.BaseUrl,
            "win-x64",
            new SpecFixture("hello", "[1.0.0]")
        );
        var client = new SeikoClient();
        client.Sync(fixture.Root, fixture.StoreDirectory);
        var lockPath = LockPath(fixture);
        var before = File.ReadAllBytes(lockPath);
        fixture.WriteHttpConfig(
            server.BaseUrl,
            "win-x64",
            new SpecFixture("hello", "[2.0.0]")
        );
        var requestsBefore = server.Requests.Count;

        var error = Assert.Throws<SeikoException>(() =>
            client.Sync(
                fixture.Root,
                fixture.StoreDirectory,
                mode: SyncMode.Locked,
                offline: true
            )
        );

        Assert.Equal("lock", error.Code);
        Assert.Contains("--locked: lock is out of date", error.Message);
        Assert.Contains(SeikoClient.OfflineCacheWarning, error.Message);
        Assert.Equal(requestsBefore, server.Requests.Count);
        Assert.Equal(before, File.ReadAllBytes(lockPath));

        var (jsonOut, jsonErr, jsonExit) = Cli.Run([
            "sync",
            "--locked",
            "--offline",
            "--root",
            fixture.Root,
            "--store",
            fixture.StoreDirectory,
            "--json",
            "--quiet",
        ]);

        Assert.True(jsonExit == 1, $"exit {jsonExit}\nstderr:\n{jsonErr}\nstdout:\n{jsonOut}");
        Assert.True(string.IsNullOrEmpty(jsonErr), $"stderr:\n{jsonErr}");
        var jsonError = JsonNode.Parse(jsonOut)!["error"]!.AsObject();
        Assert.Equal("lock", jsonError["code"]!.GetValue<string>());
        Assert.Contains(
            "--locked: lock is out of date",
            jsonError["message"]!.GetValue<string>()
        );
        Assert.Contains(
            SeikoClient.OfflineCacheWarning,
            jsonError["message"]!.GetValue<string>()
        );

        var (_, humanErr, humanExit) = Cli.Run([
            "sync",
            "--locked",
            "--offline",
            "--root",
            fixture.Root,
            "--store",
            fixture.StoreDirectory,
            "--quiet",
        ]);

        Assert.True(
            humanExit == 1,
            $"exit {humanExit}\nstderr:\n{humanErr}"
        );
        Assert.Contains("--locked: lock is out of date", humanErr);
        Assert.Contains(SeikoClient.OfflineCacheWarning, humanErr);

        var mcp = new SeikoMcpServer(fixture.Root, allowMutations: true);
        var toolResult = CallTool(
            mcp,
            "sync",
            new JsonObject
            {
                ["root"] = fixture.Root,
                ["store"] = fixture.StoreDirectory,
                ["locked"] = true,
                ["offline"] = true,
            }
        );

        Assert.True(toolResult["isError"]!.GetValue<bool>());
        Assert.Contains("--locked: lock is out of date", ToolText(toolResult));
        Assert.Contains(SeikoClient.OfflineCacheWarning, ToolText(toolResult));
        Assert.Equal(requestsBefore, server.Requests.Count);
        Assert.Equal(before, File.ReadAllBytes(lockPath));
    }

    [Fact]
    public void LockDryRunOffline_CoverageShrink_CarriesCacheSourceNote()
    {
        using var fixture = new Fixture();
        AddMultiPlatformDemo(fixture);
        fixture.WriteConfig("win-x64", new SpecFixture("demo", "[1.0.0]"));
        var client = new SeikoClient();
        client.Lock(fixture.Root, fixture.StoreDirectory);
        var lockPath = LockPath(fixture);
        var before = File.ReadAllBytes(lockPath);

        var packagePath = Path.Combine(fixture.SourceDirectory, "sei", "demo.json");
        var node = JsonNode.Parse(File.ReadAllText(packagePath))!;
        var artifacts = node["versions"]![0]!["artifacts"]!.AsArray();
        artifacts.Remove(
            artifacts.Single(item => item!["rid"]?.GetValue<string>() == "linux-x64")
        );
        File.WriteAllText(packagePath, node.ToJsonString());
        fixture.RefreshCatalog();

        var error = Assert.Throws<SeikoException>(() =>
            client.Lock(fixture.Root, fixture.StoreDirectory, dryRun: true, offline: true)
        );

        Assert.Equal("resolve", error.Code);
        Assert.Contains("coverage would shrink", error.Message);
        Assert.Contains(SeikoClient.OfflineCacheWarning, error.Message);
        Assert.Equal(before, File.ReadAllBytes(lockPath));
    }

    [Fact]
    public void SyncDryRunOffline_CompleteCacheResolutionFailure_CarriesCacheSourceNote()
    {
        using var fixture = new Fixture();
        using var server = new TestHttpServer(fixture.SourceDirectory);
        AddHello(fixture);
        fixture.WriteHttpConfig(
            server.BaseUrl,
            "win-x64",
            new SpecFixture("hello", "[1.0.0]")
        );
        var client = new SeikoClient();
        client.Sync(fixture.Root, fixture.StoreDirectory);
        var lockPath = LockPath(fixture);
        var before = File.ReadAllBytes(lockPath);
        fixture.WriteHttpConfig(
            server.BaseUrl,
            "win-x64",
            new SpecFixture("hello", "[9.0.0]")
        );
        var requestsBefore = server.Requests.Count;

        var error = Assert.Throws<SeikoException>(() =>
            client.Sync(
                fixture.Root,
                fixture.StoreDirectory,
                dryRun: true,
                offline: true
            )
        );

        Assert.Equal("resolve", error.Code);
        Assert.Contains("no version satisfies", error.Message);
        Assert.Contains(SeikoClient.OfflineCacheWarning, error.Message);
        Assert.Equal(requestsBefore, server.Requests.Count);
        Assert.Equal(before, File.ReadAllBytes(lockPath));
    }

    [Fact]
    public void NoSyncUpdateDryRunOffline_PostCacheFailure_CarriesCacheSourceNote()
    {
        using var fixture = new Fixture();
        using var server = new TestHttpServer(fixture.SourceDirectory);
        AddHello(fixture);
        fixture.WriteHttpConfig(
            server.BaseUrl,
            "win-x64",
            new SpecFixture("hello", "[1.0.0]")
        );
        var client = new SeikoClient();
        client.Sync(fixture.Root, fixture.StoreDirectory);
        var lockPath = LockPath(fixture);
        var before = File.ReadAllBytes(lockPath);
        fixture.WriteHttpConfig(
            server.BaseUrl,
            "win-x64",
            new SpecFixture("hello", "[9.0.0]")
        );
        var requestsBefore = server.Requests.Count;

        var error = Assert.Throws<SeikoException>(() =>
            client.Update(
                fixture.Root,
                "hello",
                storeRoot: fixture.StoreDirectory,
                dryRun: true,
                offline: true,
                noSync: true
            )
        );

        Assert.Equal("resolve", error.Code);
        Assert.Contains("no version satisfies", error.Message);
        Assert.Contains(SeikoClient.OfflineCacheWarning, error.Message);
        Assert.Equal(requestsBefore, server.Requests.Count);
        Assert.Equal(before, File.ReadAllBytes(lockPath));
    }

    [Fact]
    public void AddDryRunOffline_PostCacheFailure_CarriesCacheSourceNote()
    {
        using var fixture = new Fixture();
        using var server = new TestHttpServer(fixture.SourceDirectory);
        AddHello(fixture);
        fixture.WriteHttpConfig(
            server.BaseUrl,
            "win-x64",
            new SpecFixture("hello", "[1.0.0]")
        );
        var client = new SeikoClient();
        client.Sync(fixture.Root, fixture.StoreDirectory);
        var lockPath = LockPath(fixture);
        var before = File.ReadAllBytes(lockPath);
        var requestsBefore = server.Requests.Count;

        var error = Assert.Throws<SeikoException>(() =>
            client.Add(
                fixture.Root,
                "hello@[9.0.0]",
                storeRoot: fixture.StoreDirectory,
                dryRun: true,
                offline: true
            )
        );

        Assert.Equal("resolve", error.Code);
        Assert.Contains("no version satisfies", error.Message);
        Assert.Contains(SeikoClient.OfflineCacheWarning, error.Message);
        Assert.Equal(requestsBefore, server.Requests.Count);
        Assert.Equal(before, File.ReadAllBytes(lockPath));
    }

    [Fact]
    public void SyncLockedOffline_MissingCachedArtifacts_CarriesCacheSourceNote()
    {
        using var fixture = new Fixture();
        using var server = new TestHttpServer(fixture.SourceDirectory);
        AddHello(fixture);
        fixture.WriteHttpConfig(
            server.BaseUrl,
            "win-x64",
            new SpecFixture("hello", "[1.0.0]")
        );
        var client = new SeikoClient();
        client.Sync(fixture.Root, fixture.StoreDirectory);
        var digest = client.ReadLock(fixture.Root)!.Sei.Single().Artifact.Sha256;
        Directory.Delete(Path.Combine(fixture.StoreDirectory, digest), recursive: true);
        var requestsBefore = server.Requests.Count;

        var error = Assert.Throws<SeikoException>(() =>
            client.Sync(
                fixture.Root,
                fixture.StoreDirectory,
                mode: SyncMode.Locked,
                offline: true
            )
        );

        Assert.Equal("source", error.Code);
        Assert.Contains("missing cached artifacts", error.Message);
        Assert.Contains("hello 1.0.0", error.Message);
        Assert.Contains(SeikoClient.OfflineCacheWarning, error.Message);
        Assert.Equal(requestsBefore, server.Requests.Count);
        Assert.True(File.Exists(Path.Combine(fixture.Root, "hello.txt")));
    }

    [Fact]
    public void SyncFrozenOffline_UnsupportedCurrentPlatform_CarriesCacheSourceNote()
    {
        using var fixture = new Fixture();
        using var server = new TestHttpServer(fixture.SourceDirectory);
        fixture.AddSei(
            "linux-only",
            new VersionFixture
            {
                Version = "1.0.0",
                Artifacts =
                [
                    new ArtifactFixture
                    {
                        Rid = "linux-x64",
                        Files = { ["linux.txt"] = "linux" },
                    },
                ],
            }
        );
        fixture.WriteHttpConfig(
            server.BaseUrl,
            "win-x64",
            new SpecFixture("linux-only", "[1.0.0]")
        );
        var client = new SeikoClient();
        client.Lock(fixture.Root, fixture.StoreDirectory);
        var requestsBefore = server.Requests.Count;

        var error = Assert.Throws<SeikoException>(() =>
            client.Sync(
                fixture.Root,
                fixture.StoreDirectory,
                mode: SyncMode.Frozen,
                offline: true
            )
        );

        Assert.Equal("resolve", error.Code);
        Assert.Contains("current platform 'win-x64' has no solution", error.Message);
        Assert.Contains(SeikoClient.OfflineCacheWarning, error.Message);
        Assert.Equal(requestsBefore, server.Requests.Count);
    }

    [Fact]
    public void LockCheckOffline_MissingMetadata_CarriesCacheSourceNoteAndStaysIncomplete()
    {
        using var fixture = new Fixture();
        using var server = new TestHttpServer(fixture.SourceDirectory);
        AddHello(fixture);
        fixture.WriteHttpConfig(
            server.BaseUrl,
            "win-x64",
            new SpecFixture("hello", "[1.0.0]")
        );
        var client = new SeikoClient();
        client.Lock(fixture.Root, fixture.StoreDirectory);
        File.Delete(
            MetadataCache.PathFor(
                fixture.StoreDirectory,
                server.BaseUrl.TrimEnd('/') + "/sei/hello.json"
            )
        );
        var requestsBefore = server.Requests.Count;

        var error = Assert.Throws<SeikoException>(() =>
            client.Lock(fixture.Root, fixture.StoreDirectory, check: true, offline: true)
        );

        Assert.Equal("source", error.Code);
        Assert.Contains("validation incomplete", error.Message);
        Assert.Contains("hello", error.Message);
        Assert.Contains(SeikoClient.OfflineCacheWarning, error.Message);
        Assert.Equal(requestsBefore, server.Requests.Count);
    }

    [Fact]
    public void RollbackOffline_MissingCachedArtifacts_CarriesCacheSourceNote()
    {
        using var fixture = new Fixture();
        using var server = new TestHttpServer(fixture.SourceDirectory);
        AddHello(fixture);
        fixture.WriteHttpConfig(
            server.BaseUrl,
            "win-x64",
            new SpecFixture("hello", "[1.0.0]")
        );
        var client = new SeikoClient();
        client.Sync(fixture.Root, fixture.StoreDirectory);
        var firstSha = client.ReadLock(fixture.Root)!.Sei.Single().Artifact.Sha256;
        fixture.WriteHttpConfig(
            server.BaseUrl,
            "win-x64",
            new SpecFixture("hello", "[2.0.0]")
        );
        client.Sync(fixture.Root, fixture.StoreDirectory);
        Directory.Delete(Path.Combine(fixture.StoreDirectory, firstSha), recursive: true);
        var requestsBefore = server.Requests.Count;

        var error = Assert.Throws<SeikoException>(() =>
            client.Rollback(
                fixture.Root,
                fixture.StoreDirectory,
                toGeneration: 1,
                offline: true
            )
        );

        Assert.Equal("source", error.Code);
        Assert.Contains("missing cached artifacts", error.Message);
        Assert.Contains(SeikoClient.OfflineCacheWarning, error.Message);
        Assert.Equal(requestsBefore, server.Requests.Count);
    }
}

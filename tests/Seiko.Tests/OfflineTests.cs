using System.Text.Json.Nodes;
using Seiko.McpServer;
using Xunit;
using static Seiko.Tests.TestMcp;

namespace Seiko.Tests;

public sealed class OfflineTests
{
    [Fact]
    public void Sync_OfflineRequiresLockedOrFrozen()
    {
        using var fixture = new Fixture();
        Seed(fixture);

        var error = Assert.Throws<SeikoException>(() =>
            new SeikoClient().Sync(fixture.Root, fixture.StoreDirectory, offline: true)
        );

        Assert.Equal("source", error.Code);
        Assert.Contains("--locked", error.Message);
    }

    [Fact]
    public void Sync_LockedOfflineReplaysWithoutTheServer()
    {
        using var fixture = new Fixture();
        using var server = new TestHttpServer(fixture.SourceDirectory);
        Seed(fixture, server.BaseUrl);
        var client = new SeikoClient();
        client.Sync(fixture.Root, fixture.StoreDirectory);

        var result = client.Sync(
            fixture.Root,
            fixture.StoreDirectory,
            mode: SyncMode.Locked,
            offline: true
        );

        Assert.Equal(1, result.SeiInstalled);
        Assert.Equal("hello", File.ReadAllText(Path.Combine(fixture.Root, "hello.txt")));
    }

    [Fact]
    public void Sync_LockedOfflineUsesCachedHttpMetadata()
    {
        using var fixture = new Fixture();
        using var server = new TestHttpServer(fixture.SourceDirectory);
        Seed(fixture, server.BaseUrl);
        var client = new SeikoClient();
        client.Sync(fixture.Root, fixture.StoreDirectory);
        Assert.NotEmpty(
            Directory.EnumerateFiles(Path.Combine(fixture.StoreDirectory, ".metadata"))
        );

        var result = client.Sync(
            fixture.Root,
            fixture.StoreDirectory,
            mode: SyncMode.Locked,
            offline: true
        );

        Assert.Equal(1, result.SeiInstalled);
    }

    [Fact]
    public void Sync_LockedOfflineListsAllMissingMetadataAtOnce()
    {
        using var fixture = new Fixture();
        using var server = new TestHttpServer(fixture.SourceDirectory);
        fixture.AddSei(
            "a",
            new VersionFixture
            {
                Version = "1.0.0",
                Artifacts = [new ArtifactFixture { Files = { ["a.txt"] = "a" } }],
            }
        );
        fixture.AddSei(
            "b",
            new VersionFixture
            {
                Version = "1.0.0",
                Artifacts = [new ArtifactFixture { Files = { ["b.txt"] = "b" } }],
            }
        );
        fixture.WriteHttpConfig(server.BaseUrl, "win-x64", new SpecFixture("a", "[1.0.0]"));
        var client = new SeikoClient();
        client.Sync(fixture.Root, fixture.StoreDirectory);
        Directory.Delete(Path.Combine(fixture.StoreDirectory, ".metadata"), recursive: true);

        var error = Assert.Throws<SeikoException>(() =>
            client.Sync(fixture.Root, fixture.StoreDirectory, mode: SyncMode.Locked, offline: true)
        );

        Assert.Equal("source", error.Code);
        // A replay only reads per-name metadata; the root index is not needed.
        Assert.Contains("sei/a.json", error.Message);
    }

    [Fact]
    public void Sync_LockedOfflineListsMissingArtifactsAtOnce()
    {
        using var fixture = new Fixture();
        using var server = new TestHttpServer(fixture.SourceDirectory);
        Seed(fixture, server.BaseUrl);
        var client = new SeikoClient();
        client.Sync(fixture.Root, fixture.StoreDirectory);
        var digest = client.ReadLock(fixture.Root)!.Sei.Single().Artifact.Sha256;
        Directory.Delete(Path.Combine(fixture.StoreDirectory, digest), recursive: true);

        var error = Assert.Throws<SeikoException>(() =>
            client.Sync(fixture.Root, fixture.StoreDirectory, mode: SyncMode.Locked, offline: true)
        );

        Assert.Equal("source", error.Code);
        Assert.Contains("missing cached artifacts", error.Message);
        Assert.Contains("hello 1.0.0", error.Message);
        Assert.True(File.Exists(Path.Combine(fixture.Root, "hello.txt")));
    }

    [Fact]
    public void Sync_LockedOfflineFailsWhenMetadataIsNotCached()
    {
        using var fixture = new Fixture();
        using var server = new TestHttpServer(fixture.SourceDirectory);
        Seed(fixture, server.BaseUrl);
        var client = new SeikoClient();
        client.Sync(fixture.Root, fixture.StoreDirectory);
        Directory.Delete(Path.Combine(fixture.StoreDirectory, ".metadata"), recursive: true);

        var error = Assert.Throws<SeikoException>(() =>
            client.Sync(fixture.Root, fixture.StoreDirectory, mode: SyncMode.Locked, offline: true)
        );

        Assert.Equal("source", error.Code);
        Assert.Contains("missing cached metadata", error.Message);
    }

    [Fact]
    public void Sync_FrozenOfflineReplays()
    {
        using var fixture = new Fixture();
        Seed(fixture);
        var client = new SeikoClient();
        client.Sync(fixture.Root, fixture.StoreDirectory);

        var result = client.Sync(
            fixture.Root,
            fixture.StoreDirectory,
            mode: SyncMode.Frozen,
            offline: true
        );

        Assert.Equal(1, result.SeiInstalled);
    }

    [Fact]
    public void Add_OfflineUsesPureLocalSourceWithoutDryRun()
    {
        using var fixture = new Fixture();
        Seed(fixture);

        var result = new SeikoClient().Add(
            fixture.Root,
            "hello",
            storeRoot: fixture.StoreDirectory,
            offline: true
        );

        Assert.Equal(1, result.SeiInstalled);
        Assert.Equal(
            "hello",
            File.ReadAllText(Path.Combine(fixture.Root, "hello.txt"))
        );
        Assert.Single(ConfigLoader.Load(fixture.Root).Sei);
        Assert.NotNull(Seiko.LockV3.LockFile.Read(Path.Combine(fixture.Root, "seiko.lock")));
    }

    [Fact]
    public void Add_DryRunOfflineUsesTheCache()
    {
        using var fixture = new Fixture();
        Seed(fixture);
        var client = new SeikoClient();
        client.Sync(fixture.Root, fixture.StoreDirectory);

        var result = client.Add(
            fixture.Root,
            "hello",
            storeRoot: fixture.StoreDirectory,
            dryRun: true,
            offline: true
        );

        Assert.Contains(result.Preview!.Changes, change => change.Action == "keep");
        Assert.Equal("[1.0.0]", Assert.Single(ConfigLoader.Load(fixture.Root).Sei).Version);
        Assert.Equal("1.0.0", client.ReadLock(fixture.Root)!.Sei.Single().Version);
    }

    [Fact]
    public void Info_OfflineUsesOnlyTheCache()
    {
        using var fixture = new Fixture();
        using var server = new TestHttpServer(fixture.SourceDirectory);
        Seed(fixture, server.BaseUrl);
        var client = new SeikoClient();
        client.Sync(fixture.Root, fixture.StoreDirectory);

        var info = client.Info(
            fixture.Root,
            "hello",
            offline: true,
            storeRoot: fixture.StoreDirectory
        );

        Assert.Equal("hello", info.Name);
    }

    [Fact]
    public void Sync_LockedOfflineAcceptsARecordedNotFoundFromAnEarlierSource()
    {
        using var fixture = new Fixture();
        using var first = new TestHttpServer(fixture.SourceDirectory);
        using var second = new TestHttpServer(fixture.SourceDirectory);
        Seed(fixture);
        var firstIndex = Path.Combine(fixture.SourceDirectory, "index.json").Replace('\\', '/');
        File.WriteAllText(
            Path.Combine(fixture.Root, "seiko.conf"),
            $$"""
            schemaVersion = {{SeikoConfig.CurrentSchemaVersion}}
            sources = [
              { id = "first", index = "{{first.BaseUrl}}subset/missing-index.json" },
              { id = "second", index = "{{second.BaseUrl}}index.json" }
            ]
            rid = "win-x64"
            sei = [ { name = "hello", version = "[1.0.0]" } ]
            """
        );
        // The first source serves an index in a subdirectory that has no sei
        // entries, so the package is a 404 there and comes from the second
        // source; that 404 must not break the offline replay.
        Directory.CreateDirectory(Path.Combine(fixture.SourceDirectory, "subset"));
        File.WriteAllText(
            Path.Combine(fixture.SourceDirectory, "subset", "missing-index.json"),
            """{"schemaVersion":2,"sei":[]}"""
        );
        var client = new SeikoClient();
        client.Sync(fixture.Root, fixture.StoreDirectory);
        Assert.Equal("second", client.ReadLock(fixture.Root)!.Sei.Single().Source);

        var result = client.Sync(
            fixture.Root,
            fixture.StoreDirectory,
            mode: SyncMode.Locked,
            offline: true
        );

        Assert.Equal(1, result.SeiInstalled);
    }

    [Fact]
    public void Info_OfflineFailsWhenTheEntryIsNotCached()
    {
        using var fixture = new Fixture();
        using var server = new TestHttpServer(fixture.SourceDirectory);
        Seed(fixture, server.BaseUrl);
        var client = new SeikoClient();
        client.Sync(fixture.Root, fixture.StoreDirectory);
        Directory.Delete(Path.Combine(fixture.StoreDirectory, ".metadata"), recursive: true);

        var error = Assert.Throws<SeikoException>(() =>
            client.Info(fixture.Root, "hello", offline: true, storeRoot: fixture.StoreDirectory)
        );

        Assert.Equal("source", error.Code);
        Assert.Contains("sei/hello.json", error.Message);
    }

    [Fact]
    public void Offline_ResolvesRelativeLocalIndexesAgainstTheRoot()
    {
        using var fixture = new Fixture();
        using var server = new TestHttpServer(fixture.SourceDirectory);

        // The local source owns app and names dep; dep exists only in the HTTP
        // source and is not cached. `info` only reads the name, so the local
        // index (resolved against the root, not the process cwd) answers and
        // the uncached dependency does not matter.
        fixture.AddSei(
            "app",
            new VersionFixture
            {
                Version = "1.0.0",
                Dependencies = [new DepFixture("dep", "*")],
                Artifacts = [new ArtifactFixture { Files = { ["app.txt"] = "app" } }],
            }
        );
        fixture.WriteConfig("win-x64", new SpecFixture("app", "*"));
        var relative = Path.GetRelativePath(fixture.Root, fixture.SourceDirectory)
            .Replace('\\', '/');
        File.WriteAllText(
            Path.Combine(fixture.Root, "seiko.conf"),
            Config(
                $"{{ id = \"local\", index = \"{relative}/index.json\" }}",
                $"{{ id = \"http\", index = \"{server.BaseUrl}index.json\" }}"
            )
        );

        var info = new SeikoClient().Info(
            fixture.Root,
            "app",
            offline: true,
            storeRoot: fixture.StoreDirectory
        );

        Assert.Equal("app", info.Name);
    }

    [Fact]
    public void Offline_ContinuesPastALocalSourceThatDoesNotHaveTheName()
    {
        using var fixture = new Fixture();
        using var server = new TestHttpServer(fixture.SourceDirectory);

        // The first local source is empty; app lives in the second local one.
        // A local miss must not stop the walk — `info` has to reach the
        // second one instead of reporting the first as a cache gap.
        var empty = Path.Combine(fixture.Root, "empty-index");
        Directory.CreateDirectory(Path.Combine(empty, "sei"));
        File.WriteAllBytes(
            Path.Combine(empty, "index.json"),
            System.Text.Json.JsonSerializer.SerializeToUtf8Bytes(
                new IndexRoot { Sei = [] },
                SeikoJsonContext.Default.IndexRoot
            )
        );
        fixture.AddSei(
            "app",
            new VersionFixture
            {
                Version = "1.0.0",
                Dependencies = [new DepFixture("dep", "*")],
                Artifacts = [new ArtifactFixture { Files = { ["app.txt"] = "app" } }],
            }
        );
        fixture.WriteConfig("win-x64", new SpecFixture("app", "*"));
        File.WriteAllText(
            Path.Combine(fixture.Root, "seiko.conf"),
            Config(
                $"{{ id = \"empty\", index = \"{Path.Combine(empty, "index.json").Replace('\\', '/')}\" }}",
                $"{{ id = \"local\", index = \"{Path.Combine(fixture.SourceDirectory, "index.json").Replace('\\', '/')}\" }}",
                $"{{ id = \"http\", index = \"{server.BaseUrl}index.json\" }}"
            )
        );

        var info = new SeikoClient().Info(
            fixture.Root,
            "app",
            offline: true,
            storeRoot: fixture.StoreDirectory
        );

        Assert.Equal("app", info.Name);
    }

    [Fact]
    public void SyncLockedOffline_ReadsLocalMetadataOnceAcrossPrecheckAndResolve()
    {
        using var fixture = new Fixture();
        Seed(fixture);
        var client = new SeikoClient();
        client.Sync(fixture.Root, fixture.StoreDirectory);
        var reads = new List<string>();

        using (CountLocalReads(reads))
        {
            client.Sync(
                fixture.Root,
                fixture.StoreDirectory,
                mode: SyncMode.Locked,
                offline: true
            );
        }

        Assert.Equal(1, reads.Count(name => name == "hello"));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void AddOfflinePreview_ReadsLocalMetadataOnceAcrossPrecheckAndResolve(bool noSync)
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
        fixture.WriteConfig("win-x64");
        var reads = new List<string>();

        SyncResult result;
        using (CountLocalReads(reads))
        {
            result = new SeikoClient().Add(
                fixture.Root,
                "hello",
                storeRoot: fixture.StoreDirectory,
                dryRun: true,
                offline: true,
                noSync: noSync
            );
        }

        Assert.NotNull(result.Preview);
        Assert.Equal(1, reads.Count(name => name == "hello"));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void RemoveOfflinePreview_ReadsRemainingLocalMetadataOnceAcrossPrecheckAndResolve(
        bool noSync
    )
    {
        using var fixture = new Fixture();
        fixture.AddSei(
            "a",
            new VersionFixture { Version = "1.0.0", Artifacts = [new ArtifactFixture()] }
        );
        fixture.AddSei(
            "b",
            new VersionFixture { Version = "1.0.0", Artifacts = [new ArtifactFixture()] }
        );
        fixture.WriteConfig(
            "win-x64",
            new SpecFixture("a", "[1.0.0]"),
            new SpecFixture("b", "[1.0.0]")
        );
        var client = new SeikoClient();
        client.Sync(fixture.Root, fixture.StoreDirectory);
        var reads = new List<string>();

        SyncResult result;
        using (CountLocalReads(reads))
        {
            result = client.Remove(
                fixture.Root,
                "a",
                storeRoot: fixture.StoreDirectory,
                dryRun: true,
                offline: true,
                noSync: noSync
            );
        }

        Assert.NotNull(result.Preview);
        Assert.Equal(1, reads.Count(name => name == "b"));
    }

    [Theory]
    [InlineData(false, false)]
    [InlineData(true, false)]
    [InlineData(false, true)]
    public void UpdateOfflinePreview_ReadsLocalMetadataOnceAcrossPrecheckAndResolve(
        bool latest,
        bool noSync
    )
    {
        using var fixture = new Fixture();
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
        fixture.WriteConfig("win-x64", new SpecFixture("hello", "[1.0.0]"));
        var client = new SeikoClient();
        client.Sync(fixture.Root, fixture.StoreDirectory);
        var reads = new List<string>();

        SyncResult result;
        using (CountLocalReads(reads))
        {
            result = client.Update(
                fixture.Root,
                "hello",
                latest: latest,
                storeRoot: fixture.StoreDirectory,
                dryRun: true,
                offline: true,
                noSync: noSync
            );
        }

        Assert.NotNull(result.Preview);
        Assert.Equal(1, reads.Count(name => name == "hello"));
    }

    [Fact]
    public void LockCheckOffline_ReadsLocalMetadataOnceAcrossPrecheckAndResolve()
    {
        using var fixture = new Fixture();
        Seed(fixture);
        var client = new SeikoClient();
        client.Lock(fixture.Root, fixture.StoreDirectory);
        var reads = new List<string>();

        using (CountLocalReads(reads))
        {
            client.Lock(fixture.Root, fixture.StoreDirectory, check: true, offline: true);
        }

        Assert.Equal(1, reads.Count(name => name == "hello"));
    }

    [Fact]
    public void LockCheckOffline_ReportsAllMissingMetadataGaps()
    {
        using var fixture = new Fixture();
        using var server = new TestHttpServer(fixture.SourceDirectory);
        fixture.AddSei(
            "a",
            new VersionFixture
            {
                Version = "1.0.0",
                Artifacts = [new ArtifactFixture { Files = { ["a.txt"] = "a" } }],
            }
        );
        fixture.AddSei(
            "b",
            new VersionFixture
            {
                Version = "1.0.0",
                Artifacts = [new ArtifactFixture { Files = { ["b.txt"] = "b" } }],
            }
        );
        fixture.WriteHttpConfig(
            server.BaseUrl,
            "win-x64",
            new SpecFixture("a", "[1.0.0]"),
            new SpecFixture("b", "[1.0.0]")
        );
        var client = new SeikoClient();
        client.Lock(fixture.Root, fixture.StoreDirectory);
        foreach (var name in new[] { "a", "b" })
        {
            File.Delete(
                MetadataCache.PathFor(
                    fixture.StoreDirectory,
                    server.BaseUrl.TrimEnd('/') + $"/sei/{name}.json"
                )
            );
        }

        var error = Assert.Throws<SeikoException>(() =>
            client.Lock(fixture.Root, fixture.StoreDirectory, check: true, offline: true)
        );

        Assert.Equal("source", error.Code);
        Assert.Contains("validation incomplete", error.Message);
        Assert.Contains("sei/a.json from source 'http'", error.Message);
        Assert.Contains("sei/b.json from source 'http'", error.Message);
        Assert.Contains(SeikoClient.OfflineCacheWarning, error.Message);
    }

    private static void AddWinOnlyDemo(Fixture fixture)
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
                ],
            }
        );
    }

    [Fact]
    public void LockOffline_AutoCoverage_AllowsDevicePlatformWithoutSolution()
    {
        using var fixture = new Fixture();
        AddWinOnlyDemo(fixture);
        fixture.WriteConfig("linux-x64", new SpecFixture("demo", "[1.0.0]"));
        var client = new SeikoClient();
        var lockPath = Path.Combine(fixture.Root, "seiko.lock");

        var preview = client.Lock(
            fixture.Root,
            fixture.StoreDirectory,
            dryRun: true,
            offline: true
        );

        Assert.True(preview.Changed);
        Assert.False(preview.Written);
        Assert.True(preview.OfflineCacheBased);
        Assert.Contains(SeikoClient.OfflineCacheWarning, preview.Warnings);
        Assert.Contains(
            preview.LockChanges,
            change =>
                change.Action == "add"
                && change.Name == "demo"
                && change.Platform == "win-x64"
        );
        Assert.False(File.Exists(lockPath));

        var written = client.Lock(fixture.Root, fixture.StoreDirectory, offline: true);

        Assert.True(written.Written);
        Assert.False(written.OfflineCacheBased);
        Assert.DoesNotContain(SeikoClient.OfflineCacheWarning, written.Warnings);
        var locked = Seiko.LockV3.LockFile.Read(lockPath)!;
        Assert.Null(locked.Target);
        Assert.NotNull(locked.Coverage);
        Assert.Equal(["win-x64"], locked.Coverage!.Supported);
        Assert.False(locked.Coverage.Other);
        Assert.True(locked.Slice("win-x64").Supported);
        Assert.Equal("1.0.0", locked.Slice("win-x64").Find("demo")!.Version);
        var before = File.ReadAllBytes(lockPath);

        var check = client.Lock(
            fixture.Root,
            fixture.StoreDirectory,
            check: true,
            offline: true
        );

        Assert.False(check.Written);
        Assert.False(check.Changed);
        Assert.True(check.OfflineCacheBased);
        Assert.Contains(SeikoClient.OfflineCacheWarning, check.Warnings);
        Assert.Equal(before, File.ReadAllBytes(lockPath));
    }

    [Fact]
    public void LockOffline_AutoCoverage_UniversalAndRegenerateAllowDeviceWithoutSolution()
    {
        using var universal = new Fixture();
        AddWinOnlyDemo(universal);
        universal.WriteConfig("linux-x64", new SpecFixture("demo", "[1.0.0]"));
        var client = new SeikoClient();
        var lockPath = Path.Combine(universal.Root, "seiko.lock");

        var result = client.Lock(
            universal.Root,
            universal.StoreDirectory,
            universal: true,
            offline: true
        );

        Assert.True(result.Written);
        var locked = Seiko.LockV3.LockFile.Read(lockPath)!;
        Assert.Null(locked.Target);
        Assert.Equal(["win-x64"], locked.Coverage!.Supported);

        using var regenerate = new Fixture();
        AddWinOnlyDemo(regenerate);
        regenerate.WriteConfig("linux-x64", new SpecFixture("demo", "[1.0.0]"));
        var regenerateLockPath = Path.Combine(regenerate.Root, "seiko.lock");

        var rebuilt = client.Lock(
            regenerate.Root,
            regenerate.StoreDirectory,
            regenerate: true,
            offline: true
        );

        Assert.True(rebuilt.Written);
        var regenerated = Seiko.LockV3.LockFile.Read(regenerateLockPath)!;
        Assert.Null(regenerated.Target);
        Assert.Equal(["win-x64"], regenerated.Coverage!.Supported);
    }

    [Fact]
    public void LockOffline_AutoCoverage_DeviceUnsolvable_SucceedsInCliAndMcp()
    {
        using var fixture = new Fixture();
        AddWinOnlyDemo(fixture);
        fixture.WriteConfig("linux-x64", new SpecFixture("demo", "[1.0.0]"));

        var (stdout, stderr, exitCode) = Cli.Run([
            "lock",
            "--offline",
            "--root",
            fixture.Root,
            "--store",
            fixture.StoreDirectory,
            "--json",
            "--quiet",
        ]);

        Assert.True(
            exitCode == 0,
            $"exit {exitCode}\nstderr:\n{stderr}\nstdout:\n{stdout}"
        );
        Assert.DoesNotContain("sk:", stderr);
        var data = JsonNode.Parse(stdout)!["data"]!;
        Assert.True(data["written"]!.GetValue<bool>());
        Assert.False(data["offlineCacheBased"]!.GetValue<bool>());
        Assert.True(File.Exists(Path.Combine(fixture.Root, "seiko.lock")));

        using var mcpFixture = new Fixture();
        AddWinOnlyDemo(mcpFixture);
        mcpFixture.WriteConfig("linux-x64", new SpecFixture("demo", "[1.0.0]"));
        var server = new SeikoMcpServer(mcpFixture.Root, allowMutations: true);

        var result = CallTool(
            server,
            "lock",
            new JsonObject
            {
                ["root"] = mcpFixture.Root,
                ["store"] = mcpFixture.StoreDirectory,
                ["write"] = true,
                ["offline"] = true,
            }
        );

        Assert.False(result["isError"]!.GetValue<bool>(), ToolText(result));
        var written = JsonNode.Parse(ToolText(result))!.AsObject();
        Assert.True(written["written"]!.GetValue<bool>());
        Assert.False(written["offlineCacheBased"]!.GetValue<bool>());
        Assert.True(File.Exists(Path.Combine(mcpFixture.Root, "seiko.lock")));
    }

    [Fact]
    public void LockOffline_AutoCoverage_StillFailsWhenNoPlatformHasSolutionOrExplicitTargetUnsolvable()
    {
        using var fixture = new Fixture();
        AddWinOnlyDemo(fixture);
        fixture.WriteConfig("linux-x64", new SpecFixture("demo", "[2.0.0]"));
        var client = new SeikoClient();
        var lockPath = Path.Combine(fixture.Root, "seiko.lock");

        var noSolution = Assert.Throws<SeikoException>(() =>
            client.Lock(fixture.Root, fixture.StoreDirectory, offline: true)
        );

        Assert.Equal("resolve", noSolution.Code);
        Assert.Contains("no platform has a valid solution", noSolution.Message);
        Assert.DoesNotContain(SeikoClient.OfflineCacheWarning, noSolution.Message);
        Assert.False(File.Exists(lockPath));

        using var explicitFixture = new Fixture();
        AddWinOnlyDemo(explicitFixture);
        explicitFixture.WriteConfig("linux-x64", new SpecFixture("demo", "[1.0.0]"));

        var explicitError = Assert.Throws<SeikoException>(() =>
            client.Lock(
                explicitFixture.Root,
                explicitFixture.StoreDirectory,
                rids: ["linux-x64"],
                offline: true
            )
        );

        Assert.Equal("resolve", explicitError.Code);
        Assert.True(explicitError.IsUnsolvable);
        Assert.Contains("linux-x64", explicitError.Message);
        Assert.DoesNotContain(SeikoClient.OfflineCacheWarning, explicitError.Message);
        Assert.False(File.Exists(Path.Combine(explicitFixture.Root, "seiko.lock")));
    }

    [Fact]
    public void LockCheckOffline_AutoCoverage_ReportsAllDiscoveredPlatformCacheGaps()
    {
        using var fixture = new Fixture();
        using var server = new TestHttpServer(fixture.SourceDirectory);
        foreach (var name in new[] { "linux-a", "linux-b" })
        {
            fixture.AddSei(
                name,
                new VersionFixture
                {
                    Version = "1.0.0",
                    Artifacts =
                    [
                        new ArtifactFixture { Files = { [name + ".txt"] = name } },
                    ],
                }
            );
        }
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
                        Dependencies =
                        [
                            new DepFixture("linux-a", "[1.0.0]"),
                            new DepFixture("linux-b", "[1.0.0]"),
                        ],
                    },
                ],
            }
        );
        fixture.WriteHttpConfig(
            server.BaseUrl,
            "win-x64",
            new SpecFixture("demo", "[1.0.0]")
        );
        var client = new SeikoClient();
        client.Lock(fixture.Root, fixture.StoreDirectory);
        var lockPath = Path.Combine(fixture.Root, "seiko.lock");
        var locked = Seiko.LockV3.LockFile.Read(lockPath)!;
        Assert.Null(locked.Target);
        Assert.Equal(["linux-x64", "win-x64"], locked.Coverage!.Supported);
        Assert.False(locked.Coverage.Other);
        var before = File.ReadAllBytes(lockPath);
        foreach (var name in new[] { "linux-a", "linux-b" })
        {
            File.Delete(
                MetadataCache.PathFor(
                    fixture.StoreDirectory,
                    server.BaseUrl.TrimEnd('/') + $"/sei/{name}.json"
                )
            );
        }
        var requestsBefore = server.Requests.Count;

        var error = Assert.Throws<SeikoException>(() =>
            client.Lock(
                fixture.Root,
                fixture.StoreDirectory,
                check: true,
                offline: true
            )
        );

        Assert.Equal("source", error.Code);
        Assert.Contains("validation incomplete", error.Message);
        Assert.Contains("sei/linux-a.json from source 'http'", error.Message);
        Assert.Contains("sei/linux-b.json from source 'http'", error.Message);
        Assert.Contains(SeikoClient.OfflineCacheWarning, error.Message);
        Assert.Equal(requestsBefore, server.Requests.Count);
        Assert.Equal(before, File.ReadAllBytes(lockPath));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void RemoveOfflinePreview_ReportsAllMissingMetadataGaps(bool noSync)
    {
        using var fixture = new Fixture();
        using var server = new TestHttpServer(fixture.SourceDirectory);
        foreach (var name in new[] { "a", "b", "c" })
        {
            fixture.AddSei(
                name,
                new VersionFixture
                {
                    Version = "1.0.0",
                    Artifacts =
                    [
                        new ArtifactFixture { Files = { [name + ".txt"] = name } },
                    ],
                }
            );
        }
        fixture.WriteHttpConfig(
            server.BaseUrl,
            "win-x64",
            new SpecFixture("a", "[1.0.0]"),
            new SpecFixture("b", "[1.0.0]"),
            new SpecFixture("c", "[1.0.0]")
        );
        var client = new SeikoClient();
        client.Sync(fixture.Root, fixture.StoreDirectory);
        foreach (var name in new[] { "b", "c" })
        {
            File.Delete(
                MetadataCache.PathFor(
                    fixture.StoreDirectory,
                    server.BaseUrl.TrimEnd('/') + $"/sei/{name}.json"
                )
            );
        }

        var error = Assert.Throws<SeikoException>(() =>
            client.Remove(
                fixture.Root,
                "a",
                storeRoot: fixture.StoreDirectory,
                dryRun: true,
                offline: true,
                noSync: noSync
            )
        );

        Assert.Contains("sei/b.json from source 'http'", error.Message);
        Assert.Contains("sei/c.json from source 'http'", error.Message);
    }

    [Fact]
    public void UpdateLatestOfflinePreview_ReportsAllMissingMetadataGaps()
    {
        using var fixture = new Fixture();
        using var server = new TestHttpServer(fixture.SourceDirectory);
        fixture.AddSei(
            "a",
            new VersionFixture
            {
                Version = "1.0.0",
                Artifacts = [new ArtifactFixture { Files = { ["a.txt"] = "a" } }],
            }
        );
        fixture.AddSei(
            "b",
            new VersionFixture
            {
                Version = "1.0.0",
                Artifacts = [new ArtifactFixture { Files = { ["b.txt"] = "b" } }],
            }
        );
        fixture.WriteHttpConfig(
            server.BaseUrl,
            "win-x64",
            new SpecFixture("a", "[1.0.0]"),
            new SpecFixture("b", "[1.0.0]")
        );
        var client = new SeikoClient();
        client.Sync(fixture.Root, fixture.StoreDirectory);
        foreach (var name in new[] { "a", "b" })
        {
            File.Delete(
                MetadataCache.PathFor(
                    fixture.StoreDirectory,
                    server.BaseUrl.TrimEnd('/') + $"/sei/{name}.json"
                )
            );
        }

        var error = Assert.Throws<SeikoException>(() =>
            client.Update(
                fixture.Root,
                "a",
                latest: true,
                storeRoot: fixture.StoreDirectory,
                dryRun: true,
                offline: true
            )
        );

        Assert.Contains("sei/a.json from source 'http'", error.Message);
        Assert.Contains("sei/b.json from source 'http'", error.Message);
    }

    [Fact]
    public void NoSyncUpdateOfflinePreview_ReportsAllMissingMetadataGaps()
    {
        using var fixture = new Fixture();
        using var server = new TestHttpServer(fixture.SourceDirectory);
        fixture.AddSei(
            "a",
            new VersionFixture
            {
                Version = "1.0.0",
                Artifacts = [new ArtifactFixture { Files = { ["a.txt"] = "a" } }],
            }
        );
        fixture.AddSei(
            "b",
            new VersionFixture
            {
                Version = "1.0.0",
                Artifacts = [new ArtifactFixture { Files = { ["b.txt"] = "b" } }],
            }
        );
        fixture.WriteHttpConfig(
            server.BaseUrl,
            "win-x64",
            new SpecFixture("a", "[1.0.0]"),
            new SpecFixture("b", "[1.0.0]")
        );
        var client = new SeikoClient();
        client.Sync(fixture.Root, fixture.StoreDirectory);
        foreach (var name in new[] { "a", "b" })
        {
            File.Delete(
                MetadataCache.PathFor(
                    fixture.StoreDirectory,
                    server.BaseUrl.TrimEnd('/') + $"/sei/{name}.json"
                )
            );
        }

        var error = Assert.Throws<SeikoException>(() =>
            client.Update(
                fixture.Root,
                "a",
                storeRoot: fixture.StoreDirectory,
                dryRun: true,
                offline: true,
                noSync: true
            )
        );

        Assert.Contains("sei/a.json from source 'http'", error.Message);
        Assert.Contains("sei/b.json from source 'http'", error.Message);
    }

    private static IDisposable CountLocalReads(List<string> reads)
    {
        var hook = typeof(LocalSource).GetProperty(
            "ReadForTests",
            System.Reflection.BindingFlags.Static
                | System.Reflection.BindingFlags.NonPublic
        );
        Assert.NotNull(hook);
        var slot = (AsyncLocal<Action<string>?>)hook!.GetValue(null)!;
        slot.Value = reads.Add;
        return new ResetLocalReads(() => slot.Value = null);
    }

    private sealed class ResetLocalReads(Action restore) : IDisposable
    {
        public void Dispose() => restore();
    }

    private static string Config(params string[] sources) =>
        string.Join(
            "\n",
            "schemaVersion = 2",
            "sources = [",
            "  " + string.Join(",\n  ", sources),
            "]",
            "rid = \"win-x64\"",
            "sei = [",
            "  { name = \"app\", version = \"*\" }",
            "]"
        ) + "\n";

    private static void Seed(Fixture fixture, string? httpBaseUrl = null)
    {
        fixture.AddSei(
            "hello",
            new VersionFixture
            {
                Version = "1.0.0",
                Artifacts = [new ArtifactFixture { Files = { ["hello.txt"] = "hello" } }],
            }
        );
        if (httpBaseUrl is null)
        {
            fixture.WriteConfig("win-x64", new SpecFixture("hello", "[1.0.0]"));
        }
        else
        {
            fixture.WriteHttpConfig(httpBaseUrl, "win-x64", new SpecFixture("hello", "[1.0.0]"));
        }
    }
}

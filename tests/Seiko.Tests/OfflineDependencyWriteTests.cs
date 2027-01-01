using System.Text.Json.Nodes;
using Seiko.McpServer;
using Xunit;
using V3 = Seiko.LockV3;
using static Seiko.Tests.TestMcp;

namespace Seiko.Tests;

public sealed class OfflineDependencyWriteTests
{
    private static string LockPath(Fixture fixture) => Path.Combine(fixture.Root, "seiko.lock");

    private static V3.SeikoLock ReadLock(Fixture fixture) => V3.LockFile.Read(LockPath(fixture))!;

    private static void AddHello(Fixture fixture)
    {
        fixture.AddSei(
            "hello",
            new VersionFixture
            {
                Version = "1.0.0",
                Artifacts =
                [
                    new ArtifactFixture
                    {
                        Files = { ["hello.txt"] = "hello 1" },
                    },
                ],
            }
        );
    }

    private static void AddUpdateHello(Fixture fixture)
    {
        fixture.AddSei(
            "hello",
            new VersionFixture
            {
                Version = "1.0.0",
                Artifacts =
                [
                    new ArtifactFixture
                    {
                        Files = { ["hello.txt"] = "one" },
                    },
                ],
            },
            new VersionFixture
            {
                Version = "2.0.0",
                Artifacts =
                [
                    new ArtifactFixture
                    {
                        Files = { ["hello.txt"] = "two" },
                    },
                ],
            }
        );
    }

    private static string LockedString(Fixture fixture, string name) =>
        ReadLock(fixture).Slice("win-x64").Find(name)?.Version ?? "";

    private static void WriteCachedRoot(Fixture fixture, string baseUrl, string json)
    {
        var index = new Uri(baseUrl.TrimEnd('/') + "/index.json");
        var path = MetadataCache.PathFor(fixture.StoreDirectory, index.AbsoluteUri);
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        File.WriteAllText(path, json);
    }

    [Fact]
    public void OfflineAdd_LocalSourceName_WritesLockAndDeploys()
    {
        using var fixture = new Fixture();
        AddHello(fixture);
        fixture.WriteConfig("win-x64");
        var client = new SeikoClient();

        var result = client.Add(
            fixture.Root,
            "hello",
            storeRoot: fixture.StoreDirectory,
            offline: true
        );

        Assert.Equal(1, result.SeiInstalled);
        Assert.Equal(1, result.FilesDeployed);
        Assert.Equal(
            "hello 1",
            File.ReadAllText(Path.Combine(fixture.Root, "hello.txt"))
        );
        Assert.Equal("1.0.0", LockedString(fixture, "hello"));
        var spec = Assert.Single(ConfigLoader.Load(fixture.Root).Sei);
        Assert.Equal("hello", spec.Name);
        Assert.NotNull(spec.Version);
        Assert.StartsWith("[1.0.0", spec.Version);
    }

    [Fact]
    public void OfflineAdd_LocalSourceName_NoSyncWritesLockWithoutDeploy()
    {
        using var fixture = new Fixture();
        AddHello(fixture);
        fixture.WriteConfig("win-x64");
        var client = new SeikoClient();

        var result = client.Add(
            fixture.Root,
            "hello",
            storeRoot: fixture.StoreDirectory,
            offline: true,
            noSync: true
        );

        Assert.Equal(0, result.FilesDeployed);
        Assert.False(File.Exists(Path.Combine(fixture.Root, "hello.txt")));
        Assert.Equal("1.0.0", LockedString(fixture, "hello"));
        Assert.Contains(ConfigLoader.Load(fixture.Root).Sei, spec => spec.Name == "hello");
    }

    [Fact]
    public void OfflineRemove_LocalSource_UpdatesLockAndDeployment()
    {
        using var fixture = new Fixture();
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
        fixture.WriteConfig(
            "win-x64",
            new SpecFixture("a", "[1.0.0]"),
            new SpecFixture("b", "[1.0.0]")
        );
        var client = new SeikoClient();
        client.Sync(fixture.Root, fixture.StoreDirectory);

        var result = client.Remove(
            fixture.Root,
            "a",
            storeRoot: fixture.StoreDirectory,
            offline: true
        );

        Assert.False(File.Exists(Path.Combine(fixture.Root, "a.txt")));
        Assert.Equal(
            "b",
            File.ReadAllText(Path.Combine(fixture.Root, "b.txt"))
        );
        var lockAfter = ReadLock(fixture);
        Assert.Null(lockAfter.Slice("win-x64").Find("a"));
        Assert.Equal("1.0.0", lockAfter.Slice("win-x64").Find("b")!.Version);
        var spec = Assert.Single(ConfigLoader.Load(fixture.Root).Sei);
        Assert.Equal("b", spec.Name);
        Assert.Equal("b", result.Lock!.Sei.Single().Name);
    }

    [Fact]
    public void OfflineRemove_LocalSourceWithoutExistingLock_WritesLockAndDeploys()
    {
        using var fixture = new Fixture();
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
        fixture.WriteConfig(
            "win-x64",
            new SpecFixture("a", "[1.0.0]"),
            new SpecFixture("b", "[1.0.0]")
        );
        var client = new SeikoClient();
        Assert.False(File.Exists(LockPath(fixture)));

        client.Remove(
            fixture.Root,
            "a",
            storeRoot: fixture.StoreDirectory,
            offline: true
        );

        Assert.Equal("b", Assert.Single(ConfigLoader.Load(fixture.Root).Sei).Name);
        Assert.Equal("1.0.0", LockedString(fixture, "b"));
        Assert.Equal("b", File.ReadAllText(Path.Combine(fixture.Root, "b.txt")));
        Assert.False(File.Exists(Path.Combine(fixture.Root, "a.txt")));
    }

    [Fact]
    public void OfflineRemove_LocalSource_NoSyncUpdatesLockOnly()
    {
        using var fixture = new Fixture();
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
        fixture.WriteConfig(
            "win-x64",
            new SpecFixture("a", "[1.0.0]"),
            new SpecFixture("b", "[1.0.0]")
        );
        var client = new SeikoClient();
        client.Sync(fixture.Root, fixture.StoreDirectory);

        var result = client.Remove(
            fixture.Root,
            "a",
            storeRoot: fixture.StoreDirectory,
            offline: true,
            noSync: true
        );

        Assert.Equal(0, result.FilesDeployed);
        Assert.True(File.Exists(Path.Combine(fixture.Root, "a.txt")));
        Assert.Null(ReadLock(fixture).Slice("win-x64").Find("a"));
        Assert.Equal("1.0.0", LockedString(fixture, "b"));
        Assert.Equal("b", Assert.Single(ConfigLoader.Load(fixture.Root).Sei).Name);
    }

    [Fact]
    public void OfflineUpdateLatest_LocalSource_UpdatesLockAndDeployment()
    {
        using var fixture = new Fixture();
        AddUpdateHello(fixture);
        fixture.WriteConfig("win-x64", new SpecFixture("hello", "[1.0.0]"));
        var client = new SeikoClient();
        client.Sync(fixture.Root, fixture.StoreDirectory);
        Assert.Equal("one", File.ReadAllText(Path.Combine(fixture.Root, "hello.txt")));

        var result = client.Update(
            fixture.Root,
            "hello",
            latest: true,
            storeRoot: fixture.StoreDirectory,
            offline: true
        );

        Assert.Equal("two", File.ReadAllText(Path.Combine(fixture.Root, "hello.txt")));
        Assert.Equal("2.0.0", LockedString(fixture, "hello"));
        Assert.Equal(
            "[2.0.0]",
            Assert.Single(ConfigLoader.Load(fixture.Root).Sei).Version
        );
        Assert.Equal("2.0.0", result.Lock!.Sei.Single().Version);
    }

    [Fact]
    public void OfflineUpdateLatest_LocalSource_NoSyncUpdatesLockOnly()
    {
        using var fixture = new Fixture();
        AddUpdateHello(fixture);
        fixture.WriteConfig("win-x64", new SpecFixture("hello", "[1.0.0]"));
        var client = new SeikoClient();
        client.Sync(fixture.Root, fixture.StoreDirectory);

        var result = client.Update(
            fixture.Root,
            "hello",
            latest: true,
            storeRoot: fixture.StoreDirectory,
            offline: true,
            noSync: true
        );

        Assert.Equal(0, result.FilesDeployed);
        Assert.Equal("one", File.ReadAllText(Path.Combine(fixture.Root, "hello.txt")));
        Assert.Equal("2.0.0", LockedString(fixture, "hello"));
        Assert.Equal(
            "[2.0.0]",
            Assert.Single(ConfigLoader.Load(fixture.Root).Sei).Version
        );
    }


    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void OfflineUpdateLatest_DropsOldVersionsMissingDependency(bool noSync)
    {
        using var fixture = new Fixture();
        fixture.AddSei(
            "demo",
            new VersionFixture
            {
                Version = "1.0.0",
                Dependencies = [new DepFixture("old-helper", null)],
                Artifacts = [new ArtifactFixture { Files = { ["demo.txt"] = "one" } }],
            },
            new VersionFixture
            {
                Version = "2.0.0",
                Artifacts = [new ArtifactFixture { Files = { ["demo.txt"] = "two" } }],
            }
        );
        fixture.AddSei(
            "old-helper",
            new VersionFixture
            {
                Version = "1.0.0",
                Artifacts =
                [
                    new ArtifactFixture { Files = { ["old-helper.txt"] = "helper" } },
                ],
            }
        );
        fixture.WriteConfig("win-x64", new SpecFixture("demo", "[1.0.0]"));
        var client = new SeikoClient();
        client.Sync(fixture.Root, fixture.StoreDirectory);
        Assert.Equal("one", File.ReadAllText(Path.Combine(fixture.Root, "demo.txt")));
        Assert.True(File.Exists(Path.Combine(fixture.Root, "old-helper.txt")));
        // The old version's dependency is gone from the local source; only
        // the replacement version's graph is needed.
        File.Delete(Path.Combine(fixture.SourceDirectory, "sei", "old-helper.json"));
        var rootIndexPath = Path.Combine(fixture.SourceDirectory, "index.json");
        var rootIndex = JsonNode.Parse(File.ReadAllText(rootIndexPath))!.AsObject();
        var names = rootIndex["sei"]!.AsArray();
        names.Remove(names.First(item => item!.GetValue<string>() == "old-helper"));
        File.WriteAllText(rootIndexPath, rootIndex.ToJsonString());
        fixture.RefreshCatalog();

        var result = client.Update(
            fixture.Root,
            "demo",
            latest: true,
            storeRoot: fixture.StoreDirectory,
            offline: true,
            noSync: noSync
        );

        Assert.Equal(
            "[2.0.0]",
            Assert.Single(ConfigLoader.Load(fixture.Root).Sei).Version
        );
        var lockAfter = ReadLock(fixture);
        Assert.Equal("2.0.0", lockAfter.Slice("win-x64").Find("demo")!.Version);
        Assert.Null(lockAfter.Slice("win-x64").Find("old-helper"));
        if (noSync)
        {
            Assert.Equal(0, result.FilesDeployed);
            Assert.Equal("one", File.ReadAllText(Path.Combine(fixture.Root, "demo.txt")));
            Assert.True(File.Exists(Path.Combine(fixture.Root, "old-helper.txt")));
        }
        else
        {
            Assert.Equal("two", File.ReadAllText(Path.Combine(fixture.Root, "demo.txt")));
            Assert.False(File.Exists(Path.Combine(fixture.Root, "old-helper.txt")));
        }
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void OfflineUpdateLatest_OldDeclaredVersionMissingFromLocalSource(bool noSync)
    {
        using var fixture = new Fixture();
        AddUpdateHello(fixture);
        fixture.WriteConfig("win-x64", new SpecFixture("hello", "[1.0.0]"));
        var client = new SeikoClient();
        client.Sync(fixture.Root, fixture.StoreDirectory);
        Assert.Equal("one", File.ReadAllText(Path.Combine(fixture.Root, "hello.txt")));

        // The old declaration still names [1.0.0], but the local index now
        // only advertises the replacement version.
        var seiPath = Path.Combine(fixture.SourceDirectory, "sei", "hello.json");
        var index = JsonNode.Parse(File.ReadAllText(seiPath))!.AsObject();
        var versions = index["versions"]!.AsArray();
        versions.Remove(
            versions.First(item => item!["version"]!.GetValue<string>() == "1.0.0")
        );
        File.WriteAllText(seiPath, index.ToJsonString());
        fixture.RefreshCatalog();

        var result = client.Update(
            fixture.Root,
            "hello",
            latest: true,
            storeRoot: fixture.StoreDirectory,
            offline: true,
            noSync: noSync
        );

        Assert.Equal(
            "[2.0.0]",
            Assert.Single(ConfigLoader.Load(fixture.Root).Sei).Version
        );
        Assert.Equal("2.0.0", LockedString(fixture, "hello"));
        if (noSync)
        {
            Assert.Equal(0, result.FilesDeployed);
            Assert.Equal("one", File.ReadAllText(Path.Combine(fixture.Root, "hello.txt")));
        }
        else
        {
            Assert.Equal("two", File.ReadAllText(Path.Combine(fixture.Root, "hello.txt")));
        }
    }

    [Fact]
    public void OfflineUpdateLatest_ExplicitTargetConflict_ReportsBlockingPlatformAndReason()
    {
        using var fixture = new Fixture();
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
                        Files = { ["demo.txt"] = "one" },
                    },
                ],
            },
            new VersionFixture
            {
                Version = "2.0.0",
                Dependencies = [new DepFixture("helper", "[2.0.0]")],
                Artifacts =
                [
                    new ArtifactFixture
                    {
                        Rid = "win-x64",
                        Files = { ["demo.txt"] = "two" },
                    },
                ],
            }
        );
        fixture.AddSei(
            "helper",
            new VersionFixture
            {
                Version = "1.0.0",
                Artifacts =
                [
                    new ArtifactFixture
                    {
                        Rid = "win-x64",
                        Files = { ["helper.txt"] = "helper" },
                    },
                ],
            }
        );
        fixture.WriteConfig("win-x64", new SpecFixture("demo", "[1.0.0]"));
        var client = new SeikoClient();
        client.Lock(fixture.Root, fixture.StoreDirectory, rids: ["win-x64"]);
        var configPath = Path.Combine(fixture.Root, "seiko.conf");
        var configBefore = File.ReadAllBytes(configPath);
        var lockBefore = File.ReadAllBytes(LockPath(fixture));

        var error = Assert.Throws<SeikoException>(() =>
            client.Update(
                fixture.Root,
                "demo",
                latest: true,
                storeRoot: fixture.StoreDirectory,
                offline: true
            )
        );

        Assert.Equal("resolve", error.Code);
        Assert.Contains(
            "explicit target platform 'win-x64' has no solution: "
                + "version conflict for helper",
            error.Message
        );
        Assert.Equal(configBefore, File.ReadAllBytes(configPath));
        Assert.Equal(lockBefore, File.ReadAllBytes(LockPath(fixture)));
    }

    [Fact]
    public void OfflineUpdateLatest_AllPlatformsUnsolvable_ReportsEveryBlockingPlatform()
    {
        using var fixture = new Fixture();
        fixture.AddSei(
            "alpha",
            new VersionFixture
            {
                Version = "1.0.0",
                Artifacts =
                [
                    new ArtifactFixture
                    {
                        Rid = "win-x64",
                        Files = { ["alpha.txt"] = "one-win" },
                    },
                    new ArtifactFixture
                    {
                        Rid = "linux-x64",
                        Files = { ["alpha.txt"] = "one-linux" },
                    },
                ],
            },
            new VersionFixture
            {
                Version = "2.0.0",
                Artifacts =
                [
                    new ArtifactFixture
                    {
                        Rid = "win-x64",
                        Files = { ["alpha.txt"] = "two-win" },
                        Conflicts = [new DepFixture("beta", "[1.0.0]")],
                    },
                    new ArtifactFixture
                    {
                        Rid = "linux-x64",
                        Files = { ["alpha.txt"] = "two-linux" },
                        Conflicts = [new DepFixture("gamma", "[1.0.0]")],
                    },
                ],
            }
        );
        foreach (var name in new[] { "beta", "gamma" })
        {
            fixture.AddSei(
                name,
                new VersionFixture
                {
                    Version = "1.0.0",
                    Artifacts =
                    [
                        new ArtifactFixture
                        {
                            Files = { [name + ".txt"] = name },
                        },
                    ],
                }
            );
        }
        fixture.WriteConfig(
            "win-x64",
            new SpecFixture("alpha", "*"),
            new SpecFixture("beta", "[1.0.0]"),
            new SpecFixture("gamma", "[1.0.0]")
        );
        var client = new SeikoClient();
        client.Lock(fixture.Root, fixture.StoreDirectory);

        var error = Assert.Throws<SeikoException>(() =>
            client.Update(
                fixture.Root,
                "alpha",
                latest: true,
                storeRoot: fixture.StoreDirectory,
                offline: true
            )
        );

        Assert.Equal("resolve", error.Code);
        Assert.Contains(
            "win-x64: artifact conflict: alpha 2.0.0 cannot coexist with beta 1.0.0",
            error.Message
        );
        Assert.Contains(
            "linux-x64: artifact conflict: alpha 2.0.0 cannot coexist with gamma 1.0.0",
            error.Message
        );
        Assert.Contains("Other: no artifact of alpha 2.0.0 matches rid 'Other'", error.Message);
    }

    [Fact]
    public void OfflineUpdateLatestPreview_PreservesCacheGapFoundDuringPreselection()
    {
        using var fixture = new Fixture();
        using var server = new TestHttpServer(fixture.SourceDirectory);
        fixture.AddSei(
            "a",
            new VersionFixture
            {
                Version = "1.0.0",
                Artifacts =
                [
                    new ArtifactFixture
                    {
                        Rid = "win-x64",
                        Files = { ["a.txt"] = "a-one" },
                    },
                ],
            },
            new VersionFixture
            {
                Version = "2.0.0",
                Artifacts =
                [
                    new ArtifactFixture
                    {
                        Rid = "linux-x64",
                        Files = { ["a.txt"] = "a-two" },
                    },
                ],
            }
        );
        fixture.AddSei(
            "b",
            new VersionFixture
            {
                Version = "1.0.0",
                Artifacts =
                [
                    new ArtifactFixture
                    {
                        Rid = "win-x64",
                        Files = { ["b.txt"] = "b-one" },
                    },
                ],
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
        File.Delete(
            MetadataCache.PathFor(
                fixture.StoreDirectory,
                server.BaseUrl.TrimEnd('/') + "/sei/b.json"
            )
        );
        var requestsBefore = server.Requests.Count;

        var error = Assert.Throws<SeikoException>(() =>
            client.Update(
                fixture.Root,
                latest: true,
                storeRoot: fixture.StoreDirectory,
                dryRun: true,
                offline: true
            )
        );

        Assert.Equal("resolve", error.Code);
        Assert.Contains("no artifact of a 2.0.0 matches rid 'win-x64'", error.Message);
        Assert.Contains("sei/b.json from source 'http'", error.Message);
        Assert.Equal(requestsBefore, server.Requests.Count);
    }

    [Fact]
    public void OfflineUpdateLatestPreview_PreservesSourceFailureFoundDuringPreselection()
    {
        using var fixture = new Fixture();
        fixture.AddSei(
            "a",
            new VersionFixture
            {
                Version = "1.0.0",
                Artifacts =
                [
                    new ArtifactFixture
                    {
                        Rid = "win-x64",
                        Files = { ["a.txt"] = "a-one" },
                    },
                ],
            },
            new VersionFixture
            {
                Version = "2.0.0",
                Artifacts =
                [
                    new ArtifactFixture
                    {
                        Rid = "linux-x64",
                        Files = { ["a.txt"] = "a-two" },
                    },
                ],
            }
        );
        fixture.AddSei(
            "b",
            new VersionFixture
            {
                Version = "1.0.0",
                Artifacts =
                [
                    new ArtifactFixture
                    {
                        Rid = "win-x64",
                        Files = { ["b.txt"] = "b-one" },
                    },
                ],
            }
        );
        fixture.WriteConfig(
            "win-x64",
            new SpecFixture("a", "[1.0.0]"),
            new SpecFixture("b", "[1.0.0]")
        );
        var client = new SeikoClient();
        client.Sync(fixture.Root, fixture.StoreDirectory);
        File.WriteAllText(
            Path.Combine(fixture.SourceDirectory, "sei", "b.json"),
            "{ not json"
        );

        var error = Assert.Throws<SeikoException>(() =>
            client.Update(
                fixture.Root,
                latest: true,
                storeRoot: fixture.StoreDirectory,
                dryRun: true,
                offline: true
            )
        );

        Assert.Equal("source", error.Code);
        Assert.Contains("invalid sei index for b", error.Message);
        Assert.Contains("no artifact of a 2.0.0 matches rid 'win-x64'", error.Message);
    }

    [Fact]
    public void OfflineUpdateLatestNoSyncPreview_ExplicitTargetConflictWithCacheGap_ReportsBoth()
    {
        using var fixture = new Fixture();
        using var server = new TestHttpServer(fixture.SourceDirectory);
        fixture.AddSei(
            "a",
            new VersionFixture
            {
                Version = "1.0.0",
                Artifacts =
                [
                    new ArtifactFixture
                    {
                        Rid = "win-x64",
                        Files = { ["a.txt"] = "a-one" },
                    },
                ],
            },
            new VersionFixture
            {
                Version = "2.0.0",
                Artifacts =
                [
                    new ArtifactFixture
                    {
                        Rid = "linux-x64",
                        Files = { ["a.txt"] = "a-two" },
                    },
                ],
            }
        );
        fixture.AddSei(
            "b",
            new VersionFixture
            {
                Version = "1.0.0",
                Artifacts =
                [
                    new ArtifactFixture
                    {
                        Rid = "win-x64",
                        Files = { ["b.txt"] = "b-one" },
                    },
                ],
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
        client.Lock(fixture.Root, fixture.StoreDirectory, rids: ["win-x64"]);
        Assert.Equal(["win-x64"], ReadLock(fixture).Target!.Rids);
        var cachePath = MetadataCache.PathFor(
            fixture.StoreDirectory,
            server.BaseUrl.TrimEnd('/') + "/sei/b.json"
        );
        Assert.True(File.Exists(cachePath));
        File.Delete(cachePath);
        var configPath = Path.Combine(fixture.Root, "seiko.conf");
        var configBefore = File.ReadAllBytes(configPath);
        var lockBefore = File.ReadAllBytes(LockPath(fixture));
        var requestsBefore = server.Requests.Count;

        var error = Assert.Throws<SeikoException>(() =>
            client.Update(
                fixture.Root,
                latest: true,
                storeRoot: fixture.StoreDirectory,
                dryRun: true,
                offline: true,
                noSync: true
            )
        );

        Assert.Equal("resolve", error.Code);
        Assert.Contains(
            "explicit target platform 'win-x64' has no solution: "
                + "no artifact of a 2.0.0 matches rid 'win-x64'",
            error.Message
        );
        Assert.Contains("sei/b.json from source 'http'", error.Message);
        Assert.Equal(configBefore, File.ReadAllBytes(configPath));
        Assert.Equal(lockBefore, File.ReadAllBytes(LockPath(fixture)));
        Assert.Equal(requestsBefore, server.Requests.Count);
    }

    [Fact]
    public void OfflineUpdateLatestNoSyncPreview_AutoCoverageProtectedConflictWithCacheGap_ReportsBoth()
    {
        using var fixture = new Fixture();
        using var server = new TestHttpServer(fixture.SourceDirectory);
        fixture.AddSei(
            "a",
            new VersionFixture
            {
                Version = "1.0.0",
                Artifacts =
                [
                    new ArtifactFixture
                    {
                        Rid = "win-x64",
                        Files = { ["a.txt"] = "a-one" },
                    },
                ],
            },
            new VersionFixture
            {
                Version = "2.0.0",
                Artifacts =
                [
                    new ArtifactFixture
                    {
                        Rid = "linux-x64",
                        Files = { ["a.txt"] = "a-two" },
                    },
                ],
            }
        );
        fixture.AddSei(
            "b",
            new VersionFixture
            {
                Version = "1.0.0",
                Artifacts =
                [
                    new ArtifactFixture
                    {
                        Rid = "win-x64",
                        Files = { ["b.txt"] = "b-one" },
                    },
                ],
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
        var lockBefore = ReadLock(fixture);
        Assert.Null(lockBefore.Target);
        Assert.Contains("win-x64", lockBefore.Coverage!.Supported);
        File.Delete(
            MetadataCache.PathFor(
                fixture.StoreDirectory,
                server.BaseUrl.TrimEnd('/') + "/sei/b.json"
            )
        );

        var error = Assert.Throws<SeikoException>(() =>
            client.Update(
                fixture.Root,
                latest: true,
                storeRoot: fixture.StoreDirectory,
                dryRun: true,
                offline: true,
                noSync: true
            )
        );

        Assert.Equal("resolve", error.Code);
        Assert.Contains("win-x64", error.Message);
        Assert.Contains("no artifact of a 2.0.0 matches rid 'win-x64'", error.Message);
        Assert.Contains("sei/b.json from source 'http'", error.Message);
    }

    [Fact]
    public void OfflineUpdateLatestNoSyncPreview_OtherProtectedConflictWithCacheGap_ReportsBoth()
    {
        using var fixture = new Fixture();
        using var server = new TestHttpServer(fixture.SourceDirectory);
        fixture.AddSei(
            "a",
            new VersionFixture
            {
                Version = "1.0.0",
                Artifacts =
                [
                    new ArtifactFixture
                    {
                        Rid = "win-x64",
                        Files = { ["a.txt"] = "a-one-win" },
                    },
                    new ArtifactFixture
                    {
                        Files = { ["a.txt"] = "a-one-any" },
                    },
                ],
            },
            new VersionFixture
            {
                Version = "2.0.0",
                Artifacts =
                [
                    new ArtifactFixture
                    {
                        Rid = "win-x64",
                        Files = { ["a.txt"] = "a-two-win" },
                    },
                ],
            }
        );
        fixture.AddSei(
            "b",
            new VersionFixture
            {
                Version = "1.0.0",
                Artifacts =
                [
                    new ArtifactFixture
                    {
                        Files = { ["b.txt"] = "b-one" },
                    },
                ],
            }
        );
        fixture.AddSei(
            "c",
            new VersionFixture
            {
                Version = "1.0.0",
                Artifacts =
                [
                    new ArtifactFixture
                    {
                        Files = { ["c.txt"] = "c-one" },
                    },
                ],
            },
            new VersionFixture
            {
                Version = "2.0.0",
                Artifacts =
                [
                    new ArtifactFixture
                    {
                        Rid = "linux-x64",
                        Files = { ["c.txt"] = "c-two-linux" },
                    },
                    new ArtifactFixture
                    {
                        Files = { ["c.txt"] = "c-two-any" },
                    },
                ],
            }
        );
        fixture.WriteHttpConfig(
            server.BaseUrl,
            "win-x64",
            new SpecFixture("a", "[1.0.0]"),
            new SpecFixture("b", "[1.0.0]"),
            new SpecFixture("c", "[1.0.0]")
        );
        var client = new SeikoClient();
        client.Sync(fixture.Root, fixture.StoreDirectory);
        var lockBefore = ReadLock(fixture);
        Assert.Null(lockBefore.Target);
        Assert.Equal(["win-x64"], lockBefore.Coverage!.Supported);
        Assert.True(lockBefore.Coverage.Other);
        File.Delete(
            MetadataCache.PathFor(
                fixture.StoreDirectory,
                server.BaseUrl.TrimEnd('/') + "/sei/b.json"
            )
        );

        var error = Assert.Throws<SeikoException>(() =>
            client.Update(
                fixture.Root,
                latest: true,
                storeRoot: fixture.StoreDirectory,
                dryRun: true,
                offline: true,
                noSync: true
            )
        );

        Assert.Equal("resolve", error.Code);
        Assert.Contains(
            "current platform 'linux-x64' has no solution: "
                + "no artifact of a 2.0.0 matches rid 'linux-x64'",
            error.Message
        );
        Assert.Contains("Other has no solution", error.Message);
        Assert.DoesNotContain("'*'", error.Message);
        Assert.Contains("sei/b.json from source 'http'", error.Message);
    }

    [Fact]
    public void OfflineUpdateLatestNoSyncPreview_AutoCoverageUnprotectedConflictWithCacheGap_ReportsGapOnly()
    {
        using var fixture = new Fixture();
        using var server = new TestHttpServer(fixture.SourceDirectory);
        fixture.AddSei(
            "a",
            new VersionFixture
            {
                Version = "1.0.0",
                Artifacts =
                [
                    new ArtifactFixture
                    {
                        Rid = "linux-x64",
                        Files = { ["a.txt"] = "a-one" },
                    },
                ],
            },
            new VersionFixture
            {
                Version = "2.0.0",
                Artifacts =
                [
                    new ArtifactFixture
                    {
                        Rid = "linux-x64",
                        Files = { ["a.txt"] = "a-two" },
                    },
                ],
            }
        );
        fixture.AddSei(
            "b",
            new VersionFixture
            {
                Version = "1.0.0",
                Artifacts =
                [
                    new ArtifactFixture
                    {
                        Rid = "linux-x64",
                        Files = { ["b.txt"] = "b-one" },
                    },
                ],
            }
        );
        fixture.WriteHttpConfig(
            server.BaseUrl,
            "linux-x64",
            new SpecFixture("a", "[1.0.0]"),
            new SpecFixture("b", "[1.0.0]")
        );
        var client = new SeikoClient();
        client.Sync(fixture.Root, fixture.StoreDirectory);
        fixture.WriteHttpConfig(
            server.BaseUrl,
            "win-x64",
            new SpecFixture("a", "[1.0.0]"),
            new SpecFixture("b", "[1.0.0]")
        );
        var lockBefore = ReadLock(fixture);
        Assert.Equal(["linux-x64"], lockBefore.Coverage!.Supported);
        Assert.False(lockBefore.Coverage.Other);
        File.Delete(
            MetadataCache.PathFor(
                fixture.StoreDirectory,
                server.BaseUrl.TrimEnd('/') + "/sei/b.json"
            )
        );

        var error = Assert.Throws<SeikoException>(() =>
            client.Update(
                fixture.Root,
                latest: true,
                storeRoot: fixture.StoreDirectory,
                dryRun: true,
                offline: true,
                noSync: true
            )
        );

        Assert.Equal("source", error.Code);
        Assert.Contains("sei/b.json from source 'http'", error.Message);
        Assert.DoesNotContain("has no solution", error.Message);
    }

    [Fact]
    public void OfflineUpdateLatestNoSync_ExplicitMultiTargetUnsolvable_ReportsEveryBlockingRidAndReason()
    {
        using var fixture = new Fixture();
        fixture.AddSei(
            "demo",
            new VersionFixture
            {
                Version = "1.0.0",
                Artifacts =
                [
                    new ArtifactFixture
                    {
                        Rid = "linux-x64",
                        Files = { ["demo.txt"] = "one-linux" },
                    },
                    new ArtifactFixture
                    {
                        Rid = "win-x64",
                        Files = { ["demo.txt"] = "one-win" },
                    },
                ],
            },
            new VersionFixture
            {
                Version = "2.0.0",
                Artifacts =
                [
                    new ArtifactFixture
                    {
                        Rid = "linux-x64",
                        Files = { ["demo.txt"] = "two-linux" },
                        Dependencies = [new DepFixture("helper-linux", "[2.0.0]")],
                    },
                    new ArtifactFixture
                    {
                        Rid = "win-x64",
                        Files = { ["demo.txt"] = "two-win" },
                        Dependencies = [new DepFixture("helper-win", "[2.0.0]")],
                    },
                ],
            }
        );
        foreach (var name in new[] { "helper-linux", "helper-win" })
        {
            fixture.AddSei(
                name,
                new VersionFixture
                {
                    Version = "1.0.0",
                    Artifacts =
                    [
                        new ArtifactFixture
                        {
                            Files = { [name + ".txt"] = name },
                        },
                    ],
                }
            );
        }
        fixture.WriteConfig("win-x64", new SpecFixture("demo", "[1.0.0]"));
        var client = new SeikoClient();
        client.Lock(fixture.Root, fixture.StoreDirectory, rids: ["linux-x64", "win-x64"]);
        Assert.Equal(["linux-x64", "win-x64"], ReadLock(fixture).Target!.Rids);
        var configPath = Path.Combine(fixture.Root, "seiko.conf");
        var configBefore = File.ReadAllBytes(configPath);
        var lockBefore = File.ReadAllBytes(LockPath(fixture));

        var error = Assert.Throws<SeikoException>(() =>
            client.Update(
                fixture.Root,
                "demo",
                latest: true,
                storeRoot: fixture.StoreDirectory,
                offline: true,
                noSync: true
            )
        );

        Assert.Equal("resolve", error.Code);
        Assert.Contains(
            "explicit target platform 'linux-x64' has no solution: "
                + "version conflict for helper-linux",
            error.Message
        );
        Assert.Contains(
            "explicit target platform 'win-x64' has no solution: "
                + "version conflict for helper-win",
            error.Message
        );
        Assert.Equal("hint.resolve", error.HintKey);
        Assert.NotNull(error.InnerException);
        Assert.Contains(
            "explicit target platform 'linux-x64' has no solution: "
                + "version conflict for helper-linux",
            error.InnerException!.Message
        );
        Assert.NotNull(error.InnerException.InnerException);
        Assert.Contains(
            "version conflict for helper-linux",
            error.InnerException.InnerException!.Message
        );
        Assert.Equal(configBefore, File.ReadAllBytes(configPath));
        Assert.Equal(lockBefore, File.ReadAllBytes(LockPath(fixture)));
    }

    [Fact]
    public void OfflineUpdateWithinRange_LocalSource_UpdatesLockAndDeployment()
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
        fixture.WriteConfig("win-x64", new SpecFixture("hello", "[1.0.0,2.0.0]"));

        client.Update(
            fixture.Root,
            "hello",
            storeRoot: fixture.StoreDirectory,
            offline: true
        );

        Assert.Equal("2.0.0", LockedString(fixture, "hello"));
        Assert.Equal("two", File.ReadAllText(Path.Combine(fixture.Root, "hello.txt")));
    }

    [Fact]
    public void OfflineRemove_LocalOriginWithRemoteConfigured_SucceedsWhenRemoteUnused()
    {
        using var fixture = new Fixture();
        using var server = new TestHttpServer(fixture.SourceDirectory);
        fixture.WriteHttpConfig(server.BaseUrl, "win-x64");
        var origin = fixture.WriteOrigin("demo", "1.0.0", "demo.txt", "demo");
        var client = new SeikoClient();
        client.Add(fixture.Root, fixture.Rel(origin), storeRoot: fixture.StoreDirectory);
        Assert.Equal("demo", File.ReadAllText(Path.Combine(fixture.Root, "demo.txt")));
        var requestsBefore = server.Requests.Count;

        client.Remove(
            fixture.Root,
            "demo",
            storeRoot: fixture.StoreDirectory,
            offline: true
        );

        Assert.False(File.Exists(Path.Combine(fixture.Root, "demo.txt")));
        Assert.Empty(ConfigLoader.Load(fixture.Root).Sei);
        Assert.Empty(ConfigLoader.Load(fixture.Root).Origin);
        Assert.Null(ReadLock(fixture).Slice("win-x64").Find("demo"));
        Assert.Equal(requestsBefore, server.Requests.Count);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void OfflineRemove_LocalOriginWithBrokenRemoteRootCache_Succeeds(bool noSync)
    {
        using var fixture = new Fixture();
        using var server = new TestHttpServer(fixture.SourceDirectory);
        fixture.WriteHttpConfig(server.BaseUrl, "win-x64");
        var origin = fixture.WriteOrigin("demo", "1.0.0", "demo.txt", "demo");
        var client = new SeikoClient();
        client.Add(fixture.Root, fixture.Rel(origin), storeRoot: fixture.StoreDirectory);
        Assert.Equal("demo", File.ReadAllText(Path.Combine(fixture.Root, "demo.txt")));
        WriteCachedRoot(fixture, server.BaseUrl, """{"schemaVersion":99,"sei":[]}""");
        var requestsBefore = server.Requests.Count;

        var result = client.Remove(
            fixture.Root,
            "demo",
            storeRoot: fixture.StoreDirectory,
            offline: true,
            noSync: noSync
        );

        Assert.Empty(ConfigLoader.Load(fixture.Root).Sei);
        Assert.Empty(ConfigLoader.Load(fixture.Root).Origin);
        Assert.Null(ReadLock(fixture).Slice("win-x64").Find("demo"));
        Assert.Equal(requestsBefore, server.Requests.Count);
        if (noSync)
        {
            Assert.Equal(0, result.FilesDeployed);
            Assert.True(File.Exists(Path.Combine(fixture.Root, "demo.txt")));
        }
        else
        {
            Assert.False(File.Exists(Path.Combine(fixture.Root, "demo.txt")));
        }
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void OfflineAdd_LocalOriginWithBrokenRemoteRootCache_Succeeds(bool noSync)
    {
        using var fixture = new Fixture();
        using var server = new TestHttpServer(fixture.SourceDirectory);
        fixture.WriteHttpConfig(server.BaseUrl, "win-x64");
        WriteCachedRoot(fixture, server.BaseUrl, """{"schemaVersion":99,"sei":[]}""");
        var origin = fixture.WriteOrigin("demo", "1.0.0", "demo.txt", "demo");
        var client = new SeikoClient();
        var requestsBefore = server.Requests.Count;

        var result = client.Add(
            fixture.Root,
            fixture.Rel(origin),
            storeRoot: fixture.StoreDirectory,
            offline: true,
            noSync: noSync
        );

        var spec = Assert.Single(ConfigLoader.Load(fixture.Root).Sei);
        Assert.Equal("demo", spec.Name);
        Assert.Null(spec.Version);
        Assert.Equal("1.0.0", LockedString(fixture, "demo"));
        Assert.Equal(requestsBefore, server.Requests.Count);
        if (noSync)
        {
            Assert.Equal(0, result.FilesDeployed);
            Assert.False(File.Exists(Path.Combine(fixture.Root, "demo.txt")));
        }
        else
        {
            Assert.Equal("demo", File.ReadAllText(Path.Combine(fixture.Root, "demo.txt")));
        }
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void OfflineUpdateLatest_LocalOriginWithBrokenRemoteRootCache_Succeeds(bool noSync)
    {
        using var fixture = new Fixture();
        using var server = new TestHttpServer(fixture.SourceDirectory);
        fixture.WriteHttpConfig(server.BaseUrl, "win-x64");
        var origin = fixture.WriteOrigin("demo", "1.0.0", "demo.txt", "one");
        var client = new SeikoClient();
        client.Add(fixture.Root, fixture.Rel(origin), storeRoot: fixture.StoreDirectory);
        Assert.Equal("one", File.ReadAllText(Path.Combine(fixture.Root, "demo.txt")));
        fixture.WriteOrigin("demo", "2.0.0", "demo.txt", "two");
        WriteCachedRoot(fixture, server.BaseUrl, """{"seiversion":99}""");
        var requestsBefore = server.Requests.Count;

        var result = client.Update(
            fixture.Root,
            "demo",
            latest: true,
            storeRoot: fixture.StoreDirectory,
            offline: true,
            noSync: noSync
        );

        Assert.Equal(
            "[2.0.0]",
            Assert.Single(ConfigLoader.Load(fixture.Root).Sei).Version
        );
        Assert.Equal("2.0.0", LockedString(fixture, "demo"));
        Assert.Equal(requestsBefore, server.Requests.Count);
        if (noSync)
        {
            Assert.Equal(0, result.FilesDeployed);
            Assert.Equal("one", File.ReadAllText(Path.Combine(fixture.Root, "demo.txt")));
        }
        else
        {
            Assert.Equal("two", File.ReadAllText(Path.Combine(fixture.Root, "demo.txt")));
        }
    }

    [Fact]
    public void OfflineAdd_RemoteRootCacheUnsupportedSchema_StillFailsWhenNeeded()
    {
        using var fixture = new Fixture();
        using var server = new TestHttpServer(fixture.SourceDirectory);
        fixture.WriteHttpConfig(server.BaseUrl, "win-x64");
        WriteCachedRoot(fixture, server.BaseUrl, """{"schemaVersion":99,"sei":[]}""");
        var client = new SeikoClient();
        var requestsBefore = server.Requests.Count;

        var error = Assert.Throws<SeikoException>(() =>
            client.Add(
                fixture.Root,
                "hello",
                storeRoot: fixture.StoreDirectory,
                offline: true
            )
        );

        Assert.Equal("source", error.Code);
        Assert.Contains("schemaVersion 99", error.Message);
        Assert.Empty(ConfigLoader.Load(fixture.Root).Sei);
        Assert.False(File.Exists(LockPath(fixture)));
        Assert.Equal(requestsBefore, server.Requests.Count);
    }

    [Fact]
    public void OfflineAdd_LocalSourceWithBrokenRemoteRootCache_StillFailsCrossSourceCheck()
    {
        using var fixture = new Fixture();
        using var server = new TestHttpServer(fixture.SourceDirectory);
        AddHello(fixture);
        var localIndex = Path.Combine(fixture.SourceDirectory, "index.json").Replace('\\', '/');
        fixture.WriteSourcesConfig(
            [
                Fixture.SourceBlock("local", localIndex),
                Fixture.SourceBlock("http", server.BaseUrl.TrimEnd('/') + "/index.json"),
            ],
            "win-x64"
        );
        WriteCachedRoot(fixture, server.BaseUrl, """{"schemaVersion":99,"sei":[]}""");
        var client = new SeikoClient();
        var beforeConfig = File.ReadAllBytes(Path.Combine(fixture.Root, "seiko.conf"));
        var requestsBefore = server.Requests.Count;

        var error = Assert.Throws<SeikoException>(() =>
            client.Add(
                fixture.Root,
                "hello",
                storeRoot: fixture.StoreDirectory,
                offline: true
            )
        );

        Assert.Equal("source", error.Code);
        Assert.Contains("schemaVersion 99", error.Message);
        Assert.Equal(beforeConfig, File.ReadAllBytes(Path.Combine(fixture.Root, "seiko.conf")));
        Assert.False(File.Exists(LockPath(fixture)));
        Assert.Equal(requestsBefore, server.Requests.Count);
    }

    [Fact]
    public void OfflineAdd_LocalSourceWithRemoteConfigured_RejectsWhenCrossSourceNeedsRemote()
    {
        using var fixture = new Fixture();
        using var server = new TestHttpServer(fixture.SourceDirectory);
        fixture.AddSei(
            "demo",
            new VersionFixture
            {
                Version = "1.0.0",
                Artifacts = [new ArtifactFixture { Files = { ["demo.txt"] = "demo" } }],
            }
        );
        fixture.WriteHttpConfig(
            server.BaseUrl,
            "win-x64",
            new SpecFixture("demo", "[1.0.0]")
        );
        var client = new SeikoClient();
        client.Lock(fixture.Root, fixture.StoreDirectory);
        var indexPath = Path.Combine(fixture.SourceDirectory, "index.json").Replace('\\', '/');
        fixture.WriteSourcesConfig(
            [
                Fixture.SourceBlock("local", indexPath),
                Fixture.SourceBlock("http", server.BaseUrl.TrimEnd('/') + "/index.json"),
            ],
            "win-x64",
            new SpecFixture("demo", "[1.0.0]")
        );
        var configPath = Path.Combine(fixture.Root, "seiko.conf");
        var beforeConfig = File.ReadAllBytes(configPath);
        var beforeLock = File.ReadAllBytes(LockPath(fixture));

        var error = Assert.Throws<SeikoException>(() =>
            client.Add(
                fixture.Root,
                "demo",
                storeRoot: fixture.StoreDirectory,
                offline: true
            )
        );

        Assert.Equal("source", error.Code);
        Assert.Contains("cannot use remote metadata", error.Message);
        Assert.Contains("source 'http'", error.Message);
        Assert.Equal(beforeConfig, File.ReadAllBytes(configPath));
        Assert.Equal(beforeLock, File.ReadAllBytes(LockPath(fixture)));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void OfflineAdd_RemoteCachedMetadata_StillRejected(bool noSync)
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
        var configPath = Path.Combine(fixture.Root, "seiko.conf");
        var beforeConfig = File.ReadAllBytes(configPath);
        var beforeLock = File.ReadAllBytes(LockPath(fixture));
        var requestsBefore = server.Requests.Count;

        var error = Assert.Throws<SeikoException>(() =>
            client.Add(
                fixture.Root,
                "hello",
                storeRoot: fixture.StoreDirectory,
                offline: true,
                noSync: noSync
            )
        );

        Assert.Equal("source", error.Code);
        Assert.Contains("cannot use remote metadata", error.Message);
        Assert.Contains("source 'http'", error.Message);
        Assert.Equal(beforeConfig, File.ReadAllBytes(configPath));
        Assert.Equal(beforeLock, File.ReadAllBytes(LockPath(fixture)));
        Assert.Equal(requestsBefore, server.Requests.Count);
    }

    [Fact]
    public void OfflineRemove_RemoteCachedMetadata_StillRejected()
    {
        using var fixture = new Fixture();
        using var server = new TestHttpServer(fixture.SourceDirectory);
        foreach (var name in new[] { "a", "b" })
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
            new SpecFixture("b", "[1.0.0]")
        );
        var client = new SeikoClient();
        client.Sync(fixture.Root, fixture.StoreDirectory);
        var configPath = Path.Combine(fixture.Root, "seiko.conf");
        var beforeConfig = File.ReadAllBytes(configPath);
        var beforeLock = File.ReadAllBytes(LockPath(fixture));
        var requestsBefore = server.Requests.Count;

        var error = Assert.Throws<SeikoException>(() =>
            client.Remove(
                fixture.Root,
                "a",
                storeRoot: fixture.StoreDirectory,
                offline: true
            )
        );

        Assert.Equal("source", error.Code);
        Assert.Contains("cannot use remote metadata", error.Message);
        Assert.Contains("source 'http'", error.Message);
        Assert.Equal(beforeConfig, File.ReadAllBytes(configPath));
        Assert.Equal(beforeLock, File.ReadAllBytes(LockPath(fixture)));
        Assert.True(File.Exists(Path.Combine(fixture.Root, "a.txt")));
        Assert.Equal(requestsBefore, server.Requests.Count);
    }

    [Fact]
    public void OfflineUpdateLatest_RemoteCachedMetadata_StillRejected()
    {
        using var fixture = new Fixture();
        using var server = new TestHttpServer(fixture.SourceDirectory);
        AddUpdateHello(fixture);
        fixture.WriteHttpConfig(
            server.BaseUrl,
            "win-x64",
            new SpecFixture("hello", "[1.0.0]")
        );
        var client = new SeikoClient();
        client.Sync(fixture.Root, fixture.StoreDirectory);
        var configPath = Path.Combine(fixture.Root, "seiko.conf");
        var beforeConfig = File.ReadAllBytes(configPath);
        var beforeLock = File.ReadAllBytes(LockPath(fixture));
        var requestsBefore = server.Requests.Count;

        var error = Assert.Throws<SeikoException>(() =>
            client.Update(
                fixture.Root,
                "hello",
                latest: true,
                storeRoot: fixture.StoreDirectory,
                offline: true
            )
        );

        Assert.Equal("source", error.Code);
        Assert.Contains("cannot use remote metadata", error.Message);
        Assert.Contains("source 'http'", error.Message);
        Assert.Equal(beforeConfig, File.ReadAllBytes(configPath));
        Assert.Equal(beforeLock, File.ReadAllBytes(LockPath(fixture)));
        Assert.Equal("one", File.ReadAllText(Path.Combine(fixture.Root, "hello.txt")));
        Assert.Equal(requestsBefore, server.Requests.Count);
    }

    [Fact]
    public void OfflineAdd_LocalSourceMissingArtifact_DeployFails()
    {
        using var fixture = new Fixture();
        AddHello(fixture);
        fixture.WriteConfig("win-x64");
        File.Delete(
            Directory.GetFiles(Path.Combine(fixture.SourceDirectory, "artifacts")).Single()
        );
        var client = new SeikoClient();

        var error = Assert.Throws<SeikoException>(() =>
            client.Add(
                fixture.Root,
                "hello",
                storeRoot: fixture.StoreDirectory,
                offline: true
            )
        );

        Assert.Equal("source", error.Code);
        Assert.Contains("artifact", error.Message);
        Assert.False(File.Exists(Path.Combine(fixture.Root, "hello.txt")));
        Assert.Empty(ConfigLoader.Load(fixture.Root).Sei);
        Assert.False(File.Exists(LockPath(fixture)));
    }

    [Fact]
    public void OfflineAdd_LocalSourceMissingArtifact_NoSyncStillSucceeds()
    {
        using var fixture = new Fixture();
        AddHello(fixture);
        fixture.WriteConfig("win-x64");
        File.Delete(
            Directory.GetFiles(Path.Combine(fixture.SourceDirectory, "artifacts")).Single()
        );
        var client = new SeikoClient();

        var result = client.Add(
            fixture.Root,
            "hello",
            storeRoot: fixture.StoreDirectory,
            offline: true,
            noSync: true
        );

        Assert.Equal(0, result.FilesDeployed);
        Assert.Equal("1.0.0", LockedString(fixture, "hello"));
        Assert.Contains(ConfigLoader.Load(fixture.Root).Sei, spec => spec.Name == "hello");
    }

    [Fact]
    public void OfflineUpdate_UnavailableSourceNeededOnlyOnAnotherPlatform_ReportsSourceError()
    {
        using var fixture = new Fixture();
        fixture.AddSei(
            "helper",
            new VersionFixture
            {
                Version = "1.0.0",
                Artifacts =
                [
                    new ArtifactFixture { Files = { ["helper.txt"] = "helper" } },
                ],
            }
        );
        var sourceA = Path.Combine(fixture.Root, "source-a");
        Directory.CreateDirectory(Path.Combine(sourceA, "sei"));
        var aIndexPath = Path.Combine(sourceA, "index.json");
        File.WriteAllText(aIndexPath, """{"schemaVersion":2,"sei":[]}""");
        fixture.WriteOrigin(
            "demo",
            "1.0.0",
            "demo.txt",
            "win",
            fileName: "demo-win.sei"
        );
        fixture.WriteOrigin(
            "demo",
            "1.0.0",
            "demo.txt",
            "linux",
            fileName: "demo-linux.sei",
            dependencies: [("helper", null)]
        );
        var aIndex = aIndexPath.Replace('\\', '/');
        var bIndex = Path.Combine(fixture.SourceDirectory, "index.json").Replace('\\', '/');
        fixture.WriteSourcesConfig(
            [Fixture.SourceBlock("a", aIndex), Fixture.SourceBlock("b", bIndex)],
            "win-x64"
        );
        var configPath = Path.Combine(fixture.Root, "seiko.conf");
        File.WriteAllText(
            configPath,
            $$"""
            schemaVersion = {{SeikoConfig.CurrentSchemaVersion}}
            sources = [
              { id = "a", index = "{{aIndex}}" },
              { id = "b", index = "{{bIndex}}" }
            ]
            rid = "win-x64"
            origin = [
              { name = "demo", paths = ["dist/demo-win.sei", "dist/demo-linux.sei"], selectors = [ { rid = "win-x64" }, { rid = "linux-x64" } ] }
            ]
            sei = [
              { name = "demo" }
            ]
            """
        );
        var client = new SeikoClient();
        client.Sync(fixture.Root, fixture.StoreDirectory);
        Assert.Equal("win", File.ReadAllText(Path.Combine(fixture.Root, "demo.txt")));
        // The current platform's origin file has no dependencies, so its
        // prechecks never need A; the full coverage solve needs helper on
        // linux and must not treat A as an ordinary source that lacks it.
        File.WriteAllText(aIndexPath, """{"schemaVersion":99,"sei":[]}""");
        var configBefore = File.ReadAllBytes(configPath);
        var lockBefore = File.ReadAllBytes(LockPath(fixture));

        var error = Assert.Throws<SeikoException>(() =>
            client.Update(fixture.Root, storeRoot: fixture.StoreDirectory, offline: true)
        );

        Assert.Equal("source", error.Code);
        Assert.Contains("schemaVersion 99", error.Message);
        Assert.Equal(configBefore, File.ReadAllBytes(configPath));
        Assert.Equal(lockBefore, File.ReadAllBytes(LockPath(fixture)));
        Assert.Equal("win", File.ReadAllText(Path.Combine(fixture.Root, "demo.txt")));
    }

    [Fact]
    public void OfflineDependencyWrites_WorkThroughCliAndMcp()
    {
        using var fixture = new Fixture();
        AddHello(fixture);
        fixture.WriteConfig("win-x64");

        var (stdout, stderr, exitCode) = Cli.Run([
            "add",
            "hello",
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
        Assert.Equal(
            "hello 1",
            File.ReadAllText(Path.Combine(fixture.Root, "hello.txt"))
        );
        Assert.Equal("1.0.0", LockedString(fixture, "hello"));

        using var mcpFixture = new Fixture();
        AddHello(mcpFixture);
        mcpFixture.WriteConfig("win-x64");
        var server = new SeikoMcpServer(mcpFixture.Root, allowMutations: true);
        var addResult = CallTool(
            server,
            "add",
            new JsonObject
            {
                ["root"] = mcpFixture.Root,
                ["store"] = mcpFixture.StoreDirectory,
                ["spec"] = "hello",
                ["offline"] = true,
            }
        );
        Assert.False(addResult["isError"]!.GetValue<bool>(), ToolText(addResult));
        Assert.Equal("1.0.0", LockedString(mcpFixture, "hello"));
        Assert.Equal(
            "hello 1",
            File.ReadAllText(Path.Combine(mcpFixture.Root, "hello.txt"))
        );

        var removeResult = CallTool(
            server,
            "remove",
            new JsonObject
            {
                ["root"] = mcpFixture.Root,
                ["store"] = mcpFixture.StoreDirectory,
                ["name"] = "hello",
                ["offline"] = true,
            }
        );
        Assert.False(removeResult["isError"]!.GetValue<bool>(), ToolText(removeResult));
        Assert.Empty(ConfigLoader.Load(mcpFixture.Root).Sei);
        Assert.Null(ReadLock(mcpFixture).Slice("win-x64").Find("hello"));
        Assert.False(File.Exists(Path.Combine(mcpFixture.Root, "hello.txt")));
    }
}

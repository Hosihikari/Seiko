using System.Text.Json;
using System.Text.Json.Nodes;
using Xunit;
using V3 = Seiko.LockV3;

namespace Seiko.Tests;

// M4: state v4 (actual deployed RID), full v3 generation snapshots,
// cross-RID rollback protection and the v3-state transition.
public sealed class LockV3StateTests
{
    private const string ConfigPath = "config/server.properties";

    private static LocalState ReadState(Fixture fixture) =>
        JsonSerializer.Deserialize(
            File.ReadAllBytes(Path.Combine(fixture.Root, ".seiko", "state.json")),
            SeikoJsonContext.Default.LocalState
        )!;

    private static LocalState ReadSnapshotState(Fixture fixture, int generation) =>
        JsonSerializer.Deserialize(
            File.ReadAllBytes(
                Path.Combine(
                    fixture.Root,
                    ".seiko",
                    "generations",
                    generation.ToString(),
                    "state.json"
                )
            ),
            SeikoJsonContext.Default.LocalState
        )!;

    private static V3.SeikoLock ReadLockV3(Fixture fixture) =>
        V3.LockFile.Read(Path.Combine(fixture.Root, "seiko.lock"))!;

    private static string LockPath(Fixture fixture) =>
        Path.Combine(fixture.Root, "seiko.lock");

    private static string SnapshotPath(Fixture fixture, int generation, string name) =>
        Path.Combine(fixture.Root, ".seiko", "generations", generation.ToString(), name);

    private static void RewriteStateAsVersion3(string path)
    {
        var node = JsonNode.Parse(File.ReadAllText(path))!.AsObject();
        node["schemaVersion"] = 3;
        node.Remove("rid");
        File.WriteAllText(path, node.ToJsonString());
    }

    private static void RewriteAllGenerationStatesAsVersion3(Fixture fixture)
    {
        var generations = Path.Combine(fixture.Root, ".seiko", "generations");
        foreach (var directory in Directory.EnumerateDirectories(generations))
        {
            var statePath = Path.Combine(directory, "state.json");
            if (File.Exists(statePath))
            {
                RewriteStateAsVersion3(statePath);
            }
        }
    }

    private static void AddMultiPlatformDemo(Fixture fixture)
    {
        fixture.AddSei(
            "helper",
            new VersionFixture
            {
                Version = "1.0.0",
                Artifacts =
                [
                    new ArtifactFixture
                    {
                        Rid = "linux-x64",
                        Files = { ["helper.txt"] = "helper" },
                    },
                ],
            }
        );
        foreach (var (version, label) in new[] { ("1.0.0", "one"), ("2.0.0", "two") })
        {
            fixture.AddSei(
                "demo",
                new VersionFixture
                {
                    Version = version,
                    Artifacts =
                    [
                        new ArtifactFixture
                        {
                            Rid = "win-x64",
                            Files = { ["demo.txt"] = $"win-{label}" },
                        },
                        new ArtifactFixture
                        {
                            Rid = "linux-x64",
                            Files = { ["demo.txt"] = $"linux-{label}" },
                            Dependencies = [new DepFixture("helper", null)],
                        },
                    ],
                }
            );
        }
    }

    private static void DeleteStoreArtifact(Fixture fixture, string sha256)
    {
        Directory.Delete(Path.Combine(fixture.StoreDirectory, sha256), recursive: true);
        var meta = Path.Combine(fixture.StoreDirectory, ".meta", sha256 + ".json");
        if (File.Exists(meta))
        {
            File.Delete(meta);
        }
    }

    [Fact]
    public void Sync_WritesV4StateWithActualRidAndFullV3GenerationSnapshot()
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
        var client = new SeikoClient();

        client.Sync(fixture.Root, fixture.StoreDirectory);

        var state = ReadState(fixture);
        Assert.Equal(4, state.SchemaVersion);
        Assert.Equal(1, state.Generation);
        Assert.Equal("win-x64", state.Rid);
        Assert.Contains("hello.txt", state.Files.Keys);

        var snapshot = ReadSnapshotState(fixture, 1);
        Assert.Equal(4, snapshot.SchemaVersion);
        Assert.Equal("win-x64", snapshot.Rid);
        Assert.Equal(1, snapshot.Generation);
        Assert.Equal("hello.txt", Assert.Single(snapshot.Files.Keys));

        var rootLock = V3.LockFile.Read(LockPath(fixture))!;
        var snapshotLock = V3.LockFile.Read(SnapshotPath(fixture, 1, "lock.json"))!;
        Assert.Equal(
            V3.LockFile.Serialize(rootLock),
            V3.LockFile.Serialize(snapshotLock)
        );
        Assert.Equal(
            File.ReadAllBytes(Path.Combine(fixture.Root, "seiko.conf")),
            File.ReadAllBytes(SnapshotPath(fixture, 1, "seiko.conf"))
        );
    }

    [Fact]
    public void Sync_UpgradesV3StateKeepingFileRecordsAndAdoptedPreservedMarks()
    {
        using var fixture = new Fixture();
        fixture.AddSei(
            "app",
            new VersionFixture
            {
                Version = "1.0.0",
                Artifacts =
                [
                    new ArtifactFixture
                    {
                        Files = { ["hello.txt"] = "hello", [ConfigPath] = "default" },
                        Preserve = [ConfigPath],
                    },
                ],
            }
        );
        fixture.WriteConfig("win-x64", new SpecFixture("app", "[1.0.0]"));
        var client = new SeikoClient();
        client.Sync(fixture.Root, fixture.StoreDirectory);
        File.WriteAllText(Path.Combine(fixture.Root, "hello.txt"), "ADOPTED");
        client.Sync(fixture.Root, fixture.StoreDirectory, adopt: true);
        File.WriteAllText(
            Path.Combine(fixture.Root, ConfigPath.Replace('/', Path.DirectorySeparatorChar)),
            "edited"
        );
        client.Sync(fixture.Root, fixture.StoreDirectory, resetPreserved: true);

        var before = ReadState(fixture);
        Assert.Equal(3, before.Generation);
        Assert.True(before.Files["hello.txt"].Adopted);
        Assert.True(before.Files[ConfigPath].Preserved);
        var adoptedSha = before.Files["hello.txt"].Sha256;
        var adoptedOwners = before.Files["hello.txt"].Owners.ToList();
        var preservedOwners = before.Files[ConfigPath].Owners.ToList();

        // Simulate the current v3 state and its v3 generation snapshots from
        // before the v4 upgrade: the records exist, the RID does not.
        RewriteStateAsVersion3(Path.Combine(fixture.Root, ".seiko", "state.json"));
        RewriteAllGenerationStatesAsVersion3(fixture);
        var transitional = ReadState(fixture);
        Assert.Equal(3, transitional.SchemaVersion);
        Assert.Null(transitional.Rid);

        var doctor = new Doctor().Run(fixture.Root, fixture.StoreDirectory);
        Assert.DoesNotContain(doctor.Findings, finding => finding.Code == "deploy-state");

        client.Sync(fixture.Root, fixture.StoreDirectory);

        var upgraded = ReadState(fixture);
        Assert.Equal(4, upgraded.SchemaVersion);
        Assert.Equal(4, upgraded.Generation);
        Assert.Equal("win-x64", upgraded.Rid);
        Assert.True(upgraded.Files["hello.txt"].Adopted);
        Assert.Equal(adoptedSha, upgraded.Files["hello.txt"].Sha256);
        Assert.Equal(adoptedOwners, upgraded.Files["hello.txt"].Owners);
        Assert.True(upgraded.Files[ConfigPath].Preserved);
        Assert.Equal(preservedOwners, upgraded.Files[ConfigPath].Owners);
        Assert.Equal(
            "ADOPTED",
            File.ReadAllText(Path.Combine(fixture.Root, "hello.txt"))
        );

        var snapshot = ReadSnapshotState(fixture, 4);
        Assert.Equal(4, snapshot.SchemaVersion);
        Assert.Equal("win-x64", snapshot.Rid);
        Assert.True(snapshot.Files["hello.txt"].Adopted);
        Assert.True(snapshot.Files[ConfigPath].Preserved);
        Assert.NotNull(V3.LockFile.Read(SnapshotPath(fixture, 4, "lock.json")));

        var generations = client.Generations(fixture.Root, fixture.StoreDirectory);
        Assert.False(generations.Single(item => item.Generation == 3).Valid);
        Assert.True(generations.Single(item => item.Generation == 4).Valid);
        Assert.True(generations.Single(item => item.Generation == 4).Current);

        // The migration generation is rollbackable; the pre-migration one is
        // not (missing actual RID / old state schema).
        var oldError = Assert.Throws<SeikoException>(() =>
            client.Rollback(fixture.Root, fixture.StoreDirectory, toGeneration: 3)
        );
        Assert.Equal("io", oldError.Code);
        Assert.Contains("generation 3", oldError.Message);
        client.Sync(fixture.Root, fixture.StoreDirectory);
        Assert.Equal(5, ReadState(fixture).Generation);
        var rolled = client.Rollback(fixture.Root, fixture.StoreDirectory);
        Assert.Equal(4, rolled.Generation);
        Assert.Equal(4, ReadState(fixture).SchemaVersion);
        Assert.Equal("win-x64", ReadState(fixture).Rid);
        Assert.Equal(
            "ADOPTED",
            File.ReadAllText(Path.Combine(fixture.Root, "hello.txt"))
        );
    }

    [Fact]
    public void Sync_RejectsAV4StateWithoutRid()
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
        var client = new SeikoClient();
        client.Sync(fixture.Root, fixture.StoreDirectory);

        var statePath = Path.Combine(fixture.Root, ".seiko", "state.json");
        var node = JsonNode.Parse(File.ReadAllText(statePath))!.AsObject();
        node.Remove("rid");
        File.WriteAllText(statePath, node.ToJsonString());

        var error = Assert.Throws<SeikoException>(() =>
            client.Sync(fixture.Root, fixture.StoreDirectory, dryRun: true)
        );
        Assert.Equal("io", error.Code);
        Assert.Contains("no rid", error.Message);
    }

    [Fact]
    public void Rollback_RejectsCrossRidByDefaultAndRestoresHistoricalRidWhenAllowed()
    {
        using var fixture = new Fixture();
        AddMultiPlatformDemo(fixture);
        fixture.WriteConfig("win-x64", new SpecFixture("demo", "[1.0.0]"));
        var client = new SeikoClient();
        client.Sync(fixture.Root, fixture.StoreDirectory);

        var first = ReadLockV3(fixture);
        Assert.Single(first.Slice("win-x64").Packages);
        Assert.Equal(2, first.Slice("linux-x64").Packages.Count);
        Assert.Equal("win-x64", ReadState(fixture).Rid);
        Assert.Equal("win-one", File.ReadAllText(Path.Combine(fixture.Root, "demo.txt")));
        Assert.False(File.Exists(Path.Combine(fixture.Root, "helper.txt")));

        fixture.WriteConfig("linux-x64", new SpecFixture("demo", "[1.0.0]"));
        client.Sync(fixture.Root, fixture.StoreDirectory);

        Assert.Equal("linux-x64", ReadState(fixture).Rid);
        Assert.Equal(2, ReadState(fixture).Generation);
        Assert.Equal("linux-one", File.ReadAllText(Path.Combine(fixture.Root, "demo.txt")));
        Assert.Equal("helper", File.ReadAllText(Path.Combine(fixture.Root, "helper.txt")));
        var beforeRollbackConfig = File.ReadAllBytes(Path.Combine(fixture.Root, "seiko.conf"));
        var beforeRollbackLock = File.ReadAllBytes(LockPath(fixture));

        var previewError = Assert.Throws<SeikoException>(() =>
            client.PreviewRollback(fixture.Root, storeRoot: fixture.StoreDirectory)
        );
        Assert.Equal("lock", previewError.Code);
        Assert.Contains("win-x64", previewError.Message);
        Assert.Contains("linux-x64", previewError.Message);
        Assert.Contains("allow-rid-change", previewError.Message);

        var preview = client.PreviewRollback(
            fixture.Root,
            storeRoot: fixture.StoreDirectory,
            allowRidChange: true
        );
        Assert.Equal(1, preview.ToGeneration);
        Assert.Contains(preview.ConfigChanges, line => line.Contains("rid"));
        Assert.Contains("helper.txt", preview.Removed);

        var error = Assert.Throws<SeikoException>(() =>
            client.Rollback(fixture.Root, fixture.StoreDirectory)
        );
        Assert.Equal("lock", error.Code);
        Assert.Contains("allow-rid-change", error.Message);
        Assert.Equal(beforeRollbackConfig, File.ReadAllBytes(Path.Combine(fixture.Root, "seiko.conf")));
        Assert.Equal(beforeRollbackLock, File.ReadAllBytes(LockPath(fixture)));
        Assert.Equal("linux-x64", ReadState(fixture).Rid);

        var result = client.Rollback(
            fixture.Root,
            fixture.StoreDirectory,
            allowRidChange: true
        );

        Assert.Equal(1, result.Generation);
        Assert.Equal(1, result.SeiInstalled);
        Assert.Equal("win-one", File.ReadAllText(Path.Combine(fixture.Root, "demo.txt")));
        Assert.False(File.Exists(Path.Combine(fixture.Root, "helper.txt")));
        Assert.Equal("win-x64", ConfigLoader.Load(fixture.Root).Rid);
        var state = ReadState(fixture);
        Assert.Equal(4, state.SchemaVersion);
        Assert.Equal(1, state.Generation);
        Assert.Equal("win-x64", state.Rid);
        var restored = ReadLockV3(fixture);
        Assert.Equal(
            V3.LockFile.Serialize(
                V3.LockFile.Read(SnapshotPath(fixture, 1, "lock.json"))!
            ),
            V3.LockFile.Serialize(restored)
        );
        Assert.Equal(2, restored.Slice("linux-x64").Packages.Count);
        Assert.Equal("win-x64", ReadSnapshotState(fixture, 1).Rid);
    }

    [Fact]
    public void Rollback_RefetchUsesTheHistoricalSliceWhenTheStoreMissesTheArtifact()
    {
        using var fixture = new Fixture();
        AddMultiPlatformDemo(fixture);
        fixture.WriteConfig("win-x64", new SpecFixture("demo", "[1.0.0]"));
        var client = new SeikoClient();
        client.Sync(fixture.Root, fixture.StoreDirectory);
        var first = ReadLockV3(fixture);
        var firstSha = first.Slice("win-x64").Find("demo")!.Artifact.Sha256;
        Assert.Equal("win-one", File.ReadAllText(Path.Combine(fixture.Root, "demo.txt")));

        fixture.WriteConfig("win-x64", new SpecFixture("demo", "[2.0.0]"));
        client.Sync(fixture.Root, fixture.StoreDirectory);
        Assert.Equal("win-two", File.ReadAllText(Path.Combine(fixture.Root, "demo.txt")));
        Assert.Equal("2.0.0", ReadLockV3(fixture).Slice("win-x64").Find("demo")!.Version);

        DeleteStoreArtifact(fixture, firstSha);

        var result = client.Rollback(fixture.Root, fixture.StoreDirectory);

        Assert.Equal(1, result.Generation);
        Assert.Equal("win-one", File.ReadAllText(Path.Combine(fixture.Root, "demo.txt")));
        Assert.True(Directory.Exists(Path.Combine(fixture.StoreDirectory, firstSha)));
        var restored = ReadLockV3(fixture);
        Assert.Equal("1.0.0", restored.Slice("win-x64").Find("demo")!.Version);
        Assert.Equal("1.0.0", restored.Slice("linux-x64").Find("demo")!.Version);
    }

    [Fact]
    public void PreviewRollback_ShowsFullLockAndOnlyTargetSliceMissingStore()
    {
        using var fixture = new Fixture();
        AddMultiPlatformDemo(fixture);
        fixture.WriteConfig("win-x64", new SpecFixture("demo", "[1.0.0]"));
        var client = new SeikoClient();
        client.Sync(fixture.Root, fixture.StoreDirectory);
        var first = ReadLockV3(fixture);
        var linuxHelperSha = first.Slice("linux-x64").Find("helper")!.Artifact.Sha256;
        var winDemoSha = first.Slice("win-x64").Find("demo")!.Artifact.Sha256;

        fixture.WriteConfig("linux-x64", new SpecFixture("demo", "[1.0.0]"));
        client.Sync(fixture.Root, fixture.StoreDirectory);
        fixture.WriteConfig("win-x64", new SpecFixture("demo", "[2.0.0]"));
        client.Sync(fixture.Root, fixture.StoreDirectory);
        Assert.Equal("2.0.0", ReadLockV3(fixture).Slice("win-x64").Find("demo")!.Version);

        DeleteStoreArtifact(fixture, linuxHelperSha);
        DeleteStoreArtifact(fixture, winDemoSha);

        var preview = client.PreviewRollback(
            fixture.Root,
            toGeneration: 1,
            storeRoot: fixture.StoreDirectory
        );

        Assert.Equal(1, preview.ToGeneration);
        Assert.Contains(preview.MissingStore, path => path == "demo.txt");
        Assert.DoesNotContain("helper.txt", preview.MissingStore);
        Assert.Contains(
            preview.LockChanges,
            change => change.Contains("platform 'win-x64'") && change.Contains("demo 2.0.0 -> 1.0.0")
        );
        Assert.Contains(
            preview.LockChanges,
            change => change.Contains("platform 'linux-x64'") && change.Contains("demo 2.0.0 -> 1.0.0")
        );
        Assert.Equal("win-two", File.ReadAllText(Path.Combine(fixture.Root, "demo.txt")));
    }

    [Fact]
    public void Rollback_ToGenerationWithUnsupportedSliceRestoresEmptyDeployment()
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
                        Files = { ["demo.txt"] = "linux" },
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
        fixture.WriteConfig("win-x64", new SpecFixture("demo", "[1.0.0]"));
        var client = new SeikoClient();
        client.Lock(fixture.Root, fixture.StoreDirectory);
        var initial = ReadLockV3(fixture);
        Assert.False(initial.Slice("win-x64").Supported);
        Deployer.Deploy(
            fixture.Root,
            [],
            Path.Combine(fixture.Root, ".seiko"),
            LockV3Projection.ToLegacy(initial, "win-x64"),
            lockV3: initial,
            deployedRid: "win-x64"
        );
        Assert.Equal("win-x64", ReadState(fixture).Rid);
        Assert.Empty(ReadState(fixture).Files);
        Assert.False(File.Exists(Path.Combine(fixture.Root, "demo.txt")));

        fixture.WriteConfig("win-x64", new SpecFixture("demo", "[2.0.0]"));
        client.Sync(fixture.Root, fixture.StoreDirectory);
        Assert.Equal(2, ReadState(fixture).Generation);
        Assert.Equal("win", File.ReadAllText(Path.Combine(fixture.Root, "demo.txt")));

        var rolled = client.Rollback(fixture.Root, fixture.StoreDirectory);

        Assert.Equal(1, rolled.Generation);
        Assert.Equal(0, rolled.SeiInstalled);
        Assert.Equal("win-x64", ReadState(fixture).Rid);
        Assert.Empty(ReadState(fixture).Files);
        Assert.False(File.Exists(Path.Combine(fixture.Root, "demo.txt")));
    }

    [Fact]
    public void DependencyOperations_WriteV4StateAndFullV3GenerationSnapshots()
    {
        using var fixture = new Fixture();
        fixture.AddSei(
            "hello",
            new VersionFixture
            {
                Version = "1.0.0",
                Artifacts = [new ArtifactFixture { Files = { ["hello.txt"] = "v1" } }],
            },
            new VersionFixture
            {
                Version = "2.0.0",
                Artifacts = [new ArtifactFixture { Files = { ["hello.txt"] = "v2" } }],
            }
        );
        fixture.WriteConfig("win-x64", new SpecFixture("hello", "[1.0.0]"));
        var client = new SeikoClient();
        client.Sync(fixture.Root, fixture.StoreDirectory);

        var added = client.Add(
            fixture.Root,
            "hello",
            storeRoot: fixture.StoreDirectory
        );
        Assert.Equal(1, added.SeiInstalled);
        Assert.Equal("v1", File.ReadAllText(Path.Combine(fixture.Root, "hello.txt")));
        Assert.Equal(4, ReadState(fixture).SchemaVersion);
        Assert.Equal("win-x64", ReadState(fixture).Rid);
        var addGeneration = ReadState(fixture).Generation;

        var updated = client.Update(
            fixture.Root,
            "hello",
            latest: true,
            storeRoot: fixture.StoreDirectory
        );
        Assert.Equal(1, updated.SeiInstalled);
        Assert.Equal("v2", File.ReadAllText(Path.Combine(fixture.Root, "hello.txt")));
        Assert.Equal("2.0.0", ReadLockV3(fixture).Slice("win-x64").Find("hello")!.Version);
        var updateGeneration = ReadState(fixture).Generation;
        Assert.Equal(addGeneration + 1, updateGeneration);
        Assert.Equal("win-x64", ReadSnapshotState(fixture, updateGeneration).Rid);
        Assert.Equal(
            V3.LockFile.Serialize(ReadLockV3(fixture)),
            V3.LockFile.Serialize(
                V3.LockFile.Read(SnapshotPath(fixture, updateGeneration, "lock.json"))!
            )
        );

        var removed = client.Remove(
            fixture.Root,
            "hello",
            storeRoot: fixture.StoreDirectory
        );
        Assert.Equal(0, removed.SeiInstalled);
        Assert.False(File.Exists(Path.Combine(fixture.Root, "hello.txt")));
        Assert.Empty(ReadLockV3(fixture).Sei);
        Assert.Empty(ReadState(fixture).Files);
        Assert.Equal("win-x64", ReadState(fixture).Rid);
        Assert.Equal(updateGeneration + 1, ReadState(fixture).Generation);

        var rolled = client.Rollback(
            fixture.Root,
            fixture.StoreDirectory,
            toGeneration: updateGeneration
        );
        Assert.Equal(updateGeneration, rolled.Generation);
        Assert.Equal("v2", File.ReadAllText(Path.Combine(fixture.Root, "hello.txt")));
        Assert.Equal("2.0.0", ReadLockV3(fixture).Slice("win-x64").Find("hello")!.Version);
        Assert.Equal("win-x64", ReadState(fixture).Rid);
    }

    [Fact]
    public void CliRollback_AllowRidChangeFlagGatesCrossRidRollback()
    {
        using var fixture = new Fixture();
        AddMultiPlatformDemo(fixture);
        fixture.WriteConfig("win-x64", new SpecFixture("demo", "[1.0.0]"));
        var client = new SeikoClient();
        client.Sync(fixture.Root, fixture.StoreDirectory);
        fixture.WriteConfig("linux-x64", new SpecFixture("demo", "[1.0.0]"));
        client.Sync(fixture.Root, fixture.StoreDirectory);

        var (errorOut, _, errorExit) = Cli.Run([
            "rollback",
            "--root",
            fixture.Root,
            "--store",
            fixture.StoreDirectory,
            "--json",
            "--quiet",
        ]);
        Assert.Equal(1, errorExit);
        Assert.Equal("lock", JsonNode.Parse(errorOut)!["error"]!["code"]!.GetValue<string>());
        Assert.Contains("allow-rid-change", errorOut);

        var (previewOut, _, previewExit) = Cli.Run([
            "rollback",
            "--root",
            fixture.Root,
            "--store",
            fixture.StoreDirectory,
            "--dry-run",
            "--allow-rid-change",
            "--json",
            "--quiet",
        ]);
        Assert.Equal(0, previewExit);
        var previewData = JsonNode.Parse(previewOut)!["data"]!;
        Assert.Equal(1, previewData["toGeneration"]!.GetValue<int>());
        Assert.Equal("linux-x64", ReadState(fixture).Rid);

        var (resultOut, _, resultExit) = Cli.Run([
            "rollback",
            "--root",
            fixture.Root,
            "--store",
            fixture.StoreDirectory,
            "--allow-rid-change",
            "--json",
            "--quiet",
        ]);
        Assert.Equal(0, resultExit);
        Assert.Equal(1, JsonNode.Parse(resultOut)!["data"]!["generation"]!.GetValue<int>());
        Assert.Equal("win-x64", ReadState(fixture).Rid);
        Assert.Equal("win-one", File.ReadAllText(Path.Combine(fixture.Root, "demo.txt")));
    }

    [Fact]
    public void DependencyOperation_FailureRestoresV4StateLockConfigAndGeneration()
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
        fixture.AddSei(
            "extra",
            new VersionFixture
            {
                Version = "1.0.0",
                Artifacts = [new ArtifactFixture { Files = { ["extra.txt"] = "extra" } }],
            }
        );
        fixture.WriteConfig("win-x64", new SpecFixture("hello", "[1.0.0]"));
        var client = new SeikoClient();
        client.Sync(fixture.Root, fixture.StoreDirectory);
        var statePath = Path.Combine(fixture.Root, ".seiko", "state.json");
        var configPath = Path.Combine(fixture.Root, "seiko.conf");
        var stateBefore = File.ReadAllBytes(statePath);
        var configBefore = File.ReadAllBytes(configPath);
        var lockBefore = File.ReadAllBytes(LockPath(fixture));
        var generationsBefore = Directory
            .GetDirectories(Path.Combine(fixture.Root, ".seiko", "generations"))
            .Length;

        try
        {
            Deployer.AppliedForTests.Value = count =>
            {
                if (count == 1)
                {
                    throw new IOException("injected dependency update failure");
                }
            };
            Assert.Throws<IOException>(() =>
                client.Add(
                    fixture.Root,
                    "extra",
                    storeRoot: fixture.StoreDirectory
                )
            );
        }
        finally
        {
            Deployer.AppliedForTests.Value = null;
        }

        Assert.Equal(stateBefore, File.ReadAllBytes(statePath));
        Assert.Equal(configBefore, File.ReadAllBytes(configPath));
        Assert.Equal(lockBefore, File.ReadAllBytes(LockPath(fixture)));
        Assert.Equal("hello", File.ReadAllText(Path.Combine(fixture.Root, "hello.txt")));
        Assert.False(File.Exists(Path.Combine(fixture.Root, "extra.txt")));
        Assert.Equal(
            generationsBefore,
            Directory
                .GetDirectories(Path.Combine(fixture.Root, ".seiko", "generations"))
                .Length
        );
        Assert.DoesNotContain(
            ConfigLoader.Load(fixture.Root).Sei,
            spec => spec.Name == "extra"
        );
        Assert.False(File.Exists(Path.Combine(fixture.Root, ".seiko", "transaction.json")));
    }
}

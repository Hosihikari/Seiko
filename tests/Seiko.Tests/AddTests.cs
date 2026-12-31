using System.Text.Json.Nodes;
using Xunit;

namespace Seiko.Tests;

public sealed class AddTests
{
    [Fact]
    public void Add_WritesMajorRangeForStableVersion()
    {
        using var fixture = new Fixture();
        fixture.AddSei(
            "hello",
            new VersionFixture
            {
                Version = "1.2.3",
                Artifacts = [new ArtifactFixture { Files = { ["hello.txt"] = "hello" } }],
            }
        );
        fixture.WriteConfig("win-x64");

        new SeikoClient().Add(fixture.Root, "hello", storeRoot: fixture.StoreDirectory);

        Assert.Equal("[1.2.3,2.0.0)", Assert.Single(ConfigLoader.Load(fixture.Root).Sei).Version);
    }

    [Fact]
    public void Add_WritesMinorRangeForZeroMajorVersion()
    {
        using var fixture = new Fixture();
        fixture.AddSei(
            "hello",
            new VersionFixture
            {
                Version = "0.2.3",
                Artifacts = [new ArtifactFixture { Files = { ["hello.txt"] = "hello" } }],
            }
        );
        fixture.WriteConfig("win-x64");

        new SeikoClient().Add(fixture.Root, "hello", storeRoot: fixture.StoreDirectory);

        Assert.Equal("[0.2.3,0.3.0)", Assert.Single(ConfigLoader.Load(fixture.Root).Sei).Version);
    }

    [Fact]
    public void Add_RestoresConfigWhenSyncFails()
    {
        using var fixture = new Fixture();
        fixture.AddSei(
            "hello",
            new VersionFixture
            {
                Version = "1.2.3",
                Artifacts = [new ArtifactFixture { Files = { ["hello.txt"] = "hello" } }],
            }
        );
        fixture.CorruptChecksum("hello");
        fixture.WriteConfig("win-x64");

        Assert.Throws<SeikoException>(() =>
            new SeikoClient().Add(fixture.Root, "hello", storeRoot: fixture.StoreDirectory)
        );

        Assert.Empty(ConfigLoader.Load(fixture.Root).Sei);
        Assert.False(File.Exists(Path.Combine(fixture.Root, ".seiko", "transaction.json")));
        Assert.False(Directory.Exists(Path.Combine(fixture.Root, ".seiko", "transaction")));
    }

    [Fact]
    public void Add_LeavesTheLockAndDeploymentUntouchedWhenSyncFails()
    {
        using var fixture = new Fixture();
        fixture.AddSei(
            "hello",
            new VersionFixture
            {
                Version = "1.0.0",
                Artifacts = [new ArtifactFixture { Files = { ["hello.txt"] = "one" } }],
            }
        );
        fixture.AddSei(
            "other",
            new VersionFixture
            {
                Version = "1.0.0",
                Artifacts = [new ArtifactFixture { Files = { ["other.txt"] = "other" } }],
            }
        );
        fixture.WriteConfig("win-x64", new SpecFixture("hello", "[1.0.0]"));
        var client = new SeikoClient();
        client.Sync(fixture.Root, fixture.StoreDirectory);
        var lockBefore = File.ReadAllBytes(Path.Combine(fixture.Root, "seiko.lock"));
        fixture.CorruptChecksum("other");

        Assert.Throws<SeikoException>(() =>
            client.Add(fixture.Root, "other", storeRoot: fixture.StoreDirectory)
        );

        Assert.Equal(lockBefore, File.ReadAllBytes(Path.Combine(fixture.Root, "seiko.lock")));
        Assert.Equal("one", File.ReadAllText(Path.Combine(fixture.Root, "hello.txt")));
        Assert.False(File.Exists(Path.Combine(fixture.Root, "other.txt")));
        Assert.Single(ConfigLoader.Load(fixture.Root).Sei);
    }

    [Fact]
    public void Add_RecoversIncompleteConfigTransactionBeforeReading()
    {
        using var fixture = new Fixture();
        fixture.AddSei(
            "hello",
            new VersionFixture
            {
                Version = "1.2.3",
                Artifacts = [new ArtifactFixture { Files = { ["hello.txt"] = "hello" } }],
            }
        );
        fixture.WriteConfig("win-x64");
        var configPath = Path.Combine(fixture.Root, "seiko.conf");
        var stateDirectory = Path.Combine(fixture.Root, ".seiko");
        var transaction = DeploymentTransaction.Begin(fixture.Root, stateDirectory);
        transaction.WillChange("seiko.conf");
        transaction.WriteJournal();
        File.WriteAllText(configPath, "schemaVersion = 1\nsei = []\n");

        new SeikoClient().Add(fixture.Root, "hello", storeRoot: fixture.StoreDirectory);

        Assert.Equal("[1.2.3,2.0.0)", Assert.Single(ConfigLoader.Load(fixture.Root).Sei).Version);
        Assert.Contains("name = \"hello\"", File.ReadAllText(configPath));
        Assert.False(File.Exists(Path.Combine(stateDirectory, "transaction.json")));
    }

    [Fact]
    public void Add_RejectsInvalidNuGetNamesWithUsageError()
    {
        using var fixture = new Fixture();
        fixture.WriteConfig("win-x64");
        var client = new SeikoClient();
        foreach (
            var name in new[]
            {
                "bad..name",
                "bad--name",
                "bad name",
                ".leading",
                "-leading",
                new string('a', 101),
                "包",
            }
        )
        {
            var error = Assert.Throws<SeikoException>(() =>
                client.Add(fixture.Root, name, storeRoot: fixture.StoreDirectory)
            );
            Assert.Equal("usage", error.Code);
            Assert.Contains("invalid sei name", error.Message);
        }

        var (stdout, _, exitCode) = Cli.Run([
            "add",
            "bad..name",
            "--root",
            fixture.Root,
            "--store",
            fixture.StoreDirectory,
            "--json",
            "--quiet",
        ]);
        Assert.NotEqual(0, exitCode);
        var envelope = JsonNode.Parse(stdout)!;
        Assert.Equal("usage", envelope["error"]!["code"]!.GetValue<string>());
        Assert.Contains("invalid sei name", envelope["error"]!["message"]!.GetValue<string>());
    }

    [Fact]
    public void Add_WithoutRangePreservesExistingRange()
    {
        using var fixture = new Fixture();
        fixture.AddSei(
            "hello",
            new VersionFixture
            {
                Version = "1.2.3",
                Artifacts = [new ArtifactFixture { Files = { ["hello.txt"] = "hello" } }],
            }
        );
        fixture.WriteConfig("win-x64", new SpecFixture("hello", "[1.0.0,2.0.0)"));
        var client = new SeikoClient();
        client.Sync(fixture.Root, fixture.StoreDirectory);

        client.Add(fixture.Root, "hello", storeRoot: fixture.StoreDirectory);

        Assert.Equal("[1.0.0,2.0.0)", Assert.Single(ConfigLoader.Load(fixture.Root).Sei).Version);
    }

    [Fact]
    public void Add_AcceptsUtf8BomInRootLock()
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
            "other",
            new VersionFixture
            {
                Version = "1.0.0",
                Artifacts = [new ArtifactFixture { Files = { ["other.txt"] = "other" } }],
            }
        );
        fixture.WriteConfig("win-x64", new SpecFixture("hello", "[1.0.0]"));
        var client = new SeikoClient();
        client.Sync(fixture.Root, fixture.StoreDirectory);
        var lockPath = Path.Combine(fixture.Root, "seiko.lock");
        File.WriteAllBytes(
            lockPath,
            new byte[] { 0xEF, 0xBB, 0xBF }.Concat(File.ReadAllBytes(lockPath)).ToArray()
        );

        client.Add(fixture.Root, "other", storeRoot: fixture.StoreDirectory);

        Assert.Contains(ConfigLoader.Load(fixture.Root).Sei, spec => spec.Name == "other");
        Assert.Contains(client.ReadLock(fixture.Root)!.Sei, sei => sei.Name == "other");
    }

    [Fact]
    public void AddLatestInstallableNoSync_ExplicitTargetOutsideCurrentPlatform_UsesTargetDefaultRange()
    {
        using var fixture = new Fixture();
        fixture.AddSei(
            "base",
            new VersionFixture
            {
                Version = "1.0.0",
                Artifacts = [new ArtifactFixture { Files = { ["base.txt"] = "base" } }],
            }
        );
        fixture.AddSei(
            "demo",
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
                ],
            },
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
            }
        );
        fixture.WriteConfig("win-x64", new SpecFixture("base", "[1.0.0]"));
        var client = new SeikoClient();
        client.Lock(fixture.Root, fixture.StoreDirectory, rids: ["linux-x64"]);
        var lockPath = Path.Combine(fixture.Root, "seiko.lock");
        var configPath = Path.Combine(fixture.Root, "seiko.conf");
        var lockBefore = File.ReadAllBytes(lockPath);
        var configBefore = File.ReadAllBytes(configPath);

        var preview = client.Add(
            fixture.Root,
            "demo",
            storeRoot: fixture.StoreDirectory,
            latestInstallable: true,
            dryRun: true,
            noSync: true
        );

        Assert.NotNull(preview.Preview);
        Assert.Contains(
            preview.Preview!.LockChanges,
            item =>
                item.Action == "add"
                && item.Name == "demo"
                && item.To == "1.0.0"
                && item.Platform == "linux-x64"
        );
        Assert.Equal(configBefore, File.ReadAllBytes(configPath));
        Assert.Equal(lockBefore, File.ReadAllBytes(lockPath));

        var actual = client.Add(
            fixture.Root,
            "demo",
            storeRoot: fixture.StoreDirectory,
            latestInstallable: true,
            noSync: true
        );

        Assert.Equal(0, actual.FilesDeployed);
        Assert.Equal(
            "[1.0.0,2.0.0)",
            Assert
                .Single(ConfigLoader.Load(fixture.Root).Sei, spec => spec.Name == "demo")
                .Version
        );
        var after = Seiko.LockV3.LockFile.Read(lockPath)!;
        Assert.Equal("1.0.0", after.Slice("linux-x64").Find("demo")!.Version);
        Assert.Equal("1.0.0", after.Slice("linux-x64").Find("base")!.Version);
        Assert.Equal(
            Seiko.LockV3.LockFile.Serialize(preview.LockV3!),
            Seiko.LockV3.LockFile.Serialize(after)
        );
    }

    [Fact]
    public void AddLatestInstallableNoSync_MultiTargetDefaultRangeCoversAllTargets()
    {
        using var fixture = new Fixture();
        fixture.AddSei(
            "base",
            new VersionFixture
            {
                Version = "1.0.0",
                Artifacts = [new ArtifactFixture { Files = { ["base.txt"] = "base" } }],
            }
        );
        fixture.AddSei(
            "demo",
            new VersionFixture
            {
                Version = "1.2.0",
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
                Version = "1.1.0",
                Artifacts = [new ArtifactFixture { Files = { ["demo.txt"] = "any" } }],
            }
        );
        fixture.WriteConfig("win-x64", new SpecFixture("base", "[1.0.0]"));
        var client = new SeikoClient();
        client.Lock(
            fixture.Root,
            fixture.StoreDirectory,
            rids: ["linux-x64", "osx-x64"]
        );
        var lockPath = Path.Combine(fixture.Root, "seiko.lock");
        var configPath = Path.Combine(fixture.Root, "seiko.conf");
        var lockBefore = File.ReadAllBytes(lockPath);
        var configBefore = File.ReadAllBytes(configPath);

        var preview = client.Add(
            fixture.Root,
            "demo",
            storeRoot: fixture.StoreDirectory,
            latestInstallable: true,
            dryRun: true,
            noSync: true
        );

        Assert.NotNull(preview.Preview);
        Assert.Empty(preview.Preview!.DeploymentChanges);
        Assert.Contains(
            preview.Preview.LockChanges,
            item =>
                item.Action == "add"
                && item.Name == "demo"
                && item.To == "1.2.0"
                && item.Platform == "linux-x64"
        );
        Assert.Contains(
            preview.Preview.LockChanges,
            item =>
                item.Action == "add"
                && item.Name == "demo"
                && item.To == "1.1.0"
                && item.Platform == "osx-x64"
        );
        Assert.Equal(configBefore, File.ReadAllBytes(configPath));
        Assert.Equal(lockBefore, File.ReadAllBytes(lockPath));

        var actual = client.Add(
            fixture.Root,
            "demo",
            storeRoot: fixture.StoreDirectory,
            latestInstallable: true,
            noSync: true
        );

        Assert.Equal(0, actual.FilesDeployed);
        Assert.Equal(
            "[1.1.0,2.0.0)",
            Assert
                .Single(ConfigLoader.Load(fixture.Root).Sei, spec => spec.Name == "demo")
                .Version
        );
        var after = Seiko.LockV3.LockFile.Read(lockPath)!;
        Assert.Equal("1.2.0", after.Slice("linux-x64").Find("demo")!.Version);
        Assert.Equal("1.1.0", after.Slice("osx-x64").Find("demo")!.Version);
        Assert.Equal(
            Seiko.LockV3.LockFile.Serialize(preview.LockV3!),
            Seiko.LockV3.LockFile.Serialize(after)
        );
    }

    [Fact]
    public void AddLatestInstallableNoSync_ConfigInsideMultiTarget_DefaultRangeCoversOtherTarget()
    {
        using var fixture = new Fixture();
        fixture.AddSei(
            "base",
            new VersionFixture
            {
                Version = "1.0.0",
                Artifacts = [new ArtifactFixture { Files = { ["base.txt"] = "base" } }],
            }
        );
        fixture.AddSei(
            "demo",
            new VersionFixture
            {
                Version = "1.2.0",
                Artifacts =
                [
                    new ArtifactFixture
                    {
                        Rid = "win-x64",
                        Files = { ["demo.txt"] = "win" },
                    },
                ],
            },
            new VersionFixture
            {
                Version = "1.1.0",
                Artifacts = [new ArtifactFixture { Files = { ["demo.txt"] = "any" } }],
            }
        );
        fixture.WriteConfig("win-x64", new SpecFixture("base", "[1.0.0]"));
        var client = new SeikoClient();
        client.Lock(
            fixture.Root,
            fixture.StoreDirectory,
            rids: ["linux-x64", "win-x64"]
        );
        var lockPath = Path.Combine(fixture.Root, "seiko.lock");

        var preview = client.Add(
            fixture.Root,
            "demo",
            storeRoot: fixture.StoreDirectory,
            latestInstallable: true,
            dryRun: true,
            noSync: true
        );

        Assert.NotNull(preview.Preview);
        Assert.Contains(
            preview.Preview!.LockChanges,
            item =>
                item.Action == "add"
                && item.Name == "demo"
                && item.To == "1.1.0"
                && item.Platform == "linux-x64"
        );
        Assert.Contains(
            preview.Preview.LockChanges,
            item =>
                item.Action == "add"
                && item.Name == "demo"
                && item.To == "1.2.0"
                && item.Platform == "win-x64"
        );

        var actual = client.Add(
            fixture.Root,
            "demo",
            storeRoot: fixture.StoreDirectory,
            latestInstallable: true,
            noSync: true
        );

        Assert.Equal(0, actual.FilesDeployed);
        Assert.Equal(
            "[1.1.0,2.0.0)",
            Assert
                .Single(ConfigLoader.Load(fixture.Root).Sei, spec => spec.Name == "demo")
                .Version
        );
        var after = Seiko.LockV3.LockFile.Read(lockPath)!;
        Assert.Equal("1.1.0", after.Slice("linux-x64").Find("demo")!.Version);
        Assert.Equal("1.2.0", after.Slice("win-x64").Find("demo")!.Version);
        Assert.Equal(
            Seiko.LockV3.LockFile.Serialize(preview.LockV3!),
            Seiko.LockV3.LockFile.Serialize(after)
        );
    }

    [Fact]
    public void AddLatestInstallableNoSync_MultiTargetIncompatibleDefaultVersionsFailExplicitly()
    {
        using var fixture = new Fixture();
        fixture.AddSei(
            "base",
            new VersionFixture
            {
                Version = "1.0.0",
                Artifacts = [new ArtifactFixture { Files = { ["base.txt"] = "base" } }],
            }
        );
        fixture.AddSei(
            "demo",
            new VersionFixture
            {
                Version = "2.0.0",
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
                Version = "1.1.0",
                Artifacts = [new ArtifactFixture { Files = { ["demo.txt"] = "any" } }],
            }
        );
        fixture.WriteConfig("win-x64", new SpecFixture("base", "[1.0.0]"));
        var client = new SeikoClient();
        client.Lock(
            fixture.Root,
            fixture.StoreDirectory,
            rids: ["linux-x64", "osx-x64"]
        );
        var lockPath = Path.Combine(fixture.Root, "seiko.lock");
        var configPath = Path.Combine(fixture.Root, "seiko.conf");
        var lockBefore = File.ReadAllBytes(lockPath);
        var configBefore = File.ReadAllBytes(configPath);

        var previewError = Assert.Throws<SeikoException>(() =>
            client.Add(
                fixture.Root,
                "demo",
                storeRoot: fixture.StoreDirectory,
                latestInstallable: true,
                dryRun: true,
                noSync: true
            )
        );
        var actualError = Assert.Throws<SeikoException>(() =>
            client.Add(
                fixture.Root,
                "demo",
                storeRoot: fixture.StoreDirectory,
                latestInstallable: true,
                noSync: true
            )
        );

        foreach (var error in new[] { previewError, actualError })
        {
            Assert.Equal("resolve", error.Code);
            Assert.Contains("incompatible versions", error.Message);
            Assert.Contains("2.0.0 on linux-x64", error.Message);
            Assert.Contains("1.1.0 on osx-x64", error.Message);
            Assert.Contains("explicit range", error.Message);
        }

        Assert.Equal(lockBefore, File.ReadAllBytes(lockPath));
        Assert.Equal(configBefore, File.ReadAllBytes(configPath));
    }

    [Fact]
    public void AddLatestInstallableNoSync_MultiTargetZeroMajorDefaultRangeKeepsMinorBound()
    {
        using var fixture = new Fixture();
        fixture.AddSei(
            "base",
            new VersionFixture
            {
                Version = "1.0.0",
                Artifacts = [new ArtifactFixture { Files = { ["base.txt"] = "base" } }],
            }
        );
        fixture.AddSei(
            "demo",
            new VersionFixture
            {
                Version = "0.1.2",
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
                Version = "0.1.0",
                Artifacts = [new ArtifactFixture { Files = { ["demo.txt"] = "any" } }],
            }
        );
        fixture.WriteConfig("win-x64", new SpecFixture("base", "[1.0.0]"));
        var client = new SeikoClient();
        client.Lock(
            fixture.Root,
            fixture.StoreDirectory,
            rids: ["linux-x64", "osx-x64"]
        );
        var lockPath = Path.Combine(fixture.Root, "seiko.lock");

        var actual = client.Add(
            fixture.Root,
            "demo",
            storeRoot: fixture.StoreDirectory,
            latestInstallable: true,
            noSync: true
        );

        Assert.Equal(0, actual.FilesDeployed);
        Assert.Equal(
            "[0.1.0,0.2.0)",
            Assert
                .Single(ConfigLoader.Load(fixture.Root).Sei, spec => spec.Name == "demo")
                .Version
        );
        var after = Seiko.LockV3.LockFile.Read(lockPath)!;
        Assert.Equal("0.1.2", after.Slice("linux-x64").Find("demo")!.Version);
        Assert.Equal("0.1.0", after.Slice("osx-x64").Find("demo")!.Version);
    }
}

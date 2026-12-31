using System.Text;
using System.Text.Json;
using Xunit;
using V3 = Seiko.LockV3;

namespace Seiko.Tests;

public sealed class DeployTransactionTests
{
    [Fact]
    public void Sync_RollsBackPartialDeployment()
    {
        using var fixture = new Fixture();
        fixture.AddSei(
            "hello",
            new VersionFixture
            {
                Version = "1.0.0",
                Artifacts =
                [
                    new ArtifactFixture { Files = { ["a.txt"] = "one-a", ["b.txt"] = "one-b" } },
                ],
            }
        );
        fixture.WriteConfig("win-x64", new SpecFixture("hello", "[1.0.0]"));
        new SeikoClient().Sync(fixture.Root, fixture.StoreDirectory);

        fixture.AddSei(
            "hello",
            new VersionFixture
            {
                Version = "2.0.0",
                Artifacts =
                [
                    new ArtifactFixture { Files = { ["a.txt"] = "two-a", ["b.txt"] = "two-b" } },
                ],
            }
        );
        fixture.WriteConfig("win-x64", new SpecFixture("hello", "[2.0.0]"));

        try
        {
            Deployer.AppliedForTests.Value = count =>
            {
                if (count == 1)
                {
                    throw new IOException("injected deployment failure");
                }
            };
            Assert.Throws<IOException>(() =>
                new SeikoClient().Sync(fixture.Root, fixture.StoreDirectory)
            );
        }
        finally
        {
            Deployer.AppliedForTests.Value = null;
        }

        Assert.Equal("one-a", File.ReadAllText(Path.Combine(fixture.Root, "a.txt")));
        Assert.Equal("one-b", File.ReadAllText(Path.Combine(fixture.Root, "b.txt")));
        Assert.Equal("1.0.0", new SeikoClient().ReadLock(fixture.Root)!.Sei.Single().Version);
        var state = JsonSerializer.Deserialize(
            File.ReadAllBytes(Path.Combine(fixture.Root, ".seiko", "state.json")),
            SeikoJsonContext.Default.LocalState
        );
        Assert.Equal(1, state!.Generation);
        Assert.False(File.Exists(Path.Combine(fixture.Root, ".seiko", "transaction.json")));
        Assert.False(Directory.Exists(Path.Combine(fixture.Root, ".seiko", "transaction")));
    }

    // Deployment order comes from directory enumeration, so the tests pick
    // whichever of the two targets has not been published yet instead of
    // assuming one. The one-element array is filled when the callback runs.
    private static string[] InjectAfterFirstFile(Fixture fixture)
    {
        var target = new string[1];
        Deployer.AppliedForTests.Value = count =>
        {
            if (count != 1)
            {
                return;
            }

            var pending = new[] { "a.txt", "b.txt" }.First(name =>
                !File.Exists(Path.Combine(fixture.Root, name))
            );
            File.WriteAllText(Path.Combine(fixture.Root, pending), "external-user-content");
            target[0] = pending;
        };
        return target;
    }

    private static string Other(string name) => name == "a.txt" ? "b.txt" : "a.txt";

    private static string PackageContent(string name) =>
        name == "a.txt" ? "package-a" : "package-b";

    private static Fixture TwoFileFixture()
    {
        var fixture = new Fixture();
        fixture.AddSei(
            "hello",
            new VersionFixture
            {
                Version = "1.0.0",
                Artifacts =
                [
                    new ArtifactFixture
                    {
                        Files = { ["a.txt"] = "package-a", ["b.txt"] = "package-b" },
                    },
                ],
            }
        );
        fixture.WriteConfig("win-x64", new SpecFixture("hello", "[1.0.0]"));
        return fixture;
    }

    [Fact]
    public void Sync_DoesNotOverwriteAFileCreatedDuringTheDeployment()
    {
        using var fixture = TwoFileFixture();
        var injected = InjectAfterFirstFile(fixture);
        try
        {
            var error = Assert.Throws<SeikoException>(() =>
                new SeikoClient().Sync(fixture.Root, fixture.StoreDirectory)
            );
            Assert.Contains(
                "appeared during the deployment",
                error.Message,
                StringComparison.Ordinal
            );
        }
        finally
        {
            Deployer.AppliedForTests.Value = null;
        }

        // Rollback keeps the racing content; the new file is the deployer's
        // leftover and goes away with the transaction.
        Assert.True(injected[0] is not null, "callback did not run");
        Assert.Equal(
            "external-user-content",
            File.ReadAllText(Path.Combine(fixture.Root, injected[0]))
        );
        Assert.False(File.Exists(Path.Combine(fixture.Root, Other(injected[0]))));
        Assert.Null(new SeikoClient().ReadLock(fixture.Root));
    }

    [Fact]
    public void Sync_ForceOverwritesAFileCreatedDuringTheDeployment()
    {
        using var fixture = TwoFileFixture();
        try
        {
            InjectAfterFirstFile(fixture);
            new SeikoClient().Sync(fixture.Root, fixture.StoreDirectory, force: true);
        }
        finally
        {
            Deployer.AppliedForTests.Value = null;
        }

        // Every target ends up with package content under --force.
        Assert.Equal("package-a", File.ReadAllText(Path.Combine(fixture.Root, "a.txt")));
        Assert.Equal("package-b", File.ReadAllText(Path.Combine(fixture.Root, "b.txt")));
        Assert.NotNull(new SeikoClient().ReadLock(fixture.Root));
    }

    [Fact]
    public void Sync_AdoptKeepsAFileCreatedDuringTheDeployment()
    {
        using var fixture = TwoFileFixture();
        var injected = InjectAfterFirstFile(fixture);
        try
        {
            new SeikoClient().Sync(fixture.Root, fixture.StoreDirectory, adopt: true);
        }
        finally
        {
            Deployer.AppliedForTests.Value = null;
        }

        Assert.Equal(
            PackageContent(Other(injected[0])),
            File.ReadAllText(Path.Combine(fixture.Root, Other(injected[0])))
        );
        Assert.Equal(
            "external-user-content",
            File.ReadAllText(Path.Combine(fixture.Root, injected[0]))
        );
        var state = JsonSerializer.Deserialize(
            File.ReadAllBytes(Path.Combine(fixture.Root, ".seiko", "state.json")),
            SeikoJsonContext.Default.LocalState
        )!;
        Assert.True(state.Files[injected[0]].Adopted);

        // The adopted content is in the generation snapshot for rollback.
        var snapshot = Path.Combine(
            fixture.Root,
            ".seiko",
            "generations",
            state.Generation.ToString(),
            "adopted",
            injected[0]
        );
        Assert.Equal("external-user-content", File.ReadAllText(snapshot));
    }

    [Fact]
    public void Sync_RejectsFileAndDirectoryPrefixConflictBeforeWriting()
    {
        using var fixture = new Fixture();
        fixture.AddSei(
            "a",
            new VersionFixture
            {
                Version = "1.0.0",
                Artifacts = [new ArtifactFixture { Files = { ["bin/tool"] = "tool" } }],
            }
        );
        fixture.AddSei(
            "b",
            new VersionFixture
            {
                Version = "1.0.0",
                Artifacts = [new ArtifactFixture { Files = { ["bin"] = "flat" } }],
            }
        );
        fixture.WriteConfig("win-x64", new SpecFixture("a"), new SpecFixture("b"));

        var error = Assert.Throws<SeikoException>(() =>
            new SeikoClient().Sync(fixture.Root, fixture.StoreDirectory)
        );

        Assert.Equal("deploy", error.Code);
        Assert.Contains("path conflict", error.Message);
        Assert.False(Directory.Exists(Path.Combine(fixture.Root, "bin")));

        fixture.WriteConfig("win-x64", new SpecFixture("b"));
        new SeikoClient().Sync(fixture.Root, fixture.StoreDirectory);

        Assert.Equal("flat", File.ReadAllText(Path.Combine(fixture.Root, "bin")));
    }

    [Fact]
    public void Rollback_RestoresFileAfterDirectoryUpgrade()
    {
        using var fixture = new Fixture();
        fixture.AddSei(
            "hello",
            new VersionFixture
            {
                Version = "1.0.0",
                Artifacts = [new ArtifactFixture { Files = { ["tool"] = "old" } }],
            }
        );
        fixture.WriteConfig("win-x64", new SpecFixture("hello", "[1.0.0]"));
        var client = new SeikoClient();
        client.Sync(fixture.Root, fixture.StoreDirectory);

        fixture.AddSei(
            "hello",
            new VersionFixture
            {
                Version = "2.0.0",
                Artifacts = [new ArtifactFixture { Files = { ["tool/x"] = "new" } }],
            }
        );
        fixture.WriteConfig("win-x64", new SpecFixture("hello", "[2.0.0]"));
        client.Sync(fixture.Root, fixture.StoreDirectory);

        var result = client.Rollback(fixture.Root, fixture.StoreDirectory, toGeneration: 1);

        Assert.Equal(1, result.Generation);
        var tool = Path.Combine(fixture.Root, "tool");
        Assert.False(Directory.Exists(tool));
        Assert.Equal("old", File.ReadAllText(tool));
    }

    [Fact]
    public void Rollback_RejectsUnmanagedFilesInConvertedDirectory()
    {
        using var fixture = new Fixture();
        fixture.AddSei(
            "hello",
            new VersionFixture
            {
                Version = "1.0.0",
                Artifacts = [new ArtifactFixture { Files = { ["tool"] = "old" } }],
            }
        );
        fixture.WriteConfig("win-x64", new SpecFixture("hello", "[1.0.0]"));
        var client = new SeikoClient();
        client.Sync(fixture.Root, fixture.StoreDirectory);

        fixture.AddSei(
            "hello",
            new VersionFixture
            {
                Version = "2.0.0",
                Artifacts = [new ArtifactFixture { Files = { ["tool/x"] = "new" } }],
            }
        );
        fixture.WriteConfig("win-x64", new SpecFixture("hello", "[2.0.0]"));
        client.Sync(fixture.Root, fixture.StoreDirectory);
        var keep = Path.Combine(fixture.Root, "tool", "keep.txt");
        File.WriteAllText(keep, "keep");

        var error = Assert.Throws<SeikoException>(() =>
            client.Rollback(fixture.Root, fixture.StoreDirectory, toGeneration: 1)
        );

        Assert.Equal("deploy", error.Code);
        Assert.Contains("unmanaged", error.Message);
        Assert.Equal("keep", File.ReadAllText(keep));
    }

    [Fact]
    public void Rollback_RejectsUnmanagedEmptyDirectoriesInConvertedDirectory()
    {
        using var fixture = new Fixture();
        fixture.AddSei(
            "hello",
            new VersionFixture
            {
                Version = "1.0.0",
                Artifacts = [new ArtifactFixture { Files = { ["tool"] = "old" } }],
            }
        );
        fixture.WriteConfig("win-x64", new SpecFixture("hello", "[1.0.0]"));
        var client = new SeikoClient();
        client.Sync(fixture.Root, fixture.StoreDirectory);

        fixture.AddSei(
            "hello",
            new VersionFixture
            {
                Version = "2.0.0",
                Artifacts = [new ArtifactFixture { Files = { ["tool/x"] = "new" } }],
            }
        );
        fixture.WriteConfig("win-x64", new SpecFixture("hello", "[2.0.0]"));
        client.Sync(fixture.Root, fixture.StoreDirectory);
        var nested = Path.Combine(fixture.Root, "tool", "user-empty", "nested");
        Directory.CreateDirectory(nested);

        var error = Assert.Throws<SeikoException>(() =>
            client.Rollback(fixture.Root, fixture.StoreDirectory, toGeneration: 1)
        );

        Assert.Equal("deploy", error.Code);
        Assert.True(Directory.Exists(nested));
        Assert.True(File.Exists(Path.Combine(fixture.Root, "tool", "x")));
    }

    [Fact]
    public void Sync_DowngradesDirectoryToFile()
    {
        using var fixture = new Fixture();
        fixture.AddSei(
            "hello",
            new VersionFixture
            {
                Version = "1.0.0",
                Artifacts = [new ArtifactFixture { Files = { ["tool"] = "old" } }],
            }
        );
        fixture.WriteConfig("win-x64", new SpecFixture("hello", "[1.0.0]"));
        var client = new SeikoClient();
        client.Sync(fixture.Root, fixture.StoreDirectory);

        fixture.AddSei(
            "hello",
            new VersionFixture
            {
                Version = "2.0.0",
                Artifacts = [new ArtifactFixture { Files = { ["tool/x"] = "new" } }],
            }
        );
        fixture.WriteConfig("win-x64", new SpecFixture("hello", "[2.0.0]"));
        client.Sync(fixture.Root, fixture.StoreDirectory);

        fixture.WriteConfig("win-x64", new SpecFixture("hello", "[1.0.0]"));
        client.Sync(fixture.Root, fixture.StoreDirectory);

        var tool = Path.Combine(fixture.Root, "tool");
        Assert.False(Directory.Exists(tool));
        Assert.Equal("old", File.ReadAllText(tool));
    }

    [Fact]
    public void Sync_UpgradesManagedFileToDirectory()
    {
        using var fixture = new Fixture();
        fixture.AddSei(
            "hello",
            new VersionFixture
            {
                Version = "1.0.0",
                Artifacts = [new ArtifactFixture { Files = { ["tool"] = "old" } }],
            }
        );
        fixture.WriteConfig("win-x64", new SpecFixture("hello", "[1.0.0]"));
        new SeikoClient().Sync(fixture.Root, fixture.StoreDirectory);

        fixture.AddSei(
            "hello",
            new VersionFixture
            {
                Version = "2.0.0",
                Artifacts = [new ArtifactFixture { Files = { ["tool/data"] = "new" } }],
            }
        );
        fixture.WriteConfig("win-x64", new SpecFixture("hello", "[2.0.0]"));
        new SeikoClient().Sync(fixture.Root, fixture.StoreDirectory);

        Assert.True(Directory.Exists(Path.Combine(fixture.Root, "tool")));
        Assert.Equal("new", File.ReadAllText(Path.Combine(fixture.Root, "tool", "data")));
    }

    [Fact]
    public void Sync_RollsBackFileToDirectoryConversion()
    {
        using var fixture = new Fixture();
        fixture.AddSei(
            "hello",
            new VersionFixture
            {
                Version = "1.0.0",
                Artifacts = [new ArtifactFixture { Files = { ["tool"] = "old" } }],
            }
        );
        fixture.WriteConfig("win-x64", new SpecFixture("hello", "[1.0.0]"));
        new SeikoClient().Sync(fixture.Root, fixture.StoreDirectory);

        fixture.AddSei(
            "hello",
            new VersionFixture
            {
                Version = "2.0.0",
                Artifacts = [new ArtifactFixture { Files = { ["tool/data"] = "new" } }],
            }
        );
        fixture.WriteConfig("win-x64", new SpecFixture("hello", "[2.0.0]"));
        try
        {
            Deployer.AppliedForTests.Value = count =>
            {
                if (count == 1)
                {
                    throw new IOException("injected deployment failure");
                }
            };
            Assert.Throws<IOException>(() =>
                new SeikoClient().Sync(fixture.Root, fixture.StoreDirectory)
            );
        }
        finally
        {
            Deployer.AppliedForTests.Value = null;
        }

        var tool = Path.Combine(fixture.Root, "tool");
        Assert.False(Directory.Exists(tool));
        Assert.Equal("old", File.ReadAllText(tool));
        Assert.False(File.Exists(Path.Combine(fixture.Root, ".seiko", "transaction.json")));
        Assert.False(Directory.Exists(Path.Combine(fixture.Root, ".seiko", "transaction")));

        new SeikoClient().Sync(fixture.Root, fixture.StoreDirectory);
        Assert.Equal("new", File.ReadAllText(Path.Combine(tool, "data")));
    }

    [Fact]
    public void Sync_RollsBackNestedFileToDirectoryConversion()
    {
        using var fixture = new Fixture();
        fixture.AddSei(
            "hello",
            new VersionFixture
            {
                Version = "1.0.0",
                Artifacts = [new ArtifactFixture { Files = { ["tool"] = "old" } }],
            }
        );
        fixture.WriteConfig("win-x64", new SpecFixture("hello", "[1.0.0]"));
        new SeikoClient().Sync(fixture.Root, fixture.StoreDirectory);

        fixture.AddSei(
            "hello",
            new VersionFixture
            {
                Version = "2.0.0",
                Artifacts = [new ArtifactFixture { Files = { ["tool/sub/data"] = "new" } }],
            }
        );
        fixture.WriteConfig("win-x64", new SpecFixture("hello", "[2.0.0]"));
        try
        {
            Deployer.AppliedForTests.Value = count =>
            {
                if (count == 1)
                {
                    throw new IOException("injected deployment failure");
                }
            };
            Assert.Throws<IOException>(() =>
                new SeikoClient().Sync(fixture.Root, fixture.StoreDirectory)
            );
        }
        finally
        {
            Deployer.AppliedForTests.Value = null;
        }

        var tool = Path.Combine(fixture.Root, "tool");
        Assert.False(Directory.Exists(tool));
        Assert.Equal("old", File.ReadAllText(tool));
        Assert.False(File.Exists(Path.Combine(fixture.Root, ".seiko", "transaction.json")));
    }

    [Fact]
    public void AJournaledTemporaryAddedAfterTheWriteReachesTheDisk()
    {
        using var fixture = new Fixture();
        var stateDirectory = Path.Combine(fixture.Root, ".seiko");
        Directory.CreateDirectory(stateDirectory);
        File.WriteAllText(Path.Combine(fixture.Root, "tool"), "old");

        var transaction = DeploymentTransaction.Begin(fixture.Root, stateDirectory);
        transaction.WillChange("tool");
        transaction.WriteJournal();

        // A path can only appear after the plan, and its detach copy is named
        // then; the journal already on disk must learn that name.
        var name = ".seiko-detach-" + new string('b', 32);
        transaction.WillCreateTemporary(name);

        var journal = JsonSerializer.Deserialize(
            File.ReadAllBytes(Path.Combine(stateDirectory, "transaction.json")),
            SeikoJsonContext.Default.DeploymentJournal
        )!;

        Assert.Contains(name, journal.TemporaryPaths!);
    }

    [Fact]
    public void Recovery_AcceptsADetachTemporaryAndRemovesIt()
    {
        using var fixture = new Fixture();
        var root = fixture.Root;
        var stateDirectory = Path.Combine(root, ".seiko");
        Directory.CreateDirectory(stateDirectory);
        var tool = Path.Combine(root, "tool");
        File.WriteAllText(tool, "old");

        var transaction = DeploymentTransaction.Begin(root, stateDirectory);
        transaction.WillChange("tool");
        transaction.WillCreateTemporary(".seiko-detach-" + new string('a', 32));
        transaction.WriteJournal();

        // The run dies after the private copy was written: the copy is on
        // disk and only the journal names it. Recovery has to accept the
        // shape, or it refuses the whole journal and nothing recovers.
        File.WriteAllText(Path.Combine(root, ".seiko-detach-" + new string('a', 32)), "copy");

        DeploymentTransaction.Recover(root, stateDirectory);

        Assert.False(File.Exists(Path.Combine(root, ".seiko-detach-" + new string('a', 32))));
        Assert.Equal("old", File.ReadAllText(tool));
        Assert.False(File.Exists(Path.Combine(stateDirectory, "transaction.json")));
    }

    [Fact]
    public void Recover_RestoresFileAcrossNestedDirectoryConversion()
    {
        using var fixture = new Fixture();
        var root = fixture.Root;
        var stateDirectory = Path.Combine(root, ".seiko");
        Directory.CreateDirectory(stateDirectory);
        var tool = Path.Combine(root, "tool");
        File.WriteAllText(tool, "old");

        var transaction = DeploymentTransaction.Begin(root, stateDirectory);
        transaction.WillChange("tool");
        transaction.WillChange("tool/sub/data", sha256: Hashing.Sha256Bytes("new"u8));
        transaction.WriteJournal();

        File.Delete(tool);
        Directory.CreateDirectory(Path.Combine(tool, "sub"));
        File.WriteAllText(Path.Combine(tool, "sub", "data"), "new");

        DeploymentTransaction.Recover(root, stateDirectory);

        Assert.False(Directory.Exists(tool));
        Assert.Equal("old", File.ReadAllText(tool));
        Assert.False(File.Exists(Path.Combine(stateDirectory, "transaction.json")));
    }

    [Fact]
    public void ConfigSet_RecoversAPendingTransactionFirst()
    {
        using var fixture = new Fixture();
        fixture.WriteConfig("win-x64");
        var stateDirectory = Path.Combine(fixture.Root, ".seiko");
        Directory.CreateDirectory(stateDirectory);
        var transaction = DeploymentTransaction.Begin(fixture.Root, stateDirectory);
        transaction.WillChange("seiko.conf");
        transaction.WriteJournal();

        new SeikoClient().ConfigSet(fixture.Root, "rid", "linux-x64");
        DeploymentTransaction.Recover(fixture.Root, stateDirectory);

        Assert.Equal("linux-x64", new SeikoClient().ConfigGet(fixture.Root, "rid"));
    }

    [Fact]
    public void Lock_RecoversAPendingTransactionBeforeReadingConfigAndWriting()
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
        fixture.WriteConfig("win-x64", new SpecFixture("a", "[1.0.0]"));
        var client = new SeikoClient();
        client.Lock(fixture.Root, fixture.StoreDirectory);
        var configPath = Path.Combine(fixture.Root, "seiko.conf");
        var lockPath = Path.Combine(fixture.Root, "seiko.lock");
        var configA = File.ReadAllBytes(configPath);
        var lockA = File.ReadAllBytes(lockPath);
        var stateDirectory = Path.Combine(fixture.Root, ".seiko");
        var transaction = DeploymentTransaction.Begin(fixture.Root, stateDirectory);
        transaction.WillChange("seiko.conf");
        transaction.WillChange("seiko.lock");
        transaction.WriteJournal();
        fixture.WriteConfig("win-x64", new SpecFixture("b", "[1.0.0]"));

        var result = client.Lock(fixture.Root, fixture.StoreDirectory);

        Assert.True(result.Written);
        Assert.Equal(configA, File.ReadAllBytes(configPath));
        Assert.Equal(lockA, File.ReadAllBytes(lockPath));
        Assert.False(File.Exists(Path.Combine(stateDirectory, "transaction.json")));
        var locked = V3.LockFile.Read(lockPath)!;
        Assert.NotNull(locked.Slice("win-x64").Find("a"));
        Assert.Null(locked.Slice("win-x64").Find("b"));

        DeploymentTransaction.Recover(fixture.Root, stateDirectory);
        Assert.Equal(configA, File.ReadAllBytes(configPath));
        Assert.Equal(lockA, File.ReadAllBytes(lockPath));
    }

    [Fact]
    public void LockPreview_DoesNotRecoverPendingTransactionAndWarns()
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
        fixture.WriteConfig("win-x64", new SpecFixture("a", "[1.0.0]"));
        var client = new SeikoClient();
        client.Lock(fixture.Root, fixture.StoreDirectory);
        var configPath = Path.Combine(fixture.Root, "seiko.conf");
        var lockPath = Path.Combine(fixture.Root, "seiko.lock");
        var configBefore = File.ReadAllBytes(configPath);
        var lockBefore = File.ReadAllBytes(lockPath);
        var stateDirectory = Path.Combine(fixture.Root, ".seiko");
        var transaction = DeploymentTransaction.Begin(fixture.Root, stateDirectory);
        transaction.WillChange("seiko.conf");
        transaction.WriteJournal();

        var dry = client.Lock(fixture.Root, fixture.StoreDirectory, dryRun: true);

        Assert.False(dry.Written);
        Assert.Contains(SeikoClient.PendingTransactionWarning, dry.Warnings);
        Assert.Equal(configBefore, File.ReadAllBytes(configPath));
        Assert.Equal(lockBefore, File.ReadAllBytes(lockPath));
        Assert.True(File.Exists(Path.Combine(stateDirectory, "transaction.json")));

        var check = client.Lock(fixture.Root, fixture.StoreDirectory, check: true);

        Assert.False(check.Written);
        Assert.Contains(SeikoClient.PendingTransactionWarning, check.Warnings);
        Assert.Equal(configBefore, File.ReadAllBytes(configPath));
        Assert.Equal(lockBefore, File.ReadAllBytes(lockPath));
        Assert.True(File.Exists(Path.Combine(stateDirectory, "transaction.json")));
    }

    [Fact]
    public void SourceAdd_RecoversAPendingTransactionFirst()
    {
        using var fixture = new Fixture();
        fixture.WriteConfig("win-x64");
        var stateDirectory = Path.Combine(fixture.Root, ".seiko");
        Directory.CreateDirectory(stateDirectory);
        var transaction = DeploymentTransaction.Begin(fixture.Root, stateDirectory);
        transaction.WillChange("seiko.conf");
        transaction.WriteJournal();

        Directory.CreateDirectory(Path.Combine(fixture.Root, "extra"));
        File.WriteAllText(
            Path.Combine(fixture.Root, "extra", "index.json"),
            """{"schemaVersion":2,"generatedBy":"test","sei":[]}"""
        );

        new SeikoClient().SourceAdd(fixture.Root, "extra", "extra/index.json");
        DeploymentTransaction.Recover(fixture.Root, stateDirectory);

        Assert.Contains(new SeikoClient().ListSources(fixture.Root), source =>
            source.Id == "extra"
        );
    }

    [Fact]
    public void SourceRemove_RecoversAPendingTransactionFirst()
    {
        using var fixture = new Fixture();
        File.WriteAllText(
            Path.Combine(fixture.Root, "seiko.conf"),
            "schemaVersion = 2\n"
                + "sources = [\n"
                + "  { id = \"a\", index = \"a/index.json\" },\n"
                + "  { id = \"b\", index = \"b/index.json\" }\n"
                + "]\n"
                + "rid = \"win-x64\"\n"
                + "sei = []\n"
        );
        var stateDirectory = Path.Combine(fixture.Root, ".seiko");
        Directory.CreateDirectory(stateDirectory);
        var transaction = DeploymentTransaction.Begin(fixture.Root, stateDirectory);
        transaction.WillChange("seiko.conf");
        transaction.WriteJournal();

        new SeikoClient().SourceRemove(fixture.Root, "b");
        DeploymentTransaction.Recover(fixture.Root, stateDirectory);

        Assert.Equal(
            ["a"],
            new SeikoClient().ListSources(fixture.Root).Select(source => source.Id)
        );
    }

    [Fact]
    public void DryRun_DoesNotRecoverAPendingTransaction()
    {
        using var fixture = new Fixture();
        fixture.AddSei(
            "hello",
            new VersionFixture
            {
                Version = "1.0.0",
                Artifacts = [new ArtifactFixture { Files = { ["hello.txt"] = "old" } }],
            }
        );
        fixture.WriteConfig("win-x64", new SpecFixture("hello", "[1.0.0]"));
        var client = new SeikoClient();
        client.Sync(fixture.Root, fixture.StoreDirectory);

        var stateDirectory = Path.Combine(fixture.Root, ".seiko");
        var transaction = DeploymentTransaction.Begin(fixture.Root, stateDirectory);
        transaction.WillChange("hello.txt");
        transaction.WriteJournal();
        var deployed = Path.Combine(fixture.Root, "hello.txt");
        File.WriteAllText(deployed, "changed");

        var result = client.Sync(fixture.Root, fixture.StoreDirectory, dryRun: true);

        Assert.Contains(SeikoClient.PendingTransactionWarning, result.Preview!.Warnings);
        Assert.Equal("changed", File.ReadAllText(deployed));
        Assert.True(File.Exists(Path.Combine(stateDirectory, "transaction.json")));
    }

    [Fact]
    public void AddDryRun_DoesNotRecoverAPendingTransaction()
    {
        using var fixture = new Fixture();
        fixture.AddSei(
            "hello",
            new VersionFixture
            {
                Version = "1.0.0",
                Artifacts = [new ArtifactFixture { Files = { ["hello.txt"] = "old" } }],
            }
        );
        fixture.WriteConfig("win-x64", new SpecFixture("hello", "[1.0.0]"));
        var client = new SeikoClient();
        client.Sync(fixture.Root, fixture.StoreDirectory);

        var stateDirectory = Path.Combine(fixture.Root, ".seiko");
        var transaction = DeploymentTransaction.Begin(fixture.Root, stateDirectory);
        transaction.WillChange("hello.txt");
        transaction.WriteJournal();
        var deployed = Path.Combine(fixture.Root, "hello.txt");
        File.WriteAllText(deployed, "changed");

        var result = client.Add(
            fixture.Root,
            "hello@[1.0.0]",
            fixture.StoreDirectory,
            dryRun: true
        );

        Assert.Contains(SeikoClient.PendingTransactionWarning, result.Preview!.Warnings);
        Assert.Equal("changed", File.ReadAllText(deployed));
        Assert.True(File.Exists(Path.Combine(stateDirectory, "transaction.json")));
    }

    [Fact]
    public void Recover_RemovesJournaledTemporaryFiles()
    {
        using var fixture = new Fixture();
        var root = fixture.Root;
        var stateDirectory = Path.Combine(root, ".seiko");
        Directory.CreateDirectory(stateDirectory);
        var tool = Path.Combine(root, "tool");
        var temporary = ".seiko-tmp-" + new string('a', 32);
        File.WriteAllText(tool, "old");

        var transaction = DeploymentTransaction.Begin(root, stateDirectory);
        transaction.WillChange("tool");
        transaction.WillChange("tool/x");
        transaction.WillCreateTemporary("tool/" + temporary);
        transaction.WriteJournal();

        File.Delete(tool);
        Directory.CreateDirectory(tool);
        File.WriteAllText(Path.Combine(tool, temporary), "partial");

        DeploymentTransaction.Recover(root, stateDirectory);

        Assert.False(Directory.Exists(tool));
        Assert.Equal("old", File.ReadAllText(tool));
        Assert.False(File.Exists(Path.Combine(stateDirectory, "transaction.json")));
    }

    [Fact]
    public void Recover_DoesNotDeleteUnjournaledTemporaryLookalikes()
    {
        using var fixture = new Fixture();
        var root = fixture.Root;
        var stateDirectory = Path.Combine(root, ".seiko");
        Directory.CreateDirectory(stateDirectory);
        var tool = Path.Combine(root, "tool");
        var temporary = ".seiko-tmp-" + new string('a', 32);
        File.WriteAllText(tool, "old");

        var transaction = DeploymentTransaction.Begin(root, stateDirectory);
        transaction.WillChange("tool");
        transaction.WillChange("tool/x");
        transaction.WillCreateTemporary("tool/" + temporary);
        transaction.WriteJournal();

        File.Delete(tool);
        Directory.CreateDirectory(tool);
        File.WriteAllText(Path.Combine(tool, temporary), "partial");
        File.WriteAllText(Path.Combine(tool, "other.seiko-tmp-crash"), "keep");

        var error = Assert.Throws<SeikoException>(() =>
            DeploymentTransaction.Recover(root, stateDirectory)
        );

        Assert.Contains("non-empty directory", error.Message);
        Assert.True(File.Exists(Path.Combine(tool, "other.seiko-tmp-crash")));
        Assert.False(File.Exists(Path.Combine(tool, temporary)));
    }

    [Fact]
    public void Recover_KeepsNonEmptyDirectoryInsteadOfRestoringFile()
    {
        using var fixture = new Fixture();
        var root = fixture.Root;
        var stateDirectory = Path.Combine(root, ".seiko");
        Directory.CreateDirectory(stateDirectory);
        var tool = Path.Combine(root, "tool");
        File.WriteAllText(tool, "old");

        var transaction = DeploymentTransaction.Begin(root, stateDirectory);
        transaction.WillChange("tool");
        transaction.WillChange("tool/sub/data", sha256: Hashing.Sha256Bytes("new"u8));
        transaction.WriteJournal();

        File.Delete(tool);
        Directory.CreateDirectory(Path.Combine(tool, "sub"));
        File.WriteAllText(Path.Combine(tool, "sub", "data"), "new");
        File.WriteAllText(Path.Combine(tool, "keep.txt"), "keep");

        var error = Assert.Throws<SeikoException>(() =>
            DeploymentTransaction.Recover(root, stateDirectory)
        );

        Assert.Contains("non-empty directory", error.Message);
        Assert.True(Directory.Exists(tool));
        Assert.Equal("keep", File.ReadAllText(Path.Combine(tool, "keep.txt")));
        Assert.True(File.Exists(Path.Combine(stateDirectory, "transaction.json")));
    }

    [Fact]
    public void Recover_RestoresFileAcrossDirectoryConversion()
    {
        using var fixture = new Fixture();
        var root = fixture.Root;
        var stateDirectory = Path.Combine(root, ".seiko");
        Directory.CreateDirectory(stateDirectory);
        var tool = Path.Combine(root, "tool");
        File.WriteAllText(tool, "old");

        var transaction = DeploymentTransaction.Begin(root, stateDirectory);
        transaction.WillChange("tool");
        transaction.WillChange("tool/data", sha256: Hashing.Sha256Bytes("new"u8));
        transaction.WriteJournal();

        File.Delete(tool);
        Directory.CreateDirectory(tool);
        File.WriteAllText(Path.Combine(tool, "data"), "new");

        DeploymentTransaction.Recover(root, stateDirectory);

        Assert.False(Directory.Exists(tool));
        Assert.Equal("old", File.ReadAllText(tool));
        Assert.False(File.Exists(Path.Combine(stateDirectory, "transaction.json")));
        Assert.False(Directory.Exists(Path.Combine(stateDirectory, "transaction")));
    }

    [Fact]
    public void Sync_CleansUpCreatedDirectoriesOnFailure()
    {
        using var fixture = new Fixture();
        fixture.AddSei(
            "hello",
            new VersionFixture
            {
                Version = "1.0.0",
                Artifacts = [new ArtifactFixture { Files = { ["sub/hello.txt"] = "hello" } }],
            }
        );
        fixture.WriteConfig("win-x64", new SpecFixture("hello", "[1.0.0]"));

        try
        {
            Deployer.AppliedForTests.Value = count =>
            {
                if (count == 1)
                {
                    throw new IOException("injected deployment failure");
                }
            };
            Assert.Throws<IOException>(() =>
                new SeikoClient().Sync(fixture.Root, fixture.StoreDirectory)
            );
        }
        finally
        {
            Deployer.AppliedForTests.Value = null;
        }

        Assert.False(Directory.Exists(Path.Combine(fixture.Root, "sub")));
        Assert.Empty(
            Directory.EnumerateFiles(fixture.Root, "*.seiko-tmp-*", SearchOption.AllDirectories)
        );
    }

    [Fact]
    public void CommitFailureRollbackKeepsTheJournalUncommitted()
    {
        using var fixture = new Fixture();
        var root = fixture.Root;
        var stateDirectory = Path.Combine(root, ".seiko");
        Directory.CreateDirectory(stateDirectory);
        var a = Path.Combine(root, "a.txt");
        var b = Path.Combine(root, "b.txt");
        File.WriteAllText(a, "OLD-A");
        File.WriteAllText(b, "OLD-B");

        var transaction = DeploymentTransaction.Begin(root, stateDirectory);
        transaction.WillChange("b.txt");
        transaction.WillChange("a.txt");
        transaction.WriteJournal();
        File.WriteAllText(a, "NEW-A");
        File.WriteAllText(b, "NEW-B");

        var journalPath = Path.Combine(stateDirectory, "transaction.json");
        var backupB = Path.Combine(stateDirectory, "transaction", "b.txt");
        var journalCopy = Path.Combine(stateDirectory, "journal-copy.json");
        var backupCopy = Path.Combine(stateDirectory, "b-backup-copy");
        File.Copy(journalPath, journalCopy);
        File.Copy(backupB, backupCopy);

        File.Delete(journalPath);
        Directory.CreateDirectory(journalPath);
        try
        {
            Assert.ThrowsAny<Exception>(() => transaction.Commit());
        }
        finally
        {
            Directory.Delete(journalPath);
            File.Move(journalCopy, journalPath);
        }

        // Make the rollback stop after restoring a.txt.
        File.Delete(backupB);
        var rollback = Assert.Throws<SeikoException>(() =>
            transaction.RollbackAfterFailure(new IOException("commit failed"))
        );
        Assert.Contains("rollback also failed", rollback.Message);

        var persisted = JsonSerializer.Deserialize(
            File.ReadAllBytes(journalPath),
            SeikoJsonContext.Default.DeploymentJournal
        )!;
        Assert.False(persisted.Committed);
        Assert.Equal("OLD-A", File.ReadAllText(a));
        Assert.Equal("NEW-B", File.ReadAllText(b));

        // Repair the missing backup and let the next recovery finish.
        File.Move(backupCopy, backupB);
        DeploymentTransaction.Recover(root, stateDirectory);

        Assert.Equal("OLD-A", File.ReadAllText(a));
        Assert.Equal("OLD-B", File.ReadAllText(b));
        Assert.False(File.Exists(journalPath));
    }

    [Fact]
    public void Recover_RejectsDeletingAnUnrelatedFile()
    {
        using var fixture = new Fixture();
        var root = fixture.Root;
        var stateDirectory = Path.Combine(root, ".seiko");
        Directory.CreateDirectory(stateDirectory);
        var victim = Path.Combine(root, "victim.txt");
        File.WriteAllText(victim, "keep");
        var journal = new DeploymentJournal
        {
            Entries = [new DeploymentJournalEntry { Path = "victim.txt", Existed = false }],
        };
        File.WriteAllBytes(
            Path.Combine(stateDirectory, "transaction.json"),
            JsonSerializer.SerializeToUtf8Bytes(journal, SeikoJsonContext.Default.DeploymentJournal)
        );

        var error = Assert.Throws<SeikoException>(() =>
            DeploymentTransaction.Recover(root, stateDirectory)
        );

        Assert.Equal("deploy", error.Code);
        Assert.Contains("not a file created", error.Message);
        Assert.Equal("keep", File.ReadAllText(victim));
    }

    [Fact]
    public void Recover_RejectsADigestWithoutAnOwnershipMarker()
    {
        using var fixture = new Fixture();
        var root = fixture.Root;
        var stateDirectory = Path.Combine(root, ".seiko");
        Directory.CreateDirectory(stateDirectory);
        var victim = Path.Combine(root, "victim.txt");
        File.WriteAllText(victim, "victim");
        var journal = new DeploymentJournal
        {
            Entries =
            [
                new DeploymentJournalEntry
                {
                    Path = "victim.txt",
                    Existed = false,
                    Sha256 = Hashing.Sha256Bytes("victim"u8),
                },
            ],
        };
        File.WriteAllBytes(
            Path.Combine(stateDirectory, "transaction.json"),
            JsonSerializer.SerializeToUtf8Bytes(journal, SeikoJsonContext.Default.DeploymentJournal)
        );

        var error = Assert.Throws<SeikoException>(() =>
            DeploymentTransaction.Recover(root, stateDirectory)
        );

        Assert.Contains("not a file created", error.Message);
        Assert.Equal("victim", File.ReadAllText(victim));
    }

    [Fact]
    public void Recover_RejectsAnUnmarkedControlFile()
    {
        using var fixture = new Fixture();
        var root = fixture.Root;
        var stateDirectory = Path.Combine(root, ".seiko");
        Directory.CreateDirectory(stateDirectory);
        var lockFile = Path.Combine(root, "seiko.lock");
        File.WriteAllText(lockFile, "keep");
        var journal = new DeploymentJournal
        {
            Entries = [new DeploymentJournalEntry { Path = "seiko.lock", Existed = false }],
        };
        File.WriteAllBytes(
            Path.Combine(stateDirectory, "transaction.json"),
            JsonSerializer.SerializeToUtf8Bytes(journal, SeikoJsonContext.Default.DeploymentJournal)
        );

        var error = Assert.Throws<SeikoException>(() =>
            DeploymentTransaction.Recover(root, stateDirectory)
        );

        Assert.Contains("not a file created", error.Message);
        Assert.Equal("keep", File.ReadAllText(lockFile));
    }

    [Fact]
    public void Recover_DeletesACreatedFileWithTheRecordedDigest()
    {
        using var fixture = new Fixture();
        var root = fixture.Root;
        var stateDirectory = Path.Combine(root, ".seiko");
        Directory.CreateDirectory(stateDirectory);
        var created = Path.Combine(root, "created.txt");
        var transaction = DeploymentTransaction.Begin(root, stateDirectory);
        transaction.WillChange("created.txt", sha256: Hashing.Sha256Bytes("created"u8));
        transaction.WriteJournal();
        File.WriteAllText(created, "created");

        DeploymentTransaction.Recover(root, stateDirectory);

        Assert.False(File.Exists(created));
    }

    [Fact]
    public void Recover_DeletesAnUnreadableCreatedFileWithTheRecordedDigest()
    {
        if (OperatingSystem.IsWindows())
        {
            return;
        }

        using var fixture = new Fixture();
        var root = fixture.Root;
        var stateDirectory = Path.Combine(root, ".seiko");
        Directory.CreateDirectory(stateDirectory);
        var created = Path.Combine(root, "created.txt");
        var transaction = DeploymentTransaction.Begin(root, stateDirectory);
        transaction.WillChange("created.txt", sha256: Hashing.Sha256Bytes("created"u8));
        transaction.WriteJournal();
        File.WriteAllText(created, "created");
        File.SetUnixFileMode(created, UnixFileMode.None);

        DeploymentTransaction.Recover(root, stateDirectory);

        Assert.False(File.Exists(created));
    }

    [Fact]
    public void Recover_KeepsAChangedUnreadableCreatedFileAsUserVersion()
    {
        if (OperatingSystem.IsWindows())
        {
            return;
        }

        using var fixture = new Fixture();
        var root = fixture.Root;
        var stateDirectory = Path.Combine(root, ".seiko");
        Directory.CreateDirectory(stateDirectory);
        var created = Path.Combine(root, "created.txt");
        var transaction = DeploymentTransaction.Begin(root, stateDirectory);
        transaction.WillChange("created.txt", sha256: Hashing.Sha256Bytes("created"u8));
        transaction.WriteJournal();
        File.WriteAllText(created, "changed");
        File.SetUnixFileMode(created, UnixFileMode.None);

        DeploymentTransaction.Recover(root, stateDirectory);

        Assert.Equal(UnixFileMode.None, File.GetUnixFileMode(created));
        File.SetUnixFileMode(created, UnixFileMode.UserRead);
        Assert.Equal("changed", File.ReadAllText(created));
        Assert.False(File.Exists(Path.Combine(stateDirectory, "transaction.json")));
    }

    [Fact]
    public void Recover_KeepsAChangedCreatedFileAsUserVersion()
    {
        using var fixture = new Fixture();
        var root = fixture.Root;
        var stateDirectory = Path.Combine(root, ".seiko");
        Directory.CreateDirectory(stateDirectory);
        var created = Path.Combine(root, "created.txt");
        var transaction = DeploymentTransaction.Begin(root, stateDirectory);
        transaction.WillChange("created.txt", sha256: Hashing.Sha256Bytes("created"u8));
        transaction.WriteJournal();
        File.WriteAllText(created, "changed");

        DeploymentTransaction.Recover(root, stateDirectory);

        Assert.Equal("changed", File.ReadAllText(created));
        Assert.False(File.Exists(Path.Combine(stateDirectory, "transaction.json")));
    }

    [Fact]
    public void Recover_RejectsDeletingAnExistingGeneration()
    {
        using var fixture = new Fixture();
        var root = fixture.Root;
        var stateDirectory = Path.Combine(root, ".seiko");
        Directory.CreateDirectory(stateDirectory);
        var state = new LocalState { Generation = 1, Files = [] };
        File.WriteAllBytes(
            Path.Combine(stateDirectory, "state.json"),
            JsonSerializer.SerializeToUtf8Bytes(state, SeikoJsonContext.Default.LocalState)
        );
        var generation = Path.Combine(stateDirectory, "generations", "1");
        Directory.CreateDirectory(generation);
        File.WriteAllText(Path.Combine(generation, "keep.txt"), "keep");
        var journal = new DeploymentJournal
        {
            NewGenerationPath = ".seiko/generations/1",
            Entries = [],
        };
        File.WriteAllBytes(
            Path.Combine(stateDirectory, "transaction.json"),
            JsonSerializer.SerializeToUtf8Bytes(journal, SeikoJsonContext.Default.DeploymentJournal)
        );

        var error = Assert.Throws<SeikoException>(() =>
            DeploymentTransaction.Recover(root, stateDirectory)
        );

        Assert.Contains("generation directory", error.Message);
        Assert.True(Directory.Exists(generation));
        Assert.Equal("keep", File.ReadAllText(Path.Combine(generation, "keep.txt")));
    }

    [Fact]
    public void Recover_RejectsAnUnmarkedNextGeneration()
    {
        using var fixture = new Fixture();
        var root = fixture.Root;
        var stateDirectory = Path.Combine(root, ".seiko");
        Directory.CreateDirectory(stateDirectory);
        var state = new LocalState { Generation = 1, Files = [] };
        File.WriteAllBytes(
            Path.Combine(stateDirectory, "state.json"),
            JsonSerializer.SerializeToUtf8Bytes(state, SeikoJsonContext.Default.LocalState)
        );
        var generation = Path.Combine(stateDirectory, "generations", "2");
        Directory.CreateDirectory(generation);
        File.WriteAllText(Path.Combine(generation, "keep.txt"), "keep");
        var journal = new DeploymentJournal
        {
            NewGenerationPath = ".seiko/generations/2",
            Entries = [],
        };
        File.WriteAllBytes(
            Path.Combine(stateDirectory, "transaction.json"),
            JsonSerializer.SerializeToUtf8Bytes(journal, SeikoJsonContext.Default.DeploymentJournal)
        );

        var error = Assert.Throws<SeikoException>(() =>
            DeploymentTransaction.Recover(root, stateDirectory)
        );

        Assert.Contains("generation directory", error.Message);
        Assert.True(Directory.Exists(generation));
        Assert.Equal("keep", File.ReadAllText(Path.Combine(generation, "keep.txt")));
    }

    [Fact]
    public void Recover_RejectsAnUnmarkedTemporaryFile()
    {
        using var fixture = new Fixture();
        var root = fixture.Root;
        var stateDirectory = Path.Combine(root, ".seiko");
        Directory.CreateDirectory(stateDirectory);
        var temporary = Path.Combine(root, ".seiko-tmp-" + new string('a', 32));
        File.WriteAllText(temporary, "keep");
        var journal = new DeploymentJournal
        {
            Entries = [new DeploymentJournalEntry { Path = "victim.txt", Existed = true }],
            TemporaryPaths = [".seiko-tmp-" + new string('a', 32)],
        };
        File.WriteAllBytes(
            Path.Combine(stateDirectory, "transaction.json"),
            JsonSerializer.SerializeToUtf8Bytes(journal, SeikoJsonContext.Default.DeploymentJournal)
        );

        var error = Assert.Throws<SeikoException>(() =>
            DeploymentTransaction.Recover(root, stateDirectory)
        );

        Assert.Contains("not owned", error.Message);
        Assert.Equal("keep", File.ReadAllText(temporary));
    }

    [Fact]
    public void Recover_RejectsUnrelatedTemporaryPathsBeforeDeleting()
    {
        using var fixture = new Fixture();
        var root = fixture.Root;
        var stateDirectory = Path.Combine(root, ".seiko");
        Directory.CreateDirectory(stateDirectory);
        var victim = Path.Combine(root, "victim.txt");
        File.WriteAllText(victim, "keep");
        var journal = new DeploymentJournal { TemporaryPaths = ["victim.txt"], Entries = [] };
        File.WriteAllBytes(
            Path.Combine(stateDirectory, "transaction.json"),
            JsonSerializer.SerializeToUtf8Bytes(journal, SeikoJsonContext.Default.DeploymentJournal)
        );

        var error = Assert.Throws<SeikoException>(() =>
            DeploymentTransaction.Recover(root, stateDirectory)
        );

        Assert.Equal("deploy", error.Code);
        Assert.Contains("temporary", error.Message);
        Assert.Equal("keep", File.ReadAllText(victim));
    }

    [Fact]
    public void Recover_RejectsAnInvalidGenerationPathBeforeDeleting()
    {
        using var fixture = new Fixture();
        var root = fixture.Root;
        var stateDirectory = Path.Combine(root, ".seiko");
        Directory.CreateDirectory(stateDirectory);
        var victimDirectory = Path.Combine(root, "victim");
        Directory.CreateDirectory(victimDirectory);
        File.WriteAllText(Path.Combine(victimDirectory, "keep.txt"), "keep");
        var journal = new DeploymentJournal { NewGenerationPath = "victim", Entries = [] };
        File.WriteAllBytes(
            Path.Combine(stateDirectory, "transaction.json"),
            JsonSerializer.SerializeToUtf8Bytes(journal, SeikoJsonContext.Default.DeploymentJournal)
        );

        var error = Assert.Throws<SeikoException>(() =>
            DeploymentTransaction.Recover(root, stateDirectory)
        );

        Assert.Equal("deploy", error.Code);
        Assert.Contains("generation", error.Message);
        Assert.True(Directory.Exists(victimDirectory));
        Assert.Equal("keep", File.ReadAllText(Path.Combine(victimDirectory, "keep.txt")));
    }

    [Fact]
    public void Recover_RestoresALongFileName()
    {
        using var fixture = new Fixture();
        var root = fixture.Root;
        var stateDirectory = Path.Combine(root, ".seiko");
        Directory.CreateDirectory(stateDirectory);
        var name = new string('a', 205) + ".txt";
        var file = Path.Combine(root, name);
        File.WriteAllText(file, "old");

        var transaction = DeploymentTransaction.Begin(root, stateDirectory);
        transaction.WillChange(name);
        transaction.WriteJournal();
        File.WriteAllText(file, "new");

        DeploymentTransaction.Recover(root, stateDirectory);

        Assert.Equal("old", File.ReadAllText(file));
        Assert.False(File.Exists(Path.Combine(stateDirectory, "transaction.json")));
    }

    [Fact]
    public void Recover_PreservesUnrelatedRestoreLookalikes()
    {
        using var fixture = new Fixture();
        var root = fixture.Root;
        var stateDirectory = Path.Combine(root, ".seiko");
        Directory.CreateDirectory(stateDirectory);
        var file = Path.Combine(root, "payload");
        File.WriteAllText(file, "old");

        var transaction = DeploymentTransaction.Begin(root, stateDirectory);
        transaction.WillChange("payload");
        transaction.WriteJournal();
        File.WriteAllText(file, "new");
        var lookalike = Path.Combine(root, "payload.seiko-restore");
        File.WriteAllText(lookalike, "user-data");

        DeploymentTransaction.Recover(root, stateDirectory);

        Assert.Equal("old", File.ReadAllText(file));
        Assert.Equal("user-data", File.ReadAllText(lookalike));
    }

    [Fact]
    public void Recover_RestoresManagedFilesWithRestoreSuffix()
    {
        using var fixture = new Fixture();
        var root = fixture.Root;
        var stateDirectory = Path.Combine(root, ".seiko");
        Directory.CreateDirectory(stateDirectory);
        var file = Path.Combine(root, "foo");
        var suffix = Path.Combine(root, "foo.seiko-restore");
        File.WriteAllText(file, "old-foo");
        File.WriteAllText(suffix, "old-suffix");

        var transaction = DeploymentTransaction.Begin(root, stateDirectory);
        transaction.WillChange("foo");
        transaction.WillChange("foo.seiko-restore");
        transaction.WriteJournal();
        File.WriteAllText(file, "new-foo");
        File.WriteAllText(suffix, "new-suffix");

        DeploymentTransaction.Recover(root, stateDirectory);

        Assert.Equal("old-foo", File.ReadAllText(file));
        Assert.Equal("old-suffix", File.ReadAllText(suffix));
        Assert.Empty(
            Directory.EnumerateFiles(root, "*.seiko-restore-*", SearchOption.AllDirectories)
        );
    }

    [Fact]
    public void Recover_ReplacesAHardlinkWithoutTouchingTheSharedPayload()
    {
        using var fixture = new Fixture();
        var root = fixture.Root;
        var stateDirectory = Path.Combine(root, ".seiko");
        Directory.CreateDirectory(stateDirectory);
        var payload = Path.Combine(root, "store-payload.bin");
        File.WriteAllText(payload, "new-store");
        var deployed = Path.Combine(root, "file.txt");
        File.WriteAllText(deployed, "old-root");

        var transaction = DeploymentTransaction.Begin(root, stateDirectory);
        transaction.WillChange("file.txt");
        transaction.WriteJournal();

        File.Delete(deployed);
        Assert.True(FileLink.TryHardLink(payload, deployed));

        DeploymentTransaction.Recover(root, stateDirectory);

        Assert.Equal("old-root", File.ReadAllText(deployed));
        Assert.Equal("new-store", File.ReadAllText(payload));
        Assert.False(File.Exists(Path.Combine(stateDirectory, "transaction.json")));
    }

    [Fact]
    public void Recover_RollsBackAnUncommittedJournal()
    {
        using var fixture = new Fixture();
        var stateDirectory = Path.Combine(fixture.Root, ".seiko");
        var file = Path.Combine(fixture.Root, "file.txt");
        File.WriteAllText(file, "old");

        var transaction = DeploymentTransaction.Begin(fixture.Root, stateDirectory);
        transaction.WillChange("file.txt");
        transaction.WriteJournal();
        File.WriteAllText(file, "new");

        DeploymentTransaction.Recover(fixture.Root, stateDirectory);

        Assert.Equal("old", File.ReadAllText(file));
        Assert.False(File.Exists(Path.Combine(stateDirectory, "transaction.json")));
        Assert.False(Directory.Exists(Path.Combine(stateDirectory, "transaction")));
    }

    [Fact]
    public void RollbackAfterFailure_RestoresOwnedTrashWithCanonicalPaths()
    {
        using var fixture = new Fixture();
        var root = fixture.Root;
        var stateDirectory = Path.Combine(root, ".seiko");
        var config = Path.Combine(root, "config", "seiko", "hello.conf");
        var data = Path.Combine(root, "data", "seiko", "hello", "state.txt");
        Directory.CreateDirectory(Path.GetDirectoryName(config)!);
        Directory.CreateDirectory(Path.GetDirectoryName(data)!);
        File.WriteAllText(config, "fixture config");
        File.WriteAllText(data, "fixture data");

        var transaction = DeploymentTransaction.Begin(root, stateDirectory);
        transaction.WriteJournal();
        transaction.MoveToTrash("config/seiko/hello.conf");
        transaction.MoveToTrash("data/seiko/hello");
        var journalPath = Path.Combine(stateDirectory, "transaction.json");
        var journal = JsonSerializer.Deserialize(
            File.ReadAllBytes(journalPath),
            SeikoJsonContext.Default.DeploymentJournal
        )!;
        Assert.NotNull(journal.TrashPaths);
        Assert.All(journal.TrashPaths!, path => Assert.DoesNotContain('\\', path));
        Assert.False(File.Exists(config));
        Assert.False(Directory.Exists(Path.Combine(root, "data", "seiko", "hello")));

        transaction.RollbackAfterFailure(new IOException("forced"));

        Assert.Equal("fixture config", File.ReadAllText(config));
        Assert.Equal("fixture data", File.ReadAllText(data));
        Assert.False(File.Exists(journalPath));
        Assert.False(Directory.Exists(Path.Combine(stateDirectory, "transaction")));
    }

    [Fact]
    public void Recover_RestoresOwnedTrashWithCanonicalPaths()
    {
        using var fixture = new Fixture();
        var root = fixture.Root;
        var stateDirectory = Path.Combine(root, ".seiko");
        var config = Path.Combine(root, "config", "seiko", "hello.conf");
        var data = Path.Combine(root, "data", "seiko", "hello", "state.txt");
        Directory.CreateDirectory(Path.GetDirectoryName(config)!);
        Directory.CreateDirectory(Path.GetDirectoryName(data)!);
        File.WriteAllText(config, "fixture config");
        File.WriteAllText(data, "fixture data");

        var transaction = DeploymentTransaction.Begin(root, stateDirectory);
        transaction.WriteJournal();
        transaction.MoveToTrash("config/seiko/hello.conf");
        transaction.MoveToTrash("data/seiko/hello");

        DeploymentTransaction.Recover(root, stateDirectory);

        Assert.Equal("fixture config", File.ReadAllText(config));
        Assert.Equal("fixture data", File.ReadAllText(data));
        Assert.False(File.Exists(Path.Combine(stateDirectory, "transaction.json")));
        Assert.False(Directory.Exists(Path.Combine(stateDirectory, "transaction")));
    }

    [Fact]
    public void Recover_RejectsTrashWithoutOwnershipMarker()
    {
        using var fixture = new Fixture();
        var root = fixture.Root;
        var stateDirectory = Path.Combine(root, ".seiko");
        var relative = ".seiko/transaction/trash/config/seiko/hello.conf";
        var trashed = Path.Combine(root, relative.Replace('/', Path.DirectorySeparatorChar));
        Directory.CreateDirectory(Path.GetDirectoryName(trashed)!);
        File.WriteAllText(trashed, "trash");
        var journal = new DeploymentJournal
        {
            TrashPaths = [".seiko\\transaction\\trash\\config\\seiko\\hello.conf"],
        };
        File.WriteAllBytes(
            Path.Combine(stateDirectory, "transaction.json"),
            JsonSerializer.SerializeToUtf8Bytes(journal, SeikoJsonContext.Default.DeploymentJournal)
        );

        var error = Assert.Throws<SeikoException>(() =>
            DeploymentTransaction.Recover(root, stateDirectory)
        );

        Assert.Equal("deploy", error.Code);
        Assert.Contains("not owned", error.Message);
        Assert.Equal("trash", File.ReadAllText(trashed));
        Assert.False(File.Exists(Path.Combine(root, "config", "seiko", "hello.conf")));
    }

    [Fact]
    public void Recover_RejectsTrashOutsideTrashPrefix()
    {
        using var fixture = new Fixture();
        var root = fixture.Root;
        var stateDirectory = Path.Combine(root, ".seiko");
        Directory.CreateDirectory(stateDirectory);
        var file = Path.Combine(root, "config", "seiko", "hello.conf");
        Directory.CreateDirectory(Path.GetDirectoryName(file)!);
        File.WriteAllText(file, "keep");
        var journal = new DeploymentJournal { TrashPaths = ["config/seiko/hello.conf"] };
        File.WriteAllBytes(
            Path.Combine(stateDirectory, "transaction.json"),
            JsonSerializer.SerializeToUtf8Bytes(journal, SeikoJsonContext.Default.DeploymentJournal)
        );

        var error = Assert.Throws<SeikoException>(() =>
            DeploymentTransaction.Recover(root, stateDirectory)
        );

        Assert.Equal("deploy", error.Code);
        Assert.Contains("trash", error.Message);
        Assert.Equal("keep", File.ReadAllText(file));
    }

    [Fact]
    public void Recover_RejectsTrashMarkerFromAnotherOrigin()
    {
        using var fixture = new Fixture();
        var root = fixture.Root;
        var stateDirectory = Path.Combine(root, ".seiko");
        var relative = ".seiko/transaction/trash/config/seiko/hello.conf";
        var trashed = Path.Combine(root, relative.Replace('/', Path.DirectorySeparatorChar));
        Directory.CreateDirectory(Path.GetDirectoryName(trashed)!);
        File.WriteAllText(trashed, "trash");
        var ownership = Path.Combine(stateDirectory, "transaction.created");
        Directory.CreateDirectory(ownership);
        var marker = Path.Combine(
            ownership,
            Hashing.Sha256Bytes(Encoding.UTF8.GetBytes($"trash\n{relative}")) + ".created"
        );
        File.WriteAllText(marker, "trash\n.seiko/transaction/trash/config/seiko/other.conf\n\n");
        var journal = new DeploymentJournal { TrashPaths = [relative] };
        File.WriteAllBytes(
            Path.Combine(stateDirectory, "transaction.json"),
            JsonSerializer.SerializeToUtf8Bytes(journal, SeikoJsonContext.Default.DeploymentJournal)
        );

        var error = Assert.Throws<SeikoException>(() =>
            DeploymentTransaction.Recover(root, stateDirectory)
        );

        Assert.Equal("deploy", error.Code);
        Assert.Contains("not owned", error.Message);
        Assert.Equal("trash", File.ReadAllText(trashed));
    }

    [Fact]
    public void Recover_RejectsTrashPathTraversal()
    {
        using var fixture = new Fixture();
        var root = fixture.Root;
        var stateDirectory = Path.Combine(root, ".seiko");
        Directory.CreateDirectory(stateDirectory);
        var victim = Path.Combine(root, "victim.txt");
        File.WriteAllText(victim, "keep");
        var journal = new DeploymentJournal
        {
            TrashPaths = [".seiko\\transaction\\trash\\..\\..\\victim.txt"],
        };
        File.WriteAllBytes(
            Path.Combine(stateDirectory, "transaction.json"),
            JsonSerializer.SerializeToUtf8Bytes(journal, SeikoJsonContext.Default.DeploymentJournal)
        );

        var error = Assert.Throws<SeikoException>(() =>
            DeploymentTransaction.Recover(root, stateDirectory)
        );

        Assert.Equal("deploy", error.Code);
        Assert.Contains("invalid path", error.Message);
        Assert.Equal("keep", File.ReadAllText(victim));
    }
}

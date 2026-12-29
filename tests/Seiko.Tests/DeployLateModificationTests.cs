using System.Text.Json;
using Xunit;

namespace Seiko.Tests;

public sealed class DeployLateModificationTests
{
    private static void ReplaceContent(string root, string relative, string content)
    {
        var target = Path.Combine(root, relative);
        var temporary = target + ".external-" + Guid.NewGuid().ToString("N");
        File.WriteAllText(temporary, content);
        File.Move(temporary, target, overwrite: true);
    }

    private static Fixture InstalledUpdateFixture()
    {
        var fixture = new Fixture();
        fixture.AddSei(
            "hello",
            new VersionFixture
            {
                Version = "1.0.0",
                Artifacts =
                [
                    new ArtifactFixture { Files = { ["a.txt"] = "old-a", ["b.txt"] = "old-b" } },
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
                    new ArtifactFixture { Files = { ["a.txt"] = "new-a", ["b.txt"] = "new-b" } },
                ],
            }
        );
        fixture.WriteConfig("win-x64", new SpecFixture("hello", "[2.0.0]"));
        return fixture;
    }

    private static Fixture InstalledRollbackFixture()
    {
        var fixture = new Fixture();
        fixture.AddSei(
            "hello",
            new VersionFixture
            {
                Version = "1.0.0",
                Artifacts =
                [
                    new ArtifactFixture { Files = { ["a.txt"] = "v1-a", ["b.txt"] = "v1-b" } },
                ],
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
                Artifacts =
                [
                    new ArtifactFixture { Files = { ["a.txt"] = "v2-a", ["b.txt"] = "v2-b" } },
                ],
            }
        );
        fixture.WriteConfig("win-x64", new SpecFixture("hello", "[2.0.0]"));
        client.Sync(fixture.Root, fixture.StoreDirectory);
        return fixture;
    }

    private static string[] EditPendingAfterFirstMutation(
        Fixture fixture,
        Func<string, bool> stillAtPlannedContent,
        string content
    )
    {
        var edited = new string[1];
        Deployer.AppliedForTests.Value = count =>
        {
            if (count != 1 || edited[0] is not null)
            {
                return;
            }

            var pending = new[] { "a.txt", "b.txt" }
                .First(name =>
                    File.Exists(Path.Combine(fixture.Root, name))
                    && stillAtPlannedContent(File.ReadAllText(Path.Combine(fixture.Root, name)))
                );
            ReplaceContent(fixture.Root, pending, content);
            edited[0] = pending;
        };
        return edited;
    }

    private static string[] ConflictContents(Fixture fixture)
    {
        var directory = Path.Combine(fixture.Root, ".seiko", "conflicts");
        return Directory.Exists(directory)
            ? Directory
                .EnumerateFiles(directory, "*", SearchOption.AllDirectories)
                .Select(File.ReadAllText)
                .OrderBy(content => content, StringComparer.Ordinal)
                .ToArray()
            : [];
    }

    [Fact]
    public void Sync_BlocksOverwritingManagedEditSavedBeforeExistingFilePublish()
    {
        using var fixture = InstalledUpdateFixture();
        var edited = "";
        try
        {
            Deployer.AppliedForTests.Value = count =>
            {
                if (count != 1 || edited.Length > 0)
                {
                    return;
                }

                var pending = new[] { "a.txt", "b.txt" }
                    .First(name =>
                        File.Exists(Path.Combine(fixture.Root, name))
                        && File.ReadAllText(Path.Combine(fixture.Root, name)).StartsWith(
                            "old-",
                            StringComparison.Ordinal
                        )
                    );
                ReplaceContent(fixture.Root, pending, "saved-during-deployment");
                edited = pending;
            };

            var error = Assert.Throws<SeikoException>(() =>
                new SeikoClient().Sync(fixture.Root, fixture.StoreDirectory)
            );
            Assert.Equal("deploy", error.Code);
            Assert.Contains("was modified during the deployment", error.Message);
        }
        finally
        {
            Deployer.AppliedForTests.Value = null;
        }

        Assert.NotEqual("", edited);
        Assert.Equal("saved-during-deployment", File.ReadAllText(Path.Combine(fixture.Root, edited)));
        var other = edited == "a.txt" ? "b.txt" : "a.txt";
        Assert.Equal(
            other == "a.txt" ? "old-a" : "old-b",
            File.ReadAllText(Path.Combine(fixture.Root, other))
        );
        Assert.Equal("1.0.0", new SeikoClient().ReadLock(fixture.Root)!.Sei.Single().Version);
        var state = JsonSerializer.Deserialize(
            File.ReadAllBytes(Path.Combine(fixture.Root, ".seiko", "state.json")),
            SeikoJsonContext.Default.LocalState
        )!;
        Assert.Equal(1, state.Generation);
        Assert.False(File.Exists(Path.Combine(fixture.Root, ".seiko", "transaction.json")));
    }

    [Fact]
    public void Sync_ForceOverwritesManagedEditSavedBeforeExistingFilePublish()
    {
        using var fixture = InstalledUpdateFixture();
        string[] edited;
        try
        {
            edited = EditPendingAfterFirstMutation(
                fixture,
                content => content.StartsWith("old-", StringComparison.Ordinal),
                "saved-during-deployment"
            );
            new SeikoClient().Sync(fixture.Root, fixture.StoreDirectory, force: true);
        }
        finally
        {
            Deployer.AppliedForTests.Value = null;
        }

        Assert.NotEqual("", edited[0]);
        Assert.Equal("new-a", File.ReadAllText(Path.Combine(fixture.Root, "a.txt")));
        Assert.Equal("new-b", File.ReadAllText(Path.Combine(fixture.Root, "b.txt")));
        Assert.Equal("2.0.0", new SeikoClient().ReadLock(fixture.Root)!.Sei.Single().Version);
    }

    [Fact]
    public void Sync_BlocksDeletingManagedEditSavedBeforeFileDelete()
    {
        using var fixture = new Fixture();
        fixture.AddSei(
            "hello",
            new VersionFixture
            {
                Version = "1.0.0",
                Artifacts =
                [
                    new ArtifactFixture { Files = { ["a.txt"] = "old-a", ["b.txt"] = "old-b" } },
                ],
            }
        );
        fixture.WriteConfig("win-x64", new SpecFixture("hello", "[1.0.0]"));
        var client = new SeikoClient();
        client.Sync(fixture.Root, fixture.StoreDirectory);
        fixture.WriteConfig("win-x64");
        var edited = "";
        try
        {
            Deployer.AppliedForTests.Value = count =>
            {
                if (count != 1 || edited.Length > 0)
                {
                    return;
                }

                var pending = new[] { "a.txt", "b.txt" }
                    .Single(name => File.Exists(Path.Combine(fixture.Root, name)));
                ReplaceContent(fixture.Root, pending, "saved-during-deployment");
                edited = pending;
            };

            var error = Assert.Throws<SeikoException>(() =>
                client.Sync(fixture.Root, fixture.StoreDirectory)
            );
            Assert.Equal("deploy", error.Code);
            Assert.Contains("was modified during the deployment", error.Message);
            Assert.Contains("delete", error.Message);
        }
        finally
        {
            Deployer.AppliedForTests.Value = null;
        }

        Assert.NotEqual("", edited);
        Assert.Equal("saved-during-deployment", File.ReadAllText(Path.Combine(fixture.Root, edited)));
        var other = edited == "a.txt" ? "b.txt" : "a.txt";
        Assert.Equal(
            other == "a.txt" ? "old-a" : "old-b",
            File.ReadAllText(Path.Combine(fixture.Root, other))
        );
        Assert.Equal("1.0.0", client.ReadLock(fixture.Root)!.Sei.Single().Version);
    }

    [Fact]
    public void Sync_ForceDeletesManagedEditSavedBeforeFileDelete()
    {
        using var fixture = new Fixture();
        fixture.AddSei(
            "hello",
            new VersionFixture
            {
                Version = "1.0.0",
                Artifacts =
                [
                    new ArtifactFixture { Files = { ["a.txt"] = "old-a", ["b.txt"] = "old-b" } },
                ],
            }
        );
        fixture.WriteConfig("win-x64", new SpecFixture("hello", "[1.0.0]"));
        var client = new SeikoClient();
        client.Sync(fixture.Root, fixture.StoreDirectory);
        fixture.WriteConfig("win-x64");
        string[] edited;
        try
        {
            edited = EditPendingAfterFirstMutation(
                fixture,
                _ => true,
                "saved-during-deployment"
            );
            client.Sync(fixture.Root, fixture.StoreDirectory, force: true);
        }
        finally
        {
            Deployer.AppliedForTests.Value = null;
        }

        Assert.NotEqual("", edited[0]);
        Assert.False(File.Exists(Path.Combine(fixture.Root, "a.txt")));
        Assert.False(File.Exists(Path.Combine(fixture.Root, "b.txt")));
        Assert.Empty(client.ReadLock(fixture.Root)!.Sei);
    }

    [Fact]
    public void Rollback_BlocksOverwritingManagedEditSavedBeforeExistingFilePublish()
    {
        using var fixture = InstalledRollbackFixture();
        var edited = "";
        try
        {
            Deployer.AppliedForTests.Value = count =>
            {
                if (count != 1 || edited.Length > 0)
                {
                    return;
                }

                var pending = new[] { "a.txt", "b.txt" }
                    .First(name =>
                        File.Exists(Path.Combine(fixture.Root, name))
                        && File.ReadAllText(Path.Combine(fixture.Root, name)).StartsWith(
                            "v2-",
                            StringComparison.Ordinal
                        )
                    );
                ReplaceContent(fixture.Root, pending, "saved-during-deployment");
                edited = pending;
            };

            var error = Assert.Throws<SeikoException>(() =>
                new SeikoClient().Rollback(fixture.Root, fixture.StoreDirectory, toGeneration: 1)
            );
            Assert.Equal("deploy", error.Code);
            Assert.Contains("was modified during the deployment", error.Message);
        }
        finally
        {
            Deployer.AppliedForTests.Value = null;
        }

        Assert.NotEqual("", edited);
        Assert.Equal("saved-during-deployment", File.ReadAllText(Path.Combine(fixture.Root, edited)));
        var other = edited == "a.txt" ? "b.txt" : "a.txt";
        Assert.Equal(
            other == "a.txt" ? "v2-a" : "v2-b",
            File.ReadAllText(Path.Combine(fixture.Root, other))
        );
        Assert.Equal("2.0.0", new SeikoClient().ReadLock(fixture.Root)!.Sei.Single().Version);
    }

    [Fact]
    public async Task CliUpdate_BlocksOverwritingManagedEditSavedDuringDeployment()
    {
        using var fixture = new Fixture();
        fixture.AddSei(
            "race",
            new VersionFixture
            {
                Version = "1.0.0",
                Artifacts = [new ArtifactFixture { Files = { ["zzzz-user.txt"] = "managed-v1" } }],
            }
        );
        fixture.WriteConfig("win-x64");
        var install = Cli.Run([
            "add",
            "race@*",
            "--root",
            fixture.Root,
            "--store",
            fixture.StoreDirectory,
            "--json",
            "--quiet",
        ]);
        Assert.Equal(0, install.ExitCode);

        var files = new Dictionary<string, string>(StringComparer.Ordinal);
        for (var i = 0; i < 1200; i++)
        {
            files[$"a{i:0000}.txt"] = $"new-{i}";
        }
        files["zzzz-user.txt"] = "managed-v2";

        fixture.AddSei(
            "race",
            new VersionFixture
            {
                Version = "2.0.0",
                Artifacts = [new ArtifactFixture { Files = files }],
            }
        );

        var target = Path.Combine(fixture.Root, "zzzz-user.txt");
        Assert.Equal("managed-v1", File.ReadAllText(target));
        using var process = Cli.Start([
            "update",
            "race",
            "--root",
            fixture.Root,
            "--store",
            fixture.StoreDirectory,
            "--json",
            "--quiet",
        ]);
        var stdoutTask = process.StandardOutput.ReadToEndAsync();
        var stderrTask = process.StandardError.ReadToEndAsync();
        // Save while the CLI is starting and extracting its 1200 new files.
        // The mutation order comes from filesystem directory enumeration, so
        // waiting for a marker file can miss the target when the target is
        // visited first; an immediate save is always inside the CLI run.
        ReplaceContent(fixture.Root, "zzzz-user.txt", "concurrent-user-edit");

        Assert.True(process.WaitForExit(120_000), "sk update did not exit");
        var stdout = await stdoutTask;
        var stderr = await stderrTask;

        Assert.True(
            process.ExitCode != 0,
            $"sk update unexpectedly succeeded\nstdout:\n{stdout}\nstderr:\n{stderr}"
        );
        Assert.Equal("concurrent-user-edit", File.ReadAllText(target));
        Assert.Equal(
            "1.0.0",
            new SeikoClient().ReadLock(fixture.Root)!.Sei.Single().Version
        );
    }

    [Fact]
    public void Sync_KeepsReappearedSaveAfterExistingCaptureAndPreservesEarlierVersion()
    {
        using var fixture = InstalledUpdateFixture();
        var captured = "";
        try
        {
            Deployer.AfterExistingCaptureForTests.Value = relative =>
            {
                if (captured.Length > 0)
                {
                    return;
                }

                captured = relative;
                ReplaceContent(fixture.Root, relative, "reappeared-save");
            };

            var error = Assert.Throws<SeikoException>(() =>
                new SeikoClient().Sync(fixture.Root, fixture.StoreDirectory)
            );
            Assert.Equal("deploy", error.Code);
            Assert.Contains("was modified during the deployment", error.Message);
        }
        finally
        {
            Deployer.AfterExistingCaptureForTests.Value = null;
        }

        Assert.NotEqual("", captured);
        Assert.Equal(
            "reappeared-save",
            File.ReadAllText(Path.Combine(fixture.Root, captured))
        );
        var other = captured == "a.txt" ? "b.txt" : "a.txt";
        Assert.Equal(
            other == "a.txt" ? "old-a" : "old-b",
            File.ReadAllText(Path.Combine(fixture.Root, other))
        );
        Assert.Contains(
            captured == "a.txt" ? "old-a" : "old-b",
            ConflictContents(fixture)
        );
        Assert.Equal("1.0.0", new SeikoClient().ReadLock(fixture.Root)!.Sei.Single().Version);
        Assert.False(File.Exists(Path.Combine(fixture.Root, ".seiko", "transaction.json")));
        Assert.False(
            Directory.Exists(Path.Combine(fixture.Root, ".seiko", "transaction-versions"))
        );
    }

    [Fact]
    public void Sync_CapturesTwoIndependentExternalSavesAndKeepsBothOnFailure()
    {
        using var fixture = InstalledUpdateFixture();
        var captured = "";
        try
        {
            Deployer.BeforeExistingCaptureForTests.Value = relative =>
            {
                if (captured.Length > 0)
                {
                    return;
                }

                captured = relative;
                ReplaceContent(fixture.Root, relative, "external-A-first");
            };
            Deployer.AfterExistingCaptureForTests.Value = relative =>
            {
                if (relative == captured && !File.Exists(Path.Combine(fixture.Root, captured)))
                {
                    ReplaceContent(fixture.Root, relative, "external-B-second");
                }
            };

            var error = Assert.Throws<SeikoException>(() =>
                new SeikoClient().Sync(fixture.Root, fixture.StoreDirectory)
            );
            Assert.Equal("deploy", error.Code);
            Assert.Contains("was modified during the deployment", error.Message);
        }
        finally
        {
            Deployer.BeforeExistingCaptureForTests.Value = null;
            Deployer.AfterExistingCaptureForTests.Value = null;
        }

        Assert.NotEqual("", captured);
        Assert.Equal(
            "external-B-second",
            File.ReadAllText(Path.Combine(fixture.Root, captured))
        );
        var conflicts = ConflictContents(fixture);
        Assert.Contains("external-A-first", conflicts);
        var other = captured == "a.txt" ? "b.txt" : "a.txt";
        Assert.Equal(
            other == "a.txt" ? "old-a" : "old-b",
            File.ReadAllText(Path.Combine(fixture.Root, other))
        );
        Assert.False(File.Exists(Path.Combine(fixture.Root, ".seiko", "transaction.json")));
    }

    [Fact]
    public void Sync_ForceFailureKeepsBothCapturedSavesAndRollbackSave()
    {
        using var fixture = InstalledUpdateFixture();
        var captured = "";
        var rollbackSaved = false;
        try
        {
            Deployer.BeforeExistingCaptureForTests.Value = relative =>
            {
                if (captured.Length > 0)
                {
                    return;
                }

                captured = relative;
                ReplaceContent(fixture.Root, relative, "external-A-first");
            };
            Deployer.AfterExistingCaptureForTests.Value = relative =>
            {
                if (relative == captured && !File.Exists(Path.Combine(fixture.Root, captured)))
                {
                    ReplaceContent(fixture.Root, relative, "external-B-second");
                }
            };
            Deployer.AppliedForTests.Value = count =>
            {
                if (count == 1)
                {
                    throw new IOException("injected after force publish");
                }
            };
            DeploymentTransaction.BeforeRestoreEntryForTests.Value = relative =>
            {
                if (
                    !rollbackSaved
                    && relative == captured
                    && File.Exists(Path.Combine(fixture.Root, relative))
                )
                {
                    rollbackSaved = true;
                    ReplaceContent(fixture.Root, relative, "rollback-C");
                }
            };

            Assert.Throws<IOException>(() =>
                new SeikoClient().Sync(fixture.Root, fixture.StoreDirectory, force: true)
            );
        }
        finally
        {
            Deployer.BeforeExistingCaptureForTests.Value = null;
            Deployer.AfterExistingCaptureForTests.Value = null;
            Deployer.AppliedForTests.Value = null;
            DeploymentTransaction.BeforeRestoreEntryForTests.Value = null;
        }

        Assert.NotEqual("", captured);
        Assert.True(rollbackSaved);
        Assert.Equal("rollback-C", File.ReadAllText(Path.Combine(fixture.Root, captured)));
        var conflicts = ConflictContents(fixture);
        Assert.Contains("external-A-first", conflicts);
        Assert.Contains("external-B-second", conflicts);
        var other = captured == "a.txt" ? "b.txt" : "a.txt";
        Assert.Equal(
            other == "a.txt" ? "old-a" : "old-b",
            File.ReadAllText(Path.Combine(fixture.Root, other))
        );
        Assert.Equal("1.0.0", new SeikoClient().ReadLock(fixture.Root)!.Sei.Single().Version);
        Assert.False(File.Exists(Path.Combine(fixture.Root, ".seiko", "transaction.json")));
    }

    [Fact]
    public void Sync_ForceCommitDiscardsCapturedSavesAndPublishesNewContent()
    {
        using var fixture = InstalledUpdateFixture();
        var captured = "";
        try
        {
            Deployer.BeforeExistingCaptureForTests.Value = relative =>
            {
                if (captured.Length > 0)
                {
                    return;
                }

                captured = relative;
                ReplaceContent(fixture.Root, relative, "external-A-first");
            };
            Deployer.AfterExistingCaptureForTests.Value = relative =>
            {
                if (relative == captured && !File.Exists(Path.Combine(fixture.Root, captured)))
                {
                    ReplaceContent(fixture.Root, relative, "external-B-second");
                }
            };

            new SeikoClient().Sync(fixture.Root, fixture.StoreDirectory, force: true);
        }
        finally
        {
            Deployer.BeforeExistingCaptureForTests.Value = null;
            Deployer.AfterExistingCaptureForTests.Value = null;
        }

        Assert.NotEqual("", captured);
        Assert.Equal("new-a", File.ReadAllText(Path.Combine(fixture.Root, "a.txt")));
        Assert.Equal("new-b", File.ReadAllText(Path.Combine(fixture.Root, "b.txt")));
        Assert.Equal("2.0.0", new SeikoClient().ReadLock(fixture.Root)!.Sei.Single().Version);
        Assert.Empty(ConflictContents(fixture));
        Assert.False(
            Directory.Exists(Path.Combine(fixture.Root, ".seiko", "transaction-versions"))
        );
    }

    [Fact]
    public void Sync_BlocksDeletingTwoExternalSavesAndKeepsBothOnFailure()
    {
        using var fixture = new Fixture();
        fixture.AddSei(
            "hello",
            new VersionFixture
            {
                Version = "1.0.0",
                Artifacts =
                [
                    new ArtifactFixture { Files = { ["a.txt"] = "old-a", ["b.txt"] = "old-b" } },
                ],
            }
        );
        fixture.WriteConfig("win-x64", new SpecFixture("hello", "[1.0.0]"));
        var client = new SeikoClient();
        client.Sync(fixture.Root, fixture.StoreDirectory);
        fixture.WriteConfig("win-x64");
        var captured = "";
        try
        {
            Deployer.BeforeExistingCaptureForTests.Value = relative =>
            {
                if (captured.Length > 0)
                {
                    return;
                }

                captured = relative;
                ReplaceContent(fixture.Root, relative, "delete-A-first");
            };
            Deployer.AfterExistingCaptureForTests.Value = relative =>
            {
                if (relative == captured && !File.Exists(Path.Combine(fixture.Root, captured)))
                {
                    ReplaceContent(fixture.Root, relative, "delete-B-second");
                }
            };

            var error = Assert.Throws<SeikoException>(() =>
                client.Sync(fixture.Root, fixture.StoreDirectory)
            );
            Assert.Equal("deploy", error.Code);
            Assert.Contains("was modified during the deployment", error.Message);
            Assert.Contains("delete", error.Message);
        }
        finally
        {
            Deployer.BeforeExistingCaptureForTests.Value = null;
            Deployer.AfterExistingCaptureForTests.Value = null;
        }

        Assert.NotEqual("", captured);
        Assert.Equal(
            "delete-B-second",
            File.ReadAllText(Path.Combine(fixture.Root, captured))
        );
        Assert.Contains("delete-A-first", ConflictContents(fixture));
        var other = captured == "a.txt" ? "b.txt" : "a.txt";
        Assert.Equal(
            other == "a.txt" ? "old-a" : "old-b",
            File.ReadAllText(Path.Combine(fixture.Root, other))
        );
        Assert.Equal("1.0.0", client.ReadLock(fixture.Root)!.Sei.Single().Version);
        Assert.False(File.Exists(Path.Combine(fixture.Root, ".seiko", "transaction.json")));
    }

    [Fact]
    public void Sync_DeleteKeepsFileSavedAfterTheDeleteCapture()
    {
        using var fixture = new Fixture();
        fixture.AddSei(
            "hello",
            new VersionFixture
            {
                Version = "1.0.0",
                Artifacts = [new ArtifactFixture { Files = { ["a.txt"] = "old-a" } }],
            }
        );
        fixture.WriteConfig("win-x64", new SpecFixture("hello", "[1.0.0]"));
        var client = new SeikoClient();
        client.Sync(fixture.Root, fixture.StoreDirectory);
        fixture.WriteConfig("win-x64");
        var captured = "";
        try
        {
            Deployer.AfterExistingCaptureForTests.Value = relative =>
            {
                if (captured.Length > 0)
                {
                    return;
                }

                captured = relative;
                ReplaceContent(fixture.Root, relative, "saved-after-delete-capture");
            };
            client.Sync(fixture.Root, fixture.StoreDirectory);
        }
        finally
        {
            Deployer.AfterExistingCaptureForTests.Value = null;
        }

        Assert.Equal("a.txt", captured);
        Assert.Equal(
            "saved-after-delete-capture",
            File.ReadAllText(Path.Combine(fixture.Root, "a.txt"))
        );
        Assert.Empty(client.ReadLock(fixture.Root)!.Sei);
    }

    [Fact]
    public void Recover_KeepsReappearedSaveAndEarlierCapturedVersionAfterCrash()
    {
        using var fixture = new Fixture();
        var root = fixture.Root;
        var stateDirectory = Path.Combine(root, ".seiko");
        Directory.CreateDirectory(stateDirectory);
        var target = Path.Combine(root, "a.txt");
        File.WriteAllText(target, "old-managed");
        var transaction = DeploymentTransaction.Begin(root, stateDirectory);
        transaction.WillChange(
            "a.txt",
            sha256: Hashing.Sha256Bytes("new"u8)
        );
        transaction.WriteJournal();

        File.WriteAllText(target, "external-A-first");
        Assert.NotNull(transaction.CaptureExisting("a.txt"));
        File.WriteAllText(target, "external-B-second");

        DeploymentTransaction.Recover(root, stateDirectory);

        Assert.Equal("external-B-second", File.ReadAllText(target));
        Assert.Contains("external-A-first", ConflictContents(fixture));
        Assert.False(File.Exists(Path.Combine(stateDirectory, "transaction.json")));
        Assert.False(Directory.Exists(Path.Combine(stateDirectory, "transaction-versions")));
    }

    [Fact]
    public void Recover_KeepsBothCapturedVersionsAfterCrashBetweenCaptures()
    {
        using var fixture = new Fixture();
        var root = fixture.Root;
        var stateDirectory = Path.Combine(root, ".seiko");
        Directory.CreateDirectory(stateDirectory);
        var target = Path.Combine(root, "a.txt");
        File.WriteAllText(target, "old-managed");
        var transaction = DeploymentTransaction.Begin(root, stateDirectory);
        transaction.WillChange(
            "a.txt",
            sha256: Hashing.Sha256Bytes("new"u8)
        );
        transaction.WriteJournal();

        File.WriteAllText(target, "external-A-first");
        Assert.NotNull(transaction.CaptureExisting("a.txt"));
        File.WriteAllText(target, "external-B-second");
        Assert.NotNull(transaction.CaptureExisting("a.txt"));
        var journal = JsonSerializer.Deserialize(
            File.ReadAllBytes(Path.Combine(stateDirectory, "transaction.json")),
            SeikoJsonContext.Default.DeploymentJournal
        )!;
        var entry = Assert.Single(journal.Entries);
        Assert.Equal(2, entry.Captures!.Count);
        Assert.All(
            entry.Captures!,
            capture => Assert.StartsWith(".seiko/transaction-versions/", capture.Path)
        );

        DeploymentTransaction.Recover(root, stateDirectory);

        Assert.Equal("external-B-second", File.ReadAllText(target));
        Assert.Contains("external-A-first", ConflictContents(fixture));
        Assert.False(File.Exists(Path.Combine(stateDirectory, "transaction.json")));
        Assert.False(Directory.Exists(Path.Combine(stateDirectory, "transaction-versions")));
    }

    [Fact]
    public void Recover_KeepsSaveAndCapturedVersionForDeletedPath()
    {
        using var fixture = new Fixture();
        var root = fixture.Root;
        var stateDirectory = Path.Combine(root, ".seiko");
        Directory.CreateDirectory(stateDirectory);
        var target = Path.Combine(root, "a.txt");
        File.WriteAllText(target, "old-managed");
        var transaction = DeploymentTransaction.Begin(root, stateDirectory);
        transaction.WillChange("a.txt", deleted: true);
        transaction.WriteJournal();

        File.WriteAllText(target, "delete-A-first");
        Assert.NotNull(transaction.CaptureExisting("a.txt"));
        File.WriteAllText(target, "delete-B-second");

        DeploymentTransaction.Recover(root, stateDirectory);

        Assert.Equal("delete-B-second", File.ReadAllText(target));
        Assert.Contains("delete-A-first", ConflictContents(fixture));
        Assert.False(File.Exists(Path.Combine(stateDirectory, "transaction.json")));
    }

    [Fact]
    public void Sync_FailsClosedWhenManagedFileCannotBeMovedAside()
    {
        if (!OperatingSystem.IsWindows())
        {
            return;
        }

        using var fixture = InstalledUpdateFixture();
        var target = Path.Combine(fixture.Root, "a.txt");
        using var held = new FileStream(
            target,
            FileMode.Open,
            FileAccess.Read,
            FileShare.Read
        );
        try
        {
            var error = Assert.Throws<SeikoException>(() =>
                new SeikoClient().Sync(fixture.Root, fixture.StoreDirectory)
            );
            Assert.Equal("deploy", error.Code);
            Assert.Contains("cannot move managed file a.txt aside", error.Message);
        }
        finally
        {
            held.Dispose();
            Deployer.BeforeExistingCaptureForTests.Value = null;
            Deployer.AfterExistingCaptureForTests.Value = null;
        }

        Assert.Equal("old-a", File.ReadAllText(target));
        Assert.Equal("old-b", File.ReadAllText(Path.Combine(fixture.Root, "b.txt")));
        Assert.Equal("1.0.0", new SeikoClient().ReadLock(fixture.Root)!.Sei.Single().Version);
        Assert.False(File.Exists(Path.Combine(fixture.Root, ".seiko", "transaction.json")));
    }

    [Fact]
    public void Sync_FirstPreserveDetachKeepsExternalSaveSavedBeforeReplacement()
    {
        const string path = "config/server.properties";
        using var fixture = new Fixture();
        fixture.AddSei(
            "app",
            new VersionFixture
            {
                Version = "1.0.0",
                Artifacts = [new ArtifactFixture { Files = { [path] = "old-content" } }],
            }
        );
        fixture.WriteConfig("win-x64", new SpecFixture("app", "[1.0.0]"));
        var client = new SeikoClient();
        client.Sync(fixture.Root, fixture.StoreDirectory);

        fixture.AddSei(
            "app",
            new VersionFixture
            {
                Version = "1.1.0",
                Artifacts =
                [
                    new ArtifactFixture
                    {
                        Files = { [path] = "old-content" },
                        Preserve = [path],
                    },
                ],
            }
        );
        fixture.WriteConfig("win-x64", new SpecFixture("app", "[1.1.0]"));
        try
        {
            Deployer.BeforeFirstDetachMoveForTests.Value = () =>
                ReplaceContent(fixture.Root, path, "external-save");
            client.Sync(fixture.Root, fixture.StoreDirectory);
        }
        finally
        {
            Deployer.BeforeFirstDetachMoveForTests.Value = null;
        }

        Assert.Equal("external-save", File.ReadAllText(Path.Combine(fixture.Root, path)));
        Assert.Equal("1.1.0", client.ReadLock(fixture.Root)!.Sei.Single().Version);
        var state = JsonSerializer.Deserialize(
            File.ReadAllBytes(Path.Combine(fixture.Root, ".seiko", "state.json")),
            SeikoJsonContext.Default.LocalState
        )!;
        Assert.DoesNotContain(path, state.Files.Keys);
        Assert.False(File.Exists(Path.Combine(fixture.Root, ".seiko", "transaction.json")));
    }

    [Fact]
    public void Sync_FirstPreserveDetachFailureKeepsExternalSaveAndEarlierVersion()
    {
        const string path = "config/server.properties";
        using var fixture = new Fixture();
        fixture.AddSei(
            "app",
            new VersionFixture
            {
                Version = "1.0.0",
                Artifacts = [new ArtifactFixture { Files = { [path] = "old-content" } }],
            }
        );
        fixture.WriteConfig("win-x64", new SpecFixture("app", "[1.0.0]"));
        var client = new SeikoClient();
        client.Sync(fixture.Root, fixture.StoreDirectory);

        fixture.AddSei(
            "app",
            new VersionFixture
            {
                Version = "1.1.0",
                Artifacts =
                [
                    new ArtifactFixture
                    {
                        Files = { [path] = "old-content" },
                        Preserve = [path],
                    },
                ],
            }
        );
        fixture.WriteConfig("win-x64", new SpecFixture("app", "[1.1.0]"));
        try
        {
            Deployer.BeforeFirstDetachMoveForTests.Value = () =>
            {
                ReplaceContent(fixture.Root, path, "external-save");
                throw new IOException("injected after detach capture");
            };
            Assert.Throws<IOException>(() =>
                client.Sync(fixture.Root, fixture.StoreDirectory)
            );
        }
        finally
        {
            Deployer.BeforeFirstDetachMoveForTests.Value = null;
        }

        Assert.Equal("external-save", File.ReadAllText(Path.Combine(fixture.Root, path)));
        Assert.Contains("old-content", ConflictContents(fixture));
        Assert.Equal("1.0.0", client.ReadLock(fixture.Root)!.Sei.Single().Version);
        Assert.False(File.Exists(Path.Combine(fixture.Root, ".seiko", "transaction.json")));
    }

    [Fact]
    public void Sync_FirstPreserveDetachWithoutRaceWritesNoConflictCopy()
    {
        const string path = "config/server.properties";
        using var fixture = new Fixture();
        fixture.AddSei(
            "app",
            new VersionFixture
            {
                Version = "1.0.0",
                Artifacts = [new ArtifactFixture { Files = { [path] = "old-content" } }],
            }
        );
        fixture.WriteConfig("win-x64", new SpecFixture("app", "[1.0.0]"));
        var client = new SeikoClient();
        client.Sync(fixture.Root, fixture.StoreDirectory);

        fixture.AddSei(
            "app",
            new VersionFixture
            {
                Version = "1.1.0",
                Artifacts =
                [
                    new ArtifactFixture
                    {
                        Files = { [path] = "old-content" },
                        Preserve = [path],
                    },
                ],
            }
        );
        fixture.WriteConfig("win-x64", new SpecFixture("app", "[1.1.0]"));
        client.Sync(fixture.Root, fixture.StoreDirectory);

        Assert.Equal("old-content", File.ReadAllText(Path.Combine(fixture.Root, path)));
        Assert.Empty(ConflictContents(fixture));
        Assert.Equal("1.1.0", client.ReadLock(fixture.Root)!.Sei.Single().Version);
        Assert.False(File.Exists(Path.Combine(fixture.Root, ".seiko", "transaction.json")));
        Assert.False(
            Directory.Exists(Path.Combine(fixture.Root, ".seiko", "transaction-versions"))
        );
    }

    [Fact]
    public void Sync_FirstPreserveDetachSuccessKeepsEarlierCapturedSaveAndLatestVersion()
    {
        const string path = "config/server.properties";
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
                        Files =
                        {
                            [path] = "old-content",
                            ["trigger.txt"] = "old-trigger",
                        },
                    },
                ],
            }
        );
        fixture.WriteConfig("win-x64", new SpecFixture("app", "[1.0.0]"));
        var client = new SeikoClient();
        client.Sync(fixture.Root, fixture.StoreDirectory);

        fixture.AddSei(
            "app",
            new VersionFixture
            {
                Version = "1.1.0",
                Artifacts =
                [
                    new ArtifactFixture
                    {
                        Files =
                        {
                            [path] = "old-content",
                            ["trigger.txt"] = "new-trigger",
                        },
                        Preserve = [path],
                    },
                ],
            }
        );
        fixture.WriteConfig("win-x64", new SpecFixture("app", "[1.1.0]"));
        var target = Path.Combine(fixture.Root, path);
        try
        {
            Deployer.AppliedForTests.Value = count =>
            {
                if (count == 1)
                {
                    ReplaceContent(fixture.Root, path, "external-A-first");
                }
            };
            Deployer.BeforeFirstDetachMoveForTests.Value = () =>
                ReplaceContent(fixture.Root, path, "external-B-second");
            client.Sync(fixture.Root, fixture.StoreDirectory);
        }
        finally
        {
            Deployer.AppliedForTests.Value = null;
            Deployer.BeforeFirstDetachMoveForTests.Value = null;
        }

        Assert.Equal("external-B-second", File.ReadAllText(target));
        Assert.Equal(new[] { "external-A-first" }, ConflictContents(fixture));
        Assert.True(
            File.Exists(
                Path.Combine(
                    fixture.Root,
                    ".seiko",
                    "conflicts",
                    "config",
                    "server.properties",
                    Hashing.Sha256Bytes("external-A-first"u8)
                )
            )
        );
        Assert.Equal("1.1.0", client.ReadLock(fixture.Root)!.Sei.Single().Version);
        Assert.False(File.Exists(Path.Combine(fixture.Root, ".seiko", "transaction.json")));
    }

    [Fact]
    public void TransactionDetach_KeepsExternalSaveAndPreservesEarlierVersionOnRollback()
    {
        using var fixture = new Fixture();
        var root = fixture.Root;
        var stateDirectory = Path.Combine(root, ".seiko");
        Directory.CreateDirectory(stateDirectory);
        var target = Path.Combine(root, "file.txt");
        File.WriteAllText(target, "old-content");
        var transaction = DeploymentTransaction.Begin(root, stateDirectory);
        transaction.WillChange(
            "file.txt",
            sha256: Hashing.Sha256Bytes("old-content"u8)
        );
        transaction.WriteJournal();
        try
        {
            Deployer.BeforeFirstDetachMoveForTests.Value = () =>
                ReplaceContent(fixture.Root, "file.txt", "external-save");
            transaction.Detach("file.txt");
        }
        finally
        {
            Deployer.BeforeFirstDetachMoveForTests.Value = null;
        }

        Assert.Equal("external-save", File.ReadAllText(target));
        var journal = JsonSerializer.Deserialize(
            File.ReadAllBytes(Path.Combine(stateDirectory, "transaction.json")),
            SeikoJsonContext.Default.DeploymentJournal
        )!;
        var entry = Assert.Single(journal.Entries);
        Assert.True(entry.Captures!.Count >= 2);

        transaction.RollbackAfterFailure(new IOException("stop after detach"));

        Assert.Equal("external-save", File.ReadAllText(target));
        Assert.Contains("old-content", ConflictContents(fixture));
        Assert.False(File.Exists(Path.Combine(stateDirectory, "transaction.json")));
        Assert.False(Directory.Exists(Path.Combine(stateDirectory, "transaction-versions")));
    }

    [Fact]
    public void TransactionDetach_CommitKeepsEarlierCapturedSaveAndLatestVersion()
    {
        using var fixture = new Fixture();
        var root = fixture.Root;
        var stateDirectory = Path.Combine(root, ".seiko");
        Directory.CreateDirectory(stateDirectory);
        var target = Path.Combine(root, "file.txt");
        File.WriteAllText(target, "old-content");
        var transaction = DeploymentTransaction.Begin(root, stateDirectory);
        transaction.WillChange(
            "file.txt",
            sha256: Hashing.Sha256Bytes("old-content"u8)
        );
        transaction.WriteJournal();
        ReplaceContent(fixture.Root, "file.txt", "external-A-first");
        try
        {
            Deployer.BeforeFirstDetachMoveForTests.Value = () =>
                ReplaceContent(fixture.Root, "file.txt", "external-B-second");
            transaction.Detach("file.txt");
        }
        finally
        {
            Deployer.BeforeFirstDetachMoveForTests.Value = null;
        }

        transaction.Commit();

        Assert.Equal("external-B-second", File.ReadAllText(target));
        Assert.Equal(new[] { "external-A-first" }, ConflictContents(fixture));
        Assert.True(
            File.Exists(
                Path.Combine(
                    stateDirectory,
                    "conflicts",
                    "file.txt",
                    Hashing.Sha256Bytes("external-A-first"u8)
                )
            )
        );
        Assert.False(File.Exists(Path.Combine(stateDirectory, "transaction.json")));
        Assert.False(Directory.Exists(Path.Combine(stateDirectory, "transaction-versions")));
    }

    [Fact]
    public void Sync_ModeOnlyDetachKeepsExternalSaveSavedBeforeReplacement()
    {
        if (OperatingSystem.IsWindows())
        {
            return;
        }

        const string path = "bin/tool.sh";
        using var fixture = new Fixture();
        fixture.AddSei(
            "app",
            new VersionFixture
            {
                Version = "1.0.0",
                Artifacts = [new ArtifactFixture { Files = { [path] = "same-content" } }],
            }
        );
        fixture.WriteConfig("win-x64", new SpecFixture("app", "[1.0.0]"));
        var client = new SeikoClient();
        client.Sync(fixture.Root, fixture.StoreDirectory);

        fixture.AddSei(
            "app",
            new VersionFixture
            {
                Version = "1.1.0",
                Artifacts =
                [
                    new ArtifactFixture
                    {
                        Files = { [path] = "same-content" },
                        Modes = new Dictionary<string, string> { [path] = "0755" },
                    },
                ],
            }
        );
        fixture.WriteConfig("win-x64", new SpecFixture("app", "[1.1.0]"));
        var target = Path.Combine(fixture.Root, path);
        File.SetUnixFileMode(
            target,
            UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.GroupRead | UnixFileMode.OtherRead
        );
        try
        {
            Deployer.BeforeFirstDetachMoveForTests.Value = () =>
                ReplaceContent(fixture.Root, path, "external-save");
            client.Sync(fixture.Root, fixture.StoreDirectory);
        }
        finally
        {
            Deployer.BeforeFirstDetachMoveForTests.Value = null;
        }

        Assert.Equal("external-save", File.ReadAllText(target));
        Assert.Equal(
            (UnixFileMode)Convert.ToInt32("755", 8),
            File.GetUnixFileMode(target)
        );
        Assert.Equal("1.1.0", client.ReadLock(fixture.Root)!.Sei.Single().Version);
        Assert.False(File.Exists(Path.Combine(fixture.Root, ".seiko", "transaction.json")));
    }

    [Fact]
    public void Sync_ModeOnlyDetachWithoutRaceWritesNoConflictCopy()
    {
        if (OperatingSystem.IsWindows())
        {
            return;
        }

        const string path = "bin/tool.sh";
        using var fixture = new Fixture();
        fixture.AddSei(
            "app",
            new VersionFixture
            {
                Version = "1.0.0",
                Artifacts = [new ArtifactFixture { Files = { [path] = "same-content" } }],
            }
        );
        fixture.WriteConfig("win-x64", new SpecFixture("app", "[1.0.0]"));
        var client = new SeikoClient();
        client.Sync(fixture.Root, fixture.StoreDirectory);

        fixture.AddSei(
            "app",
            new VersionFixture
            {
                Version = "1.1.0",
                Artifacts =
                [
                    new ArtifactFixture
                    {
                        Files = { [path] = "same-content" },
                        Modes = new Dictionary<string, string> { [path] = "0755" },
                    },
                ],
            }
        );
        fixture.WriteConfig("win-x64", new SpecFixture("app", "[1.1.0]"));
        var target = Path.Combine(fixture.Root, path);
        File.SetUnixFileMode(
            target,
            UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.GroupRead | UnixFileMode.OtherRead
        );
        client.Sync(fixture.Root, fixture.StoreDirectory);

        Assert.Equal("same-content", File.ReadAllText(target));
        Assert.Equal(
            (UnixFileMode)Convert.ToInt32("755", 8),
            File.GetUnixFileMode(target)
        );
        Assert.Empty(ConflictContents(fixture));
        Assert.Equal("1.1.0", client.ReadLock(fixture.Root)!.Sei.Single().Version);
        Assert.False(File.Exists(Path.Combine(fixture.Root, ".seiko", "transaction.json")));
    }

    [Fact]
    public void Sync_ModeOnlyDetachSuccessKeepsEarlierCapturedSaveAndLatestVersion()
    {
        if (OperatingSystem.IsWindows())
        {
            return;
        }

        const string path = "bin/tool.sh";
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
                        Files =
                        {
                            [path] = "same-content",
                            ["trigger.txt"] = "old-trigger",
                        },
                    },
                ],
            }
        );
        fixture.WriteConfig("win-x64", new SpecFixture("app", "[1.0.0]"));
        var client = new SeikoClient();
        client.Sync(fixture.Root, fixture.StoreDirectory);

        fixture.AddSei(
            "app",
            new VersionFixture
            {
                Version = "1.1.0",
                Artifacts =
                [
                    new ArtifactFixture
                    {
                        Files =
                        {
                            [path] = "same-content",
                            ["trigger.txt"] = "new-trigger",
                        },
                        Modes = new Dictionary<string, string> { [path] = "0755" },
                    },
                ],
            }
        );
        fixture.WriteConfig("win-x64", new SpecFixture("app", "[1.1.0]"));
        var target = Path.Combine(fixture.Root, path);
        File.SetUnixFileMode(
            target,
            UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.GroupRead | UnixFileMode.OtherRead
        );
        try
        {
            Deployer.AppliedForTests.Value = count =>
            {
                if (count == 1)
                {
                    ReplaceContent(fixture.Root, path, "external-A-first");
                }
            };
            Deployer.BeforeFirstDetachMoveForTests.Value = () =>
                ReplaceContent(fixture.Root, path, "external-B-second");
            client.Sync(fixture.Root, fixture.StoreDirectory);
        }
        finally
        {
            Deployer.AppliedForTests.Value = null;
            Deployer.BeforeFirstDetachMoveForTests.Value = null;
        }

        Assert.Equal("external-B-second", File.ReadAllText(target));
        Assert.Equal(
            (UnixFileMode)Convert.ToInt32("755", 8),
            File.GetUnixFileMode(target)
        );
        Assert.Equal(new[] { "external-A-first" }, ConflictContents(fixture));
        Assert.True(
            File.Exists(
                Path.Combine(
                    fixture.Root,
                    ".seiko",
                    "conflicts",
                    "bin",
                    "tool.sh",
                    Hashing.Sha256Bytes("external-A-first"u8)
                )
            )
        );
        Assert.Equal("1.1.0", client.ReadLock(fixture.Root)!.Sei.Single().Version);
        Assert.False(File.Exists(Path.Combine(fixture.Root, ".seiko", "transaction.json")));
    }

    [Fact]
    public void Sync_ModeOnlyDetachFailureKeepsExternalSaveAndEarlierVersion()
    {
        if (OperatingSystem.IsWindows())
        {
            return;
        }

        const string path = "bin/tool.sh";
        using var fixture = new Fixture();
        fixture.AddSei(
            "app",
            new VersionFixture
            {
                Version = "1.0.0",
                Artifacts = [new ArtifactFixture { Files = { [path] = "same-content" } }],
            }
        );
        fixture.WriteConfig("win-x64", new SpecFixture("app", "[1.0.0]"));
        var client = new SeikoClient();
        client.Sync(fixture.Root, fixture.StoreDirectory);

        fixture.AddSei(
            "app",
            new VersionFixture
            {
                Version = "1.1.0",
                Artifacts =
                [
                    new ArtifactFixture
                    {
                        Files = { [path] = "same-content" },
                        Modes = new Dictionary<string, string> { [path] = "0755" },
                    },
                ],
            }
        );
        fixture.WriteConfig("win-x64", new SpecFixture("app", "[1.1.0]"));
        var target = Path.Combine(fixture.Root, path);
        File.SetUnixFileMode(
            target,
            UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.GroupRead | UnixFileMode.OtherRead
        );
        try
        {
            Deployer.BeforeFirstDetachMoveForTests.Value = () =>
            {
                ReplaceContent(fixture.Root, path, "external-save");
                throw new IOException("injected after mode detach capture");
            };
            Assert.Throws<IOException>(() =>
                client.Sync(fixture.Root, fixture.StoreDirectory)
            );
        }
        finally
        {
            Deployer.BeforeFirstDetachMoveForTests.Value = null;
        }

        Assert.Equal("external-save", File.ReadAllText(target));
        Assert.Contains("same-content", ConflictContents(fixture));
        Assert.Equal("1.0.0", client.ReadLock(fixture.Root)!.Sei.Single().Version);
        Assert.False(File.Exists(Path.Combine(fixture.Root, ".seiko", "transaction.json")));
    }

    [Fact]
    public void Sync_RollbackCreatedFileKeepsExternalSaveSavedDuringRollback()
    {
        using var fixture = new Fixture();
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
        var client = new SeikoClient();
        var created = "";
        var saved = false;
        try
        {
            Deployer.AppliedForTests.Value = count =>
            {
                if (count != 1)
                {
                    return;
                }

                created = new[] { "a.txt", "b.txt" }
                    .First(name => File.Exists(Path.Combine(fixture.Root, name)));
                throw new IOException("stop after first created file");
            };
            DeploymentTransaction.BeforeRestoreEntryForTests.Value = relative =>
            {
                if (!saved && relative == created)
                {
                    saved = true;
                    ReplaceContent(fixture.Root, relative, "rollback-created-save");
                }
            };
            Assert.Throws<IOException>(() =>
                client.Sync(fixture.Root, fixture.StoreDirectory)
            );
        }
        finally
        {
            Deployer.AppliedForTests.Value = null;
            DeploymentTransaction.BeforeRestoreEntryForTests.Value = null;
        }

        Assert.NotEqual("", created);
        Assert.True(saved);
        Assert.Equal(
            "rollback-created-save",
            File.ReadAllText(Path.Combine(fixture.Root, created))
        );
        var other = created == "a.txt" ? "b.txt" : "a.txt";
        Assert.False(File.Exists(Path.Combine(fixture.Root, other)));
        Assert.False(File.Exists(Path.Combine(fixture.Root, ".seiko", "transaction.json")));
    }

    [Fact]
    public void Sync_RollbackCreatedFileKeepsSaveAppearingAfterCapture()
    {
        using var fixture = new Fixture();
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
        var client = new SeikoClient();
        var created = "";
        var saved = false;
        try
        {
            Deployer.AppliedForTests.Value = count =>
            {
                if (count != 1)
                {
                    return;
                }

                created = new[] { "a.txt", "b.txt" }
                    .First(name => File.Exists(Path.Combine(fixture.Root, name)));
                throw new IOException("stop after first created file");
            };
            DeploymentTransaction.AfterCreatedCaptureForTests.Value = relative =>
            {
                if (!saved && relative == created)
                {
                    saved = true;
                    ReplaceContent(fixture.Root, relative, "save-after-capture");
                }
            };
            Assert.Throws<IOException>(() =>
                client.Sync(fixture.Root, fixture.StoreDirectory)
            );
        }
        finally
        {
            Deployer.AppliedForTests.Value = null;
            DeploymentTransaction.AfterCreatedCaptureForTests.Value = null;
        }

        Assert.NotEqual("", created);
        Assert.True(saved);
        Assert.Equal(
            "save-after-capture",
            File.ReadAllText(Path.Combine(fixture.Root, created))
        );
        var other = created == "a.txt" ? "b.txt" : "a.txt";
        Assert.False(File.Exists(Path.Combine(fixture.Root, other)));
        Assert.False(File.Exists(Path.Combine(fixture.Root, ".seiko", "transaction.json")));
    }

    [Fact]
    public void Recover_CreatedFileRestoresCapturedMismatchAfterCrash()
    {
        using var fixture = new Fixture();
        var root = fixture.Root;
        var stateDirectory = Path.Combine(root, ".seiko");
        Directory.CreateDirectory(stateDirectory);
        var target = Path.Combine(root, "created.txt");
        var transaction = DeploymentTransaction.Begin(root, stateDirectory);
        transaction.WillChange(
            "created.txt",
            sha256: Hashing.Sha256Bytes("created"u8)
        );
        transaction.WriteJournal();
        File.WriteAllText(target, "external-A");
        Assert.NotNull(transaction.CaptureExisting("created.txt"));

        DeploymentTransaction.Recover(root, stateDirectory);

        Assert.Equal("external-A", File.ReadAllText(target));
        Assert.False(File.Exists(Path.Combine(stateDirectory, "transaction.json")));
        Assert.False(Directory.Exists(Path.Combine(stateDirectory, "transaction-versions")));
    }

    [Fact]
    public void Recover_CreatedFileKeepsReappearedSaveAndEarlierCapturedMismatch()
    {
        using var fixture = new Fixture();
        var root = fixture.Root;
        var stateDirectory = Path.Combine(root, ".seiko");
        Directory.CreateDirectory(stateDirectory);
        var target = Path.Combine(root, "created.txt");
        var transaction = DeploymentTransaction.Begin(root, stateDirectory);
        transaction.WillChange(
            "created.txt",
            sha256: Hashing.Sha256Bytes("created"u8)
        );
        transaction.WriteJournal();
        File.WriteAllText(target, "external-A");
        Assert.NotNull(transaction.CaptureExisting("created.txt"));
        File.WriteAllText(target, "external-B");

        DeploymentTransaction.Recover(root, stateDirectory);

        Assert.Equal("external-B", File.ReadAllText(target));
        Assert.Contains("external-A", ConflictContents(fixture));
        Assert.False(File.Exists(Path.Combine(stateDirectory, "transaction.json")));
    }

    [Fact]
    public void Recover_DetachedFileCrashKeepsReappearedSaveAndEarlierVersion()
    {
        using var fixture = new Fixture();
        var root = fixture.Root;
        var stateDirectory = Path.Combine(root, ".seiko");
        Directory.CreateDirectory(stateDirectory);
        var target = Path.Combine(root, "file.txt");
        File.WriteAllText(target, "old-content");
        var transaction = DeploymentTransaction.Begin(root, stateDirectory);
        transaction.WillChange(
            "file.txt",
            sha256: Hashing.Sha256Bytes("old-content"u8)
        );
        transaction.WriteJournal();
        Assert.NotNull(transaction.CaptureExisting("file.txt"));
        File.WriteAllText(target, "external-save");

        DeploymentTransaction.Recover(root, stateDirectory);

        Assert.Equal("external-save", File.ReadAllText(target));
        Assert.Contains("old-content", ConflictContents(fixture));
        Assert.False(File.Exists(Path.Combine(stateDirectory, "transaction.json")));
    }
}

using System.Text.Json.Nodes;
using Xunit;

namespace Seiko.Tests;

// Read-only checks and previews must not materialize absent roots, stores, or
// persistent process lock files, while real mutations still create and wait on
// the same locks.
public sealed class ReadOnlySideEffectTests
{
    [Fact]
    public void CliCheck_AbsentRootLeavesNoDirectoryOrLock()
    {
        using var fixture = new Fixture();
        var absentRoot = Path.Combine(fixture.Root, "absent-root");
        var absentStore = Path.Combine(fixture.Root, "absent-store");

        var (stdout, stderr, exitCode) = Cli.Run([
            "check",
            "--root",
            absentRoot,
            "--store",
            absentStore,
            "--json",
            "--quiet",
        ]);

        Assert.True(exitCode == 1, $"exit {exitCode}\nstderr:\n{stderr}\nstdout:\n{stdout}");
        Assert.True(string.IsNullOrEmpty(stderr), $"stderr:\n{stderr}\nstdout:\n{stdout}");
        var findings = JsonNode.Parse(stdout)!["data"]!["findings"]!.AsArray();
        Assert.Contains(findings, finding =>
            finding!["code"]!.GetValue<string>() == "config"
        );
        Assert.False(Directory.Exists(absentRoot));
        Assert.False(Directory.Exists(absentStore));
        Assert.False(File.Exists(Path.Combine(absentRoot, ".seiko", "install.lock")));
    }

    [Fact]
    public void Doctor_ReadOnlyLeavesAbsentStateAndStoreUntouched()
    {
        using var fixture = new Fixture();
        fixture.WriteConfig("win-x64");
        var absentStore = Path.Combine(fixture.Root, "absent-store");

        var result = new Doctor().Run(fixture.Root, absentStore);

        Assert.Contains(result.Findings, finding => finding.Code == "lock-missing");
        Assert.False(Directory.Exists(Path.Combine(fixture.Root, ".seiko")));
        Assert.False(Directory.Exists(absentStore));
    }

    [Fact]
    public void Doctor_MissingStoreCheckDoesNotCreateStoreLocks()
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
        new SeikoClient().Sync(fixture.Root, fixture.StoreDirectory);
        var absentStore = Path.Combine(fixture.Root, "absent-store");

        var result = new Doctor().Run(fixture.Root, absentStore);

        Assert.Contains(result.Findings, finding => finding.Code == "store-missing");
        Assert.False(Directory.Exists(absentStore));
    }

    [Fact]
    public void Doctor_StagingReportDoesNotCreateStoreLocks()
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
        var sha = Assert.Single(client.ReadLock(fixture.Root)!.Sei).Artifact.Sha256;
        var locks = Path.Combine(fixture.StoreDirectory, ".locks");
        Directory.Delete(locks, recursive: true);
        var staging = Path.Combine(
            fixture.StoreDirectory,
            sha + ".tmp-" + new string('c', 32)
        );
        Directory.CreateDirectory(staging);
        File.WriteAllText(Path.Combine(staging, "part.bin"), "part");

        var result = new Doctor().Run(fixture.Root, fixture.StoreDirectory);

        Assert.Contains(result.Findings, finding => finding.Code == "staging");
        Assert.False(Directory.Exists(locks));
    }

    [Fact]
    public void PreviewRollback_NewStoreLeavesNoDirectoryOrLocks()
    {
        using var fixture = TwoGenerations();
        var newStore = Path.Combine(fixture.Root, "preview-store");

        var preview = new SeikoClient().PreviewRollback(
            fixture.Root,
            toGeneration: 1,
            storeRoot: newStore
        );

        Assert.Contains("hello.txt", preview.MissingStore);
        Assert.False(Directory.Exists(newStore));
    }

    [Fact]
    public void CliRollback_DryRunNewStoreLeavesNoDirectoryOrLocks()
    {
        using var fixture = TwoGenerations();
        var newStore = Path.Combine(fixture.Root, "preview-store");

        var (stdout, stderr, exitCode) = Cli.Run([
            "rollback",
            "--root",
            fixture.Root,
            "--store",
            newStore,
            "--to",
            "1",
            "--dry-run",
            "--json",
            "--quiet",
        ]);

        Assert.True(exitCode == 0, $"exit {exitCode}\nstderr:\n{stderr}\nstdout:\n{stdout}");
        Assert.True(string.IsNullOrEmpty(stderr), $"stderr:\n{stderr}\nstdout:\n{stdout}");
        var data = JsonNode.Parse(stdout)!["data"]!.AsObject();
        Assert.Contains(data["missingStore"]!.AsArray(), value =>
            value!.GetValue<string>() == "hello.txt"
        );
        Assert.False(Directory.Exists(newStore));
    }

    [Fact]
    public void McpRollback_DryRunNewStoreLeavesNoDirectoryOrLocks()
    {
        using var fixture = TwoGenerations();
        var newStore = Path.Combine(fixture.Root, "preview-store");
        using var mcp = new McpProcess(["--allow-mutations"]);

        var result = mcp.Call(
            "rollback",
            new JsonObject
            {
                ["root"] = fixture.Root,
                ["store"] = newStore,
                ["to"] = 1,
                ["dryRun"] = true,
            }
        );

        Assert.False(result["isError"]!.GetValue<bool>(), TestMcp.ToolText(result));
        var data = JsonNode.Parse(TestMcp.ToolText(result))!.AsObject();
        Assert.Contains(data["missingStore"]!.AsArray(), value =>
            value!.GetValue<string>() == "hello.txt"
        );
        Assert.False(Directory.Exists(newStore));
    }

    [Fact]
    public void PreviewRollback_ExistingStoreDoesNotCreateMissingLocks()
    {
        using var fixture = TwoGenerations();
        var locks = Path.Combine(fixture.StoreDirectory, ".locks");
        Directory.Delete(locks, recursive: true);

        var preview = new SeikoClient().PreviewRollback(
            fixture.Root,
            toGeneration: 1,
            storeRoot: fixture.StoreDirectory
        );

        Assert.DoesNotContain("hello.txt", preview.MissingStore);
        Assert.False(Directory.Exists(locks));
    }

    [Fact]
    public async Task PreviewRollback_WaitsForExistingArtifactLock()
    {
        using var fixture = TwoGenerations();
        var snapshot = LockFile.Read(
            Path.Combine(fixture.Root, ".seiko", "generations", "1", "lock.json")
        )!;
        var sha = snapshot.Sei.Single().Artifact.Sha256;
        using var held = ProcessLock.Acquire(
            Path.Combine(fixture.StoreDirectory, ".locks", sha + ".lock"),
            "test artifact"
        );

        var preview = Task.Run(() =>
            new SeikoClient().PreviewRollback(
                fixture.Root,
                toGeneration: 1,
                storeRoot: fixture.StoreDirectory
            )
        );
        await Task.Delay(200);
        Assert.False(preview.IsCompleted);

        held.Dispose();
        Assert.DoesNotContain("hello.txt", (await preview).MissingStore);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void Sync_DryRunNewStoreLeavesNoDirectory(bool offline)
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
        var newStore = Path.Combine(fixture.Root, "preview-store");

        var result = new SeikoClient().Sync(
            fixture.Root,
            newStore,
            dryRun: true,
            offline: offline
        );

        Assert.NotNull(result.Preview);
        Assert.False(Directory.Exists(newStore));
    }

    [Fact]
    public void Add_DryRunOfflineNewStoreLeavesNoDirectory()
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
        var newStore = Path.Combine(fixture.Root, "preview-store");

        var result = new SeikoClient().Add(
            fixture.Root,
            "hello",
            storeRoot: newStore,
            dryRun: true,
            offline: true
        );

        Assert.NotNull(result.Preview);
        Assert.False(Directory.Exists(newStore));
    }

    [Fact]
    public void McpSync_DryRunOfflineNewStoreLeavesNoDirectory()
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
        var newStore = Path.Combine(fixture.Root, "preview-store");
        using var mcp = new McpProcess(["--allow-mutations"]);

        var result = mcp.Call(
            "sync",
            new JsonObject
            {
                ["root"] = fixture.Root,
                ["store"] = newStore,
                ["dryRun"] = true,
                ["offline"] = true,
            }
        );

        Assert.False(result["isError"]!.GetValue<bool>(), TestMcp.ToolText(result));
        var data = JsonNode.Parse(TestMcp.ToolText(result))!.AsObject();
        Assert.Contains(data["lockChanges"]!.AsArray(), change =>
            change!["action"]!.GetValue<string>() == "add"
            && change["name"]!.GetValue<string>() == "hello"
        );
        Assert.Contains(data["deploymentChanges"]!.AsArray(), change =>
            change!["action"]!.GetValue<string>() == "add"
            && change["name"]!.GetValue<string>() == "hello"
        );
        Assert.False(Directory.Exists(newStore));
    }

    [Fact]
    public void CacheVerify_DoesNotCreateStoreLocks()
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
        var sha = Assert.Single(client.ReadLock(fixture.Root)!.Sei).Artifact.Sha256;
        var locks = Path.Combine(fixture.StoreDirectory, ".locks");
        Directory.Delete(locks, recursive: true);
        var staging = Path.Combine(
            fixture.StoreDirectory,
            sha + ".tmp-" + new string('c', 32)
        );
        Directory.CreateDirectory(staging);
        File.WriteAllText(Path.Combine(staging, "part.bin"), "part");

        var findings = client.CacheVerify(fixture.StoreDirectory);

        Assert.Contains(findings, finding => finding.Code == "cache-staging");
        Assert.DoesNotContain(findings, finding => finding.Severity == "error");
        Assert.False(Directory.Exists(locks));
    }

    [Fact]
    public void RealSyncStillCreatesRootAndArtifactLocks()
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

        Assert.True(File.Exists(Path.Combine(fixture.Root, ".seiko", "install.lock")));
        var sha = Assert.Single(client.ReadLock(fixture.Root)!.Sei).Artifact.Sha256;
        Assert.True(
            File.Exists(Path.Combine(fixture.StoreDirectory, ".locks", sha + ".lock"))
        );
    }

    private static Fixture TwoGenerations()
    {
        var fixture = new Fixture();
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
        fixture.WriteConfig("win-x64", new SpecFixture("hello", "[2.0.0]"));
        client.Sync(fixture.Root, fixture.StoreDirectory);
        return fixture;
    }
}

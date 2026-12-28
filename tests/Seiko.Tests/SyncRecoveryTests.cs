using Xunit;

namespace Seiko.Tests;

public sealed class SyncRecoveryTests
{
    [Fact]
    public void Sync_AfterInterruptedRemove_UsesRestoredDeclarationForLockAndDeployment()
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
        Assert.Equal("hello", File.ReadAllText(Path.Combine(fixture.Root, "hello.txt")));

        // The journal and declaration rewrite are the state an interrupted
        // `remove hello` leaves behind after its first config write.
        var stateDirectory = Path.Combine(fixture.Root, ".seiko");
        var transaction = DeploymentTransaction.Begin(fixture.Root, stateDirectory);
        transaction.WillChange("seiko.conf");
        transaction.WriteJournal();
        ConfigWriter.WriteDeclarations(fixture.Root, "sei", [], []);

        Assert.True(File.Exists(Path.Combine(stateDirectory, "transaction.json")));
        Assert.Equal("hello", File.ReadAllText(Path.Combine(fixture.Root, "hello.txt")));
        Assert.Empty(ConfigLoader.Load(fixture.Root, requireSources: false).Sei);

        // A preview still does not recover or touch the pending state.
        var preview = client.Sync(fixture.Root, fixture.StoreDirectory, dryRun: true);
        Assert.Contains(SeikoClient.PendingTransactionWarning, preview.Preview!.Warnings);
        Assert.True(File.Exists(Path.Combine(stateDirectory, "transaction.json")));
        Assert.Empty(ConfigLoader.Load(fixture.Root, requireSources: false).Sei);
        Assert.Equal("hello", File.ReadAllText(Path.Combine(fixture.Root, "hello.txt")));

        var result = client.Sync(fixture.Root, fixture.StoreDirectory);

        Assert.Equal(1, result.SeiInstalled);
        Assert.Equal("hello", File.ReadAllText(Path.Combine(fixture.Root, "hello.txt")));
        Assert.Equal("hello", Assert.Single(ConfigLoader.Load(fixture.Root).Sei).Name);
        var locked = Assert.Single(client.ReadLock(fixture.Root)!.Sei);
        Assert.Equal("hello", locked.Name);
        Assert.Equal("1.0.0", locked.Version);
        Assert.False(File.Exists(Path.Combine(stateDirectory, "transaction.json")));

        var frozen = client.Sync(fixture.Root, fixture.StoreDirectory, mode: SyncMode.Frozen);
        Assert.Equal(1, frozen.SeiInstalled);
    }

    [Fact]
    public async Task CliRemove_KilledAfterDeclarationRewrite_FirstSyncRestoresAndDeploysDeclaredPackage()
    {
        using var fixture = new Fixture();
        var files = Enumerable
            .Range(0, 500)
            .ToDictionary(index => $"files/{index:D4}.txt", _ => "x");
        fixture.AddSei(
            "hello",
            new VersionFixture
            {
                Version = "1.0.0",
                Artifacts = [new ArtifactFixture { Files = files }],
            }
        );
        fixture.WriteConfig("win-x64", new SpecFixture("hello", "[1.0.0]"));
        var client = new SeikoClient();
        client.Sync(fixture.Root, fixture.StoreDirectory);

        var stateDirectory = Path.Combine(fixture.Root, ".seiko");
        var journalPath = Path.Combine(stateDirectory, "transaction.json");
        var configPath = Path.Combine(fixture.Root, "seiko.conf");
        using var process = Cli.Start([
            "remove",
            "hello",
            "--root",
            fixture.Root,
            "--store",
            fixture.StoreDirectory,
        ]);
        var stdoutTask = process.StandardOutput.ReadToEndAsync();
        var stderrTask = process.StandardError.ReadToEndAsync();
        var deadline = DateTime.UtcNow + TimeSpan.FromSeconds(30);
        while (!process.HasExited && DateTime.UtcNow < deadline)
        {
            try
            {
                if (
                    File.Exists(journalPath)
                    && File.ReadAllText(configPath) is var text
                    && !text.Contains("hello", StringComparison.Ordinal)
                )
                {
                    break;
                }
            }
            catch (IOException) { }
            Thread.Sleep(1);
        }

        if (!process.HasExited)
        {
            try
            {
                process.Kill(entireProcessTree: true);
            }
            catch (InvalidOperationException) { }
            process.WaitForExit(5000);
        }

        _ = await stdoutTask;
        _ = await stderrTask;
        Assert.True(
            File.Exists(journalPath),
            "remove completed before the test could interrupt it after its config write"
        );
        Assert.Empty(ConfigLoader.Load(fixture.Root, requireSources: false).Sei);

        var result = client.Sync(fixture.Root, fixture.StoreDirectory);

        Assert.Equal(1, result.SeiInstalled);
        Assert.True(File.Exists(Path.Combine(fixture.Root, "files", "0000.txt")));
        Assert.Equal("hello", Assert.Single(client.ReadLock(fixture.Root)!.Sei).Name);
        Assert.False(File.Exists(journalPath));
        var frozen = client.Sync(fixture.Root, fixture.StoreDirectory, mode: SyncMode.Frozen);
        Assert.Equal(1, frozen.SeiInstalled);
    }
}

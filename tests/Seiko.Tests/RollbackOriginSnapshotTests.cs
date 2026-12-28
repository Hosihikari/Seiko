using Xunit;

namespace Seiko.Tests;

public sealed class RollbackOriginSnapshotTests
{
    private static Fixture TwoOriginGenerations(out string oldSha, out string oldSnapshot)
    {
        var fixture = new Fixture();
        fixture.WriteConfig("win-x64");
        var client = new SeikoClient();
        var relative = fixture.WriteOrigin("roll", "1.0.0", "hello.txt", "one");
        client.Add(fixture.Root, fixture.Rel(relative), storeRoot: fixture.StoreDirectory);
        oldSha = Assert.Single(client.ReadLock(fixture.Root)!.Sei).Artifact.Sha256;
        oldSnapshot = Path.Combine(fixture.StoreDirectory, "origin", $"roll-{oldSha}.sei");
        Assert.True(File.Exists(oldSnapshot));

        fixture.WriteOrigin("roll", "2.0.0", "hello.txt", "two");
        client.Sync(fixture.Root, fixture.StoreDirectory);
        var current = Assert.Single(client.ReadLock(fixture.Root)!.Sei);
        Assert.Equal("2.0.0", current.Version);
        Assert.NotEqual(oldSha, current.Artifact.Sha256);
        Assert.Equal(
            2,
            Directory.GetFiles(Path.Combine(fixture.StoreDirectory, "origin")).Length
        );
        return fixture;
    }

    private static void RemoveOldUnpackedTree(Fixture fixture, string oldSha) =>
        Directory.Delete(Path.Combine(fixture.StoreDirectory, oldSha), recursive: true);

    [Fact]
    public void Rollback_RefetchesOlderOriginSnapshotWhenOriginalPathHoldsANewerVersion()
    {
        using var fixture = TwoOriginGenerations(out var oldSha, out var oldSnapshot);
        RemoveOldUnpackedTree(fixture, oldSha);
        var client = new SeikoClient();

        var result = client.Rollback(fixture.Root, fixture.StoreDirectory, toGeneration: 1);

        Assert.Equal(1, result.Generation);
        Assert.Equal("one", File.ReadAllText(Path.Combine(fixture.Root, "hello.txt")));
        Assert.Equal("1.0.0", Assert.Single(client.ReadLock(fixture.Root)!.Sei).Version);
        Assert.True(Directory.Exists(Path.Combine(fixture.StoreDirectory, oldSha)));
        Assert.True(File.Exists(oldSnapshot));
        Assert.True(File.Exists(Path.Combine(fixture.Root, "dist", "roll.sei")));
    }

    [Fact]
    public void Rollback_OfflineUsesTheOlderOriginSnapshotWhenOriginalPathHoldsANewerVersion()
    {
        using var fixture = TwoOriginGenerations(out var oldSha, out _);
        RemoveOldUnpackedTree(fixture, oldSha);

        var result = new SeikoClient().Rollback(
            fixture.Root,
            fixture.StoreDirectory,
            toGeneration: 1,
            offline: true
        );

        Assert.Equal(1, result.Generation);
        Assert.Equal("one", File.ReadAllText(Path.Combine(fixture.Root, "hello.txt")));
    }

    [Fact]
    public void Rollback_ReplaysEveryOriginFromItsSnapshotWhenOneArtifactNeedsRefetch()
    {
        using var fixture = new Fixture();
        fixture.WriteConfig("win-x64");
        var client = new SeikoClient();
        var first = fixture.Rel(fixture.WriteOrigin("alpha", "1.0.0", "a.txt", "a-one"));
        var second = fixture.Rel(fixture.WriteOrigin("beta", "1.0.0", "b.txt", "b-one"));
        client.AddMany(fixture.Root, [first, second], storeRoot: fixture.StoreDirectory);
        var oldLock = client.ReadLock(fixture.Root)!;
        var oldAlpha = oldLock.Sei.Single(item => item.Name == "alpha").Artifact.Sha256;
        var oldBeta = oldLock.Sei.Single(item => item.Name == "beta").Artifact.Sha256;

        fixture.WriteOrigin("alpha", "2.0.0", "a.txt", "a-two");
        fixture.WriteOrigin("beta", "2.0.0", "b.txt", "b-two");
        client.Sync(fixture.Root, fixture.StoreDirectory);
        Directory.Delete(Path.Combine(fixture.StoreDirectory, oldAlpha), recursive: true);
        Assert.True(Directory.Exists(Path.Combine(fixture.StoreDirectory, oldBeta)));

        var result = client.Rollback(fixture.Root, fixture.StoreDirectory, toGeneration: 1);

        Assert.Equal(1, result.Generation);
        Assert.Equal("a-one", File.ReadAllText(Path.Combine(fixture.Root, "a.txt")));
        Assert.Equal("b-one", File.ReadAllText(Path.Combine(fixture.Root, "b.txt")));
    }

    [Fact]
    public void Rollback_StillFailsChecksumWhenOriginalChangedAndOldSnapshotIsMissing()
    {
        using var fixture = TwoOriginGenerations(out var oldSha, out var oldSnapshot);
        RemoveOldUnpackedTree(fixture, oldSha);
        File.Delete(oldSnapshot);
        var client = new SeikoClient();

        var error = Assert.Throws<SeikoException>(() =>
            client.Rollback(fixture.Root, fixture.StoreDirectory, toGeneration: 1)
        );

        Assert.Equal("checksum", error.Code);
        Assert.Contains("origin file changed since it was locked", error.Message);
        Assert.Equal("two", File.ReadAllText(Path.Combine(fixture.Root, "hello.txt")));
        Assert.Equal("2.0.0", Assert.Single(client.ReadLock(fixture.Root)!.Sei).Version);
    }

    [Fact]
    public void Rollback_StillVerifiesTheFallbackSnapshotDigest()
    {
        using var fixture = TwoOriginGenerations(out var oldSha, out var oldSnapshot);
        RemoveOldUnpackedTree(fixture, oldSha);
        var wrong = fixture.WriteOrigin(
            "roll",
            "1.0.0",
            "hello.txt",
            "wrong",
            fileName: "wrong.sei"
        );
        File.Copy(Path.Combine(fixture.Root, wrong), oldSnapshot, overwrite: true);
        File.Delete(Path.Combine(fixture.Root, wrong));
        var client = new SeikoClient();

        var error = Assert.Throws<SeikoException>(() =>
            client.Rollback(fixture.Root, fixture.StoreDirectory, toGeneration: 1)
        );

        Assert.Equal("checksum", error.Code);
        Assert.Equal("two", File.ReadAllText(Path.Combine(fixture.Root, "hello.txt")));
    }

    [Fact]
    public void CliRollback_RefetchesOlderOriginSnapshotWhenOriginalPathHoldsANewerVersion()
    {
        using var fixture = TwoOriginGenerations(out var oldSha, out _);
        RemoveOldUnpackedTree(fixture, oldSha);

        var result = Cli.Run([
            "rollback",
            "--root",
            fixture.Root,
            "--store",
            fixture.StoreDirectory,
            "--to",
            "1",
            "--json",
        ]);

        Assert.True(
            result.ExitCode == 0,
            $"exit {result.ExitCode}\nstderr:\n{result.Stderr}\nstdout:\n{result.Stdout}"
        );
        Assert.Equal("one", File.ReadAllText(Path.Combine(fixture.Root, "hello.txt")));
    }
}

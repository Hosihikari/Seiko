using Seiko;
using Xunit;

namespace Seiko.Tests;

public sealed class OriginSnapshotBindingTests
{
    [Fact]
    public void Sync_MissingOriginal_UsesTheSnapshotBoundToThisRootAndPath()
    {
        using var first = new Fixture();
        using var second = new Fixture();
        var client = new SeikoClient();
        first.WriteConfig("win-x64");
        var path = first.WriteOrigin("hello", "1.0.0", "hello.txt", "one");
        client.Add(first.Root, first.Rel(path), storeRoot: first.StoreDirectory);
        client.Sync(first.Root, first.StoreDirectory, mode: SyncMode.Frozen);
        File.Delete(Path.Combine(first.Root, path));

        // The other root shares the store and writes a newer snapshot with the
        // same name. It must not replace this root's missing input.
        second.WriteConfig("win-x64");
        var otherPath = second.WriteOrigin("hello", "2.0.0", "hello.txt", "two");
        client.Add(second.Root, second.Rel(otherPath), storeRoot: first.StoreDirectory);

        var preview = client.Sync(first.Root, first.StoreDirectory, dryRun: true);
        Assert.Equal("1.0.0", Assert.Single(preview.Lock.Sei).Version);

        var result = client.Sync(first.Root, first.StoreDirectory);

        Assert.Equal(1, result.SeiInstalled);
        Assert.Equal("one", File.ReadAllText(Path.Combine(first.Root, "hello.txt")));
        var locked = Assert.Single(client.ReadLock(first.Root)!.Sei);
        Assert.Equal("1.0.0", locked.Version);
        Assert.Equal("dist/hello.sei", locked.OriginPath);
        Assert.Equal("two", File.ReadAllText(Path.Combine(second.Root, "hello.txt")));

        var offline = client.Sync(
            first.Root,
            first.StoreDirectory,
            mode: SyncMode.Locked,
            offline: true
        );
        Assert.Equal(1, offline.SeiInstalled);
        Assert.Equal("one", File.ReadAllText(Path.Combine(first.Root, "hello.txt")));

        var info = client.Info(first.Root, "hello", storeRoot: first.StoreDirectory);
        Assert.Equal("1.0.0", Assert.Single(info.Versions).Version);
    }

    [Fact]
    public void Sync_Locked_MissingOriginal_UsesTheSnapshotBoundToThisRootAndPath()
    {
        using var first = new Fixture();
        using var second = new Fixture();
        var client = new SeikoClient();
        first.WriteConfig("win-x64");
        var path = first.WriteOrigin("hello", "1.0.0", "hello.txt", "one");
        client.Add(first.Root, first.Rel(path), storeRoot: first.StoreDirectory);
        File.Delete(Path.Combine(first.Root, path));

        second.WriteConfig("win-x64");
        var otherPath = second.WriteOrigin("hello", "2.0.0", "hello.txt", "two");
        client.Add(second.Root, second.Rel(otherPath), storeRoot: first.StoreDirectory);

        var result = client.Sync(first.Root, first.StoreDirectory, mode: SyncMode.Locked);

        Assert.Equal(1, result.SeiInstalled);
        Assert.Equal("one", File.ReadAllText(Path.Combine(first.Root, "hello.txt")));
    }

    [Fact]
    public void Sync_FollowsANewOriginalAndKeepsOlderGenerationsReplayable()
    {
        using var first = new Fixture();
        using var second = new Fixture();
        var client = new SeikoClient();
        first.WriteConfig("win-x64");
        var path = first.WriteOrigin("hello", "1.0.0", "hello.txt", "one");
        client.Add(first.Root, first.Rel(path), storeRoot: first.StoreDirectory);

        // A newer original at the same declared path is a normal update and is
        // captured under its own digest.
        first.WriteOrigin("hello", "1.0.1", "hello.txt", "two");
        client.Sync(first.Root, first.StoreDirectory);
        Assert.Equal("two", File.ReadAllText(Path.Combine(first.Root, "hello.txt")));
        Assert.Equal("1.0.1", Assert.Single(client.ReadLock(first.Root)!.Sei).Version);
        File.Delete(Path.Combine(first.Root, path));

        // A different root adds a still newer same-name snapshot to the store.
        second.WriteConfig("win-x64");
        var otherPath = second.WriteOrigin("hello", "2.0.0", "hello.txt", "three");
        client.Add(second.Root, second.Rel(otherPath), storeRoot: first.StoreDirectory);

        client.Rollback(first.Root, first.StoreDirectory, toGeneration: 1);
        Assert.Equal("one", File.ReadAllText(Path.Combine(first.Root, "hello.txt")));

        var result = client.Sync(first.Root, first.StoreDirectory);

        Assert.Equal(1, result.SeiInstalled);
        Assert.Equal("one", File.ReadAllText(Path.Combine(first.Root, "hello.txt")));
        Assert.Equal(
            "1.0.0",
            Assert.Single(client.ReadLock(first.Root)!.Sei).Version
        );

        var frozen = client.Sync(first.Root, first.StoreDirectory, mode: SyncMode.Frozen);
        Assert.Equal(1, frozen.SeiInstalled);
        Assert.Equal("one", File.ReadAllText(Path.Combine(first.Root, "hello.txt")));
    }

    [Fact]
    public void Sync_MissingOriginal_ReusesOneSnapshotForIdenticalContentAcrossRoots()
    {
        using var first = new Fixture();
        using var second = new Fixture();
        first.WriteConfig("win-x64");
        var path = first.WriteOrigin("hello", "1.0.0", "hello.txt", "same");
        Directory.CreateDirectory(Path.Combine(second.Root, "dist"));
        File.Copy(Path.Combine(first.Root, path), Path.Combine(second.Root, path));
        second.WriteConfig("win-x64");

        var client = new SeikoClient();
        client.Add(first.Root, first.Rel(path), storeRoot: first.StoreDirectory);
        client.Add(second.Root, second.Rel(path), storeRoot: first.StoreDirectory);
        Assert.Single(
            Directory.GetFiles(Path.Combine(first.StoreDirectory, "origin"), "*.sei")
        );

        File.Delete(Path.Combine(first.Root, path));
        File.Delete(Path.Combine(second.Root, path));

        var firstResult = client.Sync(first.Root, first.StoreDirectory);
        var secondResult = client.Sync(second.Root, first.StoreDirectory);

        Assert.Equal(1, firstResult.SeiInstalled);
        Assert.Equal(1, secondResult.SeiInstalled);
        Assert.Equal("same", File.ReadAllText(Path.Combine(first.Root, "hello.txt")));
        Assert.Equal("same", File.ReadAllText(Path.Combine(second.Root, "hello.txt")));
    }

    [Fact]
    public async Task Add_ConcurrentlyCapturesOneSharedSnapshotForIdenticalContent()
    {
        using var first = new Fixture();
        using var second = new Fixture();
        first.WriteConfig("win-x64");
        var path = first.WriteOrigin("hello", "1.0.0", "hello.txt", "same");
        Directory.CreateDirectory(Path.Combine(second.Root, "dist"));
        File.Copy(Path.Combine(first.Root, path), Path.Combine(second.Root, path));
        second.WriteConfig("win-x64");

        var client = new SeikoClient();
        await Task.WhenAll(
            Task.Run(() => client.Add(first.Root, first.Rel(path), storeRoot: first.StoreDirectory)),
            Task.Run(() =>
                client.Add(second.Root, second.Rel(path), storeRoot: first.StoreDirectory)
            )
        );

        Assert.Single(
            Directory.GetFiles(Path.Combine(first.StoreDirectory, "origin"), "*.sei")
        );
        File.Delete(Path.Combine(first.Root, path));
        File.Delete(Path.Combine(second.Root, path));

        Assert.Equal(1, client.Sync(first.Root, first.StoreDirectory).SeiInstalled);
        Assert.Equal(1, client.Sync(second.Root, first.StoreDirectory).SeiInstalled);
        Assert.Equal("same", File.ReadAllText(Path.Combine(first.Root, "hello.txt")));
        Assert.Equal("same", File.ReadAllText(Path.Combine(second.Root, "hello.txt")));
    }

    [Fact]
    public void Sync_MissingOriginal_WithoutOwnLockBinding_DoesNotUseAnotherRootsOnlySnapshot()
    {
        using var first = new Fixture();
        using var second = new Fixture();
        first.WriteConfig("win-x64");
        second.WriteConfig("win-x64");
        var client = new SeikoClient();
        var otherPath = second.WriteOrigin("hello", "2.0.0", "hello.txt", "two");
        client.Add(second.Root, second.Rel(otherPath), storeRoot: first.StoreDirectory);
        Assert.Single(
            Directory.GetFiles(Path.Combine(first.StoreDirectory, "origin"), "*.sei")
        );

        // first never locked hello at this path; the only snapshot in the store
        // belongs to second and must not be chosen merely by its name.
        DeclareOrigin(first, "\"dist/hello.sei\"");

        var error = Assert.Throws<SeikoException>(() =>
            client.Sync(first.Root, first.StoreDirectory)
        );

        Assert.Equal("checksum", error.Code);
        Assert.Contains("no snapshot", error.Message);
        Assert.False(File.Exists(Path.Combine(first.Root, "hello.txt")));
    }

    [Fact]
    public void Sync_MissingOriginal_WithLockOnAnotherPath_DoesNotUseThatPathsSnapshot()
    {
        using var first = new Fixture();
        first.WriteConfig("win-x64");
        var client = new SeikoClient();
        var oldPath = first.WriteOrigin(
            "hello",
            "1.0.0",
            "hello.txt",
            "old",
            fileName: "hello-a.sei"
        );
        client.Add(first.Root, first.Rel(oldPath), storeRoot: first.StoreDirectory);
        File.Delete(Path.Combine(first.Root, oldPath));

        // The declaration now selects another missing path. The old path's
        // snapshot is not bound to it, even though it is the only snapshot.
        DeclareOrigin(first, "\"dist/hello-b.sei\"");

        var error = Assert.Throws<SeikoException>(() =>
            client.Sync(first.Root, first.StoreDirectory)
        );

        Assert.Equal("checksum", error.Code);
        Assert.Contains("no snapshot", error.Message);
        Assert.Equal(
            "dist/hello-a.sei",
            Assert.Single(client.ReadLock(first.Root)!.Sei).OriginPath
        );
    }

    private static void DeclareOrigin(Fixture fixture, string paths)
    {
        fixture.WriteConfig("win-x64");
        var configPath = Path.Combine(fixture.Root, "seiko.conf");
        var text = File
            .ReadAllText(configPath)
            .Replace("sei = []", "", StringComparison.Ordinal);
        text +=
            $"origin = [ {{ name = \"hello\", paths = [{paths}], selectors = [ {{ rid = \"*\" }} ] }} ]\n"
            + "sei = [ { name = \"hello\" } ]\n";
        File.WriteAllText(configPath, text);
    }
}

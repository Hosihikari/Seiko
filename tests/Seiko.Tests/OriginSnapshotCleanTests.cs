using Seiko;
using Xunit;

namespace Seiko.Tests;

public sealed class OriginSnapshotCleanTests
{
    [Theory]
    [InlineData("app.tmp-tools", "app.tmp-tools-1.0.0.sei")]
    [InlineData("app.tmp-", "app.tmp-.sei")]
    [InlineData(
        "app.tmp-0123456789abcdef0123456789abcdef",
        "app.tmp-0123456789abcdef0123456789abcdef-1.0.0.sei"
    )]
    public void CacheClean_KeepsReferencedSnapshotWithTmpSuffixInItsName(
        string name,
        string fileName
    )
    {
        using var fixture = new Fixture();
        fixture.WriteConfig("win-x64");
        var client = new SeikoClient();
        var path = fixture.WriteOrigin(
            name,
            "1.0.0",
            "hello.txt",
            "one",
            fileName: fileName
        );
        client.Add(fixture.Root, fixture.Rel(path), storeRoot: fixture.StoreDirectory);
        var folder = Path.Combine(fixture.StoreDirectory, "origin");
        var snapshot = Assert.Single(Directory.GetFiles(folder));
        Assert.Equal(name, OriginSnapshot.NameOf(snapshot));
        Assert.Contains(".tmp-", Path.GetFileName(snapshot), StringComparison.Ordinal);
        File.Delete(Path.Combine(fixture.Root, path));

        var clean = client.CacheClean(fixture.Root, fixture.StoreDirectory);

        Assert.Equal(0, clean.Removed);
        Assert.True(File.Exists(snapshot));
        client.Sync(fixture.Root, fixture.StoreDirectory, mode: SyncMode.Frozen);
        Assert.Equal("one", File.ReadAllText(Path.Combine(fixture.Root, "hello.txt")));
    }

    [Fact]
    public void CacheClean_KeepsRetainedGenerationSnapshotsWithTmpSuffixInTheirNames()
    {
        using var fixture = new Fixture();
        fixture.WriteConfig("win-x64");
        var client = new SeikoClient();
        var path = fixture.WriteOrigin(
            "app.tmp-tools",
            "1.0.0",
            "hello.txt",
            "one"
        );
        client.Add(fixture.Root, fixture.Rel(path), storeRoot: fixture.StoreDirectory);
        fixture.WriteOrigin(
            "app.tmp-tools",
            "1.0.1",
            "hello.txt",
            "two"
        );
        client.Sync(fixture.Root, fixture.StoreDirectory);
        var folder = Path.Combine(fixture.StoreDirectory, "origin");
        var snapshots = Directory.GetFiles(folder, "*.sei").OrderBy(path => path).ToList();
        Assert.Equal(2, snapshots.Count);
        File.Delete(Path.Combine(fixture.Root, path));

        var clean = client.CacheClean(fixture.Root, fixture.StoreDirectory);

        Assert.Equal(0, clean.Removed);
        Assert.All(snapshots, snapshot => Assert.True(File.Exists(snapshot)));
        client.Rollback(fixture.Root, fixture.StoreDirectory, toGeneration: 1);
        Assert.Equal("one", File.ReadAllText(Path.Combine(fixture.Root, "hello.txt")));
    }

    [Fact]
    public void CacheClean_RemovesRealTempFilesAndOrphansButNotFormalTmpLookalikes()
    {
        using var fixture = new Fixture();
        fixture.WriteConfig("win-x64");
        var client = new SeikoClient();
        client.Add(
            fixture.Root,
            fixture.Rel(fixture.WriteOrigin("app.tmp-tools", "1.0.0", "hello.txt", "one")),
            storeRoot: fixture.StoreDirectory
        );
        var folder = Path.Combine(fixture.StoreDirectory, "origin");
        var referenced = Assert.Single(Directory.GetFiles(folder));
        var name = Path.GetFileName(referenced);
        var temp = Path.Combine(folder, name + ".tmp-" + Guid.NewGuid().ToString("N"));
        var orphan = Path.Combine(folder, "app.tmp-tools-" + new string('c', 64) + ".sei");
        var lookalike = Path.Combine(folder, name + ".tmp-not-a-guid");
        File.WriteAllText(temp, "torn");
        File.WriteAllText(orphan, "orphan");
        File.WriteAllText(lookalike, "lookalike");

        var clean = client.CacheClean(fixture.Root, fixture.StoreDirectory);

        Assert.Equal(2, clean.Removed);
        Assert.True(File.Exists(referenced));
        Assert.False(File.Exists(temp));
        Assert.False(File.Exists(orphan));
        Assert.True(File.Exists(lookalike));

        var again = client.CacheClean(fixture.Root, fixture.StoreDirectory);
        Assert.Equal(0, again.Removed);
        Assert.True(File.Exists(referenced));
        Assert.True(File.Exists(lookalike));
    }

    [Fact]
    public void CacheClean_KeepsCorruptReferencedSnapshotWithTmpSuffixInItsName()
    {
        using var fixture = new Fixture();
        fixture.WriteConfig("win-x64");
        var client = new SeikoClient();
        client.Add(
            fixture.Root,
            fixture.Rel(fixture.WriteOrigin("app.tmp-tools", "1.0.0", "hello.txt", "one")),
            storeRoot: fixture.StoreDirectory
        );
        var folder = Path.Combine(fixture.StoreDirectory, "origin");
        var snapshot = Assert.Single(Directory.GetFiles(folder));
        File.WriteAllText(snapshot, "tampered");
        Assert.Contains(
            client.CacheVerify(fixture.StoreDirectory),
            finding => finding.Code == "cache-origin-corrupt"
        );

        var clean = client.CacheClean(fixture.Root, fixture.StoreDirectory);

        Assert.Equal(0, clean.Removed);
        Assert.True(File.Exists(snapshot));
        Assert.Contains(
            client.CacheVerify(fixture.StoreDirectory),
            finding => finding.Code == "cache-origin-corrupt"
        );
    }

    [Fact]
    public void CacheClean_SkipsAnOpenCaptureTempFileUntilTheNextClean()
    {
        using var fixture = new Fixture();
        fixture.WriteConfig("win-x64");
        var client = new SeikoClient();
        client.Add(
            fixture.Root,
            fixture.Rel(fixture.WriteOrigin("app.tmp-tools", "1.0.0", "hello.txt", "one")),
            storeRoot: fixture.StoreDirectory
        );
        var folder = Path.Combine(fixture.StoreDirectory, "origin");
        var referenced = Assert.Single(Directory.GetFiles(folder));
        var temp = Path.Combine(
            folder,
            Path.GetFileName(referenced) + ".tmp-" + Guid.NewGuid().ToString("N")
        );

        using (var capture = new FileStream(temp, FileMode.Create, FileAccess.Write, FileShare.None))
        {
            capture.WriteByte(1);
            capture.Flush();

            var clean = client.CacheClean(fixture.Root, fixture.StoreDirectory);

            Assert.Equal(0, clean.Removed);
            Assert.True(File.Exists(temp));
            Assert.True(File.Exists(referenced));
        }

        var after = client.CacheClean(fixture.Root, fixture.StoreDirectory);

        Assert.Equal(1, after.Removed);
        Assert.False(File.Exists(temp));
        Assert.True(File.Exists(referenced));
    }
}

using Xunit;

namespace Seiko.Tests;

public sealed class SyncModeTests
{
    [Fact]
    public void Sync_FrozenRequiresLock()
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

        var error = Assert.Throws<SeikoException>(() =>
            new SeikoClient().Sync(fixture.Root, fixture.StoreDirectory, mode: SyncMode.Frozen)
        );

        Assert.Contains("--frozen", error.Message, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public void Sync_FrozenRejectsNullVersionListFromSourceJson()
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
        File.WriteAllText(
            Path.Combine(fixture.SourceDirectory, "sei", "hello.json"),
            """{"schemaVersion":2,"name":"hello","versions":null}"""
        );

        var error = Assert.Throws<SeikoException>(() =>
            client.Sync(fixture.Root, fixture.StoreDirectory, mode: SyncMode.Frozen)
        );

        Assert.Equal("lock", error.Code);
        Assert.Contains("has no versions", error.Message);
    }

    [Fact]
    public void Sync_FrozenRejectsNewDirectSei()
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

        fixture.AddSei(
            "other",
            new VersionFixture
            {
                Version = "1.0.0",
                Artifacts = [new ArtifactFixture { Files = { ["other.txt"] = "other" } }],
            }
        );
        fixture.WriteConfig(
            "win-x64",
            new SpecFixture("hello", "[1.0.0]"),
            new SpecFixture("other", "[1.0.0]")
        );

        var error = Assert.Throws<SeikoException>(() =>
            client.Sync(fixture.Root, fixture.StoreDirectory, mode: SyncMode.Frozen)
        );
        Assert.Contains("other", error.Message, StringComparison.Ordinal);
    }

    [Fact]
    public void Sync_FrozenRejectsRemovedDirectSei()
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

        fixture.WriteConfig("win-x64");

        var error = Assert.Throws<SeikoException>(() =>
            client.Sync(fixture.Root, fixture.StoreDirectory, mode: SyncMode.Frozen)
        );
        Assert.Contains("not declared", error.Message, StringComparison.Ordinal);
    }

    [Fact]
    public void Sync_FrozenReplaysLockedSetWhenDeclarationsMatch()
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

        var result = client.Sync(fixture.Root, fixture.StoreDirectory, mode: SyncMode.Frozen);

        Assert.Equal(1, result.SeiInstalled);
        Assert.True(File.Exists(Path.Combine(fixture.Root, "hello.txt")));
    }

    [Fact]
    public void Sync_FrozenRejectsAnIncompleteLockGraph()
    {
        using var fixture = new Fixture();
        fixture.AddSei(
            "dep",
            new VersionFixture
            {
                Version = "1.0.0",
                Artifacts = [new ArtifactFixture { Files = { ["dep.txt"] = "dep" } }],
            }
        );
        fixture.AddSei(
            "app",
            new VersionFixture
            {
                Version = "1.0.0",
                Dependencies = [new DepFixture("dep", "[1.0.0]")],
                Artifacts = [new ArtifactFixture { Files = { ["app.txt"] = "app" } }],
            }
        );
        fixture.WriteConfig("win-x64", new SpecFixture("app", "[1.0.0]"));
        var client = new SeikoClient();
        client.Sync(fixture.Root, fixture.StoreDirectory);
        var lockPath = Path.Combine(fixture.Root, "seiko.lock.json");
        var node = System.Text.Json.Nodes.JsonNode.Parse(File.ReadAllText(lockPath))!;
        var packages = node["sei"]!.AsArray();
        foreach (
            var entry in packages
                .Where(item => item!["name"]!.GetValue<string>() == "dep")
                .ToList()
        )
        {
            packages.Remove(entry);
        }

        File.WriteAllText(lockPath, node.ToJsonString());

        var error = Assert.Throws<SeikoException>(() =>
            client.Sync(fixture.Root, fixture.StoreDirectory, mode: SyncMode.Frozen)
        );

        Assert.Equal("lock", error.Code);
        Assert.Contains("dep", error.Message);
        Assert.Contains("not active", error.Message);
    }

    [Fact]
    public void Sync_FrozenMatchesNonCanonicalIndexVersions()
    {
        using var fixture = new Fixture();
        fixture.AddSei(
            "hello",
            new VersionFixture
            {
                Version = "1.0",
                Artifacts = [new ArtifactFixture { Files = { ["hello.txt"] = "hello" } }],
            }
        );
        fixture.WriteConfig("win-x64", new SpecFixture("hello", "[1.0]"));
        var client = new SeikoClient();
        client.Sync(fixture.Root, fixture.StoreDirectory);
        Assert.Equal("1.0.0", Assert.Single(client.ReadLock(fixture.Root)!.Sei).Version);

        var result = client.Sync(fixture.Root, fixture.StoreDirectory, mode: SyncMode.Frozen);

        Assert.Equal(1, result.SeiInstalled);
    }

    [Fact]
    public void Sync_LockedRejectsStaleLock()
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

        fixture.AddSei(
            "other",
            new VersionFixture
            {
                Version = "1.0.0",
                Artifacts = [new ArtifactFixture { Files = { ["other.txt"] = "other" } }],
            }
        );
        fixture.WriteConfig(
            "win-x64",
            new SpecFixture("hello", "[1.0.0]"),
            new SpecFixture("other", "[1.0.0]")
        );

        var error = Assert.Throws<SeikoException>(() =>
            client.Sync(fixture.Root, fixture.StoreDirectory, mode: SyncMode.Locked)
        );
        Assert.Contains("--locked", error.Message, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public void Sync_LockedAcceptsMatchingLock()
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

        var result = client.Sync(fixture.Root, fixture.StoreDirectory, mode: SyncMode.Locked);

        Assert.Equal(1, result.SeiInstalled);
    }

    [Fact]
    public void Sync_LockedDoesNotRewriteLock()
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

        var lockPath = Path.Combine(fixture.Root, "seiko.lock.json");
        File.AppendAllText(lockPath, "\n");
        var before = File.ReadAllText(lockPath);

        client.Sync(fixture.Root, fixture.StoreDirectory, mode: SyncMode.Locked);

        Assert.Equal(before, File.ReadAllText(lockPath));
    }

    [Fact]
    public void Sync_FrozenRejectsCrossPlatformLock()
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
        client.Lock(fixture.Root, fixture.StoreDirectory, rids: ["win-x64"]);

        fixture.WriteConfig("linux-x64", new SpecFixture("hello", "[1.0.0]"));

        var error = Assert.Throws<SeikoException>(() =>
            client.Sync(fixture.Root, fixture.StoreDirectory, mode: SyncMode.Frozen)
        );

        Assert.Equal("lock", error.Code);
        Assert.Contains("win-x64", error.Message);
        Assert.Contains("linux-x64", error.Message);
    }

    [Fact]
    public void Sync_FrozenRejectsUnsatisfiedRange()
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

        fixture.WriteConfig("win-x64", new SpecFixture("hello", "[2.0.0]"));

        var error = Assert.Throws<SeikoException>(() =>
            client.Sync(fixture.Root, fixture.StoreDirectory, mode: SyncMode.Frozen)
        );
        Assert.Contains("does not satisfy", error.Message, StringComparison.OrdinalIgnoreCase);
    }
}

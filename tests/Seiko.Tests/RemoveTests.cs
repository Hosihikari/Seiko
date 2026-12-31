using Xunit;
using V3 = Seiko.LockV3;

namespace Seiko.Tests;

public sealed class RemoveTests
{
    [Fact]
    public void Remove_BlocksSilentArtifactSwitch()
    {
        using var fixture = new Fixture();
        fixture.AddSei(
            "marker",
            new VersionFixture
            {
                Version = "1.0.0",
                Artifacts = [new ArtifactFixture { Files = { ["marker.txt"] = "marker" } }],
            }
        );
        fixture.AddSei(
            "host",
            new VersionFixture
            {
                Version = "1.0.0",
                Artifacts =
                [
                    new ArtifactFixture { Files = { ["host.txt"] = "plain" } },
                    new ArtifactFixture
                    {
                        Prerequisites = [new DepFixture("marker", "*")],
                        Files = { ["host.txt"] = "preferred" },
                    },
                ],
            }
        );
        fixture.WriteConfig(
            "win-x64",
            new SpecFixture("host", "[1.0.0]"),
            new SpecFixture("marker", "[1.0.0]")
        );
        var client = new SeikoClient();
        client.Sync(fixture.Root, fixture.StoreDirectory);

        var configPath = Path.Combine(fixture.Root, "seiko.conf");
        var before = File.ReadAllText(configPath);
        var error = Assert.Throws<SeikoException>(() =>
            client.Remove(fixture.Root, "marker", storeRoot: fixture.StoreDirectory)
        );

        Assert.Equal("resolve", error.Code);
        Assert.Contains("would change host", error.Message);
        Assert.Equal(before, File.ReadAllText(configPath));
    }

    [Fact]
    public void AddMany_AddsAndRemovesInOneOperation()
    {
        using var fixture = new Fixture();
        fixture.AddSei(
            "old",
            new VersionFixture
            {
                Version = "1.0.0",
                Artifacts = [new ArtifactFixture { Files = { ["old.txt"] = "old" } }],
            }
        );
        fixture.AddSei(
            "new",
            new VersionFixture
            {
                Version = "1.0.0",
                Artifacts = [new ArtifactFixture { Files = { ["new.txt"] = "new" } }],
            }
        );
        fixture.WriteConfig("win-x64", new SpecFixture("old", "[1.0.0]"));
        var client = new SeikoClient();
        client.Sync(fixture.Root, fixture.StoreDirectory);

        client.AddMany(fixture.Root, ["new@[1.0.0]"], ["old"], storeRoot: fixture.StoreDirectory);

        var config = ConfigLoader.Load(fixture.Root);
        Assert.Equal("new", Assert.Single(config.Sei).Name);
        var lockFile = client.ReadLock(fixture.Root)!;
        Assert.Contains(lockFile.Sei, sei => sei.Name == "new");
        Assert.DoesNotContain(lockFile.Sei, sei => sei.Name == "old");
    }

    [Fact]
    public void AddMany_BlocksSilentArtifactSwitch()
    {
        using var fixture = new Fixture();
        fixture.AddSei(
            "marker",
            new VersionFixture
            {
                Version = "1.0.0",
                Artifacts = [new ArtifactFixture { Files = { ["marker.txt"] = "marker" } }],
            }
        );
        fixture.AddSei(
            "host",
            new VersionFixture
            {
                Version = "1.0.0",
                Artifacts =
                [
                    new ArtifactFixture { Files = { ["host.txt"] = "plain" } },
                    new ArtifactFixture
                    {
                        Prerequisites = [new DepFixture("marker", "*")],
                        Files = { ["host.txt"] = "preferred" },
                    },
                ],
            }
        );
        fixture.WriteConfig(
            "win-x64",
            new SpecFixture("host", "[1.0.0]"),
            new SpecFixture("marker", "[1.0.0]")
        );
        var client = new SeikoClient();
        client.Sync(fixture.Root, fixture.StoreDirectory);

        var error = Assert.Throws<SeikoException>(() =>
            client.AddMany(fixture.Root, [], ["marker"], storeRoot: fixture.StoreDirectory)
        );

        Assert.Equal("resolve", error.Code);
        Assert.Contains("would change host", error.Message);
    }

    [Fact]
    public void Remove_BlocksSilentArtifactSwitchOnAnotherPlatform()
    {
        using var fixture = CrossPlatformHostFixture();
        var client = new SeikoClient();
        var lockPath = Path.Combine(fixture.Root, "seiko.lock");
        var configPath = Path.Combine(fixture.Root, "seiko.conf");
        var beforeLock = V3.LockFile.Read(lockPath)!;
        var beforeLockText = File.ReadAllText(lockPath);
        var beforeConfig = File.ReadAllText(configPath);
        var beforeWin = beforeLock.Slice("win-x64").Find("host")!.Artifact.Sha256;
        var beforeLinux = beforeLock.Slice("linux-x64").Find("host")!.Artifact.Sha256;
        Assert.NotEqual(beforeWin, beforeLinux);

        var error = Assert.Throws<SeikoException>(() =>
            client.Remove(fixture.Root, "marker", storeRoot: fixture.StoreDirectory)
        );

        Assert.Equal("resolve", error.Code);
        Assert.Contains("would change host", error.Message);
        Assert.Contains("linux-x64", error.Message);
        Assert.Equal(beforeConfig, File.ReadAllText(configPath));
        Assert.Equal(beforeLockText, File.ReadAllText(lockPath));

        client.AddMany(
            fixture.Root,
            ["host@[1.0.0]"],
            ["marker"],
            storeRoot: fixture.StoreDirectory
        );

        var afterLock = V3.LockFile.Read(lockPath)!;
        Assert.DoesNotContain(afterLock.Sei, sei => sei.Name == "marker");
        var afterWin = afterLock.Slice("win-x64").Find("host")!.Artifact.Sha256;
        var afterLinux = afterLock.Slice("linux-x64").Find("host")!.Artifact.Sha256;
        Assert.Equal(beforeWin, afterWin);
        Assert.NotEqual(beforeLinux, afterLinux);
        Assert.Equal(afterWin, afterLinux);
    }

    [Fact]
    public void RemovePreviewAndNoSync_BlockSilentArtifactSwitchOnAnotherPlatform()
    {
        using var fixture = CrossPlatformHostFixture();
        var client = new SeikoClient();
        var lockPath = Path.Combine(fixture.Root, "seiko.lock");
        var configPath = Path.Combine(fixture.Root, "seiko.conf");
        var beforeLock = File.ReadAllText(lockPath);
        var beforeConfig = File.ReadAllText(configPath);

        var preview = Assert.Throws<SeikoException>(() =>
            client.Remove(
                fixture.Root,
                "marker",
                storeRoot: fixture.StoreDirectory,
                dryRun: true
            )
        );
        Assert.Equal("resolve", preview.Code);
        Assert.Contains("would change host", preview.Message);
        Assert.Contains("linux-x64", preview.Message);

        var noSync = Assert.Throws<SeikoException>(() =>
            client.Remove(
                fixture.Root,
                "marker",
                storeRoot: fixture.StoreDirectory,
                noSync: true
            )
        );
        Assert.Equal("resolve", noSync.Code);
        Assert.Contains("would change host", noSync.Message);
        Assert.Contains("linux-x64", noSync.Message);
        Assert.Equal(beforeConfig, File.ReadAllText(configPath));
        Assert.Equal(beforeLock, File.ReadAllText(lockPath));
    }

    [Fact]
    public void AddMany_BlocksSilentArtifactSwitchOnAnotherPlatform()
    {
        using var fixture = CrossPlatformHostFixture();
        var client = new SeikoClient();
        var lockPath = Path.Combine(fixture.Root, "seiko.lock");
        var configPath = Path.Combine(fixture.Root, "seiko.conf");
        var beforeLock = File.ReadAllText(lockPath);
        var beforeConfig = File.ReadAllText(configPath);

        var error = Assert.Throws<SeikoException>(() =>
            client.AddMany(
                fixture.Root,
                ["other@[1.0.0]"],
                ["marker"],
                storeRoot: fixture.StoreDirectory
            )
        );

        Assert.Equal("resolve", error.Code);
        Assert.Contains("would change host", error.Message);
        Assert.Contains("linux-x64", error.Message);
        Assert.Equal(beforeConfig, File.ReadAllText(configPath));
        Assert.Equal(beforeLock, File.ReadAllText(lockPath));
    }

    [Fact]
    public void RemoveNoSync_ExplicitTargetOutsideCurrentPlatform_KeepsLockedSelection()
    {
        using var fixture = ExplicitTargetCrossPlatformFixture();
        var client = new SeikoClient();
        var lockPath = Path.Combine(fixture.Root, "seiko.lock");
        var configPath = Path.Combine(fixture.Root, "seiko.conf");
        var beforeLock = File.ReadAllBytes(lockPath);
        var beforeConfig = File.ReadAllBytes(configPath);
        var linuxSha = V3.LockFile.Read(lockPath)!.Slice("linux-x64").Find("demo")!.Artifact.Sha256;

        var preview = client.Remove(
            fixture.Root,
            "extra",
            storeRoot: fixture.StoreDirectory,
            dryRun: true,
            noSync: true
        );

        Assert.NotNull(preview.Preview);
        Assert.Contains(
            preview.Preview!.LockChanges,
            item =>
                item.Action == "remove"
                && item.Name == "extra"
                && item.Platform == "linux-x64"
        );
        Assert.Equal(beforeConfig, File.ReadAllBytes(configPath));
        Assert.Equal(beforeLock, File.ReadAllBytes(lockPath));

        var actual = client.Remove(
            fixture.Root,
            "extra",
            storeRoot: fixture.StoreDirectory,
            noSync: true
        );

        Assert.Equal(0, actual.FilesDeployed);
        var after = V3.LockFile.Read(lockPath)!;
        Assert.Equal(linuxSha, after.Slice("linux-x64").Find("demo")!.Artifact.Sha256);
        Assert.Null(after.Slice("linux-x64").Find("extra"));
        Assert.Equal(
            V3.LockFile.Serialize(preview.LockV3!),
            V3.LockFile.Serialize(after)
        );
        Assert.DoesNotContain(
            ConfigLoader.Load(fixture.Root).Sei,
            spec => spec.Name == "extra"
        );
    }

    [Fact]
    public void AddManyRemoveNoSync_ExplicitTargetOutsideCurrentPlatform_KeepsLockedSelection()
    {
        using var fixture = ExplicitTargetCrossPlatformFixture();
        fixture.AddSei(
            "fresh",
            new VersionFixture
            {
                Version = "1.0.0",
                Artifacts = [new ArtifactFixture { Files = { ["fresh.txt"] = "fresh" } }],
            }
        );
        var client = new SeikoClient();
        var lockPath = Path.Combine(fixture.Root, "seiko.lock");
        var beforeLinuxSha = V3.LockFile.Read(lockPath)!
            .Slice("linux-x64")
            .Find("demo")!
            .Artifact.Sha256;

        var preview = client.AddMany(
            fixture.Root,
            ["fresh@[1.0.0]"],
            ["extra"],
            storeRoot: fixture.StoreDirectory,
            dryRun: true,
            noSync: true
        );

        Assert.NotNull(preview.Preview);
        Assert.Contains(
            preview.Preview!.LockChanges,
            item =>
                item.Action == "add" && item.Name == "fresh" && item.Platform == "linux-x64"
        );
        Assert.Contains(
            preview.Preview.LockChanges,
            item =>
                item.Action == "remove" && item.Name == "extra" && item.Platform == "linux-x64"
        );

        var actual = client.AddMany(
            fixture.Root,
            ["fresh@[1.0.0]"],
            ["extra"],
            storeRoot: fixture.StoreDirectory,
            noSync: true
        );

        Assert.Equal(0, actual.FilesDeployed);
        var after = V3.LockFile.Read(lockPath)!;
        Assert.Equal(beforeLinuxSha, after.Slice("linux-x64").Find("demo")!.Artifact.Sha256);
        Assert.NotNull(after.Slice("linux-x64").Find("fresh"));
        Assert.Null(after.Slice("linux-x64").Find("extra"));
        Assert.Equal(
            V3.LockFile.Serialize(preview.LockV3!),
            V3.LockFile.Serialize(after)
        );
    }

    [Fact]
    public void RemoveNoSync_ExplicitTargetOutsideCurrentPlatform_StillRejectsCoveredSwitch()
    {
        using var fixture = new Fixture();
        fixture.AddSei(
            "marker",
            new VersionFixture
            {
                Version = "1.0.0",
                Artifacts = [new ArtifactFixture { Files = { ["marker.txt"] = "marker" } }],
            }
        );
        fixture.AddSei(
            "host",
            new VersionFixture
            {
                Version = "1.0.0",
                Artifacts =
                [
                    new ArtifactFixture { Files = { ["host.txt"] = "plain" } },
                    new ArtifactFixture
                    {
                        Rid = "linux-x64",
                        Prerequisites = [new DepFixture("marker", "*")],
                        Files = { ["host.txt"] = "preferred" },
                    },
                ],
            }
        );
        fixture.WriteConfig(
            "win-x64",
            new SpecFixture("host", "[1.0.0]"),
            new SpecFixture("marker", "[1.0.0]")
        );
        var client = new SeikoClient();
        client.Lock(fixture.Root, fixture.StoreDirectory, rids: ["linux-x64"]);

        var error = Assert.Throws<SeikoException>(() =>
            client.Remove(
                fixture.Root,
                "marker",
                storeRoot: fixture.StoreDirectory,
                noSync: true
            )
        );

        Assert.Equal("resolve", error.Code);
        Assert.Contains("would change host", error.Message);
        Assert.Contains("linux-x64", error.Message);
    }

    [Fact]
    public void Remove_AcceptsUtf8BomInRootLock()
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
        var lockPath = Path.Combine(fixture.Root, "seiko.lock");
        File.WriteAllBytes(
            lockPath,
            new byte[] { 0xEF, 0xBB, 0xBF }.Concat(File.ReadAllBytes(lockPath)).ToArray()
        );

        client.Remove(fixture.Root, "hello", storeRoot: fixture.StoreDirectory);

        Assert.Empty(ConfigLoader.Load(fixture.Root).Sei);
        Assert.DoesNotContain(client.ReadLock(fixture.Root)!.Sei, sei => sei.Name == "hello");
    }

    private static Fixture ExplicitTargetCrossPlatformFixture()
    {
        var fixture = new Fixture();
        fixture.AddSei(
            "demo",
            new VersionFixture
            {
                Version = "1.0.0",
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
        fixture.AddSei(
            "extra",
            new VersionFixture
            {
                Version = "1.0.0",
                Artifacts = [new ArtifactFixture { Files = { ["extra.txt"] = "extra" } }],
            }
        );
        fixture.WriteConfig(
            "win-x64",
            new SpecFixture("demo", "[1.0.0]"),
            new SpecFixture("extra", "[1.0.0]")
        );
        var client = new SeikoClient();
        client.Lock(fixture.Root, fixture.StoreDirectory, rids: ["linux-x64"]);
        return fixture;
    }

    private static Fixture CrossPlatformHostFixture()
    {
        var fixture = new Fixture();
        fixture.AddSei(
            "marker",
            new VersionFixture
            {
                Version = "1.0.0",
                Artifacts = [new ArtifactFixture { Files = { ["marker.txt"] = "marker" } }],
            }
        );
        fixture.AddSei(
            "host",
            new VersionFixture
            {
                Version = "1.0.0",
                Artifacts =
                [
                    new ArtifactFixture { Files = { ["host.txt"] = "plain" } },
                    new ArtifactFixture
                    {
                        Rid = "linux-x64",
                        Prerequisites = [new DepFixture("marker", "*")],
                        Files = { ["host.txt"] = "preferred" },
                    },
                ],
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
        fixture.WriteConfig(
            "win-x64",
            new SpecFixture("host", "[1.0.0]"),
            new SpecFixture("marker", "[1.0.0]")
        );
        new SeikoClient().Sync(fixture.Root, fixture.StoreDirectory);
        return fixture;
    }
}

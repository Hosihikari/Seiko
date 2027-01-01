using System.IO.Compression;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using Seiko.LockV3;
using Xunit;
using V3 = Seiko.LockV3;

namespace Seiko.Tests;

public sealed class LockV3SyncTests
{
    private static void AddHello(Fixture fixture, string version = "1.0.0", string content = "hello")
    {
        fixture.AddSei(
            "hello",
            new VersionFixture
            {
                Version = version,
                Artifacts = [new ArtifactFixture { Files = { ["hello.txt"] = content } }],
            }
        );
    }

    private static V3.SeikoLock ReadLock(Fixture fixture) =>
        V3.LockFile.Read(Path.Combine(fixture.Root, "seiko.lock"))!;

    private static string LockPath(Fixture fixture) =>
        Path.Combine(fixture.Root, "seiko.lock");

    private static JsonNode ReadJson(string path) => JsonNode.Parse(File.ReadAllText(path))!;

    private static string ArtifactSha(Fixture fixture, string name, string version, string? rid)
    {
        var path = Path.Combine(fixture.SourceDirectory, "sei", name + ".json");
        var node = ReadJson(path);
        var entry = node["versions"]!.AsArray()
            .Single(item => item!["version"]!.GetValue<string>() == version)!;
        var artifact = entry["artifacts"]!.AsArray()
            .Single(item =>
                string.Equals(
                    item!["rid"]?.GetValue<string>() ?? "",
                    rid ?? "",
                    StringComparison.Ordinal
                )
            )!;
        return artifact["source"]!["sha256"]!.GetValue<string>();
    }

    // Rebuilds one source artifact's payload and records its new digest and
    // size in the index, as a republished package would look.
    private static void MutateArtifact(
        Fixture fixture,
        string name,
        string version,
        string? rid,
        string file,
        string content
    )
    {
        var path = Path.Combine(fixture.SourceDirectory, "sei", name + ".json");
        var node = ReadJson(path);
        var entry = node["versions"]!.AsArray()
            .Single(item => item!["version"]!.GetValue<string>() == version)!;
        var artifact = entry["artifacts"]!.AsArray()
            .Single(item =>
                string.Equals(
                    item!["rid"]?.GetValue<string>() ?? "",
                    rid ?? "",
                    StringComparison.Ordinal
                )
            )!;
        var url = artifact["source"]!["url"]!.GetValue<string>();
        var full = Path.Combine(
            fixture.SourceDirectory,
            url.Replace('/', Path.DirectorySeparatorChar)
        );
        using (var zip = ZipFile.Open(full, ZipArchiveMode.Update))
        {
            zip.GetEntry(file)?.Delete();
            var created = zip.CreateEntry(file);
            using var stream = created.Open();
            stream.Write(Encoding.UTF8.GetBytes(content));
        }

        artifact["source"]!["sha256"] = Hashing.Sha256File(full);
        artifact["source"]!["size"] = new FileInfo(full).Length;
        File.WriteAllText(path, node.ToJsonString());
        fixture.RefreshCatalog();
    }

    private static void RemoveArtifact(Fixture fixture, string name, string version, string rid)
    {
        var path = Path.Combine(fixture.SourceDirectory, "sei", name + ".json");
        var node = ReadJson(path);
        var entry = node["versions"]!.AsArray()
            .Single(item => item!["version"]!.GetValue<string>() == version)!;
        var artifacts = entry["artifacts"]!.AsArray();
        artifacts.Remove(
            artifacts.Single(item =>
                string.Equals(
                    item!["rid"]?.GetValue<string>() ?? "",
                    rid,
                    StringComparison.Ordinal
                )
            )
        );
        File.WriteAllText(path, node.ToJsonString());
        fixture.RefreshCatalog();
    }

    private static void AddMultiPlatformDemo(Fixture fixture)
    {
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
                        Files = { ["demo.txt"] = "win1" },
                    },
                    new ArtifactFixture
                    {
                        Rid = "linux-x64",
                        Files = { ["demo.txt"] = "linux1" },
                    },
                ],
            }
        );
    }

    [Fact]
    public void Lock_WritesV3WithoutDeployingOrRecordingState()
    {
        using var fixture = new Fixture();
        AddHello(fixture);
        fixture.WriteConfig("win-x64", new SpecFixture("hello", "[1.0.0]"));
        var client = new SeikoClient();

        var result = client.Lock(fixture.Root, fixture.StoreDirectory);

        Assert.True(result.Written);
        Assert.True(result.Changed);
        Assert.NotEmpty(result.Changes);
        var lockFile = ReadLock(fixture);
        Assert.Equal(3, lockFile.SchemaVersion);
        Assert.Equal(["hello"], lockFile.Direct);
        var package = Assert.Single(lockFile.Sei);
        Assert.Equal("hello", package.Name);
        Assert.Equal("1.0.0", package.Version);
        Assert.Null(lockFile.Target);
        Assert.Null(lockFile.Coverage);
        Assert.False(File.Exists(Path.Combine(fixture.Root, "hello.txt")));
        Assert.False(File.Exists(Path.Combine(fixture.Root, ".seiko", "state.json")));
        Assert.False(Directory.Exists(Path.Combine(fixture.Root, ".seiko", "generations")));
    }

    [Fact]
    public void Sync_WritesSeikoLockAndIgnoresLegacySeikoLockJson()
    {
        using var fixture = new Fixture();
        AddHello(fixture);
        fixture.WriteConfig("win-x64", new SpecFixture("hello", "[1.0.0]"));
        var legacyPath = Path.Combine(fixture.Root, "seiko.lock.json");
        const string legacy = "{ this is not a lock and must not be read";
        File.WriteAllText(legacyPath, legacy);
        var client = new SeikoClient();

        var result = client.Sync(fixture.Root, fixture.StoreDirectory);

        Assert.Equal(1, result.SeiInstalled);
        var lockFile = ReadLock(fixture);
        Assert.Equal(3, lockFile.SchemaVersion);
        Assert.Equal(["hello"], lockFile.Direct);
        Assert.Equal("hello", File.ReadAllText(Path.Combine(fixture.Root, "hello.txt")));
        Assert.Equal(legacy, File.ReadAllText(legacyPath));

        // A later lock command keeps using seiko.lock and leaves the old file alone.
        fixture.AddSei(
            "hello",
            new VersionFixture
            {
                Version = "2.0.0",
                Artifacts = [new ArtifactFixture { Files = { ["hello.txt"] = "two" } }],
            }
        );
        fixture.WriteConfig("win-x64", new SpecFixture("hello", "[2.0.0]"));
        client.Lock(fixture.Root, fixture.StoreDirectory);
        Assert.Equal("2.0.0", Assert.Single(ReadLock(fixture).Sei).Version);
        Assert.Equal(legacy, File.ReadAllText(legacyPath));
    }

    [Fact]
    public void Lock_RidRepeatableAndUniversalChangeCoverageScope()
    {
        using var fixture = new Fixture();
        AddMultiPlatformDemo(fixture);
        fixture.WriteConfig("win-x64", new SpecFixture("demo", "[1.0.0]"));
        var client = new SeikoClient();

        var explicitResult = client.Lock(
            fixture.Root,
            fixture.StoreDirectory,
            rids: [" WIN-X64 ", "win-x64", "linux-x64"]
        );

        Assert.True(explicitResult.Written);
        var explicitLock = ReadLock(fixture);
        Assert.NotNull(explicitLock.Target);
        Assert.Equal(["linux-x64", "win-x64"], explicitLock.Target!.Rids);
        Assert.Null(explicitLock.Coverage);
        var outside = Assert.Throws<SeikoException>(() => explicitLock.Slice("osx-arm64"));
        Assert.Equal("lock", outside.Code);

        var universal = client.Lock(
            fixture.Root,
            fixture.StoreDirectory,
            universal: true
        );

        Assert.True(universal.Written);
        var universalLock = ReadLock(fixture);
        Assert.Null(universalLock.Target);
        var coverage = Assert.IsType<LockCoverage>(universalLock.Coverage);
        Assert.Equal(["linux-x64", "win-x64"], coverage.Supported);
        Assert.False(coverage.Other);
        Assert.True(universalLock.Slice("win-x64").Supported);
        Assert.True(universalLock.Slice("linux-x64").Supported);
        Assert.False(universalLock.Slice(ResolutionTarget.Other).Supported);
    }

    [Fact]
    public void Lock_RegenerateReplacesLegacyV2AndKeepsOldFileOnFailure()
    {
        using var fixture = new Fixture();
        AddHello(fixture);
        fixture.WriteConfig("win-x64", new SpecFixture("hello", "[1.0.0]"));
        var client = new SeikoClient();
        client.Lock(fixture.Root, fixture.StoreDirectory);
        var lockPath = LockPath(fixture);
        var legacy = LockFile.Read(lockPath)!;
        var legacyBytes = JsonSerializer.SerializeToUtf8Bytes(
            legacy,
            SeikoJsonContext.Default.SeikoLock
        );
        Assert.Contains("\"schemaVersion\": 2", Encoding.UTF8.GetString(legacyBytes));
        File.WriteAllBytes(lockPath, legacyBytes);

        var oldError = Assert.Throws<SeikoException>(() =>
            client.Lock(fixture.Root, fixture.StoreDirectory)
        );
        Assert.Equal("io", oldError.Code);
        Assert.Contains("unsupported lock schemaVersion 2", oldError.Message);

        fixture.WriteConfig("win-x64", new SpecFixture("hello", "[9.0.0]"));
        Assert.Throws<SeikoException>(() =>
            client.Lock(fixture.Root, fixture.StoreDirectory, regenerate: true)
        );
        Assert.Equal(legacyBytes, File.ReadAllBytes(lockPath));

        fixture.WriteConfig("win-x64", new SpecFixture("hello", "[1.0.0]"));
        var result = client.Lock(fixture.Root, fixture.StoreDirectory, regenerate: true);
        Assert.True(result.Written);
        Assert.Equal(3, ReadLock(fixture).SchemaVersion);
        Assert.Contains("\"schemaVersion\": 3", File.ReadAllText(lockPath));
    }

    [Fact]
    public void Lock_CheckFailsOnSubstantiveChangeAndIgnoresCoverageFold()
    {
        using var fixture = new Fixture();
        fixture.AddSei(
            "hello",
            new VersionFixture
            {
                Version = "1.0.0",
                Artifacts = [new ArtifactFixture { Files = { ["hello.txt"] = "one" } }],
            },
            new VersionFixture
            {
                Version = "2.0.0",
                Artifacts = [new ArtifactFixture { Files = { ["hello.txt"] = "two" } }],
            }
        );
        fixture.WriteConfig("win-x64", new SpecFixture("hello"));
        var client = new SeikoClient();
        client.Lock(fixture.Root, fixture.StoreDirectory);
        var lockPath = LockPath(fixture);
        var before = File.ReadAllBytes(lockPath);
        Assert.Equal("2.0.0", ReadLock(fixture).Sei.Single().Version);

        var upToDate = client.Lock(fixture.Root, fixture.StoreDirectory, check: true);
        Assert.False(upToDate.Written);
        Assert.False(upToDate.Changed);
        Assert.Empty(upToDate.Changes);
        Assert.Equal(before, File.ReadAllBytes(lockPath));

        fixture.WriteConfig("win-x64", new SpecFixture("hello", "[1.0.0]"));
        var error = Assert.Throws<SeikoException>(() =>
            client.Lock(fixture.Root, fixture.StoreDirectory, check: true)
        );
        Assert.Equal("lock", error.Code);
        Assert.Contains("lock check failed", error.Message);
        Assert.Equal(before, File.ReadAllBytes(lockPath));

        // A lock that spells a folded platform classification out explicitly
        // still has the same slices as the fresh universal result.
        using var folded = new Fixture();
        AddHello(folded);
        folded.WriteConfig("win-x64", new SpecFixture("hello", "[1.0.0]"));
        client.Lock(folded.Root, folded.StoreDirectory);
        var foldedNode = ReadJson(LockPath(folded));
        foldedNode["coverage"] = new JsonObject
        {
            ["supported"] = new JsonArray("win-x64"),
            ["other"] = true,
        };
        File.WriteAllText(LockPath(folded), foldedNode.ToJsonString());

        var foldedResult = client.Lock(folded.Root, folded.StoreDirectory, check: true);
        Assert.False(foldedResult.Changed);
        Assert.Empty(foldedResult.Changes);

        // The same old lock whose unsupported platform becomes solvable does
        // fail the check: support changed from unsupported to solved.
        foldedNode["coverage"] = new JsonObject
        {
            ["unsupported"] = new JsonArray("osx-arm64"),
            ["other"] = true,
        };
        foldedNode["sei"]![0]!["artifacts"]![0]!["when"] = new JsonObject
        {
            ["other"] = true,
        };
        File.WriteAllText(LockPath(folded), foldedNode.ToJsonString());

        var supportError = Assert.Throws<SeikoException>(() =>
            client.Lock(folded.Root, folded.StoreDirectory, check: true)
        );
        Assert.Equal("lock", supportError.Code);
        Assert.Contains("support changed", supportError.Message);
        Assert.Contains("osx-arm64", supportError.Message);
    }

    [Fact]
    public void Lock_DryRunAndAtomicFailureLeaveExistingFileUntouched()
    {
        using var fixture = new Fixture();
        fixture.AddSei(
            "hello",
            new VersionFixture
            {
                Version = "1.0.0",
                Artifacts = [new ArtifactFixture { Files = { ["hello.txt"] = "one" } }],
            },
            new VersionFixture
            {
                Version = "2.0.0",
                Artifacts = [new ArtifactFixture { Files = { ["hello.txt"] = "two" } }],
            }
        );
        fixture.WriteConfig("win-x64", new SpecFixture("hello"));
        var client = new SeikoClient();
        var lockPath = LockPath(fixture);

        var firstPreview = client.Lock(
            fixture.Root,
            fixture.StoreDirectory,
            dryRun: true
        );
        Assert.False(firstPreview.Written);
        Assert.True(firstPreview.Changed);
        Assert.Contains("create lock", firstPreview.Changes[0]);
        Assert.False(File.Exists(lockPath));

        client.Lock(fixture.Root, fixture.StoreDirectory);
        var before = File.ReadAllBytes(lockPath);
        fixture.WriteConfig("win-x64", new SpecFixture("hello", "[1.0.0]"));
        var preview = client.Lock(fixture.Root, fixture.StoreDirectory, dryRun: true);
        Assert.False(preview.Written);
        Assert.True(preview.Changed);
        Assert.NotEmpty(preview.Changes);
        Assert.Equal(before, File.ReadAllBytes(lockPath));

        fixture.WriteConfig("win-x64", new SpecFixture("hello", "[9.0.0]"));
        Assert.Throws<SeikoException>(() =>
            client.Lock(fixture.Root, fixture.StoreDirectory)
        );
        Assert.Equal(before, File.ReadAllBytes(lockPath));
    }

    [Fact]
    public void Lock_CoverageShrinkFailsUnlessRegenerateIsExplicit()
    {
        using var fixture = new Fixture();
        AddMultiPlatformDemo(fixture);
        fixture.WriteConfig("win-x64", new SpecFixture("demo", "[1.0.0]"));
        var client = new SeikoClient();
        client.Lock(fixture.Root, fixture.StoreDirectory);
        var lockPath = LockPath(fixture);
        var before = File.ReadAllBytes(lockPath);
        Assert.True(ReadLock(fixture).Slice("linux-x64").Supported);

        RemoveArtifact(fixture, "demo", "1.0.0", "linux-x64");

        var error = Assert.Throws<SeikoException>(() =>
            client.Lock(fixture.Root, fixture.StoreDirectory)
        );
        Assert.Equal("resolve", error.Code);
        Assert.Contains("coverage would shrink", error.Message);
        Assert.Contains("linux-x64", error.Message);
        Assert.Equal(before, File.ReadAllBytes(lockPath));

        var regenerated = client.Lock(
            fixture.Root,
            fixture.StoreDirectory,
            regenerate: true
        );
        Assert.True(regenerated.Written);
        var lockFile = ReadLock(fixture);
        Assert.True(lockFile.Slice("win-x64").Supported);
        Assert.False(lockFile.Slice("linux-x64").Supported);
    }

    [Fact]
    public void Sync_ReusesLockUntilCurrentPlatformChangesThenResolvesAllPlatforms()
    {
        using var fixture = new Fixture();
        AddMultiPlatformDemo(fixture);
        fixture.WriteConfig("win-x64", new SpecFixture("demo", "[1.0.0]"));
        var client = new SeikoClient();
        client.Sync(fixture.Root, fixture.StoreDirectory);
        Assert.Equal("win1", File.ReadAllText(Path.Combine(fixture.Root, "demo.txt")));
        var lockPath = LockPath(fixture);
        var before = File.ReadAllBytes(lockPath);
        var oldLock = ReadLock(fixture);
        var oldLinuxSha = oldLock.Slice("linux-x64").Find("demo")!.Artifact.Sha256;
        var oldWinSha = oldLock.Slice("win-x64").Find("demo")!.Artifact.Sha256;
        Assert.NotEqual(oldLinuxSha, oldWinSha);

        MutateArtifact(fixture, "demo", "1.0.0", "linux-x64", "demo.txt", "linux2");
        var newLinuxSha = ArtifactSha(fixture, "demo", "1.0.0", "linux-x64");
        Assert.NotEqual(oldLinuxSha, newLinuxSha);

        var reused = client.Sync(fixture.Root, fixture.StoreDirectory);

        Assert.Equal(1, reused.SeiInstalled);
        Assert.Equal(before, File.ReadAllBytes(lockPath));
        Assert.Equal(oldLinuxSha, ReadLock(fixture).Slice("linux-x64").Find("demo")!.Artifact.Sha256);

        MutateArtifact(fixture, "demo", "1.0.0", "win-x64", "demo.txt", "win2");
        var newWinSha = ArtifactSha(fixture, "demo", "1.0.0", "win-x64");
        var updated = client.Sync(fixture.Root, fixture.StoreDirectory);

        Assert.Equal(1, updated.SeiInstalled);
        Assert.Equal("win2", File.ReadAllText(Path.Combine(fixture.Root, "demo.txt")));
        Assert.NotEqual(before, File.ReadAllBytes(lockPath));
        var current = ReadLock(fixture);
        Assert.Equal(newWinSha, current.Slice("win-x64").Find("demo")!.Artifact.Sha256);
        Assert.Equal(newLinuxSha, current.Slice("linux-x64").Find("demo")!.Artifact.Sha256);
    }

    [Fact]
    public void Sync_LockedComparesOnlyCurrentPlatformAndNeverWritesLock()
    {
        using var fixture = new Fixture();
        AddMultiPlatformDemo(fixture);
        fixture.WriteConfig("win-x64", new SpecFixture("demo", "[1.0.0]"));
        var client = new SeikoClient();
        client.Sync(fixture.Root, fixture.StoreDirectory);
        var lockPath = LockPath(fixture);
        var before = File.ReadAllBytes(lockPath);

        MutateArtifact(fixture, "demo", "1.0.0", "linux-x64", "demo.txt", "linux2");
        var locked = client.Sync(
            fixture.Root,
            fixture.StoreDirectory,
            mode: SyncMode.Locked
        );
        Assert.Equal(1, locked.SeiInstalled);
        Assert.Equal(before, File.ReadAllBytes(lockPath));
        Assert.Equal("win1", File.ReadAllText(Path.Combine(fixture.Root, "demo.txt")));

        MutateArtifact(fixture, "demo", "1.0.0", "win-x64", "demo.txt", "win2");
        var error = Assert.Throws<SeikoException>(() =>
            client.Sync(
                fixture.Root,
                fixture.StoreDirectory,
                mode: SyncMode.Locked
            )
        );
        Assert.Equal("lock", error.Code);
        Assert.Contains("--locked: lock is out of date", error.Message);
        Assert.Equal(before, File.ReadAllBytes(lockPath));
    }

    [Fact]
    public void Sync_RejectsCurrentPlatformOutsideExplicitTarget()
    {
        using var fixture = new Fixture();
        AddHello(fixture);
        fixture.WriteConfig("win-x64", new SpecFixture("hello", "[1.0.0]"));
        var client = new SeikoClient();
        client.Lock(fixture.Root, fixture.StoreDirectory, rids: ["linux-x64"]);
        var lockPath = LockPath(fixture);
        var before = File.ReadAllBytes(lockPath);

        var normal = Assert.Throws<SeikoException>(() =>
            client.Sync(fixture.Root, fixture.StoreDirectory)
        );
        Assert.Equal("lock", normal.Code);
        Assert.Contains("outside lock target", normal.Message);

        var locked = Assert.Throws<SeikoException>(() =>
            client.Sync(fixture.Root, fixture.StoreDirectory, mode: SyncMode.Locked)
        );
        Assert.Equal("lock", locked.Code);
        Assert.Contains("outside lock target", locked.Message);

        var frozen = Assert.Throws<SeikoException>(() =>
            client.Sync(fixture.Root, fixture.StoreDirectory, mode: SyncMode.Frozen)
        );
        Assert.Equal("lock", frozen.Code);
        Assert.Contains("linux-x64", frozen.Message);
        Assert.Contains("win-x64", frozen.Message);
        Assert.Equal(before, File.ReadAllBytes(lockPath));
    }

    [Fact]
    public void Sync_UnsupportedCurrentPlatformFailsWithoutWritingLockOrDeploying()
    {
        using var fixture = new Fixture();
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
                        Files = { ["demo.txt"] = "win1" },
                    },
                ],
            }
        );
        fixture.WriteConfig("linux-x64", new SpecFixture("demo"));
        var client = new SeikoClient();

        var error = Assert.Throws<SeikoException>(() =>
            client.Sync(fixture.Root, fixture.StoreDirectory)
        );

        Assert.Equal("resolve", error.Code);
        Assert.Contains("linux-x64", error.Message);
        Assert.Contains("no solution", error.Message);
        Assert.False(File.Exists(LockPath(fixture)));
        Assert.False(File.Exists(Path.Combine(fixture.Root, ".seiko", "state.json")));
        Assert.False(File.Exists(Path.Combine(fixture.Root, "demo.txt")));
    }

    [Fact]
    public void Sync_UnsupportedCurrentPlatformInLockFailsForEveryDeployMode()
    {
        using var fixture = new Fixture();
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
                        Files = { ["demo.txt"] = "win1" },
                    },
                ],
            }
        );
        fixture.WriteConfig("linux-x64", new SpecFixture("demo"));
        var client = new SeikoClient();
        client.Lock(fixture.Root, fixture.StoreDirectory);
        var lockPath = LockPath(fixture);
        var before = File.ReadAllBytes(lockPath);
        Assert.False(ReadLock(fixture).Slice("linux-x64").Supported);

        foreach (var mode in new[] { SyncMode.Normal, SyncMode.Locked, SyncMode.Frozen })
        {
            var error = Assert.Throws<SeikoException>(() =>
                client.Sync(fixture.Root, fixture.StoreDirectory, mode: mode)
            );

            Assert.Equal("resolve", error.Code);
            Assert.Contains("linux-x64", error.Message);
            Assert.Contains("no solution", error.Message);
            Assert.Equal(before, File.ReadAllBytes(lockPath));
            Assert.False(File.Exists(Path.Combine(fixture.Root, ".seiko", "state.json")));
            Assert.False(File.Exists(Path.Combine(fixture.Root, "demo.txt")));
        }
    }

    [Fact]
    public void Add_DefaultDeployRejectsUnsupportedCurrentPlatformAndRollsBack()
    {
        using var fixture = new Fixture();
        fixture.WriteConfig("linux-x64");
        var configPath = Path.Combine(fixture.Root, "seiko.conf");
        var configBefore = File.ReadAllBytes(configPath);
        var fresh = fixture.WriteOrigin(
            "fresh",
            "1.0.0",
            "fresh.txt",
            "fresh",
            rid: "win-x64",
            fileName: "fresh-win.sei"
        );
        var client = new SeikoClient();

        var error = Assert.Throws<SeikoException>(() =>
            client.Add(
                fixture.Root,
                fixture.Rel(fresh),
                storeRoot: fixture.StoreDirectory
            )
        );

        Assert.Equal("resolve", error.Code);
        Assert.Contains("linux-x64", error.Message);
        Assert.Contains("no solution", error.Message);
        Assert.Equal(configBefore, File.ReadAllBytes(configPath));
        Assert.False(File.Exists(LockPath(fixture)));
        Assert.False(File.Exists(Path.Combine(fixture.Root, ".seiko", "state.json")));
        Assert.False(File.Exists(Path.Combine(fixture.Root, "fresh.txt")));
    }

    [Fact]
    public void Sync_CurrentPlatformOriginallyUnsupportedCanBecomeSupported()
    {
        using var fixture = new Fixture();
        fixture.AddSei(
            "demo",
            new VersionFixture
            {
                Version = "1.0.0",
                Artifacts =
                [
                    new ArtifactFixture
                    {
                        Rid = "linux-x64",
                        Files = { ["demo.txt"] = "linux1" },
                    },
                ],
            }
        );
        fixture.WriteConfig("win-x64", new SpecFixture("demo"));
        var client = new SeikoClient();
        client.Lock(fixture.Root, fixture.StoreDirectory);

        var initial = ReadLock(fixture);
        Assert.False(initial.Slice("win-x64").Supported);
        Assert.True(initial.Slice("linux-x64").Supported);
        Assert.False(File.Exists(Path.Combine(fixture.Root, "demo.txt")));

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
                        Files = { ["demo.txt"] = "win2" },
                    },
                ],
            }
        );

        var second = client.Sync(fixture.Root, fixture.StoreDirectory);

        Assert.Equal(1, second.SeiInstalled);
        Assert.Equal("win2", File.ReadAllText(Path.Combine(fixture.Root, "demo.txt")));
        var updated = ReadLock(fixture);
        Assert.True(updated.Slice("win-x64").Supported);
        var win = updated.Slice("win-x64").Find("demo")!;
        Assert.Equal("2.0.0", win.Version);
        var linux = updated.Slice("linux-x64").Find("demo")!;
        Assert.Equal("1.0.0", linux.Version);
    }

    [Fact]
    public void Offline_LockCheckUsesLocalCacheMarksResultAndReportsIncomplete()
    {
        using var fixture = new Fixture();
        using var server = new TestHttpServer(fixture.SourceDirectory);
        AddHello(fixture);
        fixture.WriteHttpConfig(server.BaseUrl, "win-x64", new SpecFixture("hello", "[1.0.0]"));
        var client = new SeikoClient();
        client.Lock(fixture.Root, fixture.StoreDirectory);
        var lockPath = LockPath(fixture);
        var before = File.ReadAllBytes(lockPath);
        var requestsBefore = server.Requests.Count;

        var check = client.Lock(fixture.Root, fixture.StoreDirectory, check: true, offline: true);

        Assert.False(check.Written);
        Assert.False(check.Changed);
        Assert.True(check.OfflineCacheBased);
        Assert.Contains(SeikoClient.OfflineCacheWarning, check.Warnings);
        Assert.Equal(requestsBefore, server.Requests.Count);
        Assert.Equal(before, File.ReadAllBytes(lockPath));

        File.Delete(
            MetadataCache.PathFor(
                fixture.StoreDirectory,
                server.BaseUrl.TrimEnd('/') + "/sei/hello.json"
            )
        );
        var error = Assert.Throws<SeikoException>(() =>
            client.Lock(fixture.Root, fixture.StoreDirectory, check: true, offline: true)
        );
        Assert.Contains("validation incomplete", error.Message);
        Assert.Contains("hello", error.Message);
        Assert.Equal(before, File.ReadAllBytes(lockPath));
    }

    [Fact]
    public void Offline_LockWriteRejectsRemoteCacheButAllowsPureLocalSources()
    {
        using var remote = new Fixture();
        using var server = new TestHttpServer(remote.SourceDirectory);
        AddHello(remote);
        remote.WriteHttpConfig(server.BaseUrl, "win-x64", new SpecFixture("hello", "[1.0.0]"));
        var client = new SeikoClient();
        client.Lock(remote.Root, remote.StoreDirectory);
        var lockPath = LockPath(remote);
        var before = File.ReadAllBytes(lockPath);

        var remoteError = Assert.Throws<SeikoException>(() =>
            client.Lock(remote.Root, remote.StoreDirectory, offline: true)
        );
        Assert.Equal("source", remoteError.Code);
        Assert.Contains("cannot use remote metadata", remoteError.Message);
        Assert.Contains("local sources and origin files", remoteError.Message);
        Assert.Equal(before, File.ReadAllBytes(lockPath));

        using var local = new Fixture();
        AddHello(local);
        local.WriteConfig("win-x64", new SpecFixture("hello", "[1.0.0]"));
        var localResult = client.Lock(local.Root, local.StoreDirectory, offline: true);
        Assert.True(localResult.Written);
        Assert.Equal("hello", ReadLock(local).Sei.Single().Name);

        using var origin = new Fixture();
        origin.WriteConfig("win-x64");
        var file = origin.WriteOrigin("hello", "1.0.0", "hello.txt", "origin");
        var added = client.Add(
            origin.Root,
            origin.Rel(file),
            storeRoot: origin.StoreDirectory,
            offline: true,
            noSync: true
        );
        Assert.Equal(0, added.FilesDeployed);
        Assert.Equal("hello", ReadLock(origin).Sei.Single().Name);
    }

    [Fact]
    public void OfflineLocalAddNoSync_AllowsPlatformOtherThanConfiguredDevice()
    {
        using var fixture = new Fixture();
        fixture.WriteConfig("win-x64");
        var file = fixture.WriteOrigin(
            "demo",
            "1.0.0",
            "demo.txt",
            "linux",
            rid: "linux-x64"
        );
        var client = new SeikoClient();
        var configPath = Path.Combine(fixture.Root, "seiko.conf");
        var beforeConfig = File.ReadAllBytes(configPath);

        var preview = client.Add(
            fixture.Root,
            fixture.Rel(file),
            storeRoot: fixture.StoreDirectory,
            dryRun: true,
            noSync: true,
            offline: true
        );

        Assert.NotNull(preview.Preview);
        Assert.Empty(preview.Preview!.DeploymentChanges);
        Assert.Contains(
            preview.Preview.LockChanges,
            item =>
                item.Action == "add"
                && item.Name == "demo"
                && item.Platform == "linux-x64"
        );
        Assert.Equal(beforeConfig, File.ReadAllBytes(configPath));
        Assert.False(File.Exists(LockPath(fixture)));

        var actual = client.Add(
            fixture.Root,
            fixture.Rel(file),
            storeRoot: fixture.StoreDirectory,
            noSync: true,
            offline: true
        );

        Assert.Equal(0, actual.FilesDeployed);
        var locked = ReadLock(fixture);
        Assert.Equal("1.0.0", locked.Slice("linux-x64").Find("demo")!.Version);
        var config = ConfigLoader.Load(fixture.Root);
        Assert.Contains(config.Sei, spec => spec.Name == "demo");
        Assert.Contains(config.Origin, origin => origin.Name == "demo");
        Assert.False(File.Exists(Path.Combine(fixture.Root, "demo.txt")));
    }

    [Fact]
    public void Offline_SyncLockedAndFrozenCarryLocalCacheWarning()
    {
        using var fixture = new Fixture();
        using var server = new TestHttpServer(fixture.SourceDirectory);
        AddHello(fixture);
        fixture.WriteHttpConfig(server.BaseUrl, "win-x64", new SpecFixture("hello", "[1.0.0]"));
        var client = new SeikoClient();
        client.Sync(fixture.Root, fixture.StoreDirectory);
        var lockPath = LockPath(fixture);
        var before = File.ReadAllBytes(lockPath);

        var locked = client.Sync(
            fixture.Root,
            fixture.StoreDirectory,
            mode: SyncMode.Locked,
            offline: true
        );
        Assert.Contains(SeikoClient.OfflineCacheWarning, locked.Warnings);
        Assert.Equal(before, File.ReadAllBytes(lockPath));

        var frozen = client.Sync(
            fixture.Root,
            fixture.StoreDirectory,
            mode: SyncMode.Frozen,
            offline: true
        );
        Assert.Contains(SeikoClient.OfflineCacheWarning, frozen.Warnings);
        Assert.Equal(before, File.ReadAllBytes(lockPath));
    }

    [Fact]
    public void NoSyncUpdateDryRunOffline_CarriesLocalCacheWarning()
    {
        using var fixture = new Fixture();
        using var server = new TestHttpServer(fixture.SourceDirectory);
        AddHello(fixture);
        AddHello(fixture, "2.0.0", "two");
        fixture.WriteHttpConfig(server.BaseUrl, "win-x64", new SpecFixture("hello", "[1.0.0]"));
        var client = new SeikoClient();
        client.Sync(fixture.Root, fixture.StoreDirectory);
        fixture.WriteHttpConfig(server.BaseUrl, "win-x64", new SpecFixture("hello", "*"));
        var requestsBefore = server.Requests.Count;

        var preview = client.Update(
            fixture.Root,
            "hello",
            storeRoot: fixture.StoreDirectory,
            dryRun: true,
            noSync: true,
            offline: true
        );

        Assert.NotNull(preview.Preview);
        Assert.Contains(SeikoClient.OfflineCacheWarning, preview.Warnings);
        Assert.Contains(SeikoClient.OfflineCacheWarning, preview.Preview!.Warnings);
        Assert.Contains(
            preview.Preview.LockChanges,
            item => item.Action == "update" && item.Name == "hello" && item.To == "2.0.0"
        );

        var env = new Dictionary<string, string> { ["SEIKO_STORE"] = fixture.StoreDirectory };
        var (stdout, stderr, exitCode) = Cli.Run(
            [
                "update",
                "hello",
                "--no-sync",
                "--dry-run",
                "--offline",
                "--root",
                fixture.Root,
                "--store",
                fixture.StoreDirectory,
                "--json",
                "--quiet",
            ],
            env
        );

        Assert.True(exitCode == 0, $"exit {exitCode}\nstderr:\n{stderr}\nstdout:\n{stdout}");
        Assert.True(string.IsNullOrEmpty(stderr), $"stderr:\n{stderr}");
        var data = JsonNode.Parse(stdout)!["data"]!.AsObject();
        Assert.Contains(
            data["warnings"]!.AsArray(),
            warning => warning!.GetValue<string>() == SeikoClient.OfflineCacheWarning
        );
        Assert.Contains(
            data["lockChanges"]!.AsArray(),
            change =>
                change!["action"]!.GetValue<string>() == "update"
                && change["name"]!.GetValue<string>() == "hello"
                && change["to"]!.GetValue<string>() == "2.0.0"
        );
        Assert.Equal(requestsBefore, server.Requests.Count);

        var (human, humanErr, humanExit) = Cli.Run(
            [
                "update",
                "hello",
                "--no-sync",
                "--dry-run",
                "--offline",
                "--root",
                fixture.Root,
                "--store",
                fixture.StoreDirectory,
                "--quiet",
            ],
            env
        );

        Assert.True(
            humanExit == 0,
            $"exit {humanExit}\nstderr:\n{humanErr}\nstdout:\n{human}"
        );
        Assert.True(string.IsNullOrEmpty(humanErr), $"stderr:\n{humanErr}");
        Assert.Contains($"warning\t{SeikoClient.OfflineCacheWarning}", human);
        Assert.Contains("hello 1.0.0 → 2.0.0", human);
        Assert.Equal(requestsBefore, server.Requests.Count);
    }

    [Fact]
    public void NoSync_AddUpdatesDeclarationAndLockWithoutDeployOrArtifactDownload()
    {
        using var fixture = new Fixture();
        using var server = new TestHttpServer(fixture.SourceDirectory);
        AddHello(fixture);
        fixture.WriteHttpConfig(server.BaseUrl, "win-x64");
        var client = new SeikoClient();

        var result = client.Add(
            fixture.Root,
            "hello",
            storeRoot: fixture.StoreDirectory,
            noSync: true
        );

        Assert.Equal(0, result.FilesDeployed);
        Assert.Equal("hello", ReadLock(fixture).Sei.Single().Name);
        Assert.Equal(["hello"], ReadLock(fixture).Direct);
        Assert.Contains(
            ConfigLoader.Load(fixture.Root).Sei,
            spec => spec.Name == "hello"
        );
        Assert.False(File.Exists(Path.Combine(fixture.Root, "hello.txt")));
        Assert.False(File.Exists(Path.Combine(fixture.Root, ".seiko", "state.json")));
        Assert.False(Directory.Exists(Path.Combine(fixture.Root, ".seiko", "generations")));
        var paths = server.Requests.Select(request => request.Path).ToList();
        Assert.Contains("/sei/hello.json", paths);
        Assert.DoesNotContain(paths, path => path.StartsWith("/artifacts/", StringComparison.Ordinal));
    }

    [Fact]
    public void NoSync_AddSolvesOtherPlatformsWhenCurrentPlatformIsUnsupported()
    {
        using var fixture = new Fixture();
        fixture.AddSei(
            "demo",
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
        fixture.WriteConfig("win-x64");
        var client = new SeikoClient();

        var result = client.Add(
            fixture.Root,
            "demo",
            storeRoot: fixture.StoreDirectory,
            noSync: true
        );

        Assert.Equal(0, result.FilesDeployed);
        var lockFile = ReadLock(fixture);
        Assert.Equal(["demo"], lockFile.Direct);
        Assert.True(lockFile.Slice("linux-x64").Supported);
        Assert.False(lockFile.Slice("win-x64").Supported);
        Assert.False(File.Exists(Path.Combine(fixture.Root, "demo.txt")));
    }

    [Fact]
    public void NoSync_FailureRollsBackDeclarationAndLock()
    {
        using var fixture = new Fixture();
        AddHello(fixture);
        fixture.WriteConfig("win-x64", new SpecFixture("hello", "[1.0.0]"));
        var client = new SeikoClient();
        client.Sync(fixture.Root, fixture.StoreDirectory);
        var configPath = Path.Combine(fixture.Root, "seiko.conf");
        var lockPath = LockPath(fixture);
        var configBefore = File.ReadAllBytes(configPath);
        var lockBefore = File.ReadAllBytes(lockPath);
        var origin = fixture.WriteOrigin(
            "broken",
            "1.0.0",
            "broken.txt",
            "broken",
            dependencies: [("missing", null)]
        );

        Assert.Throws<SeikoException>(() =>
            client.Add(
                fixture.Root,
                fixture.Rel(origin),
                storeRoot: fixture.StoreDirectory,
                noSync: true
            )
        );

        Assert.Equal(configBefore, File.ReadAllBytes(configPath));
        Assert.Equal(lockBefore, File.ReadAllBytes(lockPath));
        Assert.Equal("hello", ReadLock(fixture).Sei.Single().Name);
        Assert.Equal("hello", File.ReadAllText(Path.Combine(fixture.Root, "hello.txt")));
    }

    [Fact]
    public void NoSync_UpdateAndRemoveRewriteLockWithoutDeployingOrAddingGeneration()
    {
        using var fixture = new Fixture();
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
        var statePath = Path.Combine(fixture.Root, ".seiko", "state.json");
        var stateBefore = File.ReadAllBytes(statePath);

        var updated = client.Update(
            fixture.Root,
            "hello",
            latest: true,
            storeRoot: fixture.StoreDirectory,
            noSync: true
        );

        Assert.Equal(0, updated.FilesDeployed);
        Assert.Equal("2.0.0", ReadLock(fixture).Sei.Single().Version);
        Assert.Equal("[2.0.0]", ConfigLoader.Load(fixture.Root).Sei.Single().Version);
        Assert.Equal("v1", File.ReadAllText(Path.Combine(fixture.Root, "hello.txt")));
        Assert.Equal(stateBefore, File.ReadAllBytes(statePath));
        Assert.Single(Directory.GetDirectories(Path.Combine(fixture.Root, ".seiko", "generations")));

        var removed = client.Remove(
            fixture.Root,
            "hello",
            storeRoot: fixture.StoreDirectory,
            noSync: true
        );

        Assert.Equal(0, removed.FilesDeployed);
        Assert.Empty(ReadLock(fixture).Sei);
        Assert.Empty(ConfigLoader.Load(fixture.Root).Sei);
        Assert.Equal("v1", File.ReadAllText(Path.Combine(fixture.Root, "hello.txt")));
        Assert.Equal(stateBefore, File.ReadAllBytes(statePath));
        Assert.Single(Directory.GetDirectories(Path.Combine(fixture.Root, ".seiko", "generations")));
    }

    [Fact]
    public void NoSyncUpdateDryRun_PreviewsFullLockOutsideCurrentPlatformWithoutDeployment()
    {
        using var fixture = new Fixture();
        fixture.AddSei(
            "demo",
            new VersionFixture
            {
                Version = "1.0.0",
                Artifacts = [new ArtifactFixture { Files = { ["demo.txt"] = "v1" } }],
            }
        );
        fixture.WriteConfig("win-x64", new SpecFixture("demo"));
        var client = new SeikoClient();
        client.Lock(fixture.Root, fixture.StoreDirectory, rids: ["linux-x64"]);
        fixture.AddSei(
            "demo",
            new VersionFixture
            {
                Version = "2.0.0",
                Artifacts = [new ArtifactFixture { Files = { ["demo.txt"] = "v2" } }],
            }
        );
        var configBefore = File.ReadAllBytes(Path.Combine(fixture.Root, "seiko.conf"));
        var lockBefore = File.ReadAllBytes(LockPath(fixture));

        var preview = client.Update(
            fixture.Root,
            "demo",
            storeRoot: fixture.StoreDirectory,
            dryRun: true,
            noSync: true
        );

        Assert.NotNull(preview.Preview);
        Assert.Empty(preview.Preview!.DeploymentChanges);
        var change = Assert.Single(
            preview.Preview.LockChanges,
            item => item.Action == "update" && item.Name == "demo"
        );
        Assert.Equal("1.0.0", change.From);
        Assert.Equal("2.0.0", change.To);
        Assert.Equal("linux-x64", change.Platform);
        Assert.Equal(configBefore, File.ReadAllBytes(Path.Combine(fixture.Root, "seiko.conf")));
        Assert.Equal(lockBefore, File.ReadAllBytes(LockPath(fixture)));
        Assert.Equal("2.0.0", preview.LockV3!.Slice("linux-x64").Find("demo")!.Version);

        var actual = client.Update(
            fixture.Root,
            "demo",
            storeRoot: fixture.StoreDirectory,
            noSync: true
        );

        Assert.Equal(0, actual.FilesDeployed);
        Assert.Equal(
            V3.LockFile.Serialize(preview.LockV3!),
            V3.LockFile.Serialize(ReadLock(fixture))
        );
        Assert.False(File.Exists(Path.Combine(fixture.Root, "demo.txt")));
    }

    [Fact]
    public void NoSyncAddDryRun_PreviewsFullLockOutsideCurrentPlatformWithoutDeployment()
    {
        using var fixture = new Fixture();
        fixture.AddSei(
            "demo",
            new VersionFixture
            {
                Version = "1.0.0",
                Artifacts = [new ArtifactFixture { Files = { ["demo.txt"] = "demo" } }],
            }
        );
        fixture.WriteConfig("win-x64", new SpecFixture("demo"));
        var client = new SeikoClient();
        client.Lock(fixture.Root, fixture.StoreDirectory, rids: ["linux-x64"]);
        fixture.AddSei(
            "extra",
            new VersionFixture
            {
                Version = "1.0.0",
                Artifacts = [new ArtifactFixture { Files = { ["extra.txt"] = "extra" } }],
            }
        );
        var configBefore = File.ReadAllBytes(Path.Combine(fixture.Root, "seiko.conf"));
        var lockBefore = File.ReadAllBytes(LockPath(fixture));

        var preview = client.AddMany(
            fixture.Root,
            ["extra"],
            storeRoot: fixture.StoreDirectory,
            dryRun: true,
            noSync: true
        );

        Assert.NotNull(preview.Preview);
        Assert.Empty(preview.Preview!.DeploymentChanges);
        Assert.Contains(
            preview.Preview.LockChanges,
            item =>
                item.Action == "add"
                && item.Name == "extra"
                && item.To == "1.0.0"
                && item.Platform == "linux-x64"
        );
        Assert.Equal(configBefore, File.ReadAllBytes(Path.Combine(fixture.Root, "seiko.conf")));
        Assert.Equal(lockBefore, File.ReadAllBytes(LockPath(fixture)));

        var actual = client.AddMany(
            fixture.Root,
            ["extra"],
            storeRoot: fixture.StoreDirectory,
            noSync: true
        );

        Assert.Equal(0, actual.FilesDeployed);
        Assert.Equal(
            V3.LockFile.Serialize(preview.LockV3!),
            V3.LockFile.Serialize(ReadLock(fixture))
        );
        Assert.False(File.Exists(Path.Combine(fixture.Root, "extra.txt")));
    }

    [Fact]
    public void NoSyncRemoveDryRun_PreviewsFullLockOutsideCurrentPlatformWithoutDeployment()
    {
        using var fixture = new Fixture();
        fixture.AddSei(
            "demo",
            new VersionFixture
            {
                Version = "1.0.0",
                Artifacts = [new ArtifactFixture { Files = { ["demo.txt"] = "demo" } }],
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
            new SpecFixture("demo"),
            new SpecFixture("extra")
        );
        var client = new SeikoClient();
        client.Lock(fixture.Root, fixture.StoreDirectory, rids: ["linux-x64"]);
        var configBefore = File.ReadAllBytes(Path.Combine(fixture.Root, "seiko.conf"));
        var lockBefore = File.ReadAllBytes(LockPath(fixture));

        var preview = client.Remove(
            fixture.Root,
            "extra",
            storeRoot: fixture.StoreDirectory,
            dryRun: true,
            noSync: true
        );

        Assert.NotNull(preview.Preview);
        Assert.Empty(preview.Preview!.DeploymentChanges);
        Assert.Contains(
            preview.Preview.LockChanges,
            item =>
                item.Action == "remove"
                && item.Name == "extra"
                && item.From == "1.0.0"
                && item.Platform == "linux-x64"
        );
        Assert.Equal(configBefore, File.ReadAllBytes(Path.Combine(fixture.Root, "seiko.conf")));
        Assert.Equal(lockBefore, File.ReadAllBytes(LockPath(fixture)));

        var actual = client.Remove(
            fixture.Root,
            "extra",
            storeRoot: fixture.StoreDirectory,
            noSync: true
        );

        Assert.Equal(0, actual.FilesDeployed);
        Assert.Equal(
            V3.LockFile.Serialize(preview.LockV3!),
            V3.LockFile.Serialize(ReadLock(fixture))
        );
        Assert.False(File.Exists(Path.Combine(fixture.Root, "extra.txt")));
    }

    [Fact]
    public void NoSyncUpdateDryRun_OnCoveredPlatformStillHasEmptyDeploymentChanges()
    {
        using var fixture = new Fixture();
        fixture.AddSei(
            "demo",
            new VersionFixture
            {
                Version = "1.0.0",
                Artifacts = [new ArtifactFixture { Files = { ["demo.txt"] = "v1" } }],
            }
        );
        fixture.WriteConfig("win-x64", new SpecFixture("demo"));
        var client = new SeikoClient();
        client.Sync(fixture.Root, fixture.StoreDirectory);
        fixture.AddSei(
            "demo",
            new VersionFixture
            {
                Version = "2.0.0",
                Artifacts = [new ArtifactFixture { Files = { ["demo.txt"] = "v2" } }],
            }
        );
        var configBefore = File.ReadAllBytes(Path.Combine(fixture.Root, "seiko.conf"));
        var lockBefore = File.ReadAllBytes(LockPath(fixture));
        var stateBefore = File.ReadAllBytes(
            Path.Combine(fixture.Root, ".seiko", "state.json")
        );

        var preview = client.Update(
            fixture.Root,
            "demo",
            storeRoot: fixture.StoreDirectory,
            dryRun: true,
            noSync: true
        );

        Assert.NotNull(preview.Preview);
        Assert.Empty(preview.Preview!.DeploymentChanges);
        Assert.Contains(
            preview.Preview.LockChanges,
            item =>
                item.Action == "update"
                && item.Name == "demo"
                && item.To == "2.0.0"
        );
        Assert.Equal("v1", File.ReadAllText(Path.Combine(fixture.Root, "demo.txt")));
        Assert.Equal(configBefore, File.ReadAllBytes(Path.Combine(fixture.Root, "seiko.conf")));
        Assert.Equal(lockBefore, File.ReadAllBytes(LockPath(fixture)));
        Assert.Equal(
            stateBefore,
            File.ReadAllBytes(Path.Combine(fixture.Root, ".seiko", "state.json"))
        );

        var actual = client.Update(
            fixture.Root,
            "demo",
            storeRoot: fixture.StoreDirectory,
            noSync: true
        );

        Assert.Equal(0, actual.FilesDeployed);
        Assert.Equal(
            V3.LockFile.Serialize(preview.LockV3!),
            V3.LockFile.Serialize(ReadLock(fixture))
        );
        Assert.Equal("v1", File.ReadAllText(Path.Combine(fixture.Root, "demo.txt")));
    }

    [Theory]
    [InlineData("missing-rid")]
    [InlineData("corrupt")]
    public void NoSyncUpdateDryRun_ToleratesUnreadableDeploymentState(string damage)
    {
        using var fixture = new Fixture();
        fixture.AddSei(
            "demo",
            new VersionFixture
            {
                Version = "1.0.0",
                Artifacts = [new ArtifactFixture { Files = { ["demo.txt"] = "v1" } }],
            }
        );
        fixture.WriteConfig("win-x64", new SpecFixture("demo"));
        var client = new SeikoClient();
        client.Sync(fixture.Root, fixture.StoreDirectory);
        fixture.AddSei(
            "demo",
            new VersionFixture
            {
                Version = "2.0.0",
                Artifacts = [new ArtifactFixture { Files = { ["demo.txt"] = "v2" } }],
            }
        );
        var statePath = Path.Combine(fixture.Root, ".seiko", "state.json");
        if (damage == "missing-rid")
        {
            var node = JsonNode.Parse(File.ReadAllText(statePath))!.AsObject();
            node.Remove("rid");
            File.WriteAllText(statePath, node.ToJsonString());
        }
        else
        {
            File.WriteAllText(statePath, "{");
        }

        var stateBefore = File.ReadAllBytes(statePath);
        var configBefore = File.ReadAllBytes(Path.Combine(fixture.Root, "seiko.conf"));
        var lockBefore = File.ReadAllBytes(LockPath(fixture));

        var preview = client.Update(
            fixture.Root,
            "demo",
            storeRoot: fixture.StoreDirectory,
            dryRun: true,
            noSync: true
        );

        Assert.NotNull(preview.Preview);
        Assert.Empty(preview.Preview!.DeploymentChanges);
        Assert.Contains(
            preview.Preview.LockChanges,
            item =>
                item.Action == "update"
                && item.Name == "demo"
                && item.To == "2.0.0"
        );
        Assert.Equal(stateBefore, File.ReadAllBytes(statePath));
        Assert.Equal(configBefore, File.ReadAllBytes(Path.Combine(fixture.Root, "seiko.conf")));
        Assert.Equal(lockBefore, File.ReadAllBytes(LockPath(fixture)));

        var actual = client.Update(
            fixture.Root,
            "demo",
            storeRoot: fixture.StoreDirectory,
            noSync: true
        );

        Assert.Equal(0, actual.FilesDeployed);
        Assert.Equal(stateBefore, File.ReadAllBytes(statePath));
        Assert.Equal("v1", File.ReadAllText(Path.Combine(fixture.Root, "demo.txt")));
        Assert.Equal(
            V3.LockFile.Serialize(preview.LockV3!),
            V3.LockFile.Serialize(ReadLock(fixture))
        );
    }

    [Fact]
    public void Sync_NuGetStyleNamesRoundTripThroughRelationsAndLock()
    {
        using var fixture = new Fixture();
        fixture.AddSei(
            "core.lib-2",
            new VersionFixture
            {
                Version = "1.0.0",
                Artifacts = [new ArtifactFixture { Files = { ["core.txt"] = "core" } }],
            }
        );
        fixture.AddSei(
            "app_1",
            new VersionFixture
            {
                Version = "1.0.0",
                Dependencies = [new DepFixture("core.lib-2", "[1.0.0]")],
                Artifacts = [new ArtifactFixture { Files = { ["app.txt"] = "app" } }],
            }
        );
        fixture.WriteConfig("win-x64", new SpecFixture("app_1", "[1.0.0]"));
        new SeikoClient().Sync(fixture.Root, fixture.StoreDirectory);

        var text = File.ReadAllText(LockPath(fixture));
        var parsed = V3.LockFile.Parse(text);
        Assert.Equal(text, V3.LockFile.Serialize(parsed));
        var app = parsed.Slice("win-x64").Find("app_1")!;
        var dependency = Assert.Single(app.Package.Dependencies);
        Assert.Equal("core.lib-2", dependency.Name);
        Assert.Equal("[1.0.0]", dependency.Version);
        Assert.Contains("\"core.lib-2@[1.0.0]\"", text);
        Assert.NotNull(parsed.Slice("win-x64").Find("core.lib-2"));
    }

    [Fact]
    public void CliLock_JsonCheckAndConflictingFlagsUseTheExpectedContract()
    {
        using var fixture = new Fixture();
        AddHello(fixture);
        fixture.WriteConfig("win-x64", new SpecFixture("hello", "[1.0.0]"));

        var (stdout, stderr, exitCode) = Cli.Run([
            "lock",
            "--root",
            fixture.Root,
            "--store",
            fixture.StoreDirectory,
            "--json",
            "--quiet",
        ]);

        Assert.Equal(0, exitCode);
        Assert.DoesNotContain("sk:", stderr);
        var data = JsonNode.Parse(stdout)!["data"]!;
        Assert.True(data["written"]!.GetValue<bool>());
        Assert.True(data["changed"]!.GetValue<bool>());
        Assert.False(data["offlineCacheBased"]!.GetValue<bool>());
        Assert.False(data.AsObject().ContainsKey("changes"));
        Assert.NotEmpty(data["lockChanges"]!.AsArray());
        Assert.Empty(data["deploymentChanges"]!.AsArray());
        Assert.True(File.Exists(LockPath(fixture)));
        Assert.False(File.Exists(Path.Combine(fixture.Root, "hello.txt")));

        var (checkOut, checkErr, checkExit) = Cli.Run([
            "lock",
            "--root",
            fixture.Root,
            "--store",
            fixture.StoreDirectory,
            "--check",
            "--json",
            "--quiet",
        ]);

        Assert.Equal(0, checkExit);
        Assert.DoesNotContain("sk:", checkErr);
        var checkData = JsonNode.Parse(checkOut)!["data"]!;
        Assert.False(checkData["written"]!.GetValue<bool>());
        Assert.False(checkData["changed"]!.GetValue<bool>());
        Assert.False(checkData.AsObject().ContainsKey("changes"));
        Assert.Empty(checkData["lockChanges"]!.AsArray());
        Assert.Empty(checkData["deploymentChanges"]!.AsArray());

        var (conflictOut, _, conflictExit) = Cli.Run([
            "lock",
            "--root",
            fixture.Root,
            "--store",
            fixture.StoreDirectory,
            "--rid",
            "win-x64",
            "--universal",
            "--json",
            "--quiet",
        ]);

        Assert.Equal(2, conflictExit);
        Assert.Equal("usage", JsonNode.Parse(conflictOut)!["error"]!["code"]!.GetValue<string>());
    }

    [Fact]
    public void CompatLockReader_AcceptsUtf8BomForV3AndLegacyLocks()
    {
        using var fixture = new Fixture();
        AddHello(fixture);
        fixture.WriteConfig("win-x64", new SpecFixture("hello", "[1.0.0]"));
        var client = new SeikoClient();
        client.Lock(fixture.Root, fixture.StoreDirectory);
        var lockPath = LockPath(fixture);

        File.WriteAllBytes(
            lockPath,
            new byte[] { 0xEF, 0xBB, 0xBF }.Concat(File.ReadAllBytes(lockPath)).ToArray()
        );

        var full = LockFile.ReadV3(lockPath);
        Assert.NotNull(full);
        Assert.Equal(["hello"], full!.Sei.Select(sei => sei.Name));
        Assert.Equal(
            V3.LockFile.Serialize(full),
            V3.LockFile.Serialize(V3.LockFile.Read(lockPath)!)
        );
        var legacy = LockFile.Read(lockPath);
        Assert.NotNull(legacy);
        Assert.Equal(["hello"], legacy!.Sei.Select(sei => sei.Name));

        var legacyBytes = JsonSerializer.SerializeToUtf8Bytes(
            legacy,
            SeikoJsonContext.Default.SeikoLock
        );
        File.WriteAllBytes(
            lockPath,
            new byte[] { 0xEF, 0xBB, 0xBF }.Concat(legacyBytes).ToArray()
        );

        Assert.Null(LockFile.ReadV3(lockPath));
        var parsedLegacy = LockFile.Read(lockPath);
        Assert.NotNull(parsedLegacy);
        Assert.Equal(["hello"], parsedLegacy!.Sei.Select(sei => sei.Name));
    }

    [Fact]
    public void CacheClean_AcceptsUtf8BomV3RootLock()
    {
        using var fixture = new Fixture();
        AddHello(fixture);
        fixture.WriteConfig("win-x64", new SpecFixture("hello", "[1.0.0]"));
        var client = new SeikoClient();
        client.Sync(fixture.Root, fixture.StoreDirectory);
        var digest = Assert.Single(ReadLock(fixture).Sei).Artifacts.Single().Sha256;
        var stale = Path.Combine(fixture.StoreDirectory, new string('a', 64));
        Directory.CreateDirectory(stale);
        File.WriteAllText(Path.Combine(stale, "junk"), "junk");
        var lockPath = LockPath(fixture);
        File.WriteAllBytes(
            lockPath,
            new byte[] { 0xEF, 0xBB, 0xBF }.Concat(File.ReadAllBytes(lockPath)).ToArray()
        );

        var clean = client.CacheClean(fixture.Root, fixture.StoreDirectory);

        Assert.Equal(1, clean.Removed);
        Assert.False(Directory.Exists(stale));
        Assert.True(Directory.Exists(Path.Combine(fixture.StoreDirectory, digest)));
        Assert.Equal(0xEF, File.ReadAllBytes(lockPath)[0]);
    }
}

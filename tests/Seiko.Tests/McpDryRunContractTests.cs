using System.Security.Cryptography;
using System.Text.Json.Nodes;
using Seiko.McpServer;
using Xunit;
using static Seiko.Tests.TestMcp;

namespace Seiko.Tests;

public sealed class McpDryRunContractTests
{
    [Fact]
    public void ToolsList_AllMutationToolsDeclareDryRunAndOffline()
    {
        var server = new SeikoMcpServer(Path.GetTempPath(), allowMutations: true);
        var response = server.Handle("""{"jsonrpc":"2.0","id":1,"method":"tools/list"}""")!;
        var tools = JsonNode.Parse(response)!["result"]!["tools"]!.AsArray();
        string[] mutationTools =
        [
            "add",
            "remove",
            "update",
            "source_add",
            "source_remove",
            "config_set",
            "cache_clean",
            "sync",
            "rollback",
            "init",
        ];

        foreach (var name in mutationTools)
        {
            var tool = Assert.Single(
                tools,
                item => item!["name"]!.GetValue<string>() == name
            )!;
            var properties = tool["inputSchema"]!["properties"]!.AsObject();
            Assert.True(
                properties.TryGetPropertyValue("dryRun", out var dryRun),
                $"{name} schema is missing dryRun"
            );
            Assert.Equal("boolean", dryRun!["type"]!.GetValue<string>());
            Assert.True(
                properties.TryGetPropertyValue("offline", out var offline),
                $"{name} schema is missing offline"
            );
            Assert.Equal("boolean", offline!["type"]!.GetValue<string>());
        }
    }

    [Fact]
    public void ConfigSet_DryRunReturnsProspectiveRidWithoutWriting()
    {
        using var fixture = new Fixture();
        fixture.WriteConfig("win-x64");
        var before = TreeSignature(fixture.Root);
        var server = new SeikoMcpServer(fixture.Root, allowMutations: true);

        var result = CallTool(
            server,
            "config_set",
            new JsonObject
            {
                ["root"] = fixture.Root,
                ["key"] = "rid",
                ["value"] = "linux-x64",
                ["dryRun"] = true,
                ["offline"] = true,
            }
        );

        Assert.False(result["isError"]!.GetValue<bool>(), ToolText(result));
        var data = JsonNode.Parse(ToolText(result))!.AsObject();
        Assert.Equal("linux-x64", data["rid"]!.GetValue<string>());
        Assert.Equal("win-x64", ConfigLoader.Load(fixture.Root).Rid);
        Assert.Equal(before, TreeSignature(fixture.Root));
    }

    [Fact]
    public void ConfigSet_DryRunStillValidatesTheKeyAndConfigLayout()
    {
        using var fixture = new Fixture();
        fixture.WriteConfig("win-x64");
        var server = new SeikoMcpServer(fixture.Root, allowMutations: true);

        var unknown = CallTool(
            server,
            "config_set",
            new JsonObject
            {
                ["root"] = fixture.Root,
                ["key"] = "theme",
                ["value"] = "dark",
                ["dryRun"] = true,
            }
        );
        Assert.True(unknown["isError"]!.GetValue<bool>());
        Assert.Contains("unsupported config key: theme", ToolText(unknown));
        Assert.Equal("win-x64", ConfigLoader.Load(fixture.Root).Rid);

        var path = Path.Combine(fixture.Root, "seiko.conf");
        File.WriteAllText(
            path,
            $$"""
            schemaVersion = {{SeikoConfig.CurrentSchemaVersion}}
            sources = [{ id = "local", index = "source/index.json" }], rid = "win-x64"
            sei = []
            """
        );
        var before = TreeSignature(fixture.Root);

        var unsafeLayout = CallTool(
            server,
            "config_set",
            new JsonObject
            {
                ["root"] = fixture.Root,
                ["key"] = "rid",
                ["value"] = "linux-x64",
                ["dryRun"] = true,
            }
        );

        Assert.True(unsafeLayout["isError"]!.GetValue<bool>());
        Assert.Contains("cannot safely edit rid", ToolText(unsafeLayout));
        Assert.Equal(before, TreeSignature(fixture.Root));
    }

    [Fact]
    public void SourceAdd_DryRunReturnsProspectiveSourcesWithoutWriting()
    {
        using var fixture = new Fixture();
        fixture.WriteConfig("win-x64");
        var before = TreeSignature(fixture.Root);
        var server = new SeikoMcpServer(fixture.Root, allowMutations: true);

        var result = CallTool(
            server,
            "source_add",
            new JsonObject
            {
                ["root"] = fixture.Root,
                ["id"] = "extra",
                ["index"] = "https://example.invalid/index.json",
                ["mirrors"] = new JsonArray("https://example.invalid/mirror.json"),
                ["tokenHosts"] = new JsonArray("example.invalid"),
                ["dryRun"] = true,
                ["offline"] = true,
            }
        );

        Assert.False(result["isError"]!.GetValue<bool>(), ToolText(result));
        var data = JsonNode.Parse(ToolText(result))!.AsArray();
        Assert.Equal(2, data.Count);
        var added = data[1]!.AsObject();
        Assert.Equal("extra", added["id"]!.GetValue<string>());
        Assert.Equal("https://example.invalid/index.json", added["index"]!.GetValue<string>());
        Assert.Equal(
            "https://example.invalid/mirror.json",
            added["mirrors"]![0]!.GetValue<string>()
        );
        Assert.Equal("example.invalid", added["tokenHosts"]![0]!.GetValue<string>());
        var stored = Assert.Single(ConfigLoader.Load(fixture.Root, requireSources: false).Sources);
        Assert.Equal("local", stored.Id);
        Assert.Equal(before, TreeSignature(fixture.Root));
    }

    [Fact]
    public void SourceAdd_DryRunStillValidatesLocalIndexAndLeavesNoLock()
    {
        using var fixture = new Fixture();
        fixture.WriteConfig("win-x64");
        var before = TreeSignature(fixture.Root);
        var server = new SeikoMcpServer(fixture.Root, allowMutations: true);

        var result = CallTool(
            server,
            "source_add",
            new JsonObject
            {
                ["root"] = fixture.Root,
                ["id"] = "extra",
                ["index"] = Path.Combine(fixture.Root, "missing"),
                ["dryRun"] = true,
            }
        );

        Assert.True(result["isError"]!.GetValue<bool>());
        Assert.Contains("index not found", ToolText(result));
        Assert.Equal(before, TreeSignature(fixture.Root));
    }

    [Fact]
    public void SourceRemove_DryRunReturnsProspectiveSourcesWithoutWriting()
    {
        using var fixture = new Fixture();
        fixture.WriteSourcesConfig(
            [
                Fixture.SourceBlock("first", IndexPath(fixture)),
                Fixture.SourceBlock("second", IndexPath(fixture)),
            ],
            "win-x64"
        );
        var before = TreeSignature(fixture.Root);
        var server = new SeikoMcpServer(fixture.Root, allowMutations: true);

        var result = CallTool(
            server,
            "source_remove",
            new JsonObject
            {
                ["root"] = fixture.Root,
                ["id"] = "second",
                ["dryRun"] = true,
                ["offline"] = true,
            }
        );

        Assert.False(result["isError"]!.GetValue<bool>(), ToolText(result));
        var data = JsonNode.Parse(ToolText(result))!.AsArray();
        var remaining = Assert.Single(data)!;
        Assert.Equal("first", remaining["id"]!.GetValue<string>());
        Assert.Equal(
            2,
            ConfigLoader.Load(fixture.Root, requireSources: false).Sources.Count
        );
        Assert.Equal(before, TreeSignature(fixture.Root));
    }

    [Fact]
    public void SourceRemove_DryRunStillRejectsTheLastSourceWithoutTakingALock()
    {
        using var fixture = new Fixture();
        fixture.WriteConfig("win-x64");
        var before = TreeSignature(fixture.Root);
        var server = new SeikoMcpServer(fixture.Root, allowMutations: true);

        var result = CallTool(
            server,
            "source_remove",
            new JsonObject
            {
                ["root"] = fixture.Root,
                ["id"] = "local",
                ["dryRun"] = true,
            }
        );

        Assert.True(result["isError"]!.GetValue<bool>());
        Assert.Contains("at least one source is required", ToolText(result));
        Assert.Equal(before, TreeSignature(fixture.Root));
    }

    [Fact]
    public void Init_DryRunReturnsPathWithoutCreatingRootOrConfig()
    {
        using var fixture = new Fixture();
        var target = Path.Combine(fixture.Root, "fresh-root");
        var before = TreeSignature(fixture.Root);
        var server = new SeikoMcpServer(fixture.Root, allowMutations: true);

        var result = CallTool(
            server,
            "init",
            new JsonObject
            {
                ["root"] = target,
                ["dryRun"] = true,
                ["offline"] = true,
            }
        );

        Assert.False(result["isError"]!.GetValue<bool>(), ToolText(result));
        var data = JsonNode.Parse(ToolText(result))!.AsObject();
        Assert.Equal(Path.Combine(target, "seiko.conf"), data["created"]!.GetValue<string>());
        Assert.False(Directory.Exists(target));
        Assert.Equal(before, TreeSignature(fixture.Root));
    }

    [Fact]
    public void Init_DryRunStillRejectsAnExistingConfig()
    {
        using var fixture = new Fixture();
        fixture.WriteConfig("win-x64");
        var before = TreeSignature(fixture.Root);
        var server = new SeikoMcpServer(fixture.Root, allowMutations: true);

        var result = CallTool(
            server,
            "init",
            new JsonObject { ["root"] = fixture.Root, ["dryRun"] = true }
        );

        Assert.True(result["isError"]!.GetValue<bool>());
        Assert.Contains("already exists", ToolText(result));
        Assert.Equal(before, TreeSignature(fixture.Root));
    }

    [Fact]
    public void CacheClean_DryRunReportsRemovalWithoutDeleting()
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

        var orphanDigest = new string('a', 64);
        var orphanDirectory = Path.Combine(fixture.StoreDirectory, orphanDigest);
        Directory.CreateDirectory(orphanDirectory);
        File.WriteAllText(Path.Combine(orphanDirectory, "junk.bin"), "0123456789");
        var orphanMeta = Path.Combine(
            fixture.StoreDirectory,
            ".meta",
            orphanDigest + ".json"
        );
        Directory.CreateDirectory(Path.GetDirectoryName(orphanMeta)!);
        File.WriteAllText(orphanMeta, "{}");

        var origin = Path.Combine(fixture.StoreDirectory, "origin");
        Directory.CreateDirectory(origin);
        var snapshotName = "orphan-" + new string('b', 64) + ".sei";
        var orphanSnapshot = Path.Combine(origin, snapshotName);
        File.WriteAllText(orphanSnapshot, "orphan-bytes");
        var tempSnapshot = Path.Combine(
            origin,
            snapshotName + ".tmp-" + new string('c', 32)
        );
        File.WriteAllText(tempSnapshot, "temp-bytes");

        var stagingDigest = new string('d', 64);
        var staging = Path.Combine(
            fixture.StoreDirectory,
            stagingDigest + ".tmp-" + new string('a', 32)
        );
        Directory.CreateDirectory(staging);
        File.WriteAllText(Path.Combine(staging, "part.bin"), "stage");

        var before = TreeSignature(fixture.StoreDirectory);
        var server = new SeikoMcpServer(fixture.Root, allowMutations: true);
        var result = CallTool(
            server,
            "cache_clean",
            new JsonObject
            {
                ["root"] = fixture.Root,
                ["store"] = fixture.StoreDirectory,
                ["dryRun"] = true,
                ["offline"] = true,
            }
        );

        Assert.False(result["isError"]!.GetValue<bool>(), ToolText(result));
        var data = JsonNode.Parse(ToolText(result))!.AsObject();
        Assert.Equal(4, data["removed"]!.GetValue<int>());
        Assert.Equal(37, data["bytes"]!.GetValue<long>());
        Assert.Equal(before, TreeSignature(fixture.StoreDirectory));
        Assert.True(Directory.Exists(orphanDirectory));
        Assert.True(File.Exists(orphanMeta));
        Assert.True(File.Exists(orphanSnapshot));
        Assert.True(File.Exists(tempSnapshot));
        Assert.True(Directory.Exists(staging));

        var real = client.CacheClean(fixture.Root, fixture.StoreDirectory);
        Assert.Equal(4, real.Removed);
        Assert.Equal(37, real.Bytes);
        Assert.False(Directory.Exists(orphanDirectory));
        Assert.False(File.Exists(orphanMeta));
        Assert.False(File.Exists(orphanSnapshot));
        Assert.False(File.Exists(tempSnapshot));
        Assert.False(Directory.Exists(staging));
    }

    [Fact]
    public void CacheClean_DryRunMatchesRealCleanWithBusyArtifact()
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

        var busyDigest = new string('e', 64);
        var busyDirectory = Path.Combine(fixture.StoreDirectory, busyDigest);
        Directory.CreateDirectory(busyDirectory);
        File.WriteAllText(Path.Combine(busyDirectory, "busy.bin"), "busy");
        var busyStaging = Path.Combine(
            fixture.StoreDirectory,
            busyDigest + ".tmp-" + new string('c', 32)
        );
        Directory.CreateDirectory(busyStaging);
        File.WriteAllText(Path.Combine(busyStaging, "part.bin"), "part");

        var freeDigest = new string('f', 64);
        var freeDirectory = Path.Combine(fixture.StoreDirectory, freeDigest);
        Directory.CreateDirectory(freeDirectory);
        File.WriteAllText(Path.Combine(freeDirectory, "free.bin"), "free");

        using var held = ProcessLock.Acquire(
            Path.Combine(fixture.StoreDirectory, ".locks", busyDigest + ".lock"),
            "test artifact lock"
        );
        var before = TreeSignature(fixture.StoreDirectory);
        var server = new SeikoMcpServer(fixture.Root, allowMutations: true);
        var result = CallTool(
            server,
            "cache_clean",
            new JsonObject
            {
                ["root"] = fixture.Root,
                ["store"] = fixture.StoreDirectory,
                ["dryRun"] = true,
            }
        );

        Assert.False(result["isError"]!.GetValue<bool>(), ToolText(result));
        var data = JsonNode.Parse(ToolText(result))!.AsObject();
        Assert.Equal(1, data["removed"]!.GetValue<int>());
        Assert.Equal(4, data["bytes"]!.GetValue<long>());
        Assert.Equal(before, TreeSignature(fixture.StoreDirectory));
        Assert.True(Directory.Exists(busyDirectory));
        Assert.True(Directory.Exists(busyStaging));
        Assert.True(Directory.Exists(freeDirectory));

        var real = client.CacheClean(fixture.Root, fixture.StoreDirectory);
        Assert.Equal(1, real.Removed);
        Assert.Equal(4, real.Bytes);
        Assert.True(Directory.Exists(busyDirectory));
        Assert.True(Directory.Exists(busyStaging));
        Assert.False(Directory.Exists(freeDirectory));
    }

    [Theory]
    [InlineData("source_add")]
    [InlineData("source_remove")]
    [InlineData("config_set")]
    [InlineData("cache_clean")]
    [InlineData("init")]
    public void MutationTools_RejectNonBooleanDryRun(string tool)
    {
        using var fixture = new Fixture();
        var arguments = ToolArguments(fixture, tool);
        arguments["dryRun"] = "true";
        var server = new SeikoMcpServer(fixture.Root, allowMutations: true);

        var result = CallTool(server, tool, arguments);

        Assert.True(result["isError"]!.GetValue<bool>());
        Assert.Contains("dryRun must be a boolean", ToolText(result));
    }

    [Theory]
    [InlineData("source_add")]
    [InlineData("source_remove")]
    [InlineData("config_set")]
    [InlineData("cache_clean")]
    [InlineData("init")]
    public void MutationTools_RejectNonBooleanOffline(string tool)
    {
        using var fixture = new Fixture();
        var arguments = ToolArguments(fixture, tool);
        arguments["offline"] = "true";
        var server = new SeikoMcpServer(fixture.Root, allowMutations: true);

        var result = CallTool(server, tool, arguments);

        Assert.True(result["isError"]!.GetValue<bool>());
        Assert.Contains("offline must be a boolean", ToolText(result));
    }

    private static JsonObject ToolArguments(Fixture fixture, string tool)
    {
        fixture.WriteSourcesConfig(
            [
                Fixture.SourceBlock("first", IndexPath(fixture)),
                Fixture.SourceBlock("second", IndexPath(fixture)),
            ],
            "win-x64"
        );
        return tool switch
        {
            "source_add" => new JsonObject
            {
                ["root"] = fixture.Root,
                ["id"] = "extra",
                ["index"] = "https://example.invalid/index.json",
            },
            "source_remove" => new JsonObject
            {
                ["root"] = fixture.Root,
                ["id"] = "second",
            },
            "config_set" => new JsonObject
            {
                ["root"] = fixture.Root,
                ["key"] = "rid",
                ["value"] = "linux-x64",
            },
            "cache_clean" => new JsonObject
            {
                ["root"] = fixture.Root,
                ["store"] = fixture.StoreDirectory,
            },
            "init" => new JsonObject { ["root"] = Path.Combine(fixture.Root, "fresh-root") },
            _ => throw new ArgumentOutOfRangeException(nameof(tool), tool, null),
        };
    }

    private static string IndexPath(Fixture fixture) =>
        Path.Combine(fixture.SourceDirectory, "index.json").Replace('\\', '/');

    private static string TreeSignature(string root)
    {
        var entries = new List<string>();
        foreach (
            var path in Directory
                .EnumerateFileSystemEntries(root, "*", SearchOption.AllDirectories)
                .OrderBy(path => path, StringComparer.Ordinal)
        )
        {
            var relative = Path.GetRelativePath(root, path).Replace('\\', '/');
            string value;
            if (Directory.Exists(path))
            {
                value = "dir";
            }
            else
            {
                try
                {
                    value = Convert.ToHexString(SHA256.HashData(File.ReadAllBytes(path)));
                }
                catch (IOException)
                {
                    value = "locked";
                }
            }

            entries.Add(relative + "=" + value);
        }

        return string.Join("\n", entries);
    }
}

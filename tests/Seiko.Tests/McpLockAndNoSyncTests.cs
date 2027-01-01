using System.Text.Json.Nodes;
using Seiko.McpServer;
using Xunit;
using V3 = Seiko.LockV3;
using static Seiko.Tests.TestMcp;

namespace Seiko.Tests;

public sealed class McpLockAndNoSyncTests
{
    private static V3.SeikoLock ReadLock(Fixture fixture) =>
        V3.LockFile.Read(Path.Combine(fixture.Root, "seiko.lock"))!;

    private static JsonObject CallOk(SeikoMcpServer server, string tool, JsonObject arguments)
    {
        var result = CallTool(server, tool, arguments);
        Assert.False(result["isError"]!.GetValue<bool>(), ToolText(result));
        return JsonNode.Parse(ToolText(result))!.AsObject();
    }

    private static void AddLockedHello(Fixture fixture)
    {
        fixture.AddSei(
            "hello",
            new VersionFixture
            {
                Version = "1.0.0",
                Artifacts = [new ArtifactFixture { Files = { ["hello.txt"] = "hello" } }],
            }
        );
        fixture.WriteConfig("win-x64");
        new SeikoClient().Lock(fixture.Root, fixture.StoreDirectory);
    }

    private static void AddTwoPlatformDemo(Fixture fixture)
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
    }

    [Fact]
    public void LockTool_SchemaExposesLockManagementOptions()
    {
        var server = new SeikoMcpServer(Path.GetTempPath(), allowMutations: true);
        var response = server.Handle("""{"jsonrpc":"2.0","id":1,"method":"tools/list"}""")!;
        var tools = JsonNode.Parse(response)!["result"]!["tools"]!.AsArray();
        var tool = Assert.Single(tools, item => item!["name"]!.GetValue<string>() == "lock")!;
        var properties = tool["inputSchema"]!["properties"]!.AsObject();

        foreach (
            var name in new[]
            {
                "root",
                "rids",
                "universal",
                "regenerate",
                "check",
                "write",
                "pre",
                "allowCritical",
                "jobs",
                "proxy",
                "store",
                "dryRun",
                "offline",
            }
        )
        {
            Assert.True(properties.ContainsKey(name), $"lock schema is missing {name}");
        }

        Assert.Equal("array", properties["rids"]!["type"]!.GetValue<string>());
        Assert.Equal("string", properties["rids"]!["items"]!["type"]!.GetValue<string>());
        Assert.Equal("boolean", properties["write"]!["type"]!.GetValue<string>());
        Assert.Equal("boolean", properties["check"]!["type"]!.GetValue<string>());
        Assert.Equal("boolean", properties["universal"]!["type"]!.GetValue<string>());
        Assert.Equal("boolean", properties["regenerate"]!["type"]!.GetValue<string>());
    }

    [Fact]
    public void LockTool_WriteSupportsTargetsUniversalAndRegenerate()
    {
        using var fixture = new Fixture();
        AddTwoPlatformDemo(fixture);
        fixture.WriteConfig("win-x64", new SpecFixture("demo", "[1.0.0]"));
        var server = new SeikoMcpServer(fixture.Root, allowMutations: true);

        var first = CallOk(
            server,
            "lock",
            new JsonObject
            {
                ["root"] = fixture.Root,
                ["store"] = fixture.StoreDirectory,
                ["write"] = true,
            }
        );
        Assert.True(first["written"]!.GetValue<bool>());
        Assert.True(first["changed"]!.GetValue<bool>());
        Assert.False(first["offlineCacheBased"]!.GetValue<bool>());
        Assert.Empty(first["deploymentChanges"]!.AsArray());
        Assert.IsType<JsonArray>(first["lockChanges"]);
        Assert.False(first.ContainsKey("changes"));
        Assert.NotNull(first["platform"]);
        var automatic = ReadLock(fixture);
        Assert.Null(automatic.Target);
        Assert.True(automatic.Slice("win-x64").Supported);
        Assert.True(automatic.Slice("linux-x64").Supported);
        Assert.False(File.Exists(Path.Combine(fixture.Root, "demo.txt")));
        Assert.False(File.Exists(Path.Combine(fixture.Root, ".seiko", "state.json")));

        var limited = CallOk(
            server,
            "lock",
            new JsonObject
            {
                ["root"] = fixture.Root,
                ["store"] = fixture.StoreDirectory,
                ["rids"] = new JsonArray("linux-x64"),
            }
        );
        Assert.True(limited["written"]!.GetValue<bool>());
        var explicitLock = ReadLock(fixture);
        Assert.Equal(["linux-x64"], explicitLock.Target!.Rids);

        var universal = CallOk(
            server,
            "lock",
            new JsonObject
            {
                ["root"] = fixture.Root,
                ["store"] = fixture.StoreDirectory,
                ["universal"] = true,
            }
        );
        Assert.True(universal["written"]!.GetValue<bool>());
        var cleared = ReadLock(fixture);
        Assert.Null(cleared.Target);
        Assert.True(cleared.Slice("win-x64").Supported);
        Assert.True(cleared.Slice("linux-x64").Supported);

        CallOk(
            server,
            "lock",
            new JsonObject
            {
                ["root"] = fixture.Root,
                ["store"] = fixture.StoreDirectory,
                ["rids"] = new JsonArray("linux-x64"),
            }
        );
        Assert.Equal(["linux-x64"], ReadLock(fixture).Target!.Rids);

        var regenerated = CallOk(
            server,
            "lock",
            new JsonObject
            {
                ["root"] = fixture.Root,
                ["store"] = fixture.StoreDirectory,
                ["regenerate"] = true,
            }
        );
        Assert.True(regenerated["written"]!.GetValue<bool>());
        var rebuilt = ReadLock(fixture);
        Assert.Null(rebuilt.Target);
        Assert.True(rebuilt.Slice("win-x64").Supported);
        Assert.True(rebuilt.Slice("linux-x64").Supported);
    }

    [Fact]
    public void LockTool_CheckAndDryRunWorkWithoutMutationsPermission()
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
        new SeikoClient().Lock(fixture.Root, fixture.StoreDirectory);
        var lockPath = Path.Combine(fixture.Root, "seiko.lock");
        var lockBefore = File.ReadAllBytes(lockPath);
        var server = new SeikoMcpServer(fixture.Root, allowMutations: false);

        var raw = CallTool(server, "lock", new JsonObject { ["root"] = fixture.Root });
        Assert.False(raw["isError"]!.GetValue<bool>());
        Assert.Equal(File.ReadAllText(lockPath), ToolText(raw));

        var upToDate = CallOk(
            server,
            "lock",
            new JsonObject
            {
                ["root"] = fixture.Root,
                ["store"] = fixture.StoreDirectory,
                ["check"] = true,
            }
        );
        Assert.False(upToDate["written"]!.GetValue<bool>());
        Assert.False(upToDate["changed"]!.GetValue<bool>());
        Assert.False(upToDate.ContainsKey("changes"));
        Assert.Empty(upToDate["lockChanges"]!.AsArray());
        Assert.Empty(upToDate["deploymentChanges"]!.AsArray());
        Assert.Equal(lockBefore, File.ReadAllBytes(lockPath));

        fixture.WriteConfig("win-x64", new SpecFixture("hello", "[1.0.0]"));
        var stale = CallTool(
            server,
            "lock",
            new JsonObject
            {
                ["root"] = fixture.Root,
                ["store"] = fixture.StoreDirectory,
                ["check"] = true,
            }
        );
        Assert.True(stale["isError"]!.GetValue<bool>());
        Assert.Contains("lock check failed", ToolText(stale));
        Assert.Equal(lockBefore, File.ReadAllBytes(lockPath));

        var preview = CallOk(
            server,
            "lock",
            new JsonObject
            {
                ["root"] = fixture.Root,
                ["store"] = fixture.StoreDirectory,
                ["dryRun"] = true,
            }
        );
        Assert.False(preview["written"]!.GetValue<bool>());
        Assert.True(preview["changed"]!.GetValue<bool>());
        Assert.False(preview.ContainsKey("changes"));
        Assert.Empty(preview["deploymentChanges"]!.AsArray());
        Assert.Contains(
            preview["lockChanges"]!.AsArray(),
            change => change!["action"]!.GetValue<string>() == "update"
        );
        Assert.Equal(lockBefore, File.ReadAllBytes(lockPath));

        var denied = CallTool(
            server,
            "lock",
            new JsonObject
            {
                ["root"] = fixture.Root,
                ["store"] = fixture.StoreDirectory,
                ["write"] = true,
            }
        );
        Assert.True(denied["isError"]!.GetValue<bool>());
        Assert.Contains("mutations are disabled", ToolText(denied));
        Assert.Equal(lockBefore, File.ReadAllBytes(lockPath));
    }

    [Fact]
    public void LockTool_CheckRootIsNotRestrictedByAllowlist()
    {
        using var fixture = new Fixture();
        AddLockedHello(fixture);
        var lockPath = Path.Combine(fixture.Root, "seiko.lock");
        var lockBefore = File.ReadAllBytes(lockPath);
        var server = new SeikoMcpServer(
            fixture.Root,
            allowMutations: true,
            allowedRoots: [fixture.SourceDirectory],
            defaultStore: fixture.StoreDirectory
        );

        var raw = CallTool(server, "lock", new JsonObject { ["root"] = fixture.Root });
        Assert.False(raw["isError"]!.GetValue<bool>(), ToolText(raw));

        var check = CallOk(
            server,
            "lock",
            new JsonObject
            {
                ["root"] = fixture.Root,
                ["store"] = fixture.StoreDirectory,
                ["check"] = true,
            }
        );
        Assert.False(check["written"]!.GetValue<bool>());
        Assert.False(check["changed"]!.GetValue<bool>());
        Assert.Equal(lockBefore, File.ReadAllBytes(lockPath));

        var missingRoot = CallTool(
            server,
            "lock",
            new JsonObject
            {
                ["store"] = fixture.StoreDirectory,
                ["check"] = true,
            }
        );
        Assert.True(missingRoot["isError"]!.GetValue<bool>());
        Assert.Contains("root is required", ToolText(missingRoot));

        var dryRun = CallTool(
            server,
            "lock",
            new JsonObject
            {
                ["root"] = fixture.Root,
                ["store"] = fixture.StoreDirectory,
                ["dryRun"] = true,
            }
        );
        Assert.True(dryRun["isError"]!.GetValue<bool>());
        Assert.Contains("outside --allowed-root", ToolText(dryRun));

        var write = CallTool(
            server,
            "lock",
            new JsonObject
            {
                ["root"] = fixture.Root,
                ["store"] = fixture.StoreDirectory,
                ["write"] = true,
            }
        );
        Assert.True(write["isError"]!.GetValue<bool>());
        Assert.Contains("outside --allowed-root", ToolText(write));
        Assert.Equal(lockBefore, File.ReadAllBytes(lockPath));
    }

    [Fact]
    public void LockTool_CheckStoreIsNotRestrictedByAllowlist()
    {
        using var fixture = new Fixture();
        AddLockedHello(fixture);
        var lockPath = Path.Combine(fixture.Root, "seiko.lock");
        var lockBefore = File.ReadAllBytes(lockPath);
        var server = new SeikoMcpServer(
            fixture.Root,
            allowMutations: true,
            allowedRoots: [fixture.Root],
            allowedStores: [fixture.SourceDirectory],
            defaultStore: fixture.StoreDirectory
        );

        var explicitStore = CallOk(
            server,
            "lock",
            new JsonObject
            {
                ["root"] = fixture.Root,
                ["store"] = fixture.StoreDirectory,
                ["check"] = true,
            }
        );
        Assert.False(explicitStore["written"]!.GetValue<bool>());
        Assert.False(explicitStore["changed"]!.GetValue<bool>());

        var defaultStore = CallOk(
            server,
            "lock",
            new JsonObject { ["root"] = fixture.Root, ["check"] = true }
        );
        Assert.False(defaultStore["written"]!.GetValue<bool>());
        Assert.False(defaultStore["changed"]!.GetValue<bool>());
        Assert.Equal(lockBefore, File.ReadAllBytes(lockPath));

        var dryRun = CallTool(
            server,
            "lock",
            new JsonObject
            {
                ["root"] = fixture.Root,
                ["store"] = fixture.StoreDirectory,
                ["dryRun"] = true,
            }
        );
        Assert.True(dryRun["isError"]!.GetValue<bool>());
        Assert.Contains("outside --allowed-store", ToolText(dryRun));

        var write = CallTool(
            server,
            "lock",
            new JsonObject
            {
                ["root"] = fixture.Root,
                ["store"] = fixture.StoreDirectory,
                ["write"] = true,
            }
        );
        Assert.True(write["isError"]!.GetValue<bool>());
        Assert.Contains("outside --allowed-store", ToolText(write));
        Assert.Equal(lockBefore, File.ReadAllBytes(lockPath));
    }

    [Fact]
    public void AddTool_NoSyncUpdatesDeclarationAndLockWithoutDeploying()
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
        var server = new SeikoMcpServer(fixture.Root, allowMutations: true);

        var data = CallOk(
            server,
            "add",
            new JsonObject
            {
                ["root"] = fixture.Root,
                ["store"] = fixture.StoreDirectory,
                ["spec"] = "demo",
                ["noSync"] = true,
            }
        );

        Assert.Equal(0, data["files"]!.GetValue<int>());
        var lockFile = ReadLock(fixture);
        Assert.Equal(["demo"], lockFile.Direct);
        Assert.True(lockFile.Slice("linux-x64").Supported);
        Assert.False(lockFile.Slice("win-x64").Supported);
        Assert.Contains(
            ConfigLoader.Load(fixture.Root).Sei,
            spec => spec.Name == "demo"
        );
        Assert.False(File.Exists(Path.Combine(fixture.Root, "demo.txt")));
        Assert.False(File.Exists(Path.Combine(fixture.Root, ".seiko", "state.json")));
        Assert.False(Directory.Exists(Path.Combine(fixture.Root, ".seiko", "generations")));
    }

    [Fact]
    public void AddTool_NoSyncDryRunPreviewsOnlyLockChanges()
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
        var configPath = Path.Combine(fixture.Root, "seiko.conf");
        var configBefore = File.ReadAllBytes(configPath);
        var server = new SeikoMcpServer(fixture.Root, allowMutations: true);

        var data = CallOk(
            server,
            "add",
            new JsonObject
            {
                ["root"] = fixture.Root,
                ["store"] = fixture.StoreDirectory,
                ["spec"] = "hello",
                ["noSync"] = true,
                ["dryRun"] = true,
            }
        );

        Assert.Contains(
            data["lockChanges"]!.AsArray(),
            change =>
                change!["action"]!.GetValue<string>() == "add"
                && change["name"]!.GetValue<string>() == "hello"
        );
        Assert.Empty(data["deploymentChanges"]!.AsArray());
        Assert.Equal(configBefore, File.ReadAllBytes(configPath));
        Assert.False(File.Exists(Path.Combine(fixture.Root, "seiko.lock")));
        Assert.False(File.Exists(Path.Combine(fixture.Root, "hello.txt")));
    }

    [Fact]
    public void UpdateTool_NoSyncUpdatesLockWithoutDeployingOrAddingGeneration()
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
        new SeikoClient().Sync(fixture.Root, fixture.StoreDirectory);
        var statePath = Path.Combine(fixture.Root, ".seiko", "state.json");
        var stateBefore = File.ReadAllBytes(statePath);
        var server = new SeikoMcpServer(fixture.Root, allowMutations: true);

        var data = CallOk(
            server,
            "update",
            new JsonObject
            {
                ["root"] = fixture.Root,
                ["store"] = fixture.StoreDirectory,
                ["name"] = "hello",
                ["latest"] = true,
                ["noSync"] = true,
            }
        );

        Assert.Equal(0, data["files"]!.GetValue<int>());
        Assert.Equal("2.0.0", ReadLock(fixture).Sei.Single().Version);
        Assert.Equal("[2.0.0]", ConfigLoader.Load(fixture.Root).Sei.Single().Version);
        Assert.Equal("v1", File.ReadAllText(Path.Combine(fixture.Root, "hello.txt")));
        Assert.Equal(stateBefore, File.ReadAllBytes(statePath));
        Assert.Single(Directory.GetDirectories(Path.Combine(fixture.Root, ".seiko", "generations")));
    }

    [Fact]
    public void RemoveTool_NoSyncUpdatesLockWithoutDeployingOrAddingGeneration()
    {
        using var fixture = new Fixture();
        fixture.AddSei(
            "hello",
            new VersionFixture
            {
                Version = "1.0.0",
                Artifacts = [new ArtifactFixture { Files = { ["hello.txt"] = "v1" } }],
            }
        );
        fixture.WriteConfig("win-x64", new SpecFixture("hello", "[1.0.0]"));
        new SeikoClient().Sync(fixture.Root, fixture.StoreDirectory);
        var statePath = Path.Combine(fixture.Root, ".seiko", "state.json");
        var stateBefore = File.ReadAllBytes(statePath);
        var server = new SeikoMcpServer(fixture.Root, allowMutations: true);

        var data = CallOk(
            server,
            "remove",
            new JsonObject
            {
                ["root"] = fixture.Root,
                ["store"] = fixture.StoreDirectory,
                ["name"] = "hello",
                ["noSync"] = true,
            }
        );

        Assert.Equal(0, data["files"]!.GetValue<int>());
        Assert.Empty(ReadLock(fixture).Sei);
        Assert.Empty(ConfigLoader.Load(fixture.Root).Sei);
        Assert.Equal("v1", File.ReadAllText(Path.Combine(fixture.Root, "hello.txt")));
        Assert.Equal(stateBefore, File.ReadAllBytes(statePath));
        Assert.Single(Directory.GetDirectories(Path.Combine(fixture.Root, ".seiko", "generations")));
    }
}

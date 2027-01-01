using System.Text.Json.Nodes;
using Seiko.McpServer;
using Xunit;
using static Seiko.Tests.TestMcp;

namespace Seiko.Tests;

public sealed class McpDryRunWriteTests
{
    [Fact]
    public void DoctorClean_WithMutationsPermissionDeletesLeftovers()
    {
        using var fixture = new Fixture();
        fixture.WriteConfig("win-x64");
        var partial = Path.Combine(fixture.StoreDirectory, ".partial", "demo.part");
        Directory.CreateDirectory(Path.GetDirectoryName(partial)!);
        File.WriteAllText(partial, "resume-me");
        var staging = Path.Combine(
            fixture.StoreDirectory,
            new string('d', 64) + ".tmp-" + new string('c', 32)
        );
        Directory.CreateDirectory(staging);
        var server = new SeikoMcpServer(fixture.Root, allowMutations: true);

        var result = CallTool(
            server,
            "doctor",
            new JsonObject
            {
                ["root"] = fixture.Root,
                ["store"] = fixture.StoreDirectory,
                ["clean"] = true,
            }
        );

        Assert.False(result["isError"]!.GetValue<bool>(), ToolText(result));
        Assert.Equal(2, JsonNode.Parse(ToolText(result))!["cleanCount"]!.GetValue<int>());
        Assert.False(File.Exists(partial));
        Assert.False(Directory.Exists(staging));
    }

    [Fact]
    public void MutationOnlyTools_WithoutAllowMutations_AreRefusedWithoutWriting()
    {
        using var fixture = new Fixture();
        fixture.WriteConfig("win-x64");
        var before = WriteScenario.Signature(fixture.Root, fixture.StoreDirectory);
        var server = new SeikoMcpServer(fixture.Root, allowMutations: false);

        foreach (
            var definition in server
                .ToolDefinitions()
                .Where(item => item.CanMutate && !item.AlwaysRegistered)
        )
        {
            var result = CallTool(
                server,
                definition.Name,
                new JsonObject
                {
                    ["root"] = fixture.Root,
                    ["store"] = fixture.StoreDirectory,
                    ["dryRun"] = true,
                    ["offline"] = true,
                }
            );

            Assert.True(result["isError"]!.GetValue<bool>(), definition.Name);
            Assert.Contains("mutations are disabled", ToolText(result));
        }

        Assert.Equal(before, WriteScenario.Signature(fixture.Root, fixture.StoreDirectory));
    }

    [Fact]
    public void DoctorCleanDryRun_ReportsLeftoversWithoutDeleting()
    {
        using var fixture = new Fixture();
        fixture.WriteConfig("win-x64");
        var partial = Path.Combine(fixture.StoreDirectory, ".partial", "demo.part");
        Directory.CreateDirectory(Path.GetDirectoryName(partial)!);
        File.WriteAllText(partial, "resume-me");
        var staging = Path.Combine(
            fixture.StoreDirectory,
            new string('d', 64) + ".tmp-" + new string('c', 32)
        );
        Directory.CreateDirectory(staging);
        var server = new SeikoMcpServer(fixture.Root, allowMutations: true);

        var result = CallTool(
            server,
            "doctor",
            new JsonObject
            {
                ["root"] = fixture.Root,
                ["store"] = fixture.StoreDirectory,
                ["clean"] = true,
                ["dryRun"] = true,
                ["offline"] = true,
            }
        );

        Assert.False(result["isError"]!.GetValue<bool>(), ToolText(result));
        var data = JsonNode.Parse(ToolText(result))!.AsObject();
        Assert.Equal(2, data["cleanCount"]!.GetValue<int>());
        Assert.Equal("resume-me", File.ReadAllText(partial));
        Assert.True(Directory.Exists(staging));
    }

    [Fact]
    public void DoctorCleanDryRun_WithoutMutationsPermissionPreviewsOnly()
    {
        using var fixture = new Fixture();
        fixture.WriteConfig("win-x64");
        var partial = Path.Combine(fixture.StoreDirectory, ".partial", "demo.part");
        Directory.CreateDirectory(Path.GetDirectoryName(partial)!);
        File.WriteAllText(partial, "resume-me");
        var server = new SeikoMcpServer(fixture.Root, allowMutations: false);

        var preview = CallTool(
            server,
            "doctor",
            new JsonObject
            {
                ["root"] = fixture.Root,
                ["store"] = fixture.StoreDirectory,
                ["clean"] = true,
                ["dryRun"] = true,
            }
        );

        Assert.False(preview["isError"]!.GetValue<bool>(), ToolText(preview));
        Assert.Equal(1, JsonNode.Parse(ToolText(preview))!["cleanCount"]!.GetValue<int>());
        Assert.Equal("resume-me", File.ReadAllText(partial));

        var apply = CallTool(
            server,
            "doctor",
            new JsonObject
            {
                ["root"] = fixture.Root,
                ["store"] = fixture.StoreDirectory,
                ["clean"] = true,
            }
        );

        Assert.True(apply["isError"]!.GetValue<bool>());
        Assert.Contains("--allow-mutations", ToolText(apply));
        Assert.Equal("resume-me", File.ReadAllText(partial));
    }

    [Fact]
    public void IndexCatalogDryRun_ReportsStaleWithoutWriting()
    {
        using var fixture = new Fixture();
        fixture.AddSei(
            "hello",
            new VersionFixture
            {
                Version = "1.0.0",
                Artifacts = [new ArtifactFixture()],
            }
        );
        var catalog = Path.Combine(fixture.SourceDirectory, "catalog.json");
        File.WriteAllText(catalog, "old-catalog");
        var before = File.ReadAllBytes(catalog);
        var server = new SeikoMcpServer(
            fixture.Root,
            allowMutations: true,
            allowedRoots: [fixture.SourceDirectory]
        );

        var result = CallTool(
            server,
            "index_catalog",
            new JsonObject
            {
                ["path"] = fixture.SourceDirectory,
                ["dryRun"] = true,
                ["offline"] = true,
            }
        );

        Assert.False(result["isError"]!.GetValue<bool>(), ToolText(result));
        var data = JsonNode.Parse(ToolText(result))!.AsObject();
        Assert.Equal(1, data["sei"]!.GetValue<int>());
        Assert.False(data["wrote"]!.GetValue<bool>());
        Assert.True(data["stale"]!.GetValue<bool>());
        Assert.Equal(before, File.ReadAllBytes(catalog));
    }

    [Fact]
    public void IndexCatalogDryRun_WithoutMutationsPermissionPreviewsOnly()
    {
        using var fixture = new Fixture();
        fixture.AddSei(
            "hello",
            new VersionFixture
            {
                Version = "1.0.0",
                Artifacts = [new ArtifactFixture()],
            }
        );
        var catalog = Path.Combine(fixture.SourceDirectory, "catalog.json");
        File.WriteAllText(catalog, "old-catalog");
        var before = File.ReadAllBytes(catalog);
        var server = new SeikoMcpServer(
            fixture.Root,
            allowMutations: false,
            allowedRoots: [fixture.SourceDirectory]
        );

        var preview = CallTool(
            server,
            "index_catalog",
            new JsonObject { ["path"] = fixture.SourceDirectory, ["dryRun"] = true }
        );

        Assert.False(preview["isError"]!.GetValue<bool>(), ToolText(preview));
        var data = JsonNode.Parse(ToolText(preview))!.AsObject();
        Assert.False(data["wrote"]!.GetValue<bool>());
        Assert.True(data["stale"]!.GetValue<bool>());
        Assert.Equal(before, File.ReadAllBytes(catalog));

        var apply = CallTool(
            server,
            "index_catalog",
            new JsonObject { ["path"] = fixture.SourceDirectory }
        );

        Assert.True(apply["isError"]!.GetValue<bool>());
        Assert.Contains("mutations are disabled", ToolText(apply));
        Assert.Equal(before, File.ReadAllBytes(catalog));
    }

    [Fact]
    public void IndexCatalogDryRun_KeepsWriteTargetValidation()
    {
        var allowed = NewDirectory();
        var outside = NewDirectory();
        try
        {
            var server = new SeikoMcpServer(
                allowed,
                allowMutations: false,
                allowedRoots: [allowed]
            );

            var missingPath = CallTool(
                server,
                "index_catalog",
                new JsonObject { ["dryRun"] = true }
            );
            Assert.True(missingPath["isError"]!.GetValue<bool>());
            Assert.Contains("path is required", ToolText(missingPath));
            Assert.False(File.Exists(Path.Combine(allowed, "catalog.json")));

            var outsideResult = CallTool(
                server,
                "index_catalog",
                new JsonObject { ["path"] = outside, ["dryRun"] = true }
            );
            Assert.True(outsideResult["isError"]!.GetValue<bool>());
            Assert.Contains("outside --allowed-root", ToolText(outsideResult));
            Assert.False(File.Exists(Path.Combine(outside, "catalog.json")));
        }
        finally
        {
            Directory.Delete(allowed, recursive: true);
            Directory.Delete(outside, recursive: true);
        }
    }

    [Fact]
    public void HybridWriteTools_DeclareMutationFlagsInSchema()
    {
        var server = new SeikoMcpServer(Path.GetTempPath(), allowMutations: true);
        var response = server.Handle("""{"jsonrpc":"2.0","id":1,"method":"tools/list"}""")!;
        var tools = JsonNode.Parse(response)!["result"]!["tools"]!.AsArray();
        foreach (var name in new[] { "doctor", "index_catalog", "lock" })
        {
            var tool = Assert.Single(tools, item => item!["name"]!.GetValue<string>() == name)!;
            var properties = tool["inputSchema"]!["properties"]!.AsObject();
            foreach (var property in new[] { "dryRun", "offline" })
            {
                Assert.True(
                    properties.TryGetPropertyValue(property, out var node),
                    $"{name} schema is missing {property}"
                );
                Assert.Equal("boolean", node!["type"]!.GetValue<string>());
            }
        }
    }

    [Fact]
    public void HybridWriteTools_RejectNonBooleanMutationFlagsWithoutWriting()
    {
        using var fixture = new Fixture();
        fixture.WriteConfig("win-x64");
        var partial = Path.Combine(fixture.StoreDirectory, ".partial", "demo.part");
        Directory.CreateDirectory(Path.GetDirectoryName(partial)!);
        File.WriteAllText(partial, "resume-me");
        var catalog = Path.Combine(fixture.SourceDirectory, "catalog.json");
        File.WriteAllText(catalog, "old-catalog");
        var before = File.ReadAllBytes(catalog);
        var server = new SeikoMcpServer(fixture.Root, allowMutations: true);

        foreach (var property in new[] { "dryRun", "offline" })
        {
            var doctor = CallTool(
                server,
                "doctor",
                new JsonObject
                {
                    ["root"] = fixture.Root,
                    ["store"] = fixture.StoreDirectory,
                    ["clean"] = true,
                    [property] = "true",
                }
            );
            Assert.True(doctor["isError"]!.GetValue<bool>());
            Assert.Contains($"{property} must be a boolean", ToolText(doctor));
            Assert.Equal("resume-me", File.ReadAllText(partial));

            var catalogResult = CallTool(
                server,
                "index_catalog",
                new JsonObject
                {
                    ["path"] = fixture.SourceDirectory,
                    [property] = "true",
                }
            );
            Assert.True(catalogResult["isError"]!.GetValue<bool>());
            Assert.Contains($"{property} must be a boolean", ToolText(catalogResult));
            Assert.Equal(before, File.ReadAllBytes(catalog));
        }
    }

    [Fact]
    public void RealMcp_AllMutatingToolsDryRun_DoNotWriteOrDelete()
    {
        using var scenario = WriteScenario.Create();
        var fixture = scenario.Fixture;
        var before = scenario.Signature();
        using var mcp = new McpProcess(["--allow-mutations"]);

        var add = CallOk(
            mcp,
            "add",
            new JsonObject
            {
                ["root"] = fixture.Root,
                ["store"] = fixture.StoreDirectory,
                ["spec"] = "extra",
                ["dryRun"] = true,
                ["offline"] = true,
            }
        );
        Assert.Contains(add["lockChanges"]!.AsArray(), change =>
            change!["action"]!.GetValue<string>() == "add"
            && change["name"]!.GetValue<string>() == "extra"
        );
        Assert.Contains(add["deploymentChanges"]!.AsArray(), change =>
            change!["action"]!.GetValue<string>() == "add"
            && change["name"]!.GetValue<string>() == "extra"
        );

        var remove = CallOk(
            mcp,
            "remove",
            new JsonObject
            {
                ["root"] = fixture.Root,
                ["store"] = fixture.StoreDirectory,
                ["name"] = "hello",
                ["dryRun"] = true,
                ["offline"] = true,
            }
        );
        Assert.Contains(remove["lockChanges"]!.AsArray(), change =>
            change!["action"]!.GetValue<string>() == "remove"
            && change["name"]!.GetValue<string>() == "hello"
        );
        Assert.Contains(remove["deploymentChanges"]!.AsArray(), change =>
            change!["action"]!.GetValue<string>() == "remove"
            && change["name"]!.GetValue<string>() == "hello"
        );

        var update = CallOk(
            mcp,
            "update",
            new JsonObject
            {
                ["root"] = fixture.Root,
                ["store"] = fixture.StoreDirectory,
                ["name"] = "hello",
                ["dryRun"] = true,
                ["offline"] = true,
            }
        );
        Assert.Contains(update["lockChanges"]!.AsArray(), change =>
            change!["action"]!.GetValue<string>() == "update"
            && change["name"]!.GetValue<string>() == "hello"
            && change["to"]!.GetValue<string>() == "3.0.0"
        );
        Assert.Contains(update["deploymentChanges"]!.AsArray(), change =>
            change!["action"]!.GetValue<string>() == "update"
            && change["name"]!.GetValue<string>() == "hello"
            && change["from"]!.GetValue<string>() == "2.0.0"
            && change["to"]!.GetValue<string>() == "3.0.0"
        );

        var sync = CallOk(
            mcp,
            "sync",
            new JsonObject
            {
                ["root"] = fixture.Root,
                ["store"] = fixture.StoreDirectory,
                ["dryRun"] = true,
                ["offline"] = true,
            }
        );
        Assert.Equal("win-x64", sync["platform"]!["rid"]!.GetValue<string>());
        Assert.Equal("win-x64", sync["platform"]!["installedRid"]!.GetValue<string>());
        Assert.Empty(sync["lockChanges"]!.AsArray());
        Assert.Empty(sync["deploymentChanges"]!.AsArray());

        var rollback = CallOk(
            mcp,
            "rollback",
            new JsonObject
            {
                ["root"] = fixture.Root,
                ["store"] = fixture.StoreDirectory,
                ["to"] = 1,
                ["dryRun"] = true,
                ["offline"] = true,
            }
        );
        Assert.Equal(2, rollback["fromGeneration"]!.GetValue<int>());
        Assert.Equal(1, rollback["toGeneration"]!.GetValue<int>());

        var sourceAdd = CallOk(
            mcp,
            "source_add",
            new JsonObject
            {
                ["root"] = fixture.Root,
                ["id"] = "third",
                ["index"] = "https://example.invalid/index.json",
                ["dryRun"] = true,
                ["offline"] = true,
            }
        );
        Assert.Contains(sourceAdd.AsArray(), source =>
            source!["id"]!.GetValue<string>() == "third"
        );

        var sourceRemove = CallOk(
            mcp,
            "source_remove",
            new JsonObject
            {
                ["root"] = fixture.Root,
                ["id"] = "second",
                ["dryRun"] = true,
                ["offline"] = true,
            }
        );
        Assert.Equal(["first"], sourceRemove.AsArray().Select(source =>
            source!["id"]!.GetValue<string>()
        ));

        var configSet = CallOk(
            mcp,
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
        Assert.Equal("linux-x64", configSet["rid"]!.GetValue<string>());

        var cacheClean = CallOk(
            mcp,
            "cache_clean",
            new JsonObject
            {
                ["root"] = fixture.Root,
                ["store"] = fixture.StoreDirectory,
                ["dryRun"] = true,
                ["offline"] = true,
            }
        );
        Assert.True(cacheClean["removed"]!.GetValue<int>() >= 1);

        var init = CallOk(
            mcp,
            "init",
            new JsonObject { ["root"] = scenario.FreshRoot, ["dryRun"] = true }
        );
        Assert.Equal(
            Path.Combine(scenario.FreshRoot, "seiko.conf"),
            init["created"]!.GetValue<string>()
        );

        var doctor = CallOk(
            mcp,
            "doctor",
            new JsonObject
            {
                ["root"] = fixture.Root,
                ["store"] = fixture.StoreDirectory,
                ["clean"] = true,
                ["dryRun"] = true,
                ["offline"] = true,
            }
        );
        Assert.Equal(2, doctor["cleanCount"]!.GetValue<int>());

        var catalog = CallOk(
            mcp,
            "index_catalog",
            new JsonObject
            {
                ["path"] = fixture.SourceDirectory,
                ["dryRun"] = true,
                ["offline"] = true,
            }
        );
        Assert.False(catalog["wrote"]!.GetValue<bool>());
        Assert.True(catalog["stale"]!.GetValue<bool>());

        Assert.Equal(before, scenario.Signature());
        Assert.Equal("resume-me", File.ReadAllText(scenario.Partial));
        Assert.True(Directory.Exists(scenario.Staging));
        Assert.Equal("sentinel-catalog", File.ReadAllText(scenario.Catalog));
        Assert.False(Directory.Exists(scenario.FreshRoot));
    }

    [Fact]
    public void RealMcp_HybridWriteToolsWithoutMutationsPermission_NeverWrite()
    {
        using var scenario = WriteScenario.Create();
        var fixture = scenario.Fixture;
        var before = scenario.Signature();
        using var mcp = new McpProcess([]);

        var doctorPreview = CallOk(
            mcp,
            "doctor",
            new JsonObject
            {
                ["root"] = fixture.Root,
                ["store"] = fixture.StoreDirectory,
                ["clean"] = true,
                ["dryRun"] = true,
            }
        );
        Assert.Equal(2, doctorPreview["cleanCount"]!.GetValue<int>());

        var catalogPreview = CallOk(
            mcp,
            "index_catalog",
            new JsonObject { ["path"] = fixture.SourceDirectory, ["dryRun"] = true }
        );
        Assert.False(catalogPreview["wrote"]!.GetValue<bool>());
        Assert.True(catalogPreview["stale"]!.GetValue<bool>());

        var badDoctorFlag = CallToolText(
            mcp,
            "doctor",
            new JsonObject
            {
                ["root"] = fixture.Root,
                ["store"] = fixture.StoreDirectory,
                ["clean"] = true,
                ["dryRun"] = "true",
            }
        );
        Assert.Contains("dryRun must be a boolean", badDoctorFlag);

        var badCatalogFlag = CallToolText(
            mcp,
            "index_catalog",
            new JsonObject { ["path"] = fixture.SourceDirectory, ["dryRun"] = "true" }
        );
        Assert.Contains("dryRun must be a boolean", badCatalogFlag);

        var doctorApply = CallToolText(
            mcp,
            "doctor",
            new JsonObject
            {
                ["root"] = fixture.Root,
                ["store"] = fixture.StoreDirectory,
                ["clean"] = true,
            }
        );
        Assert.Contains("mutations are disabled", doctorApply);

        var catalogApply = CallToolText(
            mcp,
            "index_catalog",
            new JsonObject { ["path"] = fixture.SourceDirectory }
        );
        Assert.Contains("mutations are disabled", catalogApply);

        var addApply = CallToolText(
            mcp,
            "add",
            new JsonObject
            {
                ["root"] = fixture.Root,
                ["spec"] = "extra",
                ["dryRun"] = true,
            }
        );
        Assert.Contains("mutations are disabled", addApply);

        Assert.Equal(before, scenario.Signature());
        Assert.Equal("resume-me", File.ReadAllText(scenario.Partial));
        Assert.True(Directory.Exists(scenario.Staging));
        Assert.Equal("sentinel-catalog", File.ReadAllText(scenario.Catalog));
    }

    [Fact]
    public void ToolDefinitions_DeriveDryRunSchemaAndValidationForEveryMutatingTool()
    {
        var server = new SeikoMcpServer(Path.GetTempPath(), allowMutations: true);
        var definitions = server.ToolDefinitions();

        Assert.Equal(
            new[]
            {
                "add",
                "cache_clean",
                "config_set",
                "doctor",
                "index_catalog",
                "init",
                "lock",
                "remove",
                "rollback",
                "source_add",
                "source_remove",
                "sync",
                "update",
            },
            definitions
                .Where(definition => definition.CanMutate)
                .Select(definition => definition.Name)
                .OrderBy(name => name, StringComparer.Ordinal)
        );

        foreach (var definition in definitions)
        {
            var properties = definition.Schema()["properties"]!.AsObject();
            if (!definition.CanMutate)
            {
                Assert.False(properties.ContainsKey("dryRun"), definition.Name);
                continue;
            }

            Assert.True(properties.ContainsKey("dryRun"), definition.Name);
            Assert.True(properties.ContainsKey("offline"), definition.Name);
            foreach (var property in new[] { "dryRun", "offline" })
            {
                // Central validation runs before any handler, so minimal
                // arguments suffice to prove every mutating tool rejects a
                // non-boolean flag instead of silently ignoring it.
                var result = CallTool(
                    server,
                    definition.Name,
                    new JsonObject { ["root"] = Path.GetTempPath(), [property] = "true" }
                );
                Assert.True(result["isError"]!.GetValue<bool>(), definition.Name);
                Assert.Contains(
                    $"{property} must be a boolean",
                    ToolText(result),
                    StringComparison.Ordinal
                );
            }
        }
    }

    private static JsonNode CallOk(McpProcess mcp, string tool, JsonObject arguments)
    {
        var result = mcp.Call(tool, arguments);
        Assert.False(result["isError"]!.GetValue<bool>(), $"{tool}: {ToolText(result)}");
        return JsonNode.Parse(ToolText(result))!;
    }

    private static string CallToolText(McpProcess mcp, string tool, JsonObject arguments)
    {
        var result = mcp.Call(tool, arguments);
        Assert.True(result["isError"]!.GetValue<bool>(), $"{tool}: {ToolText(result)}");
        return ToolText(result);
    }

    private static string NewDirectory()
    {
        var path = Path.Combine(Path.GetTempPath(), "seiko-tests", Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(path);
        return path;
    }
}

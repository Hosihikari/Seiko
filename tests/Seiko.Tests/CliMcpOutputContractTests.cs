using System.Text.Json.Nodes;
using Seiko.McpServer;
using Xunit;
using static Seiko.Tests.TestMcp;

namespace Seiko.Tests;

public sealed class CliMcpOutputContractTests
{
    private static void AddHello(
        Fixture fixture,
        string version = "1.0.0",
        string content = "hello"
    )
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

    private static JsonObject JsonData(string stdout) =>
        JsonNode.Parse(stdout)!.AsObject()["data"]!.AsObject();

    private static JsonObject AssertPackage(
        JsonNode? node,
        string name,
        string version,
        string source,
        bool indexVerified
    )
    {
        var package = Assert.IsType<JsonObject>(node);
        Assert.Equal(name, package["name"]!.GetValue<string>());
        Assert.Equal(version, package["version"]!.GetValue<string>());
        Assert.Equal(source, package["source"]!.GetValue<string>());
        Assert.Equal(indexVerified, package["indexVerified"]!.GetValue<bool>());
        return package;
    }

    [Fact]
    public void CliAddJson_CarriesPackagesWithSourceAndIndexVerification()
    {
        using var fixture = new Fixture();
        AddHello(fixture);
        fixture.WriteConfig("win-x64");

        var (stdout, stderr, exitCode) = Cli.Run([
            "add",
            "hello",
            "--root",
            fixture.Root,
            "--store",
            fixture.StoreDirectory,
            "--json",
            "--quiet",
        ]);

        Assert.Equal(0, exitCode);
        Assert.DoesNotContain("sk:", stderr);
        var data = JsonData(stdout);
        var packages = data["packages"]!.AsArray();
        AssertPackage(Assert.Single(packages), "hello", "1.0.0", "local", indexVerified: true);
    }

    [Fact]
    public void CliOriginAddJson_CarriesOriginSourceAsNotIndexVerified()
    {
        using var fixture = new Fixture();
        fixture.WriteConfig("win-x64");
        var origin = fixture.WriteOrigin("hello", "1.0.0", "hello.txt", "hello");

        var (stdout, stderr, exitCode) = Cli.Run([
            "add",
            fixture.Rel(origin),
            "--root",
            fixture.Root,
            "--store",
            fixture.StoreDirectory,
            "--json",
            "--quiet",
        ]);

        Assert.Equal(0, exitCode);
        Assert.DoesNotContain("sk:", stderr);
        var data = JsonData(stdout);
        AssertPackage(
            Assert.Single(data["packages"]!.AsArray()),
            "hello",
            "1.0.0",
            "origin",
            indexVerified: false
        );
    }

    [Fact]
    public void CliUpdateJson_CarriesPackagesForTheUpdatedLock()
    {
        using var fixture = new Fixture();
        AddHello(fixture);
        fixture.WriteConfig("win-x64", new SpecFixture("hello", "*"));
        new SeikoClient().Sync(fixture.Root, fixture.StoreDirectory);
        AddHello(fixture, "2.0.0", "two");

        var (stdout, stderr, exitCode) = Cli.Run([
            "update",
            "hello",
            "--root",
            fixture.Root,
            "--store",
            fixture.StoreDirectory,
            "--json",
            "--quiet",
        ]);

        Assert.Equal(0, exitCode);
        Assert.DoesNotContain("sk:", stderr);
        var data = JsonData(stdout);
        AssertPackage(
            Assert.Single(data["packages"]!.AsArray()),
            "hello",
            "2.0.0",
            "local",
            indexVerified: true
        );
    }

    [Fact]
    public void CliRemoveJson_CarriesPackagesForTheRemainingLock()
    {
        using var fixture = new Fixture();
        AddHello(fixture);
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
        new SeikoClient().Sync(fixture.Root, fixture.StoreDirectory);

        var (stdout, stderr, exitCode) = Cli.Run([
            "remove",
            "other",
            "--root",
            fixture.Root,
            "--store",
            fixture.StoreDirectory,
            "--json",
            "--quiet",
        ]);

        Assert.Equal(0, exitCode);
        Assert.DoesNotContain("sk:", stderr);
        var data = JsonData(stdout);
        AssertPackage(
            Assert.Single(data["packages"]!.AsArray()),
            "hello",
            "1.0.0",
            "local",
            indexVerified: true
        );
    }

    [Fact]
    public void McpMutationSchemas_ExposeTheDiagnosticsOption()
    {
        var server = new SeikoMcpServer(Path.GetTempPath(), allowMutations: true);
        var response = server.Handle("""{"jsonrpc":"2.0","id":1,"method":"tools/list"}""")!;
        var tools = JsonNode.Parse(response)!["result"]!["tools"]!.AsArray();

        foreach (var name in new[] { "add", "remove", "update", "sync" })
        {
            var tool = Assert.Single(tools, item => item!["name"]!.GetValue<string>() == name)!;
            var properties = tool["inputSchema"]!["properties"]!.AsObject();
            Assert.True(
                properties.TryGetPropertyValue("diagnostics", out var diagnostics),
                $"{name} schema is missing diagnostics"
            );
            Assert.Equal("boolean", diagnostics!["type"]!.GetValue<string>());
        }
    }

    [Fact]
    public void McpAddOutput_CarriesPackagesAndGatesDiagnostics()
    {
        using var fixture = new Fixture();
        AddHello(fixture);
        fixture.AddSei(
            "other",
            new VersionFixture
            {
                Version = "1.0.0",
                Artifacts = [new ArtifactFixture { Files = { ["other.txt"] = "other" } }],
            }
        );
        fixture.WriteConfig("win-x64");
        var server = new SeikoMcpServer(fixture.Root, allowMutations: true);

        var first = CallTool(
            server,
            "add",
            new JsonObject
            {
                ["root"] = fixture.Root,
                ["spec"] = "hello",
                ["store"] = fixture.StoreDirectory,
            }
        );
        Assert.False(first["isError"]!.GetValue<bool>(), ToolText(first));
        var firstData = JsonNode.Parse(ToolText(first))!.AsObject();
        AssertPackage(
            Assert.Single(firstData["packages"]!.AsArray()),
            "hello",
            "1.0.0",
            "local",
            indexVerified: true
        );
        Assert.True(firstData.ContainsKey("diagnostics"));
        Assert.Null(firstData["diagnostics"]);

        var second = CallTool(
            server,
            "add",
            new JsonObject
            {
                ["root"] = fixture.Root,
                ["spec"] = "other",
                ["store"] = fixture.StoreDirectory,
                ["diagnostics"] = true,
            }
        );
        Assert.False(second["isError"]!.GetValue<bool>(), ToolText(second));
        var secondData = JsonNode.Parse(ToolText(second))!.AsObject();
        Assert.Equal(2, secondData["packages"]!.AsArray().Count);
        Assert.NotEmpty(Assert.IsType<JsonArray>(secondData["diagnostics"]));
    }

    [Fact]
    public void McpOriginAddOutput_CarriesOriginSourceAsNotIndexVerified()
    {
        using var fixture = new Fixture();
        fixture.WriteConfig("win-x64");
        var origin = fixture.WriteOrigin("hello", "1.0.0", "hello.txt", "hello");
        var server = new SeikoMcpServer(fixture.Root, allowMutations: true);

        var result = CallTool(
            server,
            "add",
            new JsonObject
            {
                ["root"] = fixture.Root,
                ["spec"] = fixture.Rel(origin),
                ["store"] = fixture.StoreDirectory,
            }
        );

        Assert.False(result["isError"]!.GetValue<bool>(), ToolText(result));
        var data = JsonNode.Parse(ToolText(result))!.AsObject();
        AssertPackage(
            Assert.Single(data["packages"]!.AsArray()),
            "hello",
            "1.0.0",
            "origin",
            indexVerified: false
        );
    }

    [Fact]
    public void McpUpdateOutput_CarriesPackagesAndDiagnostics()
    {
        using var fixture = new Fixture();
        AddHello(fixture);
        fixture.WriteConfig("win-x64", new SpecFixture("hello", "*"));
        new SeikoClient().Sync(fixture.Root, fixture.StoreDirectory);
        AddHello(fixture, "2.0.0", "two");
        var server = new SeikoMcpServer(fixture.Root, allowMutations: true);

        var result = CallTool(
            server,
            "update",
            new JsonObject
            {
                ["root"] = fixture.Root,
                ["name"] = "hello",
                ["store"] = fixture.StoreDirectory,
                ["diagnostics"] = true,
            }
        );

        Assert.False(result["isError"]!.GetValue<bool>(), ToolText(result));
        var data = JsonNode.Parse(ToolText(result))!.AsObject();
        AssertPackage(
            Assert.Single(data["packages"]!.AsArray()),
            "hello",
            "2.0.0",
            "local",
            indexVerified: true
        );
        Assert.NotEmpty(Assert.IsType<JsonArray>(data["diagnostics"]));
    }

    [Fact]
    public void McpRemoveOutput_CarriesPackagesAndDiagnostics()
    {
        using var fixture = new Fixture();
        AddHello(fixture);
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
        new SeikoClient().Sync(fixture.Root, fixture.StoreDirectory);
        var server = new SeikoMcpServer(fixture.Root, allowMutations: true);

        var result = CallTool(
            server,
            "remove",
            new JsonObject
            {
                ["root"] = fixture.Root,
                ["name"] = "other",
                ["store"] = fixture.StoreDirectory,
                ["diagnostics"] = true,
            }
        );

        Assert.False(result["isError"]!.GetValue<bool>(), ToolText(result));
        var data = JsonNode.Parse(ToolText(result))!.AsObject();
        AssertPackage(
            Assert.Single(data["packages"]!.AsArray()),
            "hello",
            "1.0.0",
            "local",
            indexVerified: true
        );
        Assert.NotEmpty(Assert.IsType<JsonArray>(data["diagnostics"]));
    }

    [Fact]
    public void McpSyncOutput_CarriesPackagesAndGatesDiagnostics()
    {
        using var fixture = new Fixture();
        AddHello(fixture);
        fixture.WriteConfig("win-x64", new SpecFixture("hello", "[1.0.0]"));
        new SeikoClient().Sync(fixture.Root, fixture.StoreDirectory);
        var server = new SeikoMcpServer(fixture.Root, allowMutations: true);

        var result = CallTool(
            server,
            "sync",
            new JsonObject { ["root"] = fixture.Root, ["store"] = fixture.StoreDirectory }
        );

        Assert.False(result["isError"]!.GetValue<bool>(), ToolText(result));
        var data = JsonNode.Parse(ToolText(result))!.AsObject();
        AssertPackage(
            Assert.Single(data["packages"]!.AsArray()),
            "hello",
            "1.0.0",
            "local",
            indexVerified: true
        );
        Assert.True(data.ContainsKey("diagnostics"));
        Assert.Null(data["diagnostics"]);

        var withDiagnostics = CallTool(
            server,
            "sync",
            new JsonObject
            {
                ["root"] = fixture.Root,
                ["store"] = fixture.StoreDirectory,
                ["diagnostics"] = true,
            }
        );

        Assert.False(withDiagnostics["isError"]!.GetValue<bool>(), ToolText(withDiagnostics));
        var diagnosed = JsonNode.Parse(ToolText(withDiagnostics))!.AsObject();
        Assert.NotEmpty(Assert.IsType<JsonArray>(diagnosed["diagnostics"]));
    }

    [Fact]
    public void McpPreview_CarriesIndexVerifiedAndGatesDiagnostics()
    {
        using var fixture = new Fixture();
        AddHello(fixture);
        fixture.WriteConfig("win-x64");
        var server = new SeikoMcpServer(fixture.Root, allowMutations: true);

        var plain = CallTool(
            server,
            "add",
            new JsonObject
            {
                ["root"] = fixture.Root,
                ["spec"] = "hello",
                ["store"] = fixture.StoreDirectory,
                ["dryRun"] = true,
            }
        );
        Assert.False(plain["isError"]!.GetValue<bool>(), ToolText(plain));
        var plainData = JsonNode.Parse(ToolText(plain))!.AsObject();
        var plainChange = Assert.Single(
            plainData["lockChanges"]!.AsArray(),
            item => item!["name"]?.GetValue<string>() == "hello"
        )!.AsObject();
        Assert.Equal("local", plainChange["source"]!.GetValue<string>());
        Assert.True(plainChange["indexVerified"]!.GetValue<bool>());
        Assert.True(plainData.ContainsKey("diagnostics"));
        Assert.Null(plainData["diagnostics"]);

        var diagnosed = CallTool(
            server,
            "add",
            new JsonObject
            {
                ["root"] = fixture.Root,
                ["spec"] = "hello",
                ["store"] = fixture.StoreDirectory,
                ["dryRun"] = true,
                ["diagnostics"] = true,
            }
        );
        Assert.False(diagnosed["isError"]!.GetValue<bool>(), ToolText(diagnosed));
        var diagnosedData = JsonNode.Parse(ToolText(diagnosed))!.AsObject();
        Assert.NotEmpty(Assert.IsType<JsonArray>(diagnosedData["diagnostics"]));
    }

    [Fact]
    public void McpOriginPreview_MarksChangeNotIndexVerified()
    {
        using var fixture = new Fixture();
        fixture.WriteConfig("win-x64");
        var origin = fixture.WriteOrigin("hello", "1.0.0", "hello.txt", "hello");
        var server = new SeikoMcpServer(fixture.Root, allowMutations: true);

        var result = CallTool(
            server,
            "add",
            new JsonObject
            {
                ["root"] = fixture.Root,
                ["spec"] = fixture.Rel(origin),
                ["store"] = fixture.StoreDirectory,
                ["dryRun"] = true,
            }
        );

        Assert.False(result["isError"]!.GetValue<bool>(), ToolText(result));
        var data = JsonNode.Parse(ToolText(result))!.AsObject();
        var change = Assert.Single(
            data["lockChanges"]!.AsArray(),
            item => item!["name"]?.GetValue<string>() == "hello"
        )!.AsObject();
        Assert.Equal("origin", change["source"]!.GetValue<string>());
        Assert.False(change["indexVerified"]!.GetValue<bool>());
    }

    [Fact]
    public void McpSyncDryRun_RespectsDiagnosticsFlag()
    {
        using var fixture = new Fixture();
        AddHello(fixture);
        fixture.WriteConfig("win-x64", new SpecFixture("hello", "[1.0.0]"));
        new SeikoClient().Sync(fixture.Root, fixture.StoreDirectory);
        var server = new SeikoMcpServer(fixture.Root, allowMutations: true);

        var plain = CallTool(
            server,
            "sync",
            new JsonObject
            {
                ["root"] = fixture.Root,
                ["store"] = fixture.StoreDirectory,
                ["dryRun"] = true,
            }
        );
        Assert.False(plain["isError"]!.GetValue<bool>(), ToolText(plain));
        var plainData = JsonNode.Parse(ToolText(plain))!.AsObject();
        Assert.True(plainData.ContainsKey("diagnostics"));
        Assert.Null(plainData["diagnostics"]);

        var diagnosed = CallTool(
            server,
            "sync",
            new JsonObject
            {
                ["root"] = fixture.Root,
                ["store"] = fixture.StoreDirectory,
                ["dryRun"] = true,
                ["diagnostics"] = true,
            }
        );
        Assert.False(diagnosed["isError"]!.GetValue<bool>(), ToolText(diagnosed));
        var diagnosedData = JsonNode.Parse(ToolText(diagnosed))!.AsObject();
        Assert.NotEmpty(Assert.IsType<JsonArray>(diagnosedData["diagnostics"]));
    }
}

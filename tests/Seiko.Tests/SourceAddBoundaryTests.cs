using System.Text.Json.Nodes;
using Seiko.McpServer;
using Xunit;
using static Seiko.Tests.TestMcp;

namespace Seiko.Tests;

public sealed class SourceAddBoundaryTests
{
    private static Fixture LocalIndexFixture()
    {
        var fixture = new Fixture();
        fixture.WriteConfig("win-x64");
        File.WriteAllText(
            Path.Combine(fixture.Root, "index.json"),
            """{"schemaVersion":2,"generatedBy":"test","sei":[]}"""
        );
        return fixture;
    }

    private static Dictionary<string, string> CliEnvironment(Fixture fixture) =>
        new() { ["SEIKO_STORE"] = fixture.StoreDirectory };

    [Theory]
    [InlineData(".")]
    [InlineData("index.json")]
    public void Cli_SourceAddLocalIndexWithoutMirrorsSucceeds(string index)
    {
        using var fixture = LocalIndexFixture();

        var add = Cli.Run(
            ["source", "add", "extra", index, "--root", fixture.Root, "--json"],
            CliEnvironment(fixture)
        );

        Assert.True(
            add.ExitCode == 0,
            $"exit {add.ExitCode}\nstderr:\n{add.Stderr}\nstdout:\n{add.Stdout}"
        );
        var added = JsonNode.Parse(add.Stdout)!["data"]!
            .AsArray()
            .Single(item => item!["id"]!.GetValue<string>() == "extra")!;
        Assert.Equal(index, added["index"]!.GetValue<string>());
        Assert.True(added.AsObject().ContainsKey("mirrors"));
        Assert.Null(added["mirrors"]);
        var stored = Assert.Single(ConfigLoader.Load(fixture.Root).Sources, source =>
            source.Id == "extra"
        );
        Assert.Null(stored.Mirrors);
        Assert.DoesNotContain(
            "mirrors = [",
            File.ReadAllText(Path.Combine(fixture.Root, "seiko.conf"))
        );
    }

    [Fact]
    public void Cli_SourceAddMissingLocalIndexReportsSourceError()
    {
        using var fixture = new Fixture();
        fixture.WriteConfig("win-x64");
        var configPath = Path.Combine(fixture.Root, "seiko.conf");
        var before = File.ReadAllText(configPath);

        var add = Cli.Run(
            ["source", "add", "extra", "missing", "--root", fixture.Root, "--json"],
            CliEnvironment(fixture)
        );

        Assert.Equal(1, add.ExitCode);
        var error = JsonNode.Parse(add.Stdout)!["error"]!.AsObject();
        Assert.Equal("source", error["code"]!.GetValue<string>());
        Assert.Contains("index not found", error["message"]!.GetValue<string>());
        Assert.DoesNotContain("mirrors", error["message"]!.GetValue<string>());
        Assert.Equal(before, File.ReadAllText(configPath));
    }

    [Fact]
    public void Mcp_SourceAddLocalIndexAcceptsOmittedAndEmptyMirrors()
    {
        using var fixture = LocalIndexFixture();
        var mcp = new SeikoMcpServer(
            fixture.Root,
            allowMutations: true,
            defaultStore: fixture.StoreDirectory
        );

        var omitted = CallTool(
            mcp,
            "source_add",
            new JsonObject
            {
                ["root"] = fixture.Root,
                ["id"] = "omitted",
                ["index"] = ".",
            }
        );
        Assert.False(omitted["isError"]!.GetValue<bool>(), ToolText(omitted));

        var empty = CallTool(
            mcp,
            "source_add",
            new JsonObject
            {
                ["root"] = fixture.Root,
                ["id"] = "empty",
                ["index"] = "index.json",
                ["mirrors"] = new JsonArray(),
            }
        );
        Assert.False(empty["isError"]!.GetValue<bool>(), ToolText(empty));

        var addedEmpty = JsonNode
            .Parse(ToolText(empty))!
            .AsArray()
            .Single(item => item!["id"]!.GetValue<string>() == "empty")!;
        Assert.True(addedEmpty.AsObject().ContainsKey("mirrors"));
        Assert.Null(addedEmpty["mirrors"]);

        var stored = ConfigLoader.Load(fixture.Root).Sources;
        Assert.Null(Assert.Single(stored, source => source.Id == "omitted").Mirrors);
        Assert.Null(Assert.Single(stored, source => source.Id == "empty").Mirrors);
    }

    [Fact]
    public void Mcp_SourceAddLocalIndexStillRejectsNonEmptyMirrors()
    {
        using var fixture = LocalIndexFixture();
        var mcp = new SeikoMcpServer(
            fixture.Root,
            allowMutations: true,
            defaultStore: fixture.StoreDirectory
        );

        var result = CallTool(
            mcp,
            "source_add",
            new JsonObject
            {
                ["root"] = fixture.Root,
                ["id"] = "bad-local",
                ["index"] = ".",
                ["mirrors"] = new JsonArray("https://mirror.example.invalid/index.json"),
            }
        );

        Assert.True(result["isError"]!.GetValue<bool>());
        Assert.Contains("mirrors are only allowed on http(s) sources", ToolText(result));
    }

    [Fact]
    public void SourceAdd_EmptyMirrorsListIsEquivalentToAbsentForLocalAndHttp()
    {
        using var fixture = new Fixture();
        fixture.WriteConfig("win-x64");
        var client = new SeikoClient();

        client.SourceAdd(
            fixture.Root,
            "local-empty",
            Path.Combine(fixture.SourceDirectory, "index.json"),
            mirrors: []
        );
        client.SourceAdd(
            fixture.Root,
            "http-empty",
            "https://example.invalid/index.json",
            mirrors: []
        );

        var sources = client.ListSources(fixture.Root);
        Assert.Null(Assert.Single(sources, source => source.Id == "local-empty").Mirrors);
        Assert.Null(Assert.Single(sources, source => source.Id == "http-empty").Mirrors);
        Assert.DoesNotContain(
            "mirrors = [",
            File.ReadAllText(Path.Combine(fixture.Root, "seiko.conf"))
        );
    }

    [Fact]
    public void SourceAdd_DryRunWithEmptyMirrorsOnLocalIndexSucceedsWithoutWriting()
    {
        using var fixture = new Fixture();
        fixture.WriteConfig("win-x64");
        var configPath = Path.Combine(fixture.Root, "seiko.conf");
        var before = File.ReadAllText(configPath);
        var client = new SeikoClient();

        var preview = client.SourceAdd(
            fixture.Root,
            "local-preview",
            Path.Combine(fixture.SourceDirectory, "index.json"),
            mirrors: [],
            dryRun: true
        );

        Assert.Null(Assert.Single(preview, source => source.Id == "local-preview").Mirrors);
        Assert.Equal(before, File.ReadAllText(configPath));
    }
}

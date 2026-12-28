using System.Text.Json.Nodes;
using Seiko.McpServer;
using Xunit;
using static Seiko.Tests.TestMcp;

namespace Seiko.Tests;

public sealed class SourceAddReservedSourceTests
{
    private const string ReservedIndex = "http://127.0.0.1:1/index.json";

    private static Dictionary<string, string> CliEnvironment(Fixture fixture) =>
        new() { ["SEIKO_STORE"] = fixture.StoreDirectory };

    [Fact]
    public void SourceAdd_RejectsReservedOriginIdBeforeWriting()
    {
        using var fixture = new Fixture();
        fixture.WriteConfig("win-x64");
        var configPath = Path.Combine(fixture.Root, "seiko.conf");
        var before = File.ReadAllText(configPath);
        var client = new SeikoClient();

        var error = Assert.Throws<SeikoException>(() =>
            client.SourceAdd(fixture.Root, "origin", ReservedIndex)
        );

        Assert.Equal("source", error.Code);
        Assert.Contains("reserved for local files", error.Message);
        Assert.Contains("rename", error.Hint!, StringComparison.Ordinal);
        Assert.Equal("hint.origin-reserved", error.HintKey);
        Assert.Equal(before, File.ReadAllText(configPath));
        Assert.DoesNotContain(client.ListSources(fixture.Root), source => source.Id == "origin");
        Assert.False(File.Exists(Path.Combine(fixture.Root, ".seiko", "install.lock")));
    }

    [Fact]
    public void SourceAdd_DryRunRejectsReservedOriginIdWithoutWriting()
    {
        using var fixture = new Fixture();
        fixture.WriteConfig("win-x64");
        var configPath = Path.Combine(fixture.Root, "seiko.conf");
        var before = File.ReadAllText(configPath);
        var client = new SeikoClient();

        var error = Assert.Throws<SeikoException>(() =>
            client.SourceAdd(fixture.Root, "origin", ReservedIndex, dryRun: true)
        );

        Assert.Equal("source", error.Code);
        Assert.Equal("hint.origin-reserved", error.HintKey);
        Assert.Equal(before, File.ReadAllText(configPath));
        Assert.False(File.Exists(Path.Combine(fixture.Root, ".seiko", "install.lock")));
    }

    [Fact]
    public void Cli_SourceAddRejectsReservedOriginIdBeforeWriting()
    {
        using var fixture = new Fixture();
        fixture.WriteConfig("win-x64");
        var configPath = Path.Combine(fixture.Root, "seiko.conf");
        var before = File.ReadAllText(configPath);

        var add = Cli.Run(
            ["source", "add", "origin", ReservedIndex, "--root", fixture.Root, "--json"],
            CliEnvironment(fixture)
        );

        Assert.Equal(1, add.ExitCode);
        var error = JsonNode.Parse(add.Stdout)!["error"]!.AsObject();
        Assert.Equal("source", error["code"]!.GetValue<string>());
        Assert.Contains(
            "reserved for local files",
            error["message"]!.GetValue<string>(),
            StringComparison.Ordinal
        );
        Assert.Contains(
            "rename",
            error["hint"]!.GetValue<string>(),
            StringComparison.Ordinal
        );
        Assert.Equal(before, File.ReadAllText(configPath));
        Assert.False(File.Exists(Path.Combine(fixture.Root, ".seiko", "install.lock")));

        var list = Cli.Run(
            ["source", "list", "--root", fixture.Root, "--json"],
            CliEnvironment(fixture)
        );
        Assert.Equal(0, list.ExitCode);
    }

    [Fact]
    public void Mcp_SourceAddRejectsReservedOriginIdBeforeWriting()
    {
        using var fixture = new Fixture();
        fixture.WriteConfig("win-x64");
        var configPath = Path.Combine(fixture.Root, "seiko.conf");
        var before = File.ReadAllText(configPath);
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
                ["id"] = "origin",
                ["index"] = ReservedIndex,
            }
        );

        Assert.True(result["isError"]!.GetValue<bool>());
        Assert.Contains("reserved for local files", ToolText(result));
        Assert.Equal(before, File.ReadAllText(configPath));
        Assert.False(File.Exists(Path.Combine(fixture.Root, ".seiko", "install.lock")));
    }
}

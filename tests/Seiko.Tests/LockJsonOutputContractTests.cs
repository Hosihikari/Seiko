using System.Text.Json.Nodes;
using Seiko.McpServer;
using Xunit;
using static Seiko.Tests.TestMcp;

namespace Seiko.Tests;

public sealed class LockJsonOutputContractTests
{
    private static void AddHello(Fixture fixture)
    {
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
    }

    private static string LockPath(Fixture fixture) =>
        Path.Combine(fixture.Root, "seiko.lock");

    private static JsonNode Data(string stdout) => JsonNode.Parse(stdout)!["data"]!;

    [Fact]
    public void CliLockDryRunJson_UsesLockChangesAndDeploymentChangesWithoutLegacyChanges()
    {
        using var fixture = new Fixture();
        AddHello(fixture);
        fixture.WriteConfig("win-x64", new SpecFixture("hello", "[1.0.0]"));
        new SeikoClient().Lock(fixture.Root, fixture.StoreDirectory);
        var lockPath = LockPath(fixture);
        var before = File.ReadAllBytes(lockPath);
        fixture.WriteConfig("win-x64", new SpecFixture("hello", "[2.0.0]"));

        var (stdout, stderr, exitCode) = Cli.Run([
            "lock",
            "--dry-run",
            "--root",
            fixture.Root,
            "--store",
            fixture.StoreDirectory,
            "--json",
            "--quiet",
        ]);

        Assert.True(exitCode == 0, $"exit {exitCode}\nstderr:\n{stderr}\nstdout:\n{stdout}");
        Assert.DoesNotContain("sk:", stderr);
        var data = Data(stdout).AsObject();
        Assert.False(data.ContainsKey("changes"));
        Assert.False(data["written"]!.GetValue<bool>());
        Assert.True(data["changed"]!.GetValue<bool>());
        Assert.Contains(
            data["lockChanges"]!.AsArray(),
            change =>
                change!["action"]!.GetValue<string>() == "update"
                && change["name"]!.GetValue<string>() == "hello"
                && change["to"]!.GetValue<string>() == "2.0.0"
        );
        Assert.Empty(data["deploymentChanges"]!.AsArray());
        Assert.Equal(before, File.ReadAllBytes(lockPath));
    }

    [Fact]
    public void McpLockJson_UsesLockChangesAndDeploymentChangesWithoutLegacyChanges()
    {
        using var fixture = new Fixture();
        AddHello(fixture);
        fixture.WriteConfig("win-x64", new SpecFixture("hello", "[1.0.0]"));
        new SeikoClient().Lock(fixture.Root, fixture.StoreDirectory);
        var lockPath = LockPath(fixture);
        var before = File.ReadAllBytes(lockPath);
        fixture.WriteConfig("win-x64", new SpecFixture("hello", "[2.0.0]"));
        var server = new SeikoMcpServer(fixture.Root, allowMutations: true);

        var previewResult = CallTool(
            server,
            "lock",
            new JsonObject
            {
                ["root"] = fixture.Root,
                ["store"] = fixture.StoreDirectory,
                ["dryRun"] = true,
            }
        );
        Assert.False(previewResult["isError"]!.GetValue<bool>(), ToolText(previewResult));
        var preview = JsonNode.Parse(ToolText(previewResult))!.AsObject();
        Assert.False(preview.ContainsKey("changes"));
        Assert.True(preview["changed"]!.GetValue<bool>());
        Assert.Contains(
            preview["lockChanges"]!.AsArray(),
            change =>
                change!["action"]!.GetValue<string>() == "update"
                && change["name"]!.GetValue<string>() == "hello"
                && change["to"]!.GetValue<string>() == "2.0.0"
        );
        Assert.Empty(preview["deploymentChanges"]!.AsArray());
        Assert.Equal(before, File.ReadAllBytes(lockPath));

        var writeResult = CallTool(
            server,
            "lock",
            new JsonObject
            {
                ["root"] = fixture.Root,
                ["store"] = fixture.StoreDirectory,
                ["write"] = true,
            }
        );
        Assert.False(writeResult["isError"]!.GetValue<bool>(), ToolText(writeResult));
        var written = JsonNode.Parse(ToolText(writeResult))!.AsObject();
        Assert.False(written.ContainsKey("changes"));
        Assert.True(written["written"]!.GetValue<bool>());
        Assert.NotEmpty(written["lockChanges"]!.AsArray());
        Assert.Empty(written["deploymentChanges"]!.AsArray());

        var checkResult = CallTool(
            server,
            "lock",
            new JsonObject
            {
                ["root"] = fixture.Root,
                ["store"] = fixture.StoreDirectory,
                ["check"] = true,
            }
        );
        Assert.False(checkResult["isError"]!.GetValue<bool>(), ToolText(checkResult));
        var checkedData = JsonNode.Parse(ToolText(checkResult))!.AsObject();
        Assert.False(checkedData.ContainsKey("changes"));
        Assert.Empty(checkedData["lockChanges"]!.AsArray());
        Assert.Empty(checkedData["deploymentChanges"]!.AsArray());
    }
}

using System.Text.Json.Nodes;
using Seiko.McpServer;
using Xunit;
using static Seiko.Tests.TestMcp;

namespace Seiko.Tests;

// F06: changing the configured platform must be reflected by every read-only
// check and by outdated's installable calculation; the lock records the old
// target until the next sync.
public sealed class TargetPlatformTests
{
    private static Fixture FixtureAfterPlatformSwitch(
        string newVersionRid = "linux-x64",
        string configuredRid = "linux-x64"
    )
    {
        var fixture = new Fixture();
        fixture.AddSei(
            "alpha",
            new VersionFixture
            {
                Version = "1.0.0",
                Artifacts =
                [
                    new ArtifactFixture
                    {
                        Rid = "win-x64",
                        Files = { ["alpha.txt"] = "one" },
                    },
                ],
            }
        );
        fixture.WriteConfig("win-x64", new SpecFixture("alpha", "[1.0.0,2.0.0)"));
        var client = new SeikoClient();
        client.Sync(fixture.Root, fixture.StoreDirectory);
        fixture.AddSei(
            "alpha",
            new VersionFixture
            {
                Version = "1.1.0",
                Artifacts =
                [
                    new ArtifactFixture
                    {
                        Rid = newVersionRid,
                        Files = { ["alpha.txt"] = "two" },
                    },
                ],
            }
        );
        client.ConfigSet(fixture.Root, "rid", configuredRid);
        return fixture;
    }

    private static Fixture SyncedFixture(string configuredRid)
    {
        var fixture = new Fixture();
        fixture.AddSei(
            "alpha",
            new VersionFixture
            {
                Version = "1.0.0",
                Artifacts = [new ArtifactFixture { Files = { ["alpha.txt"] = "one" } }],
            }
        );
        fixture.WriteConfig(configuredRid, new SpecFixture("alpha", "[1.0.0]"));
        new SeikoClient().Sync(fixture.Root, fixture.StoreDirectory);
        return fixture;
    }

    [Fact]
    public void Doctor_ReportsLockTargetMismatchAfterConfigRidChange()
    {
        using var fixture = FixtureAfterPlatformSwitch();

        var result = new Doctor().Run(fixture.Root, fixture.StoreDirectory);

        var finding = Assert.Single(result.Findings, item => item.Code == "lock-target");
        Assert.Equal("error", finding.Severity);
        Assert.Equal(
            "lock targets rid 'win-x64', but the config selects 'linux-x64'",
            finding.Message
        );
        Assert.Equal("doctor.lock-target", finding.MessageKey);
        Assert.Equal("hint.lock-target", finding.HintKey);
        Assert.False(string.IsNullOrWhiteSpace(finding.Hint));
    }

    [Fact]
    public void Doctor_LockTargetComparisonIsCaseInsensitive()
    {
        using var fixture = SyncedFixture("win-x64");
        new SeikoClient().ConfigSet(fixture.Root, "rid", "WIN-X64");

        var result = new Doctor().Run(fixture.Root, fixture.StoreDirectory);

        Assert.DoesNotContain(result.Findings, finding => finding.Code == "lock-target");
    }

    [Fact]
    public void Doctor_TreatsBlankConfiguredRidAsHostDefault()
    {
        using var fixture = SyncedFixture(SeikoClient.DefaultRid());
        new SeikoClient().ConfigSet(fixture.Root, "rid", null);

        var result = new Doctor().Run(fixture.Root, fixture.StoreDirectory);

        Assert.DoesNotContain(result.Findings, finding => finding.Code == "lock-target");
    }

    [Theory]
    [InlineData("check")]
    [InlineData("doctor")]
    public void CliCheckCommands_ReportLockTargetMismatchAfterPlatformSwitch(string command)
    {
        using var fixture = FixtureAfterPlatformSwitch();

        var (stdout, stderr, exitCode) = Cli.Run([
            command,
            "--root",
            fixture.Root,
            "--store",
            fixture.StoreDirectory,
            "--json",
            "--quiet",
        ]);

        Assert.True(exitCode == 1, $"exit {exitCode}\nstderr:\n{stderr}\nstdout:\n{stdout}");
        Assert.True(string.IsNullOrEmpty(stderr), $"stderr:\n{stderr}");
        var data = JsonNode.Parse(stdout)!["data"]!.AsObject();
        var finding = Assert.Single(data["findings"]!.AsArray());
        Assert.Equal("error", finding!["severity"]!.GetValue<string>());
        Assert.Equal("lock-target", finding["code"]!.GetValue<string>());
        Assert.Equal(
            "lock targets rid 'win-x64', but the config selects 'linux-x64'",
            finding["message"]!.GetValue<string>()
        );
    }

    [Fact]
    public void CliCheck_TranslatesLockTargetMismatch()
    {
        using var fixture = FixtureAfterPlatformSwitch();

        var (stdout, stderr, exitCode) = Cli.Run(
            ["check", "--root", fixture.Root, "--store", fixture.StoreDirectory],
            new Dictionary<string, string> { ["LANG"] = "zh_CN.UTF-8" }
        );

        var text = stdout + stderr;
        Assert.True(exitCode == 1, $"exit {exitCode}\n{text}");
        Assert.Contains("锁的目标平台是 'win-x64'，但配置选择的是 'linux-x64'", text);
    }

    [Theory]
    [InlineData("check")]
    [InlineData("doctor")]
    public void McpCheckTools_ReportLockTargetMismatchAfterPlatformSwitch(string tool)
    {
        using var fixture = FixtureAfterPlatformSwitch();
        var server = new SeikoMcpServer(
            fixture.Root,
            allowMutations: false,
            defaultStore: fixture.StoreDirectory
        );

        var result = CallTool(server, tool, new JsonObject { ["root"] = fixture.Root });

        Assert.False(result["isError"]!.GetValue<bool>());
        var data = JsonNode.Parse(ToolText(result))!.AsObject();
        var finding = Assert.Single(data["findings"]!.AsArray());
        Assert.Equal("error", finding!["severity"]!.GetValue<string>());
        Assert.Equal("lock-target", finding["code"]!.GetValue<string>());
        Assert.Equal(
            "lock targets rid 'win-x64', but the config selects 'linux-x64'",
            finding["message"]!.GetValue<string>()
        );
    }

    [Fact]
    public void Outdated_UsesConfiguredTargetAfterPlatformSwitch()
    {
        using var fixture = FixtureAfterPlatformSwitch();

        var item = Assert.Single(
            new SeikoClient().Outdated(fixture.Root, storeRoot: fixture.StoreDirectory)
        );

        Assert.Equal("1.0.0", item.Current);
        Assert.Equal("1.1.0", item.LatestInRange);
        Assert.Equal("1.1.0", item.Latest);
        Assert.Equal("1.1.0", item.LatestInstallable);
        Assert.DoesNotContain(item.Blockers, blocker => blocker.Relation == "rid");
    }

    [Fact]
    public void Outdated_ReportsRidBlockerForConfiguredTarget()
    {
        using var fixture = FixtureAfterPlatformSwitch(newVersionRid: "win-x64");

        var item = Assert.Single(
            new SeikoClient().Outdated(fixture.Root, storeRoot: fixture.StoreDirectory)
        );

        Assert.Equal("1.1.0", item.LatestInRange);
        Assert.Null(item.LatestInstallable);
        var blocker = Assert.Single(item.Blockers, entry => entry.Relation == "rid");
        Assert.Equal("linux-x64", blocker.Target);
    }

    [Fact]
    public void CliOutdated_UsesConfiguredTargetAfterPlatformSwitch()
    {
        using var fixture = FixtureAfterPlatformSwitch();

        var (stdout, stderr, exitCode) = Cli.Run(
            [
                "outdated",
                "--root",
                fixture.Root,
                "--diagnostics",
                "--json",
                "--quiet",
            ],
            new Dictionary<string, string> { ["SEIKO_STORE"] = fixture.StoreDirectory }
        );

        Assert.True(exitCode == 0, $"exit {exitCode}\nstderr:\n{stderr}\nstdout:\n{stdout}");
        Assert.True(string.IsNullOrEmpty(stderr), $"stderr:\n{stderr}");
        var item = Assert.Single(JsonNode.Parse(stdout)!["data"]!.AsArray());
        Assert.Equal("1.1.0", item!["latestInRange"]!.GetValue<string>());
        Assert.Equal("1.1.0", item["latestInstallable"]!.GetValue<string>());
        Assert.DoesNotContain(
            item["blockers"]!.AsArray(),
            blocker => blocker!["relation"]!.GetValue<string>() == "rid"
        );
    }

    [Fact]
    public void McpOutdated_UsesConfiguredTargetAfterPlatformSwitch()
    {
        using var fixture = FixtureAfterPlatformSwitch();
        var server = new SeikoMcpServer(fixture.Root, allowMutations: false);

        var result = CallTool(
            server,
            "outdated",
            new JsonObject { ["root"] = fixture.Root, ["store"] = fixture.StoreDirectory }
        );

        Assert.False(result["isError"]!.GetValue<bool>());
        var item = Assert.Single(JsonNode.Parse(ToolText(result))!.AsArray());
        Assert.Equal("1.1.0", item!["latestInRange"]!.GetValue<string>());
        Assert.Equal("1.1.0", item["latestInstallable"]!.GetValue<string>());
        Assert.DoesNotContain(
            item["blockers"]!.AsArray(),
            blocker => blocker!["relation"]!.GetValue<string>() == "rid"
        );
    }
}

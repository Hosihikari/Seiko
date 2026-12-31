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
    public void Doctor_ReportsUncoveredPlatformAndRidMismatchAfterConfigRidChange()
    {
        using var fixture = FixtureAfterPlatformSwitch();

        var result = new Doctor().Run(fixture.Root, fixture.StoreDirectory);

        var uncovered = Assert.Single(result.Findings, item => item.Code == "lock-uncovered");
        Assert.Equal("warning", uncovered.Severity);
        Assert.Equal("lock has no solution for platform 'linux-x64'", uncovered.Message);
        Assert.Equal("doctor.lock-uncovered", uncovered.MessageKey);
        Assert.Equal("hint.lock-target", uncovered.HintKey);
        Assert.False(string.IsNullOrWhiteSpace(uncovered.Hint));

        var ridMismatch = Assert.Single(result.Findings, item => item.Code == "deploy-rid");
        Assert.Equal("warning", ridMismatch.Severity);
        Assert.Equal(
            "deployment was made for rid 'win-x64', but the configured rid is 'linux-x64'",
            ridMismatch.Message
        );
        Assert.Equal("doctor.deploy-rid", ridMismatch.MessageKey);
        Assert.Equal("hint.deploy-pending", ridMismatch.HintKey);
        Assert.False(string.IsNullOrWhiteSpace(ridMismatch.Hint));
        Assert.DoesNotContain(result.Findings, item => item.Severity == "error");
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
    public void CliCheckCommands_ReportPlatformSwitchWarningsAfterPlatformSwitch(string command)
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

        Assert.True(exitCode == 0, $"exit {exitCode}\nstderr:\n{stderr}\nstdout:\n{stdout}");
        Assert.True(string.IsNullOrEmpty(stderr), $"stderr:\n{stderr}");
        var data = JsonNode.Parse(stdout)!["data"]!.AsObject();
        var findings = data["findings"]!.AsArray();
        Assert.Equal(2, findings.Count);
        Assert.All(findings, finding => Assert.Equal("warning", finding!["severity"]!.GetValue<string>()));
        Assert.Contains(findings, finding => finding!["code"]!.GetValue<string>() == "lock-uncovered");
        Assert.Contains(findings, finding => finding!["code"]!.GetValue<string>() == "deploy-rid");

        var (strictStdout, strictStderr, strictExit) = Cli.Run([
            command,
            "--root",
            fixture.Root,
            "--store",
            fixture.StoreDirectory,
            "--strict",
            "--json",
            "--quiet",
        ]);
        Assert.True(
            strictExit == 1,
            $"exit {strictExit}\nstderr:\n{strictStderr}\nstdout:\n{strictStdout}"
        );
        Assert.True(string.IsNullOrEmpty(strictStderr), $"stderr:\n{strictStderr}");
    }

    [Fact]
    public void CliCheck_TranslatesPlatformSwitchWarnings()
    {
        using var fixture = FixtureAfterPlatformSwitch();

        var (stdout, stderr, exitCode) = Cli.Run(
            ["check", "--root", fixture.Root, "--store", fixture.StoreDirectory],
            new Dictionary<string, string> { ["LANG"] = "zh_CN.UTF-8" }
        );

        var text = stdout + stderr;
        Assert.True(exitCode == 0, $"exit {exitCode}\n{text}");
        Assert.Contains("锁对平台 'linux-x64' 没有解", text);
        Assert.Contains("实际部署的 rid 是 'win-x64'，但配置的 rid 是 'linux-x64'", text);
    }

    [Theory]
    [InlineData("check")]
    [InlineData("doctor")]
    public void McpCheckTools_ReportPlatformSwitchWarningsAfterPlatformSwitch(string tool)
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
        var findings = data["findings"]!.AsArray();
        Assert.Equal(2, findings.Count);
        Assert.All(findings, finding => Assert.Equal("warning", finding!["severity"]!.GetValue<string>()));
        Assert.Contains(findings, finding => finding!["code"]!.GetValue<string>() == "lock-uncovered");
        Assert.Contains(findings, finding => finding!["code"]!.GetValue<string>() == "deploy-rid");
        Assert.False(data["failed"]!.GetValue<bool>());

        var strict = CallTool(
            server,
            tool,
            new JsonObject { ["root"] = fixture.Root, ["strict"] = true }
        );
        Assert.False(strict["isError"]!.GetValue<bool>());
        var strictData = JsonNode.Parse(ToolText(strict))!.AsObject();
        Assert.True(strictData["failed"]!.GetValue<bool>());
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
        var data = JsonNode.Parse(stdout)!["data"]!.AsObject();
        Assert.Equal("coverage", data["platform"]!["mode"]!.GetValue<string>());
        Assert.Equal("linux-x64", data["platform"]!["rid"]!.GetValue<string>());
        Assert.Equal("win-x64", data["platform"]!["installedRid"]!.GetValue<string>());
        Assert.Empty(data["packages"]!.AsArray());
        var diagnostic = Assert.Single(data["diagnostics"]!.AsArray());
        Assert.Equal("platform-unsupported", diagnostic!["kind"]!.GetValue<string>());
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
        var data = JsonNode.Parse(ToolText(result))!.AsObject();
        Assert.Equal("coverage", data["platform"]!["mode"]!.GetValue<string>());
        Assert.Equal("linux-x64", data["platform"]!["rid"]!.GetValue<string>());
        Assert.Equal("win-x64", data["platform"]!["installedRid"]!.GetValue<string>());
        Assert.Empty(data["packages"]!.AsArray());
        var diagnostic = Assert.Single(data["diagnostics"]!.AsArray());
        Assert.Equal("platform-unsupported", diagnostic!["kind"]!.GetValue<string>());
    }

    [Fact]
    public void CliUpdateNoSync_JsonPlatformMatchesProjectedTargetSlice()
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
        fixture.WriteConfig("win-x64", new SpecFixture("demo"));
        var client = new SeikoClient();
        client.Lock(fixture.Root, fixture.StoreDirectory, rids: ["linux-x64"]);

        var (stdout, stderr, exitCode) = Cli.Run(
            [
                "update",
                "demo",
                "--no-sync",
                "--root",
                fixture.Root,
                "--store",
                fixture.StoreDirectory,
                "--json",
                "--quiet",
            ],
            new Dictionary<string, string> { ["SEIKO_STORE"] = fixture.StoreDirectory }
        );

        Assert.True(exitCode == 0, $"exit {exitCode}\nstderr:\n{stderr}\nstdout:\n{stdout}");
        Assert.True(string.IsNullOrEmpty(stderr), $"stderr:\n{stderr}");
        var data = JsonNode.Parse(stdout)!["data"]!.AsObject();
        var platform = data["platform"]!.AsObject();
        Assert.Equal("target", platform["mode"]!.GetValue<string>());
        Assert.Equal("linux-x64", platform["rid"]!.GetValue<string>());
        Assert.False(platform.ContainsKey("installedRid"));
        var package = Assert.Single(data["packages"]!.AsArray())!;
        Assert.Equal("demo", package["name"]!.GetValue<string>());
        Assert.Equal("1.0.0", package["version"]!.GetValue<string>());
    }
}

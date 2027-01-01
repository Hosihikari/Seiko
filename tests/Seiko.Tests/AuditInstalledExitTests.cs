using System.Text.Json.Nodes;
using Seiko.McpServer;
using Xunit;
using static Seiko.Tests.TestMcp;

namespace Seiko.Tests;

public sealed class AuditInstalledExitTests
{
    private static void AddAdvisoryLib(Fixture fixture)
    {
        fixture.AddSei(
            "lib",
            new VersionFixture
            {
                Version = "1.0.0",
                Advisory = new AdvisoryInfo
                {
                    Severity = "high",
                    Url = "https://example.test/advisory/1",
                },
                Artifacts =
                [
                    new ArtifactFixture
                    {
                        Rid = "win-x64",
                        Files = { ["lib.txt"] = "lib" },
                    },
                ],
            }
        );
        fixture.WriteConfig("win-x64", new SpecFixture("lib", "[1.0.0]"));
    }

    private static (string Stdout, string Stderr, int ExitCode) Run(
        Fixture fixture,
        params string[] args
    ) =>
        Cli.Run(
            args,
            new Dictionary<string, string> { ["SEIKO_STORE"] = fixture.StoreDirectory }
        );

    private static JsonObject ParseData(string stdout) =>
        JsonNode.Parse(stdout)!.AsObject()["data"]!.AsObject();

    private static JsonObject RunJson(Fixture fixture, int expectedExit, params string[] args)
    {
        var full = args.Concat(["--json", "--quiet"]).ToArray();
        var (stdout, stderr, exitCode) = Run(fixture, full);
        Assert.True(
            exitCode == expectedExit,
            $"{string.Join(' ', full)}: exit {exitCode}\nstderr:\n{stderr}\nstdout:\n{stdout}"
        );
        Assert.True(string.IsNullOrEmpty(stderr), $"stderr:\n{stderr}");
        return ParseData(stdout);
    }

    private static void AssertInstalledUnavailable(JsonObject data)
    {
        Assert.Empty(data["findings"]!.AsArray());
        Assert.Empty(data["unknown"]!.AsArray());
        var diagnostic = Assert.Single(
            data["diagnostics"]!.AsArray(),
            item => item!["kind"]!.GetValue<string>() == "installed-unavailable"
        );
        Assert.False(
            string.IsNullOrWhiteSpace(diagnostic!["message"]!.GetValue<string>())
        );
    }

    private static void BreakSnapshot(Fixture fixture, string mode)
    {
        var statePath = Path.Combine(fixture.Root, ".seiko", "state.json");
        switch (mode)
        {
            case "invalid-state":
                File.WriteAllText(statePath, "{invalid");
                break;
            case "missing-generation-lock":
                File.Delete(
                    Path.Combine(
                        fixture.Root,
                        ".seiko",
                        "generations",
                        "1",
                        "lock.json"
                    )
                );
                break;
            case "state-without-rid":
                var node = JsonNode.Parse(File.ReadAllText(statePath))!.AsObject();
                node.Remove("rid");
                File.WriteAllText(statePath, node.ToJsonString());
                break;
            default:
                throw new ArgumentOutOfRangeException(nameof(mode), mode, null);
        }
    }

    [Theory]
    [InlineData("never-deployed")]
    [InlineData("invalid-state")]
    [InlineData("missing-generation-lock")]
    [InlineData("state-without-rid")]
    public void AuditInstalled_WithoutUsableDeploymentSnapshot_FailsWithDiagnostic(
        string mode
    )
    {
        using var fixture = new Fixture();
        AddAdvisoryLib(fixture);
        var client = new SeikoClient();
        if (mode == "never-deployed")
        {
            client.Lock(fixture.Root, fixture.StoreDirectory);
            Assert.False(File.Exists(Path.Combine(fixture.Root, ".seiko", "state.json")));
        }
        else
        {
            client.Sync(fixture.Root, fixture.StoreDirectory);
            BreakSnapshot(fixture, mode);
        }

        // The project lock contains an advisory, but --installed must not fall
        // back to it when no usable deployment snapshot exists.
        var result = client.AuditQuery(
            fixture.Root,
            storeRoot: fixture.StoreDirectory,
            installed: true
        );
        Assert.Empty(result.Findings);
        Assert.Empty(result.Unknown);
        var diagnostic = Assert.Single(
            result.Diagnostics,
            item => item.Kind == "installed-unavailable"
        );
        Assert.False(string.IsNullOrWhiteSpace(diagnostic.Message));

        var json = RunJson(fixture, 1, "audit", "--root", fixture.Root, "--installed");
        AssertInstalledUnavailable(json);

        var (stdout, stderr, exitCode) = Run(
            fixture,
            "audit",
            "--root",
            fixture.Root,
            "--installed",
            "--quiet"
        );
        Assert.True(
            exitCode == 1,
            $"human audit: exit {exitCode}\nstderr:\n{stderr}\nstdout:\n{stdout}"
        );
        Assert.True(string.IsNullOrEmpty(stderr), $"stderr:\n{stderr}");
        Assert.Contains("installed-unavailable", stdout, StringComparison.Ordinal);
        Assert.DoesNotContain("lib 1.0.0", stdout, StringComparison.Ordinal);

        // The failure is independent of --fail-on: no finding exists, and even
        // an unreachable threshold still exits nonzero.
        var strictThreshold = RunJson(
            fixture,
            1,
            "audit",
            "--root",
            fixture.Root,
            "--installed",
            "--fail-on",
            "critical"
        );
        AssertInstalledUnavailable(strictThreshold);

        // Default and --rid audits still read the project lock and exit 0 when
        // no threshold is configured, even with the deployment snapshot broken.
        var all = RunJson(fixture, 0, "audit", "--root", fixture.Root);
        Assert.Single(all["findings"]!.AsArray());
        Assert.Empty(all["diagnostics"]!.AsArray());
        var rid = RunJson(
            fixture,
            0,
            "audit",
            "--root",
            fixture.Root,
            "--rid",
            "win-x64"
        );
        Assert.Single(rid["findings"]!.AsArray());
        Assert.Empty(rid["diagnostics"]!.AsArray());
    }

    [Fact]
    public void AuditInstalled_McpCarriesTheSameUnavailableDiagnosticAsCliJson()
    {
        using var fixture = new Fixture();
        AddAdvisoryLib(fixture);
        new SeikoClient().Lock(fixture.Root, fixture.StoreDirectory);
        var server = new SeikoMcpServer(
            fixture.Root,
            allowMutations: false,
            defaultStore: fixture.StoreDirectory
        );

        var response = CallTool(
            server,
            "audit",
            new JsonObject { ["root"] = fixture.Root, ["installed"] = true }
        );

        Assert.False(response["isError"]!.GetValue<bool>(), ToolText(response));
        var mcp = JsonNode.Parse(ToolText(response))!.AsObject();
        AssertInstalledUnavailable(mcp);
        var cli = RunJson(fixture, 1, "audit", "--root", fixture.Root, "--installed");
        Assert.True(
            JsonNode.DeepEquals(cli, mcp),
            $"CLI data:\n{cli.ToJsonString()}\nMCP result:\n{mcp.ToJsonString()}"
        );
    }

    [Fact]
    public void AuditInstalled_DeployedSnapshot_KeepsThresholdAndUnknownRules()
    {
        using var fixture = new Fixture();
        AddAdvisoryLib(fixture);
        var client = new SeikoClient();
        client.Sync(fixture.Root, fixture.StoreDirectory);

        var result = client.AuditQuery(
            fixture.Root,
            storeRoot: fixture.StoreDirectory,
            installed: true
        );
        Assert.Single(result.Findings);
        Assert.Empty(result.Unknown);
        Assert.Empty(result.Diagnostics);

        var belowThreshold = RunJson(
            fixture,
            0,
            "audit",
            "--root",
            fixture.Root,
            "--installed",
            "--fail-on",
            "critical"
        );
        Assert.Single(belowThreshold["findings"]!.AsArray());
        Assert.Empty(belowThreshold["diagnostics"]!.AsArray());

        var reachedThreshold = RunJson(
            fixture,
            1,
            "audit",
            "--root",
            fixture.Root,
            "--installed",
            "--fail-on",
            "high"
        );
        Assert.Single(reachedThreshold["findings"]!.AsArray());
        Assert.Empty(reachedThreshold["diagnostics"]!.AsArray());

        File.Delete(Path.Combine(fixture.SourceDirectory, "sei", "lib.json"));
        var unknown = client.AuditQuery(
            fixture.Root,
            storeRoot: fixture.StoreDirectory,
            installed: true
        );
        Assert.Empty(unknown.Findings);
        var missing = Assert.Single(unknown.Unknown);
        Assert.Equal("lib", missing.Name);
        Assert.Empty(unknown.Diagnostics);

        var unknownJson = RunJson(
            fixture,
            1,
            "audit",
            "--root",
            fixture.Root,
            "--installed",
            "--fail-on",
            "critical"
        );
        Assert.Empty(unknownJson["findings"]!.AsArray());
        Assert.Single(unknownJson["unknown"]!.AsArray());
        Assert.Empty(unknownJson["diagnostics"]!.AsArray());

        var (stdout, stderr, exitCode) = Run(
            fixture,
            "audit",
            "--root",
            fixture.Root,
            "--installed",
            "--fail-on",
            "critical",
            "--quiet"
        );
        Assert.True(
            exitCode == 1,
            $"human audit: exit {exitCode}\nstderr:\n{stderr}\nstdout:\n{stdout}"
        );
        Assert.True(string.IsNullOrEmpty(stderr), $"stderr:\n{stderr}");
        Assert.DoesNotContain("installed-unavailable", stdout, StringComparison.Ordinal);
    }
}

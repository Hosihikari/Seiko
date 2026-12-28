using System.Text.Json.Nodes;
using Seiko.McpServer;
using Xunit;
using static Seiko.Tests.TestMcp;

namespace Seiko.Tests;

public sealed class OutdatedDiagnosticsTests
{
    private static VersionFixture AppWithArtifactPrerequisite() =>
        new()
        {
            Version = "1.0.0",
            Artifacts =
            [
                new ArtifactFixture
                {
                    Files = { ["app.txt"] = "app" },
                    Prerequisites = [new DepFixture("lib", "[1.0.0]")],
                },
            ],
        };

    private static Fixture FixtureWithLibUpdate(VersionFixture appVersion)
    {
        var fixture = new Fixture();
        fixture.AddSei("app", appVersion);
        fixture.AddSei(
            "lib",
            new VersionFixture
            {
                Version = "1.0.0",
                Artifacts = [new ArtifactFixture { Files = { ["lib.txt"] = "lib" } }],
            }
        );
        fixture.WriteConfig(
            "win-x64",
            new SpecFixture("app", "[1.0.0]"),
            new SpecFixture("lib", "*")
        );
        new SeikoClient().Sync(fixture.Root, fixture.StoreDirectory);
        fixture.AddSei(
            "lib",
            new VersionFixture
            {
                Version = "2.0.0",
                Artifacts = [new ArtifactFixture { Files = { ["lib.txt"] = "lib2" } }],
            }
        );
        return fixture;
    }

    private static void AssertLibBlockedBy(
        Fixture fixture,
        string relation,
        string targetRange
    )
    {
        var item = Assert.Single(
            new SeikoClient().Outdated(fixture.Root, storeRoot: fixture.StoreDirectory),
            entry => entry.Name == "lib"
        );

        Assert.Equal("1.0.0", item.Current);
        Assert.Equal("1.0.0", item.LatestInRange);
        Assert.Equal("2.0.0", item.Latest);
        Assert.Equal("1.0.0", item.LatestInstallable);
        Assert.Contains(item.Blockers, blocker =>
            blocker.Relation == relation
            && blocker.Target == "app"
            && blocker.Range == targetRange
            && blocker.Source == "local"
        );
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void Outdated_ReportsPrerequisiteRangeAndBlocker(bool artifactScope)
    {
        var relation = new DepFixture("lib", "[1.0.0]");
        using var fixture = FixtureWithLibUpdate(
            artifactScope
                ? new VersionFixture
                {
                    Version = "1.0.0",
                    Artifacts =
                    [
                        new ArtifactFixture
                        {
                            Files = { ["app.txt"] = "app" },
                            Prerequisites = [relation],
                        },
                    ],
                }
                : new VersionFixture
                {
                    Version = "1.0.0",
                    Prerequisites = [relation],
                    Artifacts = [new ArtifactFixture { Files = { ["app.txt"] = "app" } }],
                }
        );

        AssertLibBlockedBy(fixture, "prerequisite", "[1.0.0]");
    }

    [Fact]
    public void Outdated_ReportsSelectedGroupPrerequisiteRangeAndBlocker()
    {
        using var fixture = FixtureWithLibUpdate(
            new VersionFixture
            {
                Version = "1.0.0",
                Artifacts =
                [
                    new ArtifactFixture
                    {
                        Files = { ["app.txt"] = "app" },
                        DependencyGroups =
                        [
                            new GroupFixture(
                                Prerequisites: [new DepFixture("lib", "[1.0.0]")]
                            ),
                        ],
                    },
                ],
            }
        );

        AssertLibBlockedBy(fixture, "prerequisite", "[1.0.0]");
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void Outdated_ReportsOptionalPeerRangeAndBlocker(bool artifactScope)
    {
        var relation = new DepFixture("lib", "[1.0.0]");
        using var fixture = FixtureWithLibUpdate(
            artifactScope
                ? new VersionFixture
                {
                    Version = "1.0.0",
                    Artifacts =
                    [
                        new ArtifactFixture
                        {
                            Files = { ["app.txt"] = "app" },
                            OptionalPeers = [relation],
                        },
                    ],
                }
                : new VersionFixture
                {
                    Version = "1.0.0",
                    OptionalPeers = [relation],
                    Artifacts = [new ArtifactFixture { Files = { ["app.txt"] = "app" } }],
                }
        );

        AssertLibBlockedBy(fixture, "optional-peer", "[1.0.0]");
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void Outdated_ReportsConflictRangeAndBlocker(bool artifactScope)
    {
        var relation = new DepFixture("lib", "[2.0.0]");
        using var fixture = FixtureWithLibUpdate(
            artifactScope
                ? new VersionFixture
                {
                    Version = "1.0.0",
                    Artifacts =
                    [
                        new ArtifactFixture
                        {
                            Files = { ["app.txt"] = "app" },
                            Conflicts = [relation],
                        },
                    ],
                }
                : new VersionFixture
                {
                    Version = "1.0.0",
                    Conflicts = [relation],
                    Artifacts = [new ArtifactFixture { Files = { ["app.txt"] = "app" } }],
                }
        );

        AssertLibBlockedBy(fixture, "conflict", "[2.0.0]");
    }

    [Fact]
    public void Cli_OutdatedDiagnostics_ShowsArtifactPrerequisiteBlocker()
    {
        using var fixture = FixtureWithLibUpdate(AppWithArtifactPrerequisite());

        var (stdout, stderr, exitCode) = Cli.Run(
            ["outdated", "--root", fixture.Root, "--diagnostics", "--quiet"],
            new Dictionary<string, string> { ["SEIKO_STORE"] = fixture.StoreDirectory }
        );

        Assert.True(exitCode == 0, $"exit {exitCode}\nstderr:\n{stderr}\nstdout:\n{stdout}");
        Assert.True(string.IsNullOrEmpty(stderr), $"stderr:\n{stderr}");
        Assert.Contains("blocked by prerequisite app [1.0.0] (local)", stdout);
    }

    [Fact]
    public void Mcp_OutdatedTool_ReportsArtifactPrerequisiteBlocker()
    {
        using var fixture = FixtureWithLibUpdate(AppWithArtifactPrerequisite());
        var server = new SeikoMcpServer(fixture.Root, allowMutations: false);

        var result = CallTool(
            server,
            "outdated",
            new JsonObject { ["root"] = fixture.Root, ["store"] = fixture.StoreDirectory }
        );

        Assert.False(result["isError"]!.GetValue<bool>());
        var items = JsonNode.Parse(ToolText(result))!.AsArray();
        var lib = Assert.Single(items, item => item!["name"]!.GetValue<string>() == "lib")!;
        Assert.Equal("1.0.0", lib["latestInRange"]!.GetValue<string>());
        Assert.Contains(lib["blockers"]!.AsArray(), blocker =>
            blocker!["relation"]!.GetValue<string>() == "prerequisite"
            && blocker["target"]!.GetValue<string>() == "app"
            && blocker["range"]!.GetValue<string>() == "[1.0.0]"
        );
    }
}

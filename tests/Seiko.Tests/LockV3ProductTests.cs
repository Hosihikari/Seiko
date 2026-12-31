using System.Diagnostics;
using System.Text.Json.Nodes;
using Seiko.McpServer;
using Xunit;
using V3 = Seiko.LockV3;
using static Seiko.Tests.TestMcp;

namespace Seiko.Tests;

// M5: platform-sliced product queries, CLI JSON/MCP parity, lock vs
// deployment separation, and cross-platform differential checks.
public sealed class LockV3ProductTests
{
    private static JsonNode RunCli(Fixture fixture, params string[] args) =>
        RunCli(fixture, 0, args);

    private static JsonNode RunCli(Fixture fixture, int expectedExit, params string[] args)
    {
        var full = args.Concat(["--json", "--quiet"]).ToArray();
        var (stdout, stderr, exitCode) = Cli.Run(
            full,
            new Dictionary<string, string> { ["SEIKO_STORE"] = fixture.StoreDirectory }
        );
        Assert.True(
            exitCode == expectedExit,
            $"{string.Join(' ', full)}: exit {exitCode}\nstderr:\n{stderr}\nstdout:\n{stdout}"
        );
        Assert.True(string.IsNullOrEmpty(stderr), $"stderr:\n{stderr}");
        return JsonNode.Parse(stdout)!["data"]!.DeepClone();
    }

    private static SeikoMcpServer Server(Fixture fixture, bool allowMutations = false) =>
        new(fixture.Root, allowMutations, defaultStore: fixture.StoreDirectory);

    private static JsonNode RunMcp(SeikoMcpServer server, string tool, JsonObject arguments)
    {
        var result = CallTool(server, tool, arguments);
        Assert.False(result["isError"]!.GetValue<bool>(), ToolText(result));
        return JsonNode.Parse(ToolText(result))!;
    }

    private static void AssertSame(JsonNode cli, JsonNode mcp)
    {
        Assert.True(
            JsonNode.DeepEquals(cli, mcp),
            $"CLI data:\n{cli.ToJsonString()}\nMCP result:\n{mcp.ToJsonString()}"
        );
    }

    private static void AddTwoPlatformHelpers(Fixture fixture)
    {
        fixture.AddSei(
            "winhelper",
            new VersionFixture
            {
                Version = "1.0.0",
                Artifacts =
                [
                    new ArtifactFixture
                    {
                        Rid = "win-x64",
                        Files = { ["winhelper.txt"] = "w" },
                    },
                ],
            }
        );
        fixture.AddSei(
            "linuxhelper",
            new VersionFixture
            {
                Version = "1.0.0",
                Artifacts =
                [
                    new ArtifactFixture
                    {
                        Rid = "linux-x64",
                        Files = { ["linuxhelper.txt"] = "l" },
                    },
                ],
            }
        );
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
                        Dependencies = [new DepFixture("winhelper", null)],
                    },
                    new ArtifactFixture
                    {
                        Rid = "linux-x64",
                        Files = { ["demo.txt"] = "linux" },
                        Dependencies = [new DepFixture("linuxhelper", null)],
                    },
                ],
            }
        );
    }

    [Fact]
    public void List_ShowsActualInstalledAndProjectLockIndependently()
    {
        using var fixture = new Fixture();
        fixture.AddSei(
            "hello",
            new VersionFixture
            {
                Version = "1.0.0",
                Artifacts = [new ArtifactFixture { Files = { ["hello.txt"] = "one" } }],
            }
        );
        fixture.WriteConfig("win-x64", new SpecFixture("hello", "[1.0.0]"));
        var client = new SeikoClient();
        client.Sync(fixture.Root, fixture.StoreDirectory);

        fixture.AddSei(
            "hello",
            new VersionFixture
            {
                Version = "2.0.0",
                Artifacts = [new ArtifactFixture { Files = { ["hello.txt"] = "two" } }],
            }
        );
        fixture.WriteConfig("win-x64", new SpecFixture("hello", "[2.0.0]"));
        client.Lock(fixture.Root, fixture.StoreDirectory);
        Assert.Equal(
            "2.0.0",
            V3.LockFile
                .Read(Path.Combine(fixture.Root, "seiko.lock"))!
                .Slice("win-x64")
                .Find("hello")!
                .Version
        );
        Assert.Equal("one", File.ReadAllText(Path.Combine(fixture.Root, "hello.txt")));

        var list = client.List(fixture.Root);
        Assert.Equal("universal", list.Platform.Mode);
        Assert.Equal("win-x64", list.Platform.Rid);
        Assert.Equal("win-x64", list.Platform.InstalledRid);
        var row = Assert.Single(list.Packages);
        Assert.Equal("hello", row.Name);
        Assert.Equal("1.0.0", row.Installed);
        Assert.Equal("2.0.0", row.Locked);
        Assert.Equal("update", row.Status);

        var installed = Assert.Single(client.List(fixture.Root, installed: true).Packages);
        Assert.Equal("1.0.0", installed.Installed);
        Assert.Null(installed.Locked);
        Assert.Equal("installed", installed.Status);
        var locked = Assert.Single(client.List(fixture.Root, locked: true).Packages);
        Assert.Null(locked.Installed);
        Assert.Equal("2.0.0", locked.Locked);
        Assert.Equal("locked", locked.Status);

        var server = Server(fixture);
        var cliDefault = RunCli(fixture, "list", "--root", fixture.Root);
        Assert.Equal("1.0.0", cliDefault["packages"]![0]!["installed"]!.GetValue<string>());
        Assert.Equal("2.0.0", cliDefault["packages"]![0]!["locked"]!.GetValue<string>());
        Assert.Equal("update", cliDefault["packages"]![0]!["status"]!.GetValue<string>());
        AssertSame(
            cliDefault,
            RunMcp(server, "list", new JsonObject { ["root"] = fixture.Root })
        );
        AssertSame(
            RunCli(fixture, "list", "--root", fixture.Root, "--installed"),
            RunMcp(
                server,
                "list",
                new JsonObject { ["root"] = fixture.Root, ["installed"] = true }
            )
        );
        AssertSame(
            RunCli(fixture, "list", "--root", fixture.Root, "--locked"),
            RunMcp(
                server,
                "list",
                new JsonObject { ["root"] = fixture.Root, ["locked"] = true }
            )
        );
    }

    [Fact]
    public void List_OmitsInstalledRidBeforeAnyDeployment()
    {
        using var fixture = new Fixture();
        fixture.AddSei(
            "hello",
            new VersionFixture
            {
                Version = "1.0.0",
                Artifacts = [new ArtifactFixture { Files = { ["hello.txt"] = "one" } }],
            }
        );
        fixture.WriteConfig("win-x64", new SpecFixture("hello", "[1.0.0]"));
        var client = new SeikoClient();
        client.Lock(fixture.Root, fixture.StoreDirectory);

        var list = client.List(fixture.Root);
        Assert.Equal("win-x64", list.Platform.Rid);
        Assert.Null(list.Platform.InstalledRid);
        var row = Assert.Single(list.Packages);
        Assert.Equal("pending", row.Status);

        var data = RunCli(fixture, "list", "--root", fixture.Root);
        var platform = data["platform"]!.AsObject();
        Assert.Equal("universal", platform["mode"]!.GetValue<string>());
        Assert.Equal("win-x64", platform["rid"]!.GetValue<string>());
        Assert.False(platform.ContainsKey("installedRid"));
        Assert.Null(data["packages"]![0]!["installed"]);
        Assert.Equal("pending", data["packages"]![0]!["status"]!.GetValue<string>());

        var allData = RunCli(
            fixture,
            "list",
            "--root",
            fixture.Root,
            "--all-platforms",
            "--locked"
        );
        Assert.Equal("universal", allData["platform"]!["mode"]!.GetValue<string>());
        Assert.Empty(allData["targets"]!.AsArray());
        var otherPackage = Assert.Single(allData["other"]!["packages"]!.AsArray());
        Assert.Equal("hello", otherPackage!["name"]!.GetValue<string>());
        Assert.Equal("1.0.0", otherPackage["locked"]!.GetValue<string>());

        var preview = client.Sync(fixture.Root, fixture.StoreDirectory, dryRun: true);
        Assert.NotNull(preview.Preview);
        Assert.Null(preview.Preview!.Platform.InstalledRid);
        Assert.Contains(
            preview.Preview.DeploymentChanges,
            change => change.Action == "add" && change.Name == "hello"
        );

        var previewData = RunCli(
            fixture,
            "sync",
            "--root",
            fixture.Root,
            "--store",
            fixture.StoreDirectory,
            "--dry-run"
        );
        var previewPlatform = previewData["platform"]!.AsObject();
        Assert.Equal("universal", previewPlatform["mode"]!.GetValue<string>());
        Assert.False(previewPlatform.ContainsKey("installedRid"));
        Assert.Contains(
            previewData["deploymentChanges"]!.AsArray(),
            change =>
                change!["action"]!.GetValue<string>() == "add"
                && change["name"]!.GetValue<string>() == "hello"
        );
        AssertSame(
            previewData,
            RunMcp(
                Server(fixture, allowMutations: true),
                "sync",
                new JsonObject
                {
                    ["root"] = fixture.Root,
                    ["store"] = fixture.StoreDirectory,
                    ["dryRun"] = true,
                }
            )
        );
    }

    [Fact]
    public void ListAllPlatforms_KeepsEachPlatformSliceSeparate()
    {
        using var fixture = new Fixture();
        AddTwoPlatformHelpers(fixture);
        fixture.WriteConfig("win-x64", new SpecFixture("demo", "[1.0.0]"));
        var client = new SeikoClient();
        client.Sync(fixture.Root, fixture.StoreDirectory);

        var locked = client.ListAllPlatforms(fixture.Root, locked: true);
        Assert.Equal("coverage", locked.Platform.Mode);
        var linux = Assert.Single(locked.Targets, target => target.Rid == "linux-x64");
        var win = Assert.Single(locked.Targets, target => target.Rid == "win-x64");
        Assert.Equal(
            ["demo", "linuxhelper"],
            linux.Packages.Select(package => package.Name).OrderBy(name => name).ToArray()
        );
        Assert.Equal(
            ["demo", "winhelper"],
            win.Packages.Select(package => package.Name).OrderBy(name => name).ToArray()
        );
        Assert.All(linux.Packages, package => Assert.Equal("locked", package.Status));

        var all = client.ListAllPlatforms(fixture.Root);
        var installedWin = Assert.Single(all.Targets, target => target.Rid == "win-x64");
        Assert.All(
            installedWin.Packages,
            package =>
            {
                Assert.NotNull(package.Installed);
                Assert.Equal("ok", package.Status);
            }
        );
        var otherLinux = Assert.Single(all.Targets, target => target.Rid == "linux-x64");
        Assert.All(
            otherLinux.Packages,
            package =>
            {
                Assert.Null(package.Installed);
                Assert.Equal("pending", package.Status);
            }
        );

        var onlyInstalled = client.ListAllPlatforms(fixture.Root, installed: true);
        var sole = Assert.Single(onlyInstalled.Targets);
        Assert.Equal("win-x64", sole.Rid);
        Assert.All(sole.Packages, package => Assert.Equal("installed", package.Status));
        Assert.Empty(onlyInstalled.Other.Packages);

        var server = Server(fixture);
        var cliLocked = RunCli(
            fixture,
            "list",
            "--root",
            fixture.Root,
            "--all-platforms",
            "--locked"
        );
        Assert.Equal("coverage", cliLocked["platform"]!["mode"]!.GetValue<string>());
        AssertSame(
            cliLocked,
            RunMcp(
                server,
                "list",
                new JsonObject
                {
                    ["root"] = fixture.Root,
                    ["allPlatforms"] = true,
                    ["locked"] = true,
                }
            )
        );
        AssertSame(
            RunCli(
                fixture,
                "list",
                "--root",
                fixture.Root,
                "--all-platforms",
                "--installed"
            ),
            RunMcp(
                server,
                "list",
                new JsonObject
                {
                    ["root"] = fixture.Root,
                    ["allPlatforms"] = true,
                    ["installed"] = true,
                }
            )
        );

        var (human, humanError, humanExit) = Cli.Run(
            [
                "list",
                "--root",
                fixture.Root,
                "--all-platforms",
                "--locked",
                "--quiet",
            ],
            new Dictionary<string, string> { ["SEIKO_STORE"] = fixture.StoreDirectory }
        );
        Assert.Equal(0, humanExit);
        Assert.True(string.IsNullOrEmpty(humanError), humanError);
        Assert.Contains("[linux-x64]", human);
        Assert.Contains("[win-x64]", human);
        var lines = human.Split('\n');
        var linuxIndex = Array.FindIndex(lines, line => line.Trim() == "[linux-x64]");
        var winIndex = Array.FindIndex(lines, line => line.Trim() == "[win-x64]");
        Assert.True(linuxIndex >= 0 && winIndex > linuxIndex, human);
        var linuxSection = string.Join('\n', lines[linuxIndex..winIndex]);
        var winSection = string.Join('\n', lines[winIndex..]);
        Assert.Contains("linuxhelper", linuxSection);
        Assert.DoesNotContain("winhelper", linuxSection);
        Assert.Contains("winhelper", winSection);
        Assert.DoesNotContain("linuxhelper", winSection);
    }

    [Fact]
    public void ListAllPlatforms_UniversalOverlayComparesInstalledAndLocked()
    {
        using var fixture = new Fixture();
        fixture.AddSei(
            "hello",
            new VersionFixture
            {
                Version = "1.0.0",
                Artifacts = [new ArtifactFixture { Files = { ["hello.txt"] = "one" } }],
            }
        );
        fixture.AddSei(
            "extra",
            new VersionFixture
            {
                Version = "1.0.0",
                Artifacts = [new ArtifactFixture { Files = { ["extra.txt"] = "extra" } }],
            }
        );
        fixture.WriteConfig("win-x64", new SpecFixture("hello", "[1.0.0]"));
        var client = new SeikoClient();
        client.Sync(fixture.Root, fixture.StoreDirectory);

        var initial = client.ListAllPlatforms(fixture.Root);
        Assert.Empty(initial.Targets);
        var ok = Assert.Single(initial.Other.Packages);
        Assert.Equal("hello", ok.Name);
        Assert.Equal("1.0.0", ok.Installed);
        Assert.Equal("1.0.0", ok.Locked);
        Assert.Equal("ok", ok.Status);

        fixture.AddSei(
            "hello",
            new VersionFixture
            {
                Version = "2.0.0",
                Artifacts = [new ArtifactFixture { Files = { ["hello.txt"] = "two" } }],
            }
        );
        fixture.WriteConfig("win-x64", new SpecFixture("hello", "[2.0.0]"));
        client.Lock(fixture.Root, fixture.StoreDirectory);
        var updated = client.ListAllPlatforms(fixture.Root);
        Assert.Empty(updated.Targets);
        var update = Assert.Single(updated.Other.Packages);
        Assert.Equal("1.0.0", update.Installed);
        Assert.Equal("2.0.0", update.Locked);
        Assert.Equal("update", update.Status);

        var data = RunCli(
            fixture,
            "list",
            "--root",
            fixture.Root,
            "--all-platforms"
        );
        Assert.Empty(data["targets"]!.AsArray());
        var row = Assert.Single(data["other"]!["packages"]!.AsArray());
        Assert.Equal("1.0.0", row!["installed"]!.GetValue<string>());
        Assert.Equal("2.0.0", row["locked"]!.GetValue<string>());
        Assert.Equal("update", row["status"]!.GetValue<string>());

        fixture.WriteConfig("win-x64", new SpecFixture("extra", "[1.0.0]"));
        client.Lock(fixture.Root, fixture.StoreDirectory);
        var changed = client.ListAllPlatforms(fixture.Root);
        Assert.Empty(changed.Targets);
        var rows = changed.Other.Packages.ToDictionary(package => package.Name);
        Assert.Equal("pending", rows["extra"].Status);
        Assert.Null(rows["extra"].Installed);
        Assert.Equal("1.0.0", rows["extra"].Locked);
        Assert.Equal("removed", rows["hello"].Status);
        Assert.Equal("1.0.0", rows["hello"].Installed);
        Assert.Null(rows["hello"].Locked);
    }

    [Fact]
    public void ListAllPlatforms_CoverageOtherOverlayComparesInstalledAndLocked()
    {
        using var fixture = new Fixture();
        fixture.AddSei(
            "demo",
            new VersionFixture
            {
                Version = "1.0.0",
                Artifacts =
                [
                    new ArtifactFixture { Files = { ["demo.txt"] = "any1" } },
                    new ArtifactFixture
                    {
                        Rid = "linux-x64",
                        Files = { ["demo.txt"] = "linux1" },
                    },
                ],
            }
        );
        fixture.WriteConfig("win-x64", new SpecFixture("demo", "[1.0.0]"));
        var client = new SeikoClient();
        client.Sync(fixture.Root, fixture.StoreDirectory);
        var lockFile = V3.LockFile.Read(Path.Combine(fixture.Root, "seiko.lock"))!;
        Assert.NotNull(lockFile.Coverage);
        Assert.True(lockFile.Coverage!.Other);
        Assert.Equal(["linux-x64"], lockFile.Coverage.Supported);

        var initial = client.ListAllPlatforms(fixture.Root);
        var linux = Assert.Single(initial.Targets);
        Assert.Equal("linux-x64", linux.Rid);
        Assert.Equal("pending", Assert.Single(linux.Packages).Status);
        var ok = Assert.Single(initial.Other.Packages);
        Assert.Equal("demo", ok.Name);
        Assert.Equal("1.0.0", ok.Installed);
        Assert.Equal("1.0.0", ok.Locked);
        Assert.Equal("ok", ok.Status);

        fixture.AddSei(
            "demo",
            new VersionFixture
            {
                Version = "2.0.0",
                Artifacts =
                [
                    new ArtifactFixture { Files = { ["demo.txt"] = "any2" } },
                    new ArtifactFixture
                    {
                        Rid = "linux-x64",
                        Files = { ["demo.txt"] = "linux2" },
                    },
                ],
            }
        );
        fixture.WriteConfig("win-x64", new SpecFixture("demo", "[2.0.0]"));
        client.Lock(fixture.Root, fixture.StoreDirectory);
        var updatedLock = V3.LockFile.Read(Path.Combine(fixture.Root, "seiko.lock"))!;
        Assert.True(updatedLock.Coverage!.Other);
        var updated = client.ListAllPlatforms(fixture.Root);
        var updatedLinux = Assert.Single(updated.Targets);
        Assert.Equal("pending", Assert.Single(updatedLinux.Packages).Status);
        var update = Assert.Single(updated.Other.Packages);
        Assert.Equal("1.0.0", update.Installed);
        Assert.Equal("2.0.0", update.Locked);
        Assert.Equal("update", update.Status);

        var data = RunCli(
            fixture,
            "list",
            "--root",
            fixture.Root,
            "--all-platforms"
        );
        Assert.Equal("coverage", data["platform"]!["mode"]!.GetValue<string>());
        Assert.Equal("linux-x64", Assert.Single(data["targets"]!.AsArray())!["rid"]!.GetValue<string>());
        var otherRow = Assert.Single(data["other"]!["packages"]!.AsArray());
        Assert.Equal("1.0.0", otherRow!["installed"]!.GetValue<string>());
        Assert.Equal("2.0.0", otherRow["locked"]!.GetValue<string>());
        Assert.Equal("update", otherRow["status"]!.GetValue<string>());
    }

    [Fact]
    public void ListAllPlatforms_KeepsInstalledResultOutsideExplicitTarget()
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
        fixture.WriteConfig("win-x64", new SpecFixture("demo", "[1.0.0]"));
        var client = new SeikoClient();
        client.Sync(fixture.Root, fixture.StoreDirectory);
        client.Lock(fixture.Root, fixture.StoreDirectory, rids: ["linux-x64"]);
        var lockFile = V3.LockFile.Read(Path.Combine(fixture.Root, "seiko.lock"))!;
        Assert.Equal(["linux-x64"], lockFile.Target!.Rids);

        var all = client.ListAllPlatforms(fixture.Root);
        Assert.Equal("target", all.Platform.Mode);
        var linux = Assert.Single(all.Targets, target => target.Rid == "linux-x64");
        var linuxRow = Assert.Single(linux.Packages);
        Assert.Equal("demo", linuxRow.Name);
        Assert.Null(linuxRow.Installed);
        Assert.Equal("1.0.0", linuxRow.Locked);
        Assert.Equal("pending", linuxRow.Status);

        var win = Assert.Single(all.Targets, target => target.Rid == "win-x64");
        var winRow = Assert.Single(win.Packages);
        Assert.Equal("demo", winRow.Name);
        Assert.Equal("1.0.0", winRow.Installed);
        Assert.Null(winRow.Locked);
        Assert.Equal("removed", winRow.Status);
        Assert.Empty(all.Other.Packages);

        var locked = client.ListAllPlatforms(fixture.Root, locked: true);
        Assert.Equal("linux-x64", Assert.Single(locked.Targets).Rid);
        var installed = client.ListAllPlatforms(fixture.Root, installed: true);
        Assert.Equal("win-x64", Assert.Single(installed.Targets).Rid);

        var cli = RunCli(
            fixture,
            "list",
            "--root",
            fixture.Root,
            "--all-platforms"
        );
        AssertSame(
            cli,
            RunMcp(
                Server(fixture),
                "list",
                new JsonObject { ["root"] = fixture.Root, ["allPlatforms"] = true }
            )
        );
        var cliWin = Assert.Single(
            cli["targets"]!.AsArray(),
            target => target!["rid"]!.GetValue<string>() == "win-x64"
        )!;
        var cliRow = Assert.Single(cliWin["packages"]!.AsArray());
        Assert.Equal("1.0.0", cliRow!["installed"]!.GetValue<string>());
        Assert.Null(cliRow["locked"]);
        Assert.Equal("removed", cliRow["status"]!.GetValue<string>());
    }

    [Fact]
    public void ListAllPlatforms_KeepsInstalledResultWhenClosedCoverageOmitsRid()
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
        fixture.WriteConfig("win-x64", new SpecFixture("demo", "[1.0.0]"));
        var client = new SeikoClient();
        client.Sync(fixture.Root, fixture.StoreDirectory);
        var closed = LockV3Fixture.Parse(
            new V3.SeikoLock
            {
                Coverage = new V3.LockCoverage
                {
                    Supported = ["linux-x64"],
                    Other = false,
                },
                Direct = ["demo"],
                Sei =
                [
                    LockV3Fixture.Package(
                        "demo",
                        artifacts:
                        [
                            LockV3Fixture.Artifact("linux-x64", LockV3Fixture.ShaA),
                        ]
                    ),
                ],
            }
        );
        V3.LockFile.Write(Path.Combine(fixture.Root, "seiko.lock"), closed);

        var all = client.ListAllPlatforms(fixture.Root);
        Assert.Equal("coverage", all.Platform.Mode);
        var linux = Assert.Single(all.Targets, target => target.Rid == "linux-x64");
        Assert.Equal("pending", Assert.Single(linux.Packages).Status);
        var win = Assert.Single(all.Targets, target => target.Rid == "win-x64");
        var winRow = Assert.Single(win.Packages);
        Assert.Equal("demo", winRow.Name);
        Assert.Equal("1.0.0", winRow.Installed);
        Assert.Null(winRow.Locked);
        Assert.Equal("removed", winRow.Status);
    }

    [Fact]
    public void Audit_MergesSameSourceNameVersionAcrossPlatformsAndScopesRidInstalled()
    {
        using var fixture = new Fixture();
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
                        Files = { ["lib.txt"] = "win" },
                    },
                    new ArtifactFixture
                    {
                        Rid = "linux-x64",
                        Files = { ["lib.txt"] = "linux" },
                    },
                ],
            }
        );
        fixture.WriteConfig("win-x64", new SpecFixture("lib", "*"));
        var client = new SeikoClient();
        client.Sync(fixture.Root, fixture.StoreDirectory);

        var all = client.AuditQuery(fixture.Root, storeRoot: fixture.StoreDirectory);
        Assert.Equal("coverage", all.Platform.Mode);
        Assert.Null(all.Platform.Rid);
        Assert.Null(all.Platform.InstalledRid);
        var finding = Assert.Single(all.Findings);
        Assert.Equal("lib", finding.Name);
        Assert.Equal("1.0.0", finding.Version);
        Assert.Equal("advisory", finding.Kind);
        Assert.Equal("high", finding.Severity);
        Assert.Equal(["linux-x64", "win-x64"], finding.Platforms);
        Assert.Empty(all.Unknown);

        var server = Server(fixture);
        var cliAll = RunCli(fixture, "audit", "--root", fixture.Root);
        AssertSame(
            cliAll,
            RunMcp(server, "audit", new JsonObject { ["root"] = fixture.Root })
        );

        var linux = client.AuditQuery(
            fixture.Root,
            storeRoot: fixture.StoreDirectory,
            rid: "linux-x64"
        );
        Assert.Equal("linux-x64", linux.Platform.Rid);
        Assert.Equal("win-x64", linux.Platform.InstalledRid);
        Assert.Equal(["linux-x64"], Assert.Single(linux.Findings).Platforms);
        AssertSame(
            RunCli(fixture, "audit", "--root", fixture.Root, "--rid", "linux-x64"),
            RunMcp(
                server,
                "audit",
                new JsonObject { ["root"] = fixture.Root, ["rid"] = "linux-x64" }
            )
        );

        var installed = client.AuditQuery(
            fixture.Root,
            storeRoot: fixture.StoreDirectory,
            installed: true
        );
        Assert.Equal("win-x64", installed.Platform.Rid);
        Assert.Equal("win-x64", installed.Platform.InstalledRid);
        Assert.Equal(["win-x64"], Assert.Single(installed.Findings).Platforms);
        AssertSame(
            RunCli(fixture, "audit", "--root", fixture.Root, "--installed"),
            RunMcp(
                server,
                "audit",
                new JsonObject { ["root"] = fixture.Root, ["installed"] = true }
            )
        );

        File.Delete(Path.Combine(fixture.SourceDirectory, "index.json"));
        var unknown = client.AuditQuery(fixture.Root, storeRoot: fixture.StoreDirectory);
        Assert.Empty(unknown.Findings);
        var missing = Assert.Single(unknown.Unknown);
        Assert.Equal("lib", missing.Name);
        Assert.Equal("1.0.0", missing.Version);
        Assert.Equal("local", missing.Source);
        Assert.Equal(["linux-x64", "win-x64"], missing.Platforms);
        var cliUnknown = RunCli(fixture, 1, "audit", "--root", fixture.Root);
        Assert.Single(cliUnknown["unknown"]!.AsArray());
    }

    [Fact]
    public void UpdateNoSync_ForksLockedDevicesWhileInstalledAndAuditStayOnActualDeployment()
    {
        using var fixture = new Fixture();
        fixture.AddSei(
            "lib",
            new VersionFixture
            {
                Version = "1.0.0",
                Advisory = new AdvisoryInfo { Severity = "high" },
                Artifacts =
                [
                    new ArtifactFixture
                    {
                        Rid = "win-x64",
                        Files = { ["lib.txt"] = "win1" },
                    },
                    new ArtifactFixture
                    {
                        Rid = "linux-x64",
                        Files = { ["lib.txt"] = "linux1" },
                    },
                ],
            }
        );
        fixture.WriteConfig("win-x64", new SpecFixture("lib", "*"));
        var client = new SeikoClient();
        client.Sync(fixture.Root, fixture.StoreDirectory);
        fixture.AddSei(
            "lib",
            new VersionFixture
            {
                Version = "2.0.0",
                Artifacts =
                [
                    new ArtifactFixture
                    {
                        Rid = "linux-x64",
                        Files = { ["lib.txt"] = "linux2" },
                    },
                ],
            }
        );

        client.Update(
            fixture.Root,
            "lib",
            storeRoot: fixture.StoreDirectory,
            latestInstallable: true,
            noSync: true
        );

        var lockFile = V3.LockFile.Read(Path.Combine(fixture.Root, "seiko.lock"))!;
        Assert.Equal("1.0.0", lockFile.Slice("win-x64").Find("lib")!.Version);
        Assert.Equal("2.0.0", lockFile.Slice("linux-x64").Find("lib")!.Version);
        Assert.Equal("win1", File.ReadAllText(Path.Combine(fixture.Root, "lib.txt")));

        var list = client.List(fixture.Root);
        Assert.Equal("win-x64", list.Platform.InstalledRid);
        var row = Assert.Single(list.Packages);
        Assert.Equal("1.0.0", row.Installed);
        Assert.Equal("1.0.0", row.Locked);
        Assert.Equal("ok", row.Status);
        var all = client.ListAllPlatforms(fixture.Root, locked: true);
        Assert.Equal(
            "2.0.0",
            Assert.Single(all.Targets, target => target.Rid == "linux-x64").Packages.Single().Locked
        );

        var auditAll = client.AuditQuery(fixture.Root, storeRoot: fixture.StoreDirectory);
        Assert.Equal(["win-x64"], Assert.Single(auditAll.Findings).Platforms);
        var auditLinux = client.AuditQuery(
            fixture.Root,
            storeRoot: fixture.StoreDirectory,
            rid: "linux-x64"
        );
        Assert.Empty(auditLinux.Findings);
        var auditInstalled = client.AuditQuery(
            fixture.Root,
            storeRoot: fixture.StoreDirectory,
            installed: true
        );
        Assert.Equal("win-x64", auditInstalled.Platform.Rid);
        Assert.Equal("win-x64", auditInstalled.Platform.InstalledRid);
        Assert.Equal(["win-x64"], Assert.Single(auditInstalled.Findings).Platforms);

        var doctor = new Doctor().Run(fixture.Root, fixture.StoreDirectory);
        var pending = Assert.Single(doctor.Findings, item => item.Code == "deploy-pending");
        Assert.Equal("info", pending.Severity);
        Assert.DoesNotContain(doctor.Findings, item => item.Code == "deploy-rid");
        Assert.DoesNotContain(doctor.Findings, item => item.Severity == "warning");
    }

    [Fact]
    public void CliInfo_MarksDeployedVersionInstalledAfterNoSyncUpdate()
    {
        using var fixture = new Fixture();
        fixture.AddSei(
            "demo",
            new VersionFixture
            {
                Version = "1.0.0",
                Artifacts = [new ArtifactFixture { Files = { ["demo.txt"] = "one" } }],
            }
        );
        fixture.WriteConfig("win-x64", new SpecFixture("demo", "*"));
        var client = new SeikoClient();
        client.Sync(fixture.Root, fixture.StoreDirectory);
        fixture.AddSei(
            "demo",
            new VersionFixture
            {
                Version = "2.0.0",
                Artifacts = [new ArtifactFixture { Files = { ["demo.txt"] = "two" } }],
            }
        );
        var env = new Dictionary<string, string>
        {
            ["SEIKO_STORE"] = fixture.StoreDirectory,
        };
        var (updateStdout, updateStderr, updateExit) = Cli.Run(
            [
                "update",
                "demo",
                "--latest",
                "--no-sync",
                "--root",
                fixture.Root,
                "--store",
                fixture.StoreDirectory,
                "--quiet",
            ],
            env
        );
        Assert.True(
            updateExit == 0,
            $"exit {updateExit}\nstderr:\n{updateStderr}\nstdout:\n{updateStdout}"
        );
        var lockFile = V3.LockFile.Read(Path.Combine(fixture.Root, "seiko.lock"))!;
        Assert.Equal("2.0.0", lockFile.Slice("win-x64").Find("demo")!.Version);
        Assert.Equal("one", File.ReadAllText(Path.Combine(fixture.Root, "demo.txt")));

        var (stdout, stderr, exitCode) = Cli.Run(
            ["info", "demo", "--versions", "--root", fixture.Root, "--quiet"],
            env
        );
        Assert.True(exitCode == 0, $"exit {exitCode}\nstderr:\n{stderr}\nstdout:\n{stdout}");
        Assert.Contains("1.0.0 installed", stdout);
        Assert.DoesNotContain("2.0.0 installed", stdout);
    }

    [Fact]
    public void CliInfo_DoesNotInferInstalledVersionFromLockBeforeDeployment()
    {
        using var fixture = new Fixture();
        fixture.AddSei(
            "demo",
            new VersionFixture
            {
                Version = "1.0.0",
                Artifacts = [new ArtifactFixture { Files = { ["demo.txt"] = "one" } }],
            }
        );
        fixture.WriteConfig("win-x64", new SpecFixture("demo", "[1.0.0]"));
        new SeikoClient().Lock(fixture.Root, fixture.StoreDirectory);

        var (stdout, stderr, exitCode) = Cli.Run(
            ["info", "demo", "--versions", "--root", fixture.Root, "--quiet"],
            new Dictionary<string, string> { ["SEIKO_STORE"] = fixture.StoreDirectory }
        );

        Assert.True(exitCode == 0, $"exit {exitCode}\nstderr:\n{stderr}\nstdout:\n{stdout}");
        Assert.Contains("1.0.0", stdout);
        Assert.DoesNotContain(" installed", stdout);
    }

    [Fact]
    public void CliInfo_DoesNotInferInstalledVersionWhenGenerationUnavailable()
    {
        using var fixture = new Fixture();
        fixture.AddSei(
            "demo",
            new VersionFixture
            {
                Version = "1.0.0",
                Artifacts = [new ArtifactFixture { Files = { ["demo.txt"] = "one" } }],
            }
        );
        fixture.WriteConfig("win-x64", new SpecFixture("demo", "[1.0.0]"));
        new SeikoClient().Sync(fixture.Root, fixture.StoreDirectory);
        File.Delete(
            Path.Combine(fixture.Root, ".seiko", "generations", "1", "lock.json")
        );

        var (stdout, stderr, exitCode) = Cli.Run(
            ["info", "demo", "--versions", "--root", fixture.Root, "--quiet"],
            new Dictionary<string, string> { ["SEIKO_STORE"] = fixture.StoreDirectory }
        );

        Assert.True(exitCode == 0, $"exit {exitCode}\nstderr:\n{stderr}\nstdout:\n{stdout}");
        Assert.Contains("1.0.0", stdout);
        Assert.DoesNotContain(" installed", stdout);
    }

    [Fact]
    public void UpdateLatestInstallable_SolvesOtherPlatformsWhenCurrentPlatformIsUnchanged()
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
                        Rid = "win-x64",
                        Files = { ["demo.txt"] = "win1" },
                    },
                    new ArtifactFixture
                    {
                        Rid = "linux-x64",
                        Files = { ["demo.txt"] = "linux1" },
                    },
                ],
            }
        );
        fixture.WriteConfig("win-x64", new SpecFixture("demo", "[1.0.0,2.0.0)"));
        var client = new SeikoClient();
        client.Sync(fixture.Root, fixture.StoreDirectory);
        fixture.AddSei(
            "demo",
            new VersionFixture
            {
                Version = "1.1.0",
                Artifacts =
                [
                    new ArtifactFixture
                    {
                        Rid = "linux-x64",
                        Files = { ["demo.txt"] = "linux2" },
                    },
                ],
            }
        );

        var lockPath = Path.Combine(fixture.Root, "seiko.lock");
        var before = File.ReadAllText(lockPath);
        var preview = client.Update(
            fixture.Root,
            "demo",
            storeRoot: fixture.StoreDirectory,
            latestInstallable: true,
            dryRun: true
        );
        Assert.Equal("1.0.0", preview.LockV3!.Slice("win-x64").Find("demo")!.Version);
        Assert.Equal("1.1.0", preview.LockV3!.Slice("linux-x64").Find("demo")!.Version);
        Assert.Equal(before, File.ReadAllText(lockPath));

        var updated = client.Update(
            fixture.Root,
            "demo",
            storeRoot: fixture.StoreDirectory,
            latestInstallable: true
        );

        Assert.Equal(1, updated.SeiInstalled);
        var lockFile = V3.LockFile.Read(lockPath)!;
        Assert.Equal("1.0.0", lockFile.Slice("win-x64").Find("demo")!.Version);
        Assert.Equal("1.1.0", lockFile.Slice("linux-x64").Find("demo")!.Version);
        Assert.Equal("win1", File.ReadAllText(Path.Combine(fixture.Root, "demo.txt")));
    }

    [Fact]
    public void Outdated_EvaluatesInstallableVersionsPerPlatform()
    {
        using var fixture = new Fixture();
        fixture.AddSei(
            "lib",
            new VersionFixture
            {
                Version = "1.0.0",
                Artifacts =
                [
                    new ArtifactFixture
                    {
                        Rid = "win-x64",
                        Files = { ["lib.txt"] = "win1" },
                    },
                    new ArtifactFixture
                    {
                        Rid = "linux-x64",
                        Files = { ["lib.txt"] = "linux1" },
                    },
                ],
            }
        );
        fixture.WriteConfig("win-x64", new SpecFixture("lib", "*"));
        var client = new SeikoClient();
        client.Sync(fixture.Root, fixture.StoreDirectory);
        fixture.AddSei(
            "lib",
            new VersionFixture
            {
                Version = "2.0.0",
                Artifacts =
                [
                    new ArtifactFixture
                    {
                        Rid = "win-x64",
                        Files = { ["lib.txt"] = "win2" },
                    },
                ],
            }
        );

        var win = client.OutdatedForPlatform(
            fixture.Root,
            "win-x64",
            storeRoot: fixture.StoreDirectory
        );
        Assert.Equal("win-x64", win.Platform.Rid);
        Assert.Equal("win-x64", win.Platform.InstalledRid);
        var winItem = Assert.Single(win.Packages);
        Assert.Equal("1.0.0", winItem.Current);
        Assert.Equal("2.0.0", winItem.Latest);
        Assert.Equal("2.0.0", winItem.LatestInstallable);
        Assert.DoesNotContain(winItem.Blockers, blocker => blocker.Relation == "rid");

        var linux = client.OutdatedForPlatform(
            fixture.Root,
            "linux-x64",
            storeRoot: fixture.StoreDirectory
        );
        Assert.Equal("linux-x64", linux.Platform.Rid);
        var linuxItem = Assert.Single(linux.Packages);
        Assert.Equal("2.0.0", linuxItem.Latest);
        Assert.Equal("1.0.0", linuxItem.LatestInstallable);
        var blocker = Assert.Single(linuxItem.Blockers, item => item.Relation == "rid");
        Assert.Equal("linux-x64", blocker.Target);

        var all = client.OutdatedAllPlatforms(fixture.Root, storeRoot: fixture.StoreDirectory);
        Assert.Equal("coverage", all.Platform.Mode);
        var allWin = Assert.Single(all.Targets, target => target.Rid == "win-x64");
        var allLinux = Assert.Single(all.Targets, target => target.Rid == "linux-x64");
        Assert.Equal("2.0.0", Assert.Single(allWin.Packages).LatestInstallable);
        Assert.Equal("1.0.0", Assert.Single(allLinux.Packages).LatestInstallable);
        Assert.Equal(
            ["linux-x64", "win-x64"],
            all.Targets.Select(target => target.Rid).OrderBy(rid => rid).ToArray()
        );

        var server = Server(fixture);
        var cliAll = RunCli(
            fixture,
            "outdated",
            "--root",
            fixture.Root,
            "--all-platforms"
        );
        AssertSame(
            cliAll,
            RunMcp(
                server,
                "outdated",
                new JsonObject { ["root"] = fixture.Root, ["allPlatforms"] = true }
            )
        );
        AssertSame(
            RunCli(fixture, "outdated", "--root", fixture.Root, "--rid", "linux-x64"),
            RunMcp(
                server,
                "outdated",
                new JsonObject { ["root"] = fixture.Root, ["rid"] = "linux-x64" }
            )
        );

        var (_, mutualError, mutualExit) = Cli.Run(
            [
                "outdated",
                "--root",
                fixture.Root,
                "--rid",
                "win-x64",
                "--all-platforms",
                "--quiet",
            ],
            new Dictionary<string, string> { ["SEIKO_STORE"] = fixture.StoreDirectory }
        );
        Assert.Equal(2, mutualExit);
        Assert.False(string.IsNullOrEmpty(mutualError));
    }

    [Fact]
    public void TreeAndWhy_UseEachPlatformSliceAndNeverUnionDependencies()
    {
        using var fixture = new Fixture();
        AddTwoPlatformHelpers(fixture);
        fixture.WriteConfig("win-x64", new SpecFixture("demo", "[1.0.0]"));
        var client = new SeikoClient();
        client.Sync(fixture.Root, fixture.StoreDirectory);

        var winTree = client.TreeQuery(fixture.Root, "win-x64");
        Assert.Equal("win-x64", winTree.Platform.Rid);
        var winRoot = Assert.Single(winTree.Packages);
        Assert.Equal("demo", winRoot.Name);
        Assert.Equal("winhelper", Assert.Single(winRoot.Children).Name);
        var linuxTree = client.TreeQuery(fixture.Root, "linux-x64");
        Assert.Equal("linuxhelper", Assert.Single(Assert.Single(linuxTree.Packages).Children).Name);

        var allTrees = client.TreeAllPlatforms(fixture.Root);
        Assert.Equal(
            ["linux-x64", "win-x64"],
            allTrees.Targets.Select(target => target.Rid).OrderBy(rid => rid).ToArray()
        );
        var server = Server(fixture);
        AssertSame(
            RunCli(fixture, "tree", "--root", fixture.Root, "--rid", "win-x64"),
            RunMcp(
                server,
                "tree",
                new JsonObject { ["root"] = fixture.Root, ["rid"] = "win-x64" }
            )
        );
        AssertSame(
            RunCli(fixture, "tree", "--root", fixture.Root, "--all-platforms"),
            RunMcp(
                server,
                "tree",
                new JsonObject { ["root"] = fixture.Root, ["allPlatforms"] = true }
            )
        );

        var winWhy = client.WhyForPlatform(fixture.Root, "winhelper", "win-x64");
        var chain = Assert.Single(winWhy.Chains);
        Assert.Equal(["demo", "winhelper"], chain.Select(link => link.Name).ToArray());
        Assert.Equal(
            ["direct", "artifact dependency"],
            chain.Select(link => link.Kind).ToArray()
        );
        var error = Assert.Throws<SeikoException>(() =>
            client.WhyForPlatform(fixture.Root, "winhelper", "linux-x64")
        );
        Assert.Equal("resolve", error.Code);
        var allWhy = client.WhyAllPlatforms(fixture.Root, "winhelper");
        Assert.Empty(
            Assert.Single(allWhy.Targets, target => target.Rid == "linux-x64").Chains
        );
        Assert.Single(Assert.Single(allWhy.Targets, target => target.Rid == "win-x64").Chains);
        AssertSame(
            RunCli(fixture, "why", "winhelper", "--root", fixture.Root, "--rid", "win-x64"),
            RunMcp(
                server,
                "why",
                new JsonObject
                {
                    ["root"] = fixture.Root,
                    ["name"] = "winhelper",
                    ["rid"] = "win-x64",
                }
            )
        );
        AssertSame(
            RunCli(fixture, "why", "winhelper", "--root", fixture.Root, "--all-platforms"),
            RunMcp(
                server,
                "why",
                new JsonObject
                {
                    ["root"] = fixture.Root,
                    ["name"] = "winhelper",
                    ["allPlatforms"] = true,
                }
            )
        );

        var unsupported = client.WhyForPlatform(fixture.Root, "demo", "osx-arm64");
        Assert.Empty(unsupported.Chains);
        Assert.Equal(
            "platform-unsupported",
            Assert.Single(unsupported.Diagnostics).Kind
        );
        var unsupportedTree = client.TreeQuery(fixture.Root, "osx-arm64");
        Assert.Empty(unsupportedTree.Packages);
        Assert.Equal("platform-unsupported", Assert.Single(unsupportedTree.Diagnostics).Kind);

        var (humanTree, stderr, exitCode) = Cli.Run(
            [
                "tree",
                "--root",
                fixture.Root,
                "--all-platforms",
                "--quiet",
            ],
            new Dictionary<string, string> { ["SEIKO_STORE"] = fixture.StoreDirectory }
        );
        Assert.Equal(0, exitCode);
        Assert.True(string.IsNullOrEmpty(stderr), stderr);
        Assert.Contains("[linux-x64]", humanTree);
        Assert.Contains("[win-x64]", humanTree);
        var treeLines = humanTree.Split('\n');
        var linuxHeading = Array.FindIndex(treeLines, line => line.Trim() == "[linux-x64]");
        var winHeading = Array.FindIndex(treeLines, line => line.Trim() == "[win-x64]");
        Assert.True(linuxHeading >= 0 && winHeading > linuxHeading, humanTree);
        Assert.DoesNotContain(
            "winhelper",
            string.Join('\n', treeLines[linuxHeading..winHeading])
        );
        Assert.DoesNotContain(
            "linuxhelper",
            string.Join('\n', treeLines[winHeading..])
        );
    }

    [Fact]
    public void TreeAndWhy_AllPlatformsMergeIdenticalGraphsInHumanOutput()
    {
        using var fixture = new Fixture();
        fixture.AddSei(
            "helper",
            new VersionFixture
            {
                Version = "1.0.0",
                Artifacts =
                [
                    new ArtifactFixture
                    {
                        Rid = "win-x64",
                        Files = { ["helper.txt"] = "same" },
                    },
                    new ArtifactFixture
                    {
                        Rid = "linux-x64",
                        Files = { ["helper.txt"] = "same" },
                    },
                ],
            }
        );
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
                        Dependencies = [new DepFixture("helper", null)],
                    },
                    new ArtifactFixture
                    {
                        Rid = "linux-x64",
                        Files = { ["demo.txt"] = "linux" },
                        Dependencies = [new DepFixture("helper", null)],
                    },
                ],
            }
        );
        fixture.WriteConfig("win-x64", new SpecFixture("demo", "[1.0.0]"));
        new SeikoClient().Sync(fixture.Root, fixture.StoreDirectory);

        var (tree, _, treeExit) = Cli.Run(
            ["tree", "--root", fixture.Root, "--all-platforms", "--quiet"],
            new Dictionary<string, string> { ["SEIKO_STORE"] = fixture.StoreDirectory }
        );
        Assert.Equal(0, treeExit);
        Assert.Contains("[linux-x64, win-x64]", tree);
        Assert.Equal(1, tree.Split("demo 1.0.0").Length - 1);
        Assert.Equal(1, tree.Split("helper 1.0.0").Length - 1);

        var (why, _, whyExit) = Cli.Run(
            ["why", "helper", "--root", fixture.Root, "--all-platforms", "--quiet"],
            new Dictionary<string, string> { ["SEIKO_STORE"] = fixture.StoreDirectory }
        );
        Assert.Equal(0, whyExit);
        Assert.Contains("[linux-x64, win-x64]", why);
        Assert.Equal(1, why.Split("demo -> helper").Length - 1);
    }

    [Fact]
    public void PlatformQueries_MatchSingleTargetViewsDifferential()
    {
        using var fixture = new Fixture();
        fixture.AddSei(
            "lib",
            new VersionFixture
            {
                Version = "1.0.0",
                Artifacts =
                [
                    new ArtifactFixture
                    {
                        Rid = "win-x64",
                        Files = { ["lib.txt"] = "win1" },
                    },
                    new ArtifactFixture
                    {
                        Rid = "linux-x64",
                        Files = { ["lib.txt"] = "linux1" },
                    },
                ],
            }
        );
        fixture.WriteConfig("win-x64", new SpecFixture("lib", "*"));
        var client = new SeikoClient();
        client.Sync(fixture.Root, fixture.StoreDirectory);
        fixture.AddSei(
            "lib",
            new VersionFixture
            {
                Version = "2.0.0",
                Artifacts =
                [
                    new ArtifactFixture
                    {
                        Rid = "win-x64",
                        Files = { ["lib.txt"] = "win2" },
                    },
                ],
            }
        );

        var allTrees = client.TreeAllPlatforms(fixture.Root);
        var allWhy = client.WhyAllPlatforms(fixture.Root, "lib");
        var allOutdated = client.OutdatedAllPlatforms(fixture.Root, storeRoot: fixture.StoreDirectory);
        var lockedAll = client.ListAllPlatforms(fixture.Root, locked: true);
        try
        {
            foreach (var rid in new[] { "linux-x64", "win-x64" })
            {
                var singleTree = client.TreeQuery(fixture.Root, rid);
                var allTargetTree = Assert.Single(allTrees.Targets, target => target.Rid == rid);
                Assert.True(
                    JsonNode.DeepEquals(
                        JsonNode.Parse(
                            System.Text.Json.JsonSerializer.Serialize(singleTree.Packages)
                        ),
                        JsonNode.Parse(
                            System.Text.Json.JsonSerializer.Serialize(allTargetTree.Packages)
                        )
                    ),
                    $"tree mismatch for {rid}"
                );

                var singleWhy = client.WhyForPlatform(fixture.Root, "lib", rid);
                var allTargetWhy = Assert.Single(allWhy.Targets, target => target.Rid == rid);
                Assert.True(
                    JsonNode.DeepEquals(
                        JsonNode.Parse(
                            System.Text.Json.JsonSerializer.Serialize(singleWhy.Chains)
                        ),
                        JsonNode.Parse(
                            System.Text.Json.JsonSerializer.Serialize(allTargetWhy.Chains)
                        )
                    ),
                    $"why mismatch for {rid}"
                );

                var singleOutdated = client.OutdatedForPlatform(
                    fixture.Root,
                    rid,
                    storeRoot: fixture.StoreDirectory
                );
                var allTargetOutdated = Assert.Single(
                    allOutdated.Targets,
                    target => target.Rid == rid
                );
                Assert.True(
                    JsonNode.DeepEquals(
                        JsonNode.Parse(
                            System.Text.Json.JsonSerializer.Serialize(singleOutdated.Packages)
                        ),
                        JsonNode.Parse(
                            System.Text.Json.JsonSerializer.Serialize(allTargetOutdated.Packages)
                        )
                    ),
                    $"outdated mismatch for {rid}"
                );

                client.ConfigSet(fixture.Root, "rid", rid);
                var singleLocked = client.List(fixture.Root, locked: true);
                var allLocked = Assert.Single(lockedAll.Targets, target => target.Rid == rid);
                Assert.Equal(
                    allLocked.Packages.Select(package => (package.Name, package.Locked)),
                    singleLocked.Packages.Select(package => (package.Name, package.Locked))
                );
            }
        }
        finally
        {
            client.ConfigSet(fixture.Root, "rid", "win-x64");
        }
    }

    [Fact]
    public void RawLockMcp_ReturnsTheFullV3Document()
    {
        using var fixture = new Fixture();
        AddTwoPlatformHelpers(fixture);
        fixture.WriteConfig("win-x64", new SpecFixture("demo", "[1.0.0]"));
        new SeikoClient().Sync(fixture.Root, fixture.StoreDirectory);
        var server = Server(fixture);

        var raw = CallTool(server, "lock", new JsonObject { ["root"] = fixture.Root });
        Assert.False(raw["isError"]!.GetValue<bool>());
        var text = ToolText(raw);
        var lockPath = Path.Combine(fixture.Root, "seiko.lock");
        Assert.Equal(File.ReadAllText(lockPath), text);
        var document = JsonNode.Parse(text)!;
        Assert.Equal(3, document["schemaVersion"]!.GetValue<int>());
        Assert.NotNull(document["coverage"]);
        Assert.NotNull(document["direct"]);
        Assert.NotNull(document["sei"]);
        Assert.Null(document["sources"]);
        Assert.Contains(
            document["sei"]!.AsArray(),
            package => package!["name"]!.GetValue<string>() == "demo"
        );
    }

    [Fact]
    public void LargeMultiPlatformQueries_StayWithinTimeAndMemoryBudget()
    {
        using var fixture = new Fixture();
        const int packages = 60;
        for (var index = 0; index < packages; index++)
        {
            fixture.AddSei(
                $"pkg{index:00}",
                new VersionFixture
                {
                    Version = "1.0.0",
                    Artifacts =
                    [
                        new ArtifactFixture
                        {
                            Rid = "win-x64",
                            Files = { [$"pkg{index:00}.txt"] = $"win-{index}" },
                        },
                        new ArtifactFixture
                        {
                            Rid = "linux-x64",
                            Files = { [$"pkg{index:00}.txt"] = $"linux-{index}" },
                        },
                    ],
                }
            );
        }
        fixture.WriteConfig(
            "win-x64",
            Enumerable.Range(0, packages)
                .Select(index => new SpecFixture($"pkg{index:00}", "[1.0.0]"))
                .ToArray()
        );
        var client = new SeikoClient();
        client.Sync(fixture.Root, fixture.StoreDirectory);

        var before = GC.GetAllocatedBytesForCurrentThread();
        var stopwatch = Stopwatch.StartNew();
        var list = client.ListAllPlatforms(fixture.Root, locked: true);
        var tree = client.TreeAllPlatforms(fixture.Root);
        var why = client.WhyAllPlatforms(fixture.Root, "pkg00");
        var raw = V3.LockFile.Read(Path.Combine(fixture.Root, "seiko.lock"));
        stopwatch.Stop();
        var allocated = GC.GetAllocatedBytesForCurrentThread() - before;

        Assert.Equal(2, list.Targets.Count);
        Assert.All(list.Targets, target => Assert.Equal(packages, target.Packages.Count));
        Assert.Equal(2, tree.Targets.Count);
        Assert.All(tree.Targets, target => Assert.Equal(packages, target.Packages.Count));
        Assert.Equal(2, why.Targets.Count);
        Assert.NotNull(raw);
        Assert.True(
            stopwatch.Elapsed < TimeSpan.FromSeconds(20),
            $"queries took {stopwatch.Elapsed}"
        );
        Assert.True(
            allocated < 256L * 1024 * 1024,
            $"queries allocated {allocated} bytes"
        );
    }
}

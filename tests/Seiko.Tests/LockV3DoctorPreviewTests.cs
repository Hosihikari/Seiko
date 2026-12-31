using System.Text.Json.Nodes;
using Seiko.McpServer;
using Xunit;
using V3 = Seiko.LockV3;
using static Seiko.Tests.TestMcp;

namespace Seiko.Tests;

// M5: preview lockChanges/deploymentChanges, rollback preview and doctor
// levels/strict exit behaviour.
public sealed class LockV3DoctorPreviewTests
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

    private static JsonNode RunMcp(
        SeikoMcpServer server,
        string tool,
        JsonObject arguments
    )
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

    private static void AddAppAndExtra(Fixture fixture)
    {
        fixture.AddSei(
            "app",
            new VersionFixture
            {
                Version = "1.0.0",
                Artifacts =
                [
                    new ArtifactFixture
                    {
                        Rid = "win-x64",
                        Files = { ["app.txt"] = "win" },
                    },
                    new ArtifactFixture
                    {
                        Rid = "linux-x64",
                        Files = { ["app.txt"] = "linux" },
                    },
                ],
            }
        );
        fixture.AddSei(
            "extra",
            new VersionFixture
            {
                Version = "1.0.0",
                Artifacts =
                [
                    new ArtifactFixture
                    {
                        Rid = "win-x64",
                        Files = { ["extra.txt"] = "win" },
                    },
                    new ArtifactFixture
                    {
                        Rid = "linux-x64",
                        Files = { ["extra.txt"] = "linux" },
                    },
                ],
            }
        );
    }

    [Fact]
    public void Preview_AddDryRunReportsLockAndDeploymentChangesForEveryPlatform()
    {
        using var fixture = new Fixture();
        AddAppAndExtra(fixture);
        fixture.WriteConfig("win-x64", new SpecFixture("app", "[1.0.0]"));
        var client = new SeikoClient();
        client.Sync(fixture.Root, fixture.StoreDirectory);
        var lockBefore = File.ReadAllBytes(Path.Combine(fixture.Root, "seiko.lock"));
        var configBefore = File.ReadAllBytes(Path.Combine(fixture.Root, "seiko.conf"));

        var data = RunCli(
            fixture,
            "add",
            "extra",
            "--root",
            fixture.Root,
            "--store",
            fixture.StoreDirectory,
            "--dry-run"
        );
        Assert.Equal("coverage", data["platform"]!["mode"]!.GetValue<string>());
        Assert.Equal("win-x64", data["platform"]!["rid"]!.GetValue<string>());
        Assert.Equal("win-x64", data["platform"]!["installedRid"]!.GetValue<string>());
        var lockChanges = data["lockChanges"]!.AsArray();
        Assert.Contains(
            lockChanges,
            change =>
                change!["action"]!.GetValue<string>() == "add"
                && change["name"]!.GetValue<string>() == "extra"
                && change["platform"]!.GetValue<string>() == "win-x64"
        );
        Assert.Contains(
            lockChanges,
            change =>
                change!["action"]!.GetValue<string>() == "add"
                && change["name"]!.GetValue<string>() == "extra"
                && change["platform"]!.GetValue<string>() == "linux-x64"
        );
        var deployment = data["deploymentChanges"]!.AsArray();
        var deployedChange = Assert.Single(deployment);
        Assert.Equal("add", deployedChange!["action"]!.GetValue<string>());
        Assert.Equal("extra", deployedChange["name"]!.GetValue<string>());
        Assert.Equal("win-x64", deployedChange["platform"]!.GetValue<string>());
        Assert.False(data["downloaded"]!.GetValue<bool>());

        Assert.Equal(lockBefore, File.ReadAllBytes(Path.Combine(fixture.Root, "seiko.lock")));
        Assert.Equal(
            configBefore,
            File.ReadAllBytes(Path.Combine(fixture.Root, "seiko.conf"))
        );

        var server = new SeikoMcpServer(
            fixture.Root,
            allowMutations: true,
            defaultStore: fixture.StoreDirectory
        );
        AssertSame(
            data,
            RunMcp(
                server,
                "add",
                new JsonObject
                {
                    ["root"] = fixture.Root,
                    ["spec"] = "extra",
                    ["store"] = fixture.StoreDirectory,
                    ["dryRun"] = true,
                }
            )
        );

        var (human, stderr, exitCode) = Cli.Run(
            [
                "add",
                "extra",
                "--root",
                fixture.Root,
                "--store",
                fixture.StoreDirectory,
                "--dry-run",
                "--quiet",
            ],
            new Dictionary<string, string> { ["SEIKO_STORE"] = fixture.StoreDirectory }
        );
        Assert.Equal(0, exitCode);
        Assert.True(string.IsNullOrEmpty(stderr), stderr);
        Assert.Contains("Lock changes", human);
        Assert.Contains("Deployment changes (win-x64)", human);
        Assert.Contains("linux-x64", human);
        Assert.Contains("extra 1.0.0 added", human);
    }

    [Fact]
    public void Preview_LockCommandReportsCoverageScopeChangeWithoutDeployment()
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
        var lockBefore = File.ReadAllBytes(Path.Combine(fixture.Root, "seiko.lock"));

        var data = RunCli(
            fixture,
            "lock",
            "--rid",
            "win-x64",
            "--root",
            fixture.Root,
            "--store",
            fixture.StoreDirectory,
            "--dry-run"
        );
        Assert.Equal("target", data["platform"]!["mode"]!.GetValue<string>());
        Assert.Equal("win-x64", data["platform"]!["rid"]!.GetValue<string>());
        Assert.Equal("win-x64", data["platform"]!["installedRid"]!.GetValue<string>());
        var coverage = Assert.Single(
            data["lockChanges"]!.AsArray(),
            change => change!["action"]?.GetValue<string>() == "coverage"
        )!;
        Assert.Equal("universal", coverage["from"]!.GetValue<string>());
        Assert.Equal("target=win-x64", coverage["to"]!.GetValue<string>());
        Assert.Equal("coverage scope changed", coverage["message"]!.GetValue<string>());
        Assert.Null(coverage["platform"]);
        Assert.Empty(data["deploymentChanges"]!.AsArray());
        Assert.Equal(lockBefore, File.ReadAllBytes(Path.Combine(fixture.Root, "seiko.lock")));

        var (human, _, exitCode) = Cli.Run(
            [
                "lock",
                "--rid",
                "win-x64",
                "--root",
                fixture.Root,
                "--store",
                fixture.StoreDirectory,
                "--dry-run",
                "--quiet",
            ],
            new Dictionary<string, string> { ["SEIKO_STORE"] = fixture.StoreDirectory }
        );
        Assert.Equal(0, exitCode);
        Assert.Contains("Lock changes", human);
        Assert.Contains("coverage scope changed", human);
    }

    [Fact]
    public void Preview_DeploymentChangesCompareActualInstalledAgainstProposedLock()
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

        var data = RunCli(
            fixture,
            "sync",
            "--root",
            fixture.Root,
            "--store",
            fixture.StoreDirectory,
            "--dry-run"
        );
        Assert.Equal("win-x64", data["platform"]!["rid"]!.GetValue<string>());
        Assert.Equal("win-x64", data["platform"]!["installedRid"]!.GetValue<string>());
        Assert.Empty(data["lockChanges"]!.AsArray());
        var deployment = data["deploymentChanges"]!.AsArray();
        var change = Assert.Single(deployment);
        Assert.Equal("update", change!["action"]!.GetValue<string>());
        Assert.Equal("hello", change["name"]!.GetValue<string>());
        Assert.Equal("1.0.0", change["from"]!.GetValue<string>());
        Assert.Equal("2.0.0", change["to"]!.GetValue<string>());
        Assert.Equal("win-x64", change["platform"]!.GetValue<string>());
        Assert.Equal("one", File.ReadAllText(Path.Combine(fixture.Root, "hello.txt")));
        Assert.NotNull(
            V3.LockFile
                .Read(
                    Path.Combine(
                        fixture.Root,
                        ".seiko",
                        "generations",
                        "1",
                        "lock.json"
                    )
                )!
                .Slice("win-x64")
                .Find("hello")
        );
        Assert.Equal(
            "1.0.0",
            V3.LockFile
                .Read(
                    Path.Combine(
                        fixture.Root,
                        ".seiko",
                        "generations",
                        "1",
                        "lock.json"
                    )
                )!
                .Slice("win-x64")
                .Find("hello")!
                .Version
        );

        var server = new SeikoMcpServer(
            fixture.Root,
            allowMutations: true,
            defaultStore: fixture.StoreDirectory
        );
        AssertSame(
            data,
            RunMcp(
                server,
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
    public void Preview_RollbackReportsStructuredLockAndDeploymentChanges()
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
        client.Sync(fixture.Root, fixture.StoreDirectory);
        Assert.Equal("two", File.ReadAllText(Path.Combine(fixture.Root, "hello.txt")));

        var data = RunCli(
            fixture,
            "rollback",
            "--to",
            "1",
            "--root",
            fixture.Root,
            "--store",
            fixture.StoreDirectory,
            "--dry-run"
        );
        Assert.Equal(2, data["fromGeneration"]!.GetValue<int>());
        Assert.Equal(1, data["toGeneration"]!.GetValue<int>());
        Assert.Equal("win-x64", data["platform"]!["rid"]!.GetValue<string>());
        Assert.Equal("win-x64", data["platform"]!["installedRid"]!.GetValue<string>());
        var lockChange = Assert.Single(data["lockChanges"]!.AsArray());
        Assert.Equal("update", lockChange!["action"]!.GetValue<string>());
        Assert.Equal("hello", lockChange["name"]!.GetValue<string>());
        Assert.Equal("2.0.0", lockChange["from"]!.GetValue<string>());
        Assert.Equal("1.0.0", lockChange["to"]!.GetValue<string>());
        var deploymentChange = Assert.Single(data["deploymentChanges"]!.AsArray());
        Assert.Equal("update", deploymentChange!["action"]!.GetValue<string>());
        Assert.Equal("2.0.0", deploymentChange["from"]!.GetValue<string>());
        Assert.Equal("1.0.0", deploymentChange["to"]!.GetValue<string>());
        Assert.Equal("win-x64", deploymentChange["platform"]!.GetValue<string>());
        Assert.NotEmpty(data["lock"]!.AsArray());
        Assert.Equal("two", File.ReadAllText(Path.Combine(fixture.Root, "hello.txt")));

        var server = new SeikoMcpServer(
            fixture.Root,
            allowMutations: true,
            defaultStore: fixture.StoreDirectory
        );
        AssertSame(
            data,
            RunMcp(
                server,
                "rollback",
                new JsonObject
                {
                    ["root"] = fixture.Root,
                    ["store"] = fixture.StoreDirectory,
                    ["to"] = 1,
                    ["dryRun"] = true,
                }
            )
        );

        var (human, _, exitCode) = Cli.Run(
            [
                "rollback",
                "--to",
                "1",
                "--root",
                fixture.Root,
                "--store",
                fixture.StoreDirectory,
                "--dry-run",
                "--quiet",
            ],
            new Dictionary<string, string> { ["SEIKO_STORE"] = fixture.StoreDirectory }
        );
        Assert.Equal(0, exitCode);
        Assert.Contains("Lock changes", human);
        Assert.Contains("Deployment changes (win-x64)", human);
        Assert.Contains("hello 2.0.0 → 1.0.0", human);
    }

    [Fact]
    public void Doctor_LockUpdatedNotDeployedIsInfoAndDoesNotFailStrict()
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
        client.Lock(fixture.Root, fixture.StoreDirectory, rids: ["win-x64"]);

        var result = new Doctor().Run(fixture.Root, fixture.StoreDirectory);
        var pending = Assert.Single(result.Findings, item => item.Code == "deploy-pending");
        Assert.Equal("info", pending.Severity);
        Assert.Contains("generation 1", pending.Message);
        Assert.Equal("doctor.deploy-pending", pending.MessageKey);
        Assert.Equal("hint.deploy-pending", pending.HintKey);
        Assert.DoesNotContain(result.Findings, item => item.Severity == "error");
        Assert.DoesNotContain(result.Findings, item => item.Severity == "warning");

        var data = RunCli(fixture, "doctor", "--root", fixture.Root);
        Assert.Single(data["findings"]!.AsArray());
        Assert.Equal("info", data["findings"]![0]!["severity"]!.GetValue<string>());
        Assert.Equal("deploy-pending", data["findings"]![0]!["code"]!.GetValue<string>());
        RunCli(fixture, "doctor", "--strict", "--root", fixture.Root);

        var server = new SeikoMcpServer(
            fixture.Root,
            allowMutations: false,
            defaultStore: fixture.StoreDirectory
        );
        var mcp = RunMcp(server, "doctor", new JsonObject { ["root"] = fixture.Root });
        Assert.False(mcp["failed"]!.GetValue<bool>());
        var strict = RunMcp(
            server,
            "check",
            new JsonObject { ["root"] = fixture.Root, ["strict"] = true }
        );
        Assert.False(strict["failed"]!.GetValue<bool>());
    }

    [Fact]
    public void Doctor_DeclarationMismatchIsWarningAndStrictFails()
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
        client.Lock(fixture.Root, fixture.StoreDirectory, rids: ["win-x64"]);
        fixture.WriteConfig("win-x64", new SpecFixture("hello", "[2.0.0]"));

        var result = new Doctor().Run(fixture.Root, fixture.StoreDirectory);
        var mismatch = Assert.Single(result.Findings, item => item.Code == "lock-version");
        Assert.Equal("warning", mismatch.Severity);
        Assert.Contains("does not satisfy", mismatch.Message);
        Assert.DoesNotContain(result.Findings, item => item.Severity == "error");

        var data = RunCli(fixture, "doctor", "--root", fixture.Root);
        Assert.Equal("warning", data["findings"]![0]!["severity"]!.GetValue<string>());
        RunCli(fixture, 1, "doctor", "--strict", "--root", fixture.Root);
        RunCli(fixture, 1, "check", "--strict", "--root", fixture.Root);

        var server = new SeikoMcpServer(
            fixture.Root,
            allowMutations: false,
            defaultStore: fixture.StoreDirectory
        );
        var mcp = RunMcp(server, "doctor", new JsonObject { ["root"] = fixture.Root });
        Assert.False(mcp["failed"]!.GetValue<bool>());
        var strict = RunMcp(
            server,
            "check",
            new JsonObject { ["root"] = fixture.Root, ["strict"] = true }
        );
        Assert.True(strict["failed"]!.GetValue<bool>());
    }

    [Fact]
    public void Doctor_ReportsNeverDeployedLockAsInfoOnly()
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
        File.Delete(Path.Combine(fixture.Root, ".seiko", "state.json"));
        Directory.Delete(Path.Combine(fixture.Root, ".seiko", "generations"), recursive: true);

        var result = new Doctor().Run(fixture.Root, fixture.StoreDirectory);
        var never = Assert.Single(result.Findings, item => item.Code == "deploy-never");
        Assert.Equal("info", never.Severity);
        Assert.DoesNotContain(result.Findings, item => item.Severity == "error");
        Assert.DoesNotContain(result.Findings, item => item.Severity == "warning");
        RunCli(fixture, "doctor", "--strict", "--root", fixture.Root);
    }

    [Fact]
    public void Doctor_CorruptCurrentGenerationIsAnError()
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
        new SeikoClient().Sync(fixture.Root, fixture.StoreDirectory);
        File.Delete(
            Path.Combine(fixture.Root, ".seiko", "generations", "1", "lock.json")
        );

        var data = RunCli(fixture, 1, "doctor", "--root", fixture.Root);
        var finding = Assert.Single(
            data["findings"]!.AsArray(),
            item => item!["code"]!.GetValue<string>() == "deploy-generation"
        )!;
        Assert.Equal("error", finding["severity"]!.GetValue<string>());
        Assert.Contains("missing", finding["message"]!.GetValue<string>());
        var result = new Doctor().Run(fixture.Root, fixture.StoreDirectory);
        Assert.Equal(
            "deploy-generation",
            Assert.Single(result.Findings, item => item.Severity == "error").Code
        );
    }

    [Fact]
    public void Doctor_ModifiedManagedFileIsAnError()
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
        new SeikoClient().Sync(fixture.Root, fixture.StoreDirectory);
        File.WriteAllText(Path.Combine(fixture.Root, "hello.txt"), "changed");

        var data = RunCli(fixture, 1, "doctor", "--root", fixture.Root);
        var finding = Assert.Single(
            data["findings"]!.AsArray(),
            item => item!["code"]!.GetValue<string>() == "deploy-hash"
        )!;
        Assert.Equal("error", finding["severity"]!.GetValue<string>());
    }

    [Fact]
    public void Doctor_LockCommandUncachedUpdateIsInfoOnly()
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

        var result = new Doctor().Run(fixture.Root, fixture.StoreDirectory);
        Assert.All(result.Findings, item => Assert.Equal("info", item.Severity));
        Assert.Single(result.Findings, item => item.Code == "deploy-pending");
        Assert.DoesNotContain(result.Findings, item => item.Code == "store-missing");
        RunCli(fixture, "doctor", "--root", fixture.Root);
        RunCli(fixture, "doctor", "--strict", "--root", fixture.Root);
        RunCli(fixture, "check", "--strict", "--root", fixture.Root);
    }

    [Fact]
    public void Doctor_NoSyncUpdateUncachedIsInfoOnly()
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
        fixture.WriteConfig("win-x64", new SpecFixture("hello", "*"));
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
        client.Update(fixture.Root, "hello", storeRoot: fixture.StoreDirectory, noSync: true);
        Assert.Equal(
            "2.0.0",
            V3.LockFile
                .Read(Path.Combine(fixture.Root, "seiko.lock"))!
                .Slice("win-x64")
                .Find("hello")!
                .Version
        );
        Assert.Equal("one", File.ReadAllText(Path.Combine(fixture.Root, "hello.txt")));

        var result = new Doctor().Run(fixture.Root, fixture.StoreDirectory);
        Assert.All(result.Findings, item => Assert.Equal("info", item.Severity));
        Assert.Single(result.Findings, item => item.Code == "deploy-pending");
        Assert.DoesNotContain(result.Findings, item => item.Code == "store-missing");
        RunCli(fixture, "doctor", "--strict", "--root", fixture.Root);
    }

    [Fact]
    public void Doctor_NeverDeployedLockWithEmptyStoreIsInfoOnly()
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
        new SeikoClient().Lock(fixture.Root, fixture.StoreDirectory);

        var result = new Doctor().Run(fixture.Root, fixture.StoreDirectory);
        Assert.All(result.Findings, item => Assert.Equal("info", item.Severity));
        var never = Assert.Single(result.Findings, item => item.Code == "deploy-never");
        Assert.Equal("info", never.Severity);
        Assert.DoesNotContain(result.Findings, item => item.Code == "store-missing");
        RunCli(fixture, "doctor", "--root", fixture.Root);
        RunCli(fixture, "doctor", "--strict", "--root", fixture.Root);
        RunCli(fixture, "check", "--strict", "--root", fixture.Root);
    }

    [Fact]
    public void Doctor_DeployedGenerationMissingStoreRemainsError()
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
        new SeikoClient().Sync(fixture.Root, fixture.StoreDirectory);
        var digest = V3.LockFile
            .Read(Path.Combine(fixture.Root, "seiko.lock"))!
            .Slice("win-x64")
            .Find("hello")!
            .Artifact.Sha256;
        Directory.Delete(Path.Combine(fixture.StoreDirectory, digest), recursive: true);

        var result = new Doctor().Run(fixture.Root, fixture.StoreDirectory);
        var missing = Assert.Single(result.Findings, item => item.Code == "store-missing");
        Assert.Equal("error", missing.Severity);
        RunCli(fixture, 1, "doctor", "--root", fixture.Root);
    }

    [Fact]
    public void Doctor_AndCheckRejectPlatformOptions()
    {
        using var fixture = new Fixture();
        fixture.WriteConfig("win-x64");
        foreach (var option in new[] { "--rid", "--all-platforms" })
        {
            var args = option == "--rid"
                ? new[] { "doctor", "--root", fixture.Root, "--rid", "win-x64", "--quiet" }
                : new[] { "doctor", "--root", fixture.Root, "--all-platforms", "--quiet" };
            var (_, stderr, exitCode) = Cli.Run(
                args,
                new Dictionary<string, string> { ["SEIKO_STORE"] = fixture.StoreDirectory }
            );
            Assert.NotEqual(0, exitCode);
            Assert.Contains(option, stderr);
        }
    }

    [Fact]
    public void Preview_LockDryRun_WhenSourceAddsWindowsArtifact_ReportsOnlyThatArtifactChange()
    {
        using var fixture = new Fixture();
        fixture.AddSei(
            "a",
            new VersionFixture
            {
                Version = "1.0.0",
                Artifacts =
                [
                    new ArtifactFixture { Files = { ["a.txt"] = "any" } },
                ],
            }
        );
        fixture.AddSei(
            "b",
            new VersionFixture
            {
                Version = "1.0.0",
                Artifacts =
                [
                    new ArtifactFixture { Files = { ["b.txt"] = "any" } },
                ],
            }
        );
        fixture.WriteConfig(
            "win-x64",
            new SpecFixture("a", "[1.0.0]"),
            new SpecFixture("b", "[1.0.0]")
        );
        var client = new SeikoClient();
        client.Lock(fixture.Root, fixture.StoreDirectory);
        var lockPath = Path.Combine(fixture.Root, "seiko.lock");
        var oldLock = V3.LockFile.Read(lockPath)!;
        Assert.Null(oldLock.Target);
        Assert.Null(oldLock.Coverage);

        var index = Path.Combine(fixture.SourceDirectory, "sei", "a.json");
        var node = JsonNode.Parse(File.ReadAllText(index))!;
        var artifacts = node["versions"]![0]!["artifacts"]!.AsArray();
        var windows = artifacts[0]!.DeepClone();
        windows["rid"] = "win-x64";
        artifacts.Add(windows);
        File.WriteAllText(index, node.ToJsonString());
        fixture.RefreshCatalog();

        var data = RunCli(
            fixture,
            "lock",
            "--root",
            fixture.Root,
            "--store",
            fixture.StoreDirectory,
            "--dry-run"
        );
        var lockChanges = data["lockChanges"]!.AsArray();
        Assert.Contains(
            lockChanges,
            change => change!["action"]?.GetValue<string>() == "coverage"
        );
        var update = Assert.Single(
            lockChanges,
            change => change!["action"]?.GetValue<string>() == "update"
        )!;
        Assert.Equal("a", update["name"]!.GetValue<string>());
        Assert.Equal("win-x64", update["platform"]!.GetValue<string>());
        Assert.Equal("artifact differs", update["message"]!.GetValue<string>());
        Assert.DoesNotContain(
            lockChanges,
            change => change!["action"]?.GetValue<string>() is "add" or "remove"
        );
        Assert.DoesNotContain(
            lockChanges,
            change => change!["name"]?.GetValue<string>() == "b"
        );
        Assert.Equal(
            V3.LockFile.Serialize(oldLock),
            V3.LockFile.Serialize(V3.LockFile.Read(lockPath)!)
        );
    }

    private static V3.SeikoLock UniversalAB() =>
        LockV3Fixture.Parse(
            new V3.SeikoLock
            {
                Direct = ["a", "b"],
                Sei =
                [
                    LockV3Fixture.Package(
                        "a",
                        artifacts: [LockV3Fixture.Artifact(sha: LockV3Fixture.ShaA)]
                    ),
                    LockV3Fixture.Package(
                        "b",
                        artifacts: [LockV3Fixture.Artifact(sha: LockV3Fixture.ShaB)]
                    ),
                ],
            }
        );

    private static V3.SeikoLock WindowsSplitAB() =>
        LockV3Fixture.Parse(
            new V3.SeikoLock
            {
                Coverage = new V3.LockCoverage { Supported = ["win-x64"], Other = true },
                Direct = ["a", "b"],
                Sei =
                [
                    LockV3Fixture.Package(
                        "a",
                        artifacts:
                        [
                            LockV3Fixture.Artifact("win-x64", LockV3Fixture.ShaC),
                            LockV3Fixture.Artifact(
                                when: new V3.LockWhen { Other = true },
                                sha: LockV3Fixture.ShaA
                            ),
                        ]
                    ),
                    LockV3Fixture.Package(
                        "b",
                        artifacts: [LockV3Fixture.Artifact(sha: LockV3Fixture.ShaB)]
                    ),
                ],
            }
        );

    private static V3.SeikoLock WindowsLinuxSplitAB() =>
        LockV3Fixture.Parse(
            new V3.SeikoLock
            {
                Coverage = new V3.LockCoverage
                {
                    Supported = ["linux-x64", "win-x64"],
                    Other = true,
                },
                Direct = ["a", "b"],
                Sei =
                [
                    LockV3Fixture.Package(
                        "a",
                        artifacts:
                        [
                            LockV3Fixture.Artifact("win-x64", LockV3Fixture.ShaC),
                            LockV3Fixture.Artifact("linux-x64", LockV3Fixture.ShaD),
                            LockV3Fixture.Artifact(
                                when: new V3.LockWhen { Other = true },
                                sha: LockV3Fixture.ShaA
                            ),
                        ]
                    ),
                    LockV3Fixture.Package(
                        "b",
                        artifacts: [LockV3Fixture.Artifact(sha: LockV3Fixture.ShaB)]
                    ),
                ],
            }
        );

    [Fact]
    public void DiffLock_UniversalToWindowsSplit_ReportsOnlyChangedArtifactOnWindows()
    {
        var changes = LockPreview.DiffLock(UniversalAB(), WindowsSplitAB());

        Assert.Contains(changes, change => change.Action == "coverage");
        var update = Assert.Single(changes, change => change.Action == "update");
        Assert.Equal("a", update.Name);
        Assert.Equal(LockV3Fixture.ShaC, update.Artifact);
        Assert.Equal("win-x64", update.Platform);
        Assert.Equal("artifact differs", update.Message);
        Assert.DoesNotContain(changes, change => change.Action is "add" or "remove");
        Assert.DoesNotContain(changes, change => change.Name == "b");
    }

    [Fact]
    public void DiffLock_WindowsSplitToUniversal_DoesNotReportUnchangedOtherPackagesRemoved()
    {
        var changes = LockPreview.DiffLock(WindowsSplitAB(), UniversalAB());

        Assert.Contains(changes, change => change.Action == "coverage");
        var update = Assert.Single(changes, change => change.Action == "update");
        Assert.Equal("a", update.Name);
        Assert.Equal(LockV3Fixture.ShaA, update.Artifact);
        Assert.Equal("win-x64", update.Platform);
        Assert.Equal("artifact differs", update.Message);
        Assert.DoesNotContain(changes, change => change.Action is "add" or "remove");
        Assert.DoesNotContain(changes, change => change.Name == "b");
    }

    [Fact]
    public void DiffLock_PlatformPromotedFromOther_ComparesAgainstOtherResult()
    {
        var changes = LockPreview.DiffLock(WindowsSplitAB(), WindowsLinuxSplitAB());

        Assert.Contains(changes, change => change.Action == "coverage");
        var update = Assert.Single(changes, change => change.Action == "update");
        Assert.Equal("a", update.Name);
        Assert.Equal(LockV3Fixture.ShaD, update.Artifact);
        Assert.Equal("linux-x64", update.Platform);
        Assert.Equal("artifact differs", update.Message);
        Assert.DoesNotContain(changes, change => change.Action is "add" or "remove");
        Assert.DoesNotContain(changes, change => change.Name == "b");
    }

    [Fact]
    public void DiffLock_UnsupportedPlatformFoldedIntoOther_ReportsAddedPackages()
    {
        var oldLock = LockV3Fixture.Parse(
            LockV3Fixture.Replace(
                WindowsSplitAB(),
                coverage: new V3.LockCoverage
                {
                    Supported = ["win-x64"],
                    Unsupported = ["osx-arm64"],
                    Other = true,
                }
            )
        );
        var newLock = WindowsSplitAB();

        var changes = LockPreview.DiffLock(oldLock, newLock);

        Assert.Contains(changes, change => change.Action == "coverage");
        Assert.Equal(
            ["a", "b"],
            changes
                .Where(change => change.Action == "add")
                .Select(change => change.Name!)
                .OrderBy(name => name, StringComparer.Ordinal)
                .ToArray()
        );
        Assert.All(
            changes.Where(change => change.Action == "add"),
            change => Assert.Equal("osx-arm64", change.Platform)
        );
        Assert.DoesNotContain(changes, change => change.Action is "update" or "remove");
    }

    [Fact]
    public void DiffLock_TargetExtension_LeavesOutsidePlatformUncoveredAndAddsNewPlatform()
    {
        var oldLock = LockV3Fixture.Parse(
            new V3.SeikoLock
            {
                Target = new V3.LockTarget { Rids = ["win-x64"] },
                Direct = ["a", "b"],
                Sei =
                [
                    LockV3Fixture.Package(
                        "a",
                        artifacts: [LockV3Fixture.Artifact("win-x64", LockV3Fixture.ShaC)]
                    ),
                    LockV3Fixture.Package(
                        "b",
                        artifacts: [LockV3Fixture.Artifact(sha: LockV3Fixture.ShaB)]
                    ),
                ],
            }
        );
        var newLock = LockV3Fixture.Parse(
            new V3.SeikoLock
            {
                Target = new V3.LockTarget { Rids = ["linux-x64", "win-x64"] },
                Direct = ["a", "b"],
                Sei =
                [
                    LockV3Fixture.Package(
                        "a",
                        artifacts:
                        [
                            LockV3Fixture.Artifact("win-x64", LockV3Fixture.ShaC),
                            LockV3Fixture.Artifact("linux-x64", LockV3Fixture.ShaD),
                        ]
                    ),
                    LockV3Fixture.Package(
                        "b",
                        artifacts: [LockV3Fixture.Artifact(sha: LockV3Fixture.ShaB)]
                    ),
                ],
            }
        );

        var changes = LockPreview.DiffLock(oldLock, newLock);

        Assert.Contains(changes, change => change.Action == "coverage");
        Assert.Equal(
            ["a", "b"],
            changes
                .Where(change => change.Action == "add")
                .Select(change => change.Name!)
                .OrderBy(name => name, StringComparer.Ordinal)
                .ToArray()
        );
        Assert.All(
            changes.Where(change => change.Action == "add"),
            change => Assert.Equal("linux-x64", change.Platform)
        );
        Assert.DoesNotContain(changes, change => change.Action is "update" or "remove");
    }

    private static V3.SeikoLock OriginPathLock(string originPath, string bVersion = "1.0.0") =>
        LockV3Fixture.Parse(
            new V3.SeikoLock
            {
                Direct = ["demo", "b"],
                Sei =
                [
                    LockV3Fixture.Package(
                        "demo",
                        source: OriginPaths.SourceId,
                        artifacts: [LockV3Fixture.Artifact(originPath: originPath)]
                    ),
                    LockV3Fixture.Package("b", bVersion),
                ],
            }
        );

    [Fact]
    public void DiffLock_OriginPathChange_ReportsPackageUpdateInsteadOfRepresentation()
    {
        var oldLock = OriginPathLock("dist/old/demo.sei");
        var newLock = OriginPathLock("dist/new/demo.sei");

        var changes = LockPreview.DiffLock(oldLock, newLock);

        var update = Assert.Single(changes);
        Assert.Equal("update", update.Action);
        Assert.Equal("demo", update.Name);
        Assert.Equal("1.0.0", update.From);
        Assert.Equal("1.0.0", update.To);
        Assert.Equal(PlatformViews.OtherLabel, update.Platform);
        Assert.Equal("origin path differs", update.Message);
        var described = Assert.Single(LockDiff.SubstantiveChanges(oldLock, newLock));
        Assert.Contains("demo differs", described, StringComparison.Ordinal);
        Assert.DoesNotContain("demo relations differ", described, StringComparison.Ordinal);
    }

    [Fact]
    public void DiffLock_OriginPathChange_IsStillReportedAlongsideOtherUpdates()
    {
        var oldLock = OriginPathLock("dist/old/demo.sei", "1.0.0");
        var newLock = OriginPathLock("dist/new/demo.sei", "2.0.0");

        var changes = LockPreview.DiffLock(oldLock, newLock);

        Assert.Equal(2, changes.Count);
        var demo = Assert.Single(changes, change => change.Name == "demo");
        Assert.Equal("update", demo.Action);
        Assert.Equal("origin path differs", demo.Message);
        var b = Assert.Single(changes, change => change.Name == "b");
        Assert.Equal("update", b.Action);
        Assert.DoesNotContain(changes, change => change.Action == "representation");
    }
}

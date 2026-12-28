using System.Text.Json.Nodes;
using Seiko.McpServer;
using Xunit;
using static Seiko.Tests.TestMcp;

namespace Seiko.Tests;

public sealed class IndexIdentitySchemaTests
{
    private static Fixture DemoFixture()
    {
        var fixture = new Fixture();
        fixture.AddSei(
            "demo",
            new VersionFixture
            {
                Version = "1.0.0",
                Artifacts = [new ArtifactFixture { Files = { ["demo.txt"] = "demo" } }],
            }
        );
        fixture.WriteConfig("win-x64", new SpecFixture("demo", "[1.0.0]"));
        return fixture;
    }

    private static void WriteRootWithoutSchemaVersion(Fixture fixture) =>
        File.WriteAllText(
            Path.Combine(fixture.SourceDirectory, "index.json"),
            """{"sei":["demo"]}"""
        );

    private static string CopyPackageToSourceRoot(Fixture fixture)
    {
        var package = Path.Combine(fixture.SourceDirectory, "sei-index.json");
        File.Copy(
            Path.Combine(fixture.SourceDirectory, "sei", "demo.json"),
            package,
            overwrite: true
        );
        return package;
    }

    private static string RemoveSchemaVersion(string path)
    {
        var node = JsonNode.Parse(File.ReadAllText(path))!.AsObject();
        node.Remove("schemaVersion");
        File.WriteAllText(path, node.ToJsonString());
        return path;
    }

    [Fact]
    public void VerifyPath_PackageFileUsesDeclaredNameForArtifacts()
    {
        using var fixture = DemoFixture();
        var package = CopyPackageToSourceRoot(fixture);

        var result = IndexVerifier.VerifyPath(package, checkArtifacts: true);

        Assert.Empty(result.Findings);
        Assert.Equal(1, result.Sei);
        Assert.Equal(1, result.CheckedArtifacts);
    }

    [Fact]
    public void VerifyPath_PackageFileReportsSelfDependencyOfDeclaredName()
    {
        using var fixture = new Fixture();
        fixture.AddSei(
            "demo",
            new VersionFixture
            {
                Version = "1.0.0",
                Dependencies = [new DepFixture("demo", "*")],
                Artifacts = [new ArtifactFixture { Files = { ["demo.txt"] = "demo" } }],
            }
        );
        fixture.WriteConfig("win-x64");
        var package = CopyPackageToSourceRoot(fixture);

        var result = IndexVerifier.VerifyPath(package);

        Assert.Contains(result.Findings, finding =>
            finding.Code == "dependency-self" && finding.Message.Contains("demo")
        );
    }

    [Fact]
    public void VerifyPath_PackageFileRejectsInvalidDeclaredName()
    {
        using var fixture = DemoFixture();
        var package = CopyPackageToSourceRoot(fixture);
        var node = JsonNode.Parse(File.ReadAllText(package))!.AsObject();
        node["name"] = "../demo";
        File.WriteAllText(package, node.ToJsonString());

        var result = IndexVerifier.VerifyPath(package);

        Assert.Contains(result.Findings, finding =>
            finding.Code == "sei-name"
            && finding.Severity == "error"
            && finding.Message.Contains("../demo")
        );
    }

    [Fact]
    public void Cli_IndexVerify_PackageFileUsesDeclaredNameAndChecksArtifact()
    {
        using var fixture = DemoFixture();
        var package = CopyPackageToSourceRoot(fixture);

        var (stdout, stderr, exitCode) = Cli.Run([
            "index",
            "verify",
            package,
            "--check-artifacts",
            "--strict",
            "--json",
            "--quiet",
        ]);

        Assert.True(exitCode == 0, $"exit {exitCode}\nstderr:\n{stderr}\nstdout:\n{stdout}");
        Assert.True(string.IsNullOrEmpty(stderr), $"stderr:\n{stderr}");
        var data = JsonNode.Parse(stdout)!["data"]!.AsObject();
        Assert.Equal(0, data["errors"]!.GetValue<int>());
        Assert.Equal(0, data["warnings"]!.GetValue<int>());
        Assert.Equal(1, data["checkedArtifacts"]!.GetValue<int>());
        Assert.Empty(data["findings"]!.AsArray());
    }

    [Fact]
    public void Mcp_IndexVerify_PackageFileUsesDeclaredNameAndChecksArtifact()
    {
        using var fixture = DemoFixture();
        var package = CopyPackageToSourceRoot(fixture);
        var mcp = new SeikoMcpServer(fixture.Root, allowMutations: false);

        var result = CallTool(
            mcp,
            "index_verify",
            new JsonObject
            {
                ["path"] = package,
                ["checkArtifacts"] = true,
                ["strict"] = true,
            }
        );

        Assert.False(result["isError"]!.GetValue<bool>());
        var data = JsonNode.Parse(ToolText(result))!.AsObject();
        Assert.False(data["failed"]!.GetValue<bool>());
        Assert.Equal(0, data["errors"]!.GetValue<int>());
        Assert.Equal(1, data["checkedArtifacts"]!.GetValue<int>());
    }

    [Fact]
    public void Cli_IndexVerify_PackageFileRejectsUnsupportedSchemaVersion()
    {
        using var fixture = DemoFixture();
        var package = CopyPackageToSourceRoot(fixture);
        var node = JsonNode.Parse(File.ReadAllText(package))!.AsObject();
        node["schemaVersion"] = 99;
        File.WriteAllText(package, node.ToJsonString());

        var (stdout, stderr, exitCode) = Cli.Run([
            "index",
            "verify",
            package,
            "--strict",
            "--json",
            "--quiet",
        ]);

        Assert.True(exitCode == 1, $"exit {exitCode}\nstderr:\n{stderr}\nstdout:\n{stdout}");
        Assert.True(string.IsNullOrEmpty(stderr), $"stderr:\n{stderr}");
        var data = JsonNode.Parse(stdout)!["data"]!.AsObject();
        Assert.Equal(1, data["errors"]!.GetValue<int>());
        Assert.Contains(data["findings"]!.AsArray(), finding =>
            finding!["code"]!.GetValue<string>() == "sei-schema"
            && finding["message"]!.GetValue<string>()
                .Contains("unsupported sei schemaVersion 99")
        );
    }

    [Fact]
    public void Mcp_IndexVerify_PackageFileRejectsMissingSchemaVersion()
    {
        using var fixture = DemoFixture();
        var package = CopyPackageToSourceRoot(fixture);
        RemoveSchemaVersion(package);
        var mcp = new SeikoMcpServer(fixture.Root, allowMutations: false);

        var result = CallTool(
            mcp,
            "index_verify",
            new JsonObject { ["path"] = package, ["strict"] = true }
        );

        Assert.False(result["isError"]!.GetValue<bool>());
        var data = JsonNode.Parse(ToolText(result))!.AsObject();
        Assert.True(data["failed"]!.GetValue<bool>());
        Assert.Contains(data["findings"]!.AsArray(), finding =>
            finding!["code"]!.GetValue<string>() == "sei-schema"
            && finding!["message"]!.GetValue<string>()
                .Contains("schemaVersion")
        );
    }

    [Fact]
    public void IndexVerifier_DirectoryRejectsSeiFileWithoutSchemaVersion()
    {
        using var fixture = DemoFixture();
        RemoveSchemaVersion(
            Path.Combine(fixture.SourceDirectory, "sei", "demo.json")
        );
        fixture.RefreshCatalog();

        var result = IndexVerifier.Verify(fixture.SourceDirectory);

        Assert.Contains(result.Findings, finding =>
            finding.Code == "sei-schema"
            && finding.Severity == "error"
            && finding.Message.Contains("schemaVersion")
        );
    }

    [Fact]
    public void Cli_IndexVerify_DirectoryRejectsRootWithoutSchemaVersion()
    {
        using var fixture = DemoFixture();
        WriteRootWithoutSchemaVersion(fixture);

        var (stdout, stderr, exitCode) = Cli.Run([
            "index",
            "verify",
            fixture.SourceDirectory,
            "--check-artifacts",
            "--strict",
            "--json",
            "--quiet",
        ]);

        Assert.True(exitCode == 1, $"exit {exitCode}\nstderr:\n{stderr}\nstdout:\n{stdout}");
        Assert.True(string.IsNullOrEmpty(stderr), $"stderr:\n{stderr}");
        var data = JsonNode.Parse(stdout)!["data"]!.AsObject();
        Assert.Contains(data["findings"]!.AsArray(), finding =>
            finding!["code"]!.GetValue<string>() == "index-schema"
            && finding!["message"]!.GetValue<string>()
                .Contains("index has no integer schemaVersion")
        );
    }

    [Fact]
    public void SourceStatus_LocalAndHttpRejectRootWithoutSchemaVersion()
    {
        using var fixture = DemoFixture();
        WriteRootWithoutSchemaVersion(fixture);
        var client = new SeikoClient();
        var local = Assert.Single(
            client.SourceStatus(fixture.Root, storeRoot: fixture.StoreDirectory)
        );

        using var server = new TestHttpServer(fixture.SourceDirectory);
        var config = Path.Combine(fixture.Root, "seiko.conf");
        var localIndex = Path.Combine(fixture.SourceDirectory, "index.json")
            .Replace('\\', '/');
        File.WriteAllText(
            config,
            File.ReadAllText(config).Replace(localIndex, server.BaseUrl + "index.json")
        );
        var http = Assert.Single(
            client.SourceStatus(fixture.Root, storeRoot: fixture.StoreDirectory)
        );

        Assert.False(local.Reachable);
        Assert.False(http.Reachable);
        Assert.Contains(local.Problems, problem =>
            problem.Contains("index has no integer schemaVersion")
        );
        Assert.Contains(http.Problems, problem =>
            problem.Contains("index has no integer schemaVersion")
        );
    }

    [Fact]
    public void Cli_SourceStatus_RejectsLocalRootWithoutSchemaVersion()
    {
        using var fixture = DemoFixture();
        WriteRootWithoutSchemaVersion(fixture);

        var (stdout, stderr, exitCode) = Cli.Run(
            ["source", "status", "--root", fixture.Root, "--json", "--quiet"],
            new Dictionary<string, string> { ["SEIKO_STORE"] = fixture.StoreDirectory }
        );

        Assert.True(exitCode == 1, $"exit {exitCode}\nstderr:\n{stderr}\nstdout:\n{stdout}");
        Assert.True(string.IsNullOrEmpty(stderr), $"stderr:\n{stderr}");
        var row = JsonNode.Parse(stdout)!["data"]!.AsArray()[0]!.AsObject();
        Assert.False(row["reachable"]!.GetValue<bool>());
        Assert.Contains(row["problems"]!.AsArray(), problem =>
            problem!.GetValue<string>().Contains("index has no integer schemaVersion")
        );
    }

    [Fact]
    public void Sync_LocalSourceRejectsRootWithoutSchemaVersion()
    {
        using var fixture = DemoFixture();
        WriteRootWithoutSchemaVersion(fixture);

        var error = Assert.Throws<SeikoException>(() =>
            new SeikoClient().Sync(fixture.Root, fixture.StoreDirectory)
        );

        Assert.Equal("source", error.Code);
        Assert.Contains("index has no integer schemaVersion", error.Message);
    }

    [Fact]
    public void Sync_LocalSourceRejectsSeiFileWithoutSchemaVersion()
    {
        using var fixture = DemoFixture();
        RemoveSchemaVersion(
            Path.Combine(fixture.SourceDirectory, "sei", "demo.json")
        );
        fixture.RefreshCatalog();

        var error = Assert.Throws<SeikoException>(() =>
            new SeikoClient().Sync(fixture.Root, fixture.StoreDirectory)
        );

        Assert.Equal("source", error.Code);
        Assert.Contains("invalid sei index for demo", error.Message);
        Assert.Contains("schemaVersion", error.Message);
    }

    [Fact]
    public void Sync_HttpSourceRejectsSeiFileWithoutSchemaVersion()
    {
        using var fixture = new Fixture();
        fixture.AddSei(
            "demo",
            new VersionFixture
            {
                Version = "1.0.0",
                Artifacts = [new ArtifactFixture { Files = { ["demo.txt"] = "demo" } }],
            }
        );
        using var server = new TestHttpServer(fixture.SourceDirectory);
        fixture.WriteHttpConfig(
            server.BaseUrl,
            "win-x64",
            new SpecFixture("demo", "[1.0.0]")
        );
        RemoveSchemaVersion(
            Path.Combine(fixture.SourceDirectory, "sei", "demo.json")
        );
        fixture.RefreshCatalog();

        var error = Assert.Throws<SeikoException>(() =>
            new SeikoClient().Sync(fixture.Root, fixture.StoreDirectory)
        );

        Assert.Equal("source", error.Code);
        Assert.Contains("invalid sei index for demo", error.Message);
        Assert.Contains("schemaVersion", error.Message);
    }
}

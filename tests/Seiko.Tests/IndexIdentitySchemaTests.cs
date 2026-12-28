using System.Text.Json.Nodes;
using Seiko.McpServer;
using Xunit;
using static Seiko.Tests.TestMcp;

namespace Seiko.Tests;

public sealed class IndexIdentitySchemaTests
{
    private static void AddPackage(Fixture fixture, string name) =>
        fixture.AddSei(
            name,
            new VersionFixture
            {
                Version = "1.0.0",
                Artifacts = [new ArtifactFixture { Files = { [name + ".txt"] = name } }],
            }
        );

    private static Fixture DemoFixture()
    {
        var fixture = new Fixture();
        AddPackage(fixture, "demo");
        fixture.WriteConfig("win-x64", new SpecFixture("demo", "[1.0.0]"));
        return fixture;
    }

    private static Fixture MixedSchemaFixture()
    {
        var fixture = new Fixture();
        foreach (var name in new[] { "demo", "noschema", "future" })
        {
            AddPackage(fixture, name);
        }

        fixture.WriteConfig("win-x64");
        RemoveSchemaVersion(Path.Combine(fixture.SourceDirectory, "sei", "noschema.json"));
        SetSchemaVersion(Path.Combine(fixture.SourceDirectory, "sei", "future.json"), 99);
        return fixture;
    }

    private static void SetSchemaVersion(string path, int version)
    {
        var node = JsonNode.Parse(File.ReadAllText(path))!.AsObject();
        node["schemaVersion"] = version;
        File.WriteAllText(path, node.ToJsonString());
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

    [Fact]
    public void CatalogFile_Load_SkipsSeiWithoutCurrentSchemaVersion()
    {
        using var fixture = MixedSchemaFixture();

        var loaded = CatalogFile.Load(fixture.SourceDirectory).ToList();

        Assert.Equal(["demo"], loaded.Select(sei => sei.Name).ToList());
    }

    [Fact]
    public void CatalogFile_Load_SkipsSeiWhoseDeclaredNameDoesNotMatchFileName()
    {
        using var fixture = DemoFixture();
        var original = Path.Combine(fixture.SourceDirectory, "sei", "demo.json");
        File.Copy(
            original,
            Path.Combine(fixture.SourceDirectory, "sei", "alias.json")
        );
        var bad = JsonNode.Parse(File.ReadAllText(original))!.AsObject();
        bad["name"] = "../bad";
        File.WriteAllText(
            Path.Combine(fixture.SourceDirectory, "sei", "bad.json"),
            bad.ToJsonString()
        );

        var loaded = CatalogFile.Load(fixture.SourceDirectory).ToList();

        var sei = Assert.Single(loaded);
        Assert.Equal("demo", sei.Name);
    }

    [Fact]
    public void Cli_IndexCatalog_ExcludesSeiWithoutCurrentSchemaVersion()
    {
        using var fixture = MixedSchemaFixture();

        var (stdout, stderr, exitCode) = Cli.Run([
            "index",
            "catalog",
            fixture.SourceDirectory,
            "--json",
            "--quiet",
        ]);

        Assert.True(exitCode == 0, $"exit {exitCode}\nstderr:\n{stderr}\nstdout:\n{stdout}");
        Assert.True(string.IsNullOrEmpty(stderr), $"stderr:\n{stderr}");
        var data = JsonNode.Parse(stdout)!["data"]!.AsObject();
        Assert.Equal(1, data["sei"]!.GetValue<int>());
        Assert.True(data["wrote"]!.GetValue<bool>());
        AssertCatalogOnlyContainsDemo(fixture);

        var (checkOut, checkErr, checkCode) = Cli.Run([
            "index",
            "catalog",
            fixture.SourceDirectory,
            "--check",
            "--json",
            "--quiet",
        ]);

        Assert.True(checkCode == 0, $"exit {checkCode}\nstderr:\n{checkErr}\nstdout:\n{checkOut}");
        Assert.True(string.IsNullOrEmpty(checkErr), $"stderr:\n{checkErr}");
        var checkData = JsonNode.Parse(checkOut)!["data"]!.AsObject();
        Assert.False(checkData["stale"]!.GetValue<bool>());
        Assert.False(checkData["wrote"]!.GetValue<bool>());
    }

    [Fact]
    public void Mcp_IndexCatalog_ExcludesSeiWithoutCurrentSchemaVersion()
    {
        using var fixture = MixedSchemaFixture();
        var mcp = new SeikoMcpServer(
            fixture.SourceDirectory,
            allowMutations: true,
            allowedRoots: [fixture.SourceDirectory]
        );

        var result = CallTool(
            mcp,
            "index_catalog",
            new JsonObject { ["path"] = fixture.SourceDirectory }
        );

        Assert.False(result["isError"]!.GetValue<bool>());
        var data = JsonNode.Parse(ToolText(result))!.AsObject();
        Assert.Equal(1, data["sei"]!.GetValue<int>());
        Assert.True(data["wrote"]!.GetValue<bool>());
        AssertCatalogOnlyContainsDemo(fixture);

        var checkResult = CallTool(
            mcp,
            "index_catalog",
            new JsonObject { ["path"] = fixture.SourceDirectory, ["check"] = true }
        );

        Assert.False(checkResult["isError"]!.GetValue<bool>());
        var checkData = JsonNode.Parse(ToolText(checkResult))!.AsObject();
        Assert.False(checkData["stale"]!.GetValue<bool>());
        Assert.False(checkData["wrote"]!.GetValue<bool>());
    }

    [Fact]
    public void IndexVerifier_CatalogConsistencyExcludesSeiWithoutCurrentSchemaVersion()
    {
        using var fixture = MixedSchemaFixture();

        var result = IndexVerifier.Verify(fixture.SourceDirectory);

        Assert.Equal(2, result.Findings.Count(finding => finding.Code == "sei-schema"));
        Assert.Contains(result.Findings, finding => finding.Code == "catalog-stale");

        CatalogFile.Write(
            Path.Combine(fixture.SourceDirectory, CatalogFile.FileName),
            CatalogFile.Build(CatalogFile.Load(fixture.SourceDirectory))
        );
        var regenerated = IndexVerifier.Verify(fixture.SourceDirectory);

        Assert.DoesNotContain(regenerated.Findings, finding => finding.Code == "catalog-stale");
        Assert.Equal(2, regenerated.Findings.Count(finding => finding.Code == "sei-schema"));
    }

    [Fact]
    public void CatalogFile_TryRead_RequiresExplicitCurrentSchemaVersion()
    {
        using var fixture = DemoFixture();
        var path = Path.Combine(fixture.SourceDirectory, CatalogFile.FileName);
        var node = JsonNode.Parse(File.ReadAllText(path))!.AsObject();

        node.Remove("schemaVersion");
        File.WriteAllText(path, node.ToJsonString());
        Assert.Null(CatalogFile.TryRead(path));

        node["schemaVersion"] = 99;
        File.WriteAllText(path, node.ToJsonString());
        Assert.Null(CatalogFile.TryRead(path));

        node["schemaVersion"] = SeiCatalog.CurrentSchemaVersion;
        File.WriteAllText(path, node.ToJsonString());
        Assert.NotNull(CatalogFile.TryRead(path));
    }

    [Fact]
    public void Search_LocalCatalogWithoutSchemaVersionFallsBackToPerName()
    {
        using var fixture = DemoFixture();
        WriteCatalogWithoutSchemaVersion(fixture.SourceDirectory);
        var client = new SeikoClient();

        Assert.Empty(
            client.Search(
                fixture.Root,
                "catalog-only-description",
                storeRoot: fixture.StoreDirectory
            )
        );
        Assert.Single(
            client.Search(fixture.Root, "demo", storeRoot: fixture.StoreDirectory)
        );
    }

    [Fact]
    public void Search_HttpCatalogWithoutSchemaVersionFallsBackToPerName()
    {
        using var fixture = new Fixture();
        AddPackage(fixture, "demo");
        using var server = new TestHttpServer(fixture.SourceDirectory);
        fixture.WriteHttpConfig(server.BaseUrl, "win-x64");
        WriteCatalogWithoutSchemaVersion(fixture.SourceDirectory);
        var client = new SeikoClient();

        Assert.Empty(
            client.Search(
                fixture.Root,
                "catalog-only-description",
                storeRoot: fixture.StoreDirectory
            )
        );
        Assert.Contains(server.Requests, request => request.Path == "/sei/demo.json");
        Assert.Single(
            client.Search(fixture.Root, "demo", storeRoot: fixture.StoreDirectory)
        );
    }

    [Fact]
    public void HttpSource_OfflineCachedRootWithoutSchemaVersionIsRejected()
    {
        using var fixture = new Fixture();
        var index = new Uri("https://example.invalid/index.json");
        var cachePath = MetadataCache.PathFor(fixture.StoreDirectory, index.AbsoluteUri);
        Directory.CreateDirectory(Path.GetDirectoryName(cachePath)!);
        File.WriteAllText(cachePath, """{"sei":["demo"]}""");

        using var session = new DownloadSession(1, CancellationToken.None);
        var error = Assert.Throws<SeikoException>(() =>
            new HttpSource(
                new SourceConfig { Id = "demo", Index = index.AbsoluteUri },
                proxy: null,
                session,
                metadataRoot: fixture.StoreDirectory,
                offline: true
            )
        );

        Assert.Equal("source", error.Code);
        Assert.Contains("index has no integer schemaVersion", error.Message);
    }

    private static void AssertCatalogOnlyContainsDemo(Fixture fixture)
    {
        var node = JsonNode.Parse(
            File.ReadAllText(Path.Combine(fixture.SourceDirectory, CatalogFile.FileName))
        )!.AsObject();
        Assert.Equal(SeiCatalog.CurrentSchemaVersion, node["schemaVersion"]!.GetValue<int>());
        var names = node["sei"]!.AsArray()
            .Select(entry => entry!["name"]!.GetValue<string>())
            .ToList();
        Assert.Equal(["demo"], names);
    }

    private static void WriteCatalogWithoutSchemaVersion(string directory)
    {
        var path = Path.Combine(directory, CatalogFile.FileName);
        var node = JsonNode.Parse(File.ReadAllText(path))!.AsObject();
        node["sei"]!.AsArray()[0]!["description"] = "catalog-only-description";
        node.Remove("schemaVersion");
        File.WriteAllText(path, node.ToJsonString());
    }
}

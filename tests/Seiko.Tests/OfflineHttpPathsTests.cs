using System.Security.Cryptography;
using System.Text.Json;
using System.Text.Json.Nodes;
using Seiko.McpServer;
using Xunit;
using static Seiko.Tests.TestMcp;

namespace Seiko.Tests;

public sealed class OfflineHttpPathsTests
{
    [Fact]
    public void Rollback_OfflineMissingArtifactReportsGapWithoutHttp()
    {
        using var harness = new HttpRollbackHarness();
        harness.RemoveVersionOneArtifact();
        var requestsBefore = harness.RequestCount;

        var error = Assert.Throws<SeikoException>(() =>
            harness.Client.Rollback(
                harness.Fixture.Root,
                harness.Fixture.StoreDirectory,
                toGeneration: 1,
                offline: true
            )
        );

        Assert.Equal("source", error.Code);
        Assert.Contains("offline", error.Message, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("missing cached artifacts", error.Message);
        Assert.Contains("hello 1.0.0", error.Message);
        Assert.Equal(requestsBefore, harness.RequestCount);
        Assert.Equal("v2", File.ReadAllText(Path.Combine(harness.Fixture.Root, "hello.txt")));
        Assert.Equal("2.0.0", harness.Client.ReadLock(harness.Fixture.Root)!.Sei.Single().Version);
    }

    [Fact]
    public void Rollback_OfflineCorruptArtifactCacheReportsGapWithoutHttp()
    {
        using var harness = new HttpRollbackHarness();
        harness.RemoveVersionOneStoreMetadata();
        var requestsBefore = harness.RequestCount;

        var error = Assert.Throws<SeikoException>(() =>
            harness.Client.Rollback(
                harness.Fixture.Root,
                harness.Fixture.StoreDirectory,
                toGeneration: 1,
                offline: true
            )
        );

        Assert.Equal("source", error.Code);
        Assert.Contains("offline", error.Message, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("missing cached artifacts", error.Message);
        Assert.Contains("hello 1.0.0", error.Message);
        Assert.Equal(requestsBefore, harness.RequestCount);
        Assert.Equal("v2", File.ReadAllText(Path.Combine(harness.Fixture.Root, "hello.txt")));
    }

    [Fact]
    public void Rollback_OfflineMissingMetadataReportsGapWithoutHttp()
    {
        using var harness = new HttpRollbackHarness();
        harness.RemoveVersionOneArtifact();
        harness.RemoveMetadataCache();
        var requestsBefore = harness.RequestCount;

        var error = Assert.Throws<SeikoException>(() =>
            harness.Client.Rollback(
                harness.Fixture.Root,
                harness.Fixture.StoreDirectory,
                toGeneration: 1,
                offline: true
            )
        );

        Assert.Equal("source", error.Code);
        Assert.Contains("offline", error.Message, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("metadata", error.Message);
        Assert.Equal(requestsBefore, harness.RequestCount);
        Assert.Equal("v2", File.ReadAllText(Path.Combine(harness.Fixture.Root, "hello.txt")));
    }

    [Fact]
    public void Rollback_OfflineWarmArtifactCacheStillSucceedsWithoutHttp()
    {
        using var harness = new HttpRollbackHarness();
        var requestsBefore = harness.RequestCount;

        var result = harness.Client.Rollback(
            harness.Fixture.Root,
            harness.Fixture.StoreDirectory,
            toGeneration: 1,
            offline: true
        );

        Assert.Equal(1, result.Generation);
        Assert.Equal("v1", File.ReadAllText(Path.Combine(harness.Fixture.Root, "hello.txt")));
        Assert.Equal(requestsBefore, harness.RequestCount);
    }

    [Fact]
    public void Rollback_OfflineWarmArtifactCacheSucceedsWithoutMetadataCache()
    {
        using var harness = new HttpRollbackHarness();
        harness.RemoveMetadataCache();
        var requestsBefore = harness.RequestCount;

        var result = harness.Client.Rollback(
            harness.Fixture.Root,
            harness.Fixture.StoreDirectory,
            toGeneration: 1,
            offline: true
        );

        Assert.Equal(1, result.Generation);
        Assert.Equal("v1", File.ReadAllText(Path.Combine(harness.Fixture.Root, "hello.txt")));
        Assert.Equal(requestsBefore, harness.RequestCount);
    }

    [Fact]
    public void Rollback_OfflineMissingArtifactThroughMirrorReportsGapWithoutHttp()
    {
        using var fixture = new Fixture();
        fixture.AddSei(
            "hello",
            new VersionFixture
            {
                Version = "1.0.0",
                Artifacts = [new ArtifactFixture { Files = { ["hello.txt"] = "v1" } }],
            },
            new VersionFixture
            {
                Version = "2.0.0",
                Artifacts = [new ArtifactFixture { Files = { ["hello.txt"] = "v2" } }],
            }
        );
        fixture.WriteConfig("win-x64", new SpecFixture("hello", "[1.0.0]"));
        using var server = new TestHttpServer(fixture.SourceDirectory);
        CopyIndexToMirror(fixture.SourceDirectory);
        var primary = server.BaseUrl + "missing/index.json";
        var mirror = server.BaseUrl + "mirror/index.json";
        var source = Fixture.SourceBlock("http", primary, mirrors: [mirror]);
        fixture.WriteSourcesConfig(
            [source],
            "win-x64",
            new SpecFixture("hello", "[1.0.0]")
        );
        var client = new SeikoClient();
        client.Sync(fixture.Root, fixture.StoreDirectory);
        fixture.WriteSourcesConfig(
            [source],
            "win-x64",
            new SpecFixture("hello", "[2.0.0]")
        );
        client.Sync(fixture.Root, fixture.StoreDirectory);
        var versionOneLock = LockFile.Read(
            Path.Combine(fixture.Root, ".seiko", "generations", "1", "lock.json")
        )!;
        Directory.Delete(
            Path.Combine(fixture.StoreDirectory, versionOneLock.Sei.Single().Artifact.Sha256),
            recursive: true
        );
        var requestsBefore = server.Requests.Count;

        var error = Assert.Throws<SeikoException>(() =>
            client.Rollback(
                fixture.Root,
                fixture.StoreDirectory,
                toGeneration: 1,
                offline: true
            )
        );

        Assert.Equal("source", error.Code);
        Assert.Contains("missing cached artifacts", error.Message);
        Assert.Contains("hello 1.0.0", error.Message);
        Assert.Equal(requestsBefore, server.Requests.Count);
        Assert.Equal("v2", File.ReadAllText(Path.Combine(fixture.Root, "hello.txt")));
    }

    [Fact]
    public void Rollback_OnlineMissingArtifactStillDownloadsFromHttp()
    {
        using var harness = new HttpRollbackHarness();
        harness.RemoveVersionOneArtifact();
        var requestsBefore = harness.RequestCount;

        var result = harness.Client.Rollback(
            harness.Fixture.Root,
            harness.Fixture.StoreDirectory,
            toGeneration: 1
        );

        Assert.Equal(1, result.Generation);
        Assert.Equal("v1", File.ReadAllText(Path.Combine(harness.Fixture.Root, "hello.txt")));
        Assert.Contains(
            harness.Requests.Skip(requestsBefore),
            request =>
                request.Method == "GET"
                && request.Path.Contains("artifacts/", StringComparison.Ordinal)
        );
    }

    [Fact]
    public void CliRollback_OfflineMissingArtifactReportsGapWithoutHttp()
    {
        using var harness = new HttpRollbackHarness();
        harness.RemoveVersionOneArtifact();
        var requestsBefore = harness.RequestCount;

        var (stdout, stderr, exitCode) = Cli.Run([
            "rollback",
            "--root",
            harness.Fixture.Root,
            "--store",
            harness.Fixture.StoreDirectory,
            "--to",
            "1",
            "--offline",
            "--json",
            "--quiet",
        ]);

        Assert.True(exitCode == 1, $"exit {exitCode}\nstderr:\n{stderr}\nstdout:\n{stdout}");
        var envelope = JsonNode.Parse(stdout)!.AsObject();
        var error = envelope["error"]!.AsObject();
        Assert.Equal("source", error["code"]!.GetValue<string>());
        Assert.Contains("offline", error["message"]!.GetValue<string>(), StringComparison.OrdinalIgnoreCase);
        Assert.Contains("missing cached artifacts", error["message"]!.GetValue<string>());
        Assert.True(string.IsNullOrEmpty(stderr));
        Assert.Equal(requestsBefore, harness.RequestCount);
        Assert.Equal("v2", File.ReadAllText(Path.Combine(harness.Fixture.Root, "hello.txt")));
        Assert.Equal("2.0.0", harness.Client.ReadLock(harness.Fixture.Root)!.Sei.Single().Version);
    }

    [Fact]
    public void CliRollback_OfflineDryRunReportsMissingStoreWithoutWritesOrHttp()
    {
        using var harness = new HttpRollbackHarness();
        harness.RemoveVersionOneArtifact();
        var requestsBefore = harness.RequestCount;
        var treeBefore = TreeSignature(harness.Fixture.Root);

        var (stdout, stderr, exitCode) = Cli.Run([
            "rollback",
            "--root",
            harness.Fixture.Root,
            "--store",
            harness.Fixture.StoreDirectory,
            "--to",
            "1",
            "--offline",
            "--dry-run",
            "--json",
            "--quiet",
        ]);

        Assert.True(exitCode == 0, $"exit {exitCode}\nstderr:\n{stderr}\nstdout:\n{stdout}");
        Assert.True(
            string.IsNullOrEmpty(stderr),
            $"stderr:\n{stderr}\nstdout:\n{stdout}"
        );
        var data = JsonNode.Parse(stdout)!["data"]!.AsObject();
        Assert.Contains(
            data["missingStore"]!.AsArray(),
            value => value!.GetValue<string>() == "hello.txt"
        );
        Assert.Equal(requestsBefore, harness.RequestCount);
        Assert.Equal(treeBefore, TreeSignature(harness.Fixture.Root));
    }

    [Fact]
    public void PreviewRollback_OfflineReportsMissingStoreWithoutWritesOrHttp()
    {
        using var harness = new HttpRollbackHarness();
        harness.RemoveVersionOneArtifact();
        var requestsBefore = harness.RequestCount;
        var treeBefore = TreeSignature(harness.Fixture.Root);

        var preview = harness.Client.PreviewRollback(
            harness.Fixture.Root,
            toGeneration: 1,
            storeRoot: harness.Fixture.StoreDirectory,
            offline: true
        );

        Assert.Contains("hello.txt", preview.MissingStore);
        Assert.Equal(requestsBefore, harness.RequestCount);
        Assert.Equal(treeBefore, TreeSignature(harness.Fixture.Root));
    }

    [Fact]
    public void CliRollback_OfflineWarmArtifactCacheStillSucceedsWithoutHttp()
    {
        using var harness = new HttpRollbackHarness();
        var requestsBefore = harness.RequestCount;

        var (stdout, stderr, exitCode) = Cli.Run([
            "rollback",
            "--root",
            harness.Fixture.Root,
            "--store",
            harness.Fixture.StoreDirectory,
            "--to",
            "1",
            "--offline",
            "--json",
            "--quiet",
        ]);

        Assert.True(exitCode == 0, $"exit {exitCode}\nstderr:\n{stderr}\nstdout:\n{stdout}");
        Assert.True(string.IsNullOrEmpty(stderr), $"stderr:\n{stderr}\nstdout:\n{stdout}");
        var data = JsonNode.Parse(stdout)!["data"]!.AsObject();
        Assert.Equal(1, data["generation"]!.GetValue<int>());
        Assert.Equal("v1", File.ReadAllText(Path.Combine(harness.Fixture.Root, "hello.txt")));
        Assert.Equal(requestsBefore, harness.RequestCount);
    }

    [Fact]
    public void McpRollback_OfflineWarmArtifactCacheStillSucceedsWithoutHttp()
    {
        using var harness = new HttpRollbackHarness();
        var requestsBefore = harness.RequestCount;
        var server = new SeikoMcpServer(harness.Fixture.Root, allowMutations: true);

        var result = CallTool(
            server,
            "rollback",
            new JsonObject
            {
                ["root"] = harness.Fixture.Root,
                ["store"] = harness.Fixture.StoreDirectory,
                ["to"] = 1,
                ["offline"] = true,
            }
        );

        Assert.False(result["isError"]!.GetValue<bool>(), ToolText(result));
        var data = JsonNode.Parse(ToolText(result))!.AsObject();
        Assert.Equal(1, data["generation"]!.GetValue<int>());
        Assert.Equal("v1", File.ReadAllText(Path.Combine(harness.Fixture.Root, "hello.txt")));
        Assert.Equal(requestsBefore, harness.RequestCount);
    }

    [Fact]
    public void McpRollback_OfflineMissingArtifactReportsGapWithoutHttp()
    {
        using var harness = new HttpRollbackHarness();
        harness.RemoveVersionOneArtifact();
        var requestsBefore = harness.RequestCount;
        var server = new SeikoMcpServer(harness.Fixture.Root, allowMutations: true);

        var result = CallTool(
            server,
            "rollback",
            new JsonObject
            {
                ["root"] = harness.Fixture.Root,
                ["store"] = harness.Fixture.StoreDirectory,
                ["to"] = 1,
                ["offline"] = true,
            }
        );

        Assert.True(result["isError"]!.GetValue<bool>());
        Assert.Contains("offline", ToolText(result), StringComparison.OrdinalIgnoreCase);
        Assert.Contains("missing cached artifacts", ToolText(result));
        Assert.Equal(requestsBefore, harness.RequestCount);
        Assert.Equal("v2", File.ReadAllText(Path.Combine(harness.Fixture.Root, "hello.txt")));
        Assert.Equal("2.0.0", harness.Client.ReadLock(harness.Fixture.Root)!.Sei.Single().Version);
    }

    [Fact]
    public void McpRollback_OfflineDryRunReportsMissingStoreWithoutWritesOrHttp()
    {
        using var harness = new HttpRollbackHarness();
        harness.RemoveVersionOneArtifact();
        var requestsBefore = harness.RequestCount;
        var treeBefore = TreeSignature(harness.Fixture.Root);
        var server = new SeikoMcpServer(harness.Fixture.Root, allowMutations: true);

        var result = CallTool(
            server,
            "rollback",
            new JsonObject
            {
                ["root"] = harness.Fixture.Root,
                ["store"] = harness.Fixture.StoreDirectory,
                ["to"] = 1,
                ["offline"] = true,
                ["dryRun"] = true,
            }
        );

        Assert.False(result["isError"]!.GetValue<bool>(), ToolText(result));
        var data = JsonNode.Parse(ToolText(result))!.AsObject();
        Assert.Contains(
            data["missingStore"]!.AsArray(),
            value => value!.GetValue<string>() == "hello.txt"
        );
        Assert.Equal(requestsBefore, harness.RequestCount);
        Assert.Equal(treeBefore, TreeSignature(harness.Fixture.Root));
    }

    [Fact]
    public async Task HttpSource_OfflineDownloadFailsClosedWithoutHttp()
    {
        using var fixture = new Fixture();
        await File.WriteAllTextAsync(
            Path.Combine(fixture.SourceDirectory, "index.json"),
            """{"schemaVersion":2,"generatedBy":"test","sei":[]}"""
        );
        using var server = new TestHttpServer(fixture.SourceDirectory);
        using var session = new DownloadSession(4, CancellationToken.None);
        using var source = new HttpSource(
            new SourceConfig { Id = "test", Index = server.BaseUrl + "index.json" },
            proxy: null,
            session,
            metadataRoot: fixture.StoreDirectory,
            offline: true
        );
        var downloadDirectory = Path.Combine(fixture.Root, "download");
        Directory.CreateDirectory(downloadDirectory);

        var error = await Assert.ThrowsAsync<SeikoException>(() =>
            source.DownloadAsync(
                "hello",
                new ArtifactLocation
                {
                    Url = "artifacts/blob.bin",
                    Sha256 = new string('a', 64),
                    Size = 1,
                },
                downloadDirectory,
                session,
                CancellationToken.None
            )
        );

        Assert.Equal("source", error.Code);
        Assert.Contains("offline", error.Message, StringComparison.OrdinalIgnoreCase);
        Assert.Empty(server.Requests);
    }

    [Fact]
    public void CliIndexVerify_OfflineCheckArtifactsReportsGapWithoutHttp()
    {
        using var fixture = new Fixture();
        fixture.AddSei(
            "hello",
            new VersionFixture
            {
                Version = "1.0.0",
                Artifacts = [new ArtifactFixture { Files = { ["hello.txt"] = "hello" } }],
            }
        );
        fixture.WriteConfig("win-x64");
        using var server = PointArtifactAtLoopback(fixture);
        var requestsBefore = server.Requests.Count;

        var (stdout, stderr, exitCode) = Cli.Run([
            "index",
            "verify",
            fixture.SourceDirectory,
            "--offline",
            "--strict",
            "--check-artifacts",
            "--json",
            "--quiet",
        ]);

        Assert.True(exitCode == 1, $"exit {exitCode}\nstderr:\n{stderr}\nstdout:\n{stdout}");
        Assert.True(string.IsNullOrEmpty(stderr));
        var data = JsonNode.Parse(stdout)!["data"]!.AsObject();
        Assert.Equal(0, data["checkedArtifacts"]!.GetValue<int>());
        Assert.True(data["errors"]!.GetValue<int>() > 0);
        Assert.Contains(
            data["findings"]!.AsArray(),
            finding =>
                finding!["severity"]!.GetValue<string>() == "error"
                && finding["code"]!.GetValue<string>() == "artifact-offline"
                && finding["message"]!.GetValue<string>()
                    .Contains("offline", StringComparison.OrdinalIgnoreCase)
        );
        Assert.Equal(requestsBefore, server.Requests.Count);
    }

    [Fact]
    public void McpIndexVerify_OfflineCheckArtifactsReportsGapWithoutHttp()
    {
        using var fixture = new Fixture();
        fixture.AddSei(
            "hello",
            new VersionFixture
            {
                Version = "1.0.0",
                Artifacts = [new ArtifactFixture { Files = { ["hello.txt"] = "hello" } }],
            }
        );
        fixture.WriteConfig("win-x64");
        using var server = PointArtifactAtLoopback(fixture);
        var requestsBefore = server.Requests.Count;
        var mcp = new SeikoMcpServer(fixture.Root, allowMutations: false);

        var result = CallTool(
            mcp,
            "index_verify",
            new JsonObject
            {
                ["path"] = fixture.SourceDirectory,
                ["checkArtifacts"] = true,
                ["offline"] = true,
                ["strict"] = true,
            }
        );

        Assert.False(result["isError"]!.GetValue<bool>());
        var data = JsonNode.Parse(ToolText(result))!.AsObject();
        Assert.Equal(0, data["checkedArtifacts"]!.GetValue<int>());
        Assert.True(data["failed"]!.GetValue<bool>());
        Assert.Contains(
            data["findings"]!.AsArray(),
            finding =>
                finding!["severity"]!.GetValue<string>() == "error"
                && finding["code"]!.GetValue<string>() == "artifact-offline"
        );
        Assert.Equal(requestsBefore, server.Requests.Count);
    }

    [Fact]
    public void CliIndexVerify_OnlineCheckArtifactsStillDownloadsFromHttp()
    {
        using var fixture = new Fixture();
        fixture.AddSei(
            "hello",
            new VersionFixture
            {
                Version = "1.0.0",
                Artifacts = [new ArtifactFixture { Files = { ["hello.txt"] = "hello" } }],
            }
        );
        fixture.WriteConfig("win-x64");
        using var server = PointArtifactAtLoopback(fixture);
        var requestsBefore = server.Requests.Count;

        var (stdout, stderr, exitCode) = Cli.Run([
            "index",
            "verify",
            fixture.SourceDirectory,
            "--strict",
            "--check-artifacts",
            "--json",
            "--quiet",
        ]);

        Assert.True(exitCode == 0, $"exit {exitCode}\nstderr:\n{stderr}\nstdout:\n{stdout}");
        Assert.True(
            string.IsNullOrEmpty(stderr),
            $"stderr:\n{stderr}\nstdout:\n{stdout}"
        );
        var data = JsonNode.Parse(stdout)!["data"]!.AsObject();
        Assert.Equal(1, data["checkedArtifacts"]!.GetValue<int>());
        Assert.Equal(0, data["errors"]!.GetValue<int>());
        Assert.Contains(
            server.Requests.Skip(requestsBefore),
            request =>
                request.Method == "GET"
                && request.Path.Contains("artifacts/", StringComparison.Ordinal)
        );
    }

    [Fact]
    public void CliIndexVerify_OfflineCheckArtifactsStillValidatesLocalArtifacts()
    {
        using var fixture = new Fixture();
        fixture.AddSei(
            "hello",
            new VersionFixture
            {
                Version = "1.0.0",
                Artifacts = [new ArtifactFixture { Files = { ["hello.txt"] = "hello" } }],
            }
        );
        fixture.WriteConfig("win-x64");

        var (stdout, stderr, exitCode) = Cli.Run([
            "index",
            "verify",
            fixture.SourceDirectory,
            "--offline",
            "--strict",
            "--check-artifacts",
            "--json",
            "--quiet",
        ]);

        Assert.True(exitCode == 0, $"exit {exitCode}\nstderr:\n{stderr}\nstdout:\n{stdout}");
        Assert.True(
            string.IsNullOrEmpty(stderr),
            $"stderr:\n{stderr}\nstdout:\n{stdout}"
        );
        var data = JsonNode.Parse(stdout)!["data"]!.AsObject();
        Assert.Equal(1, data["checkedArtifacts"]!.GetValue<int>());
        Assert.Equal(0, data["errors"]!.GetValue<int>());
    }

    [Fact]
    public void IndexVerifier_OfflineCheckArtifactsReportsRemoteGapWithoutHttp()
    {
        using var fixture = new Fixture();
        fixture.AddSei(
            "hello",
            new VersionFixture
            {
                Version = "1.0.0",
                Artifacts = [new ArtifactFixture { Files = { ["hello.txt"] = "hello" } }],
            }
        );
        fixture.WriteConfig("win-x64");
        using var server = PointArtifactAtLoopback(fixture);
        var requestsBefore = server.Requests.Count;

        var result = IndexVerifier.Verify(
            fixture.SourceDirectory,
            checkArtifacts: true,
            offline: true
        );

        var finding = Assert.Single(result.Findings);
        Assert.Equal("error", finding.Severity);
        Assert.Equal("artifact-offline", finding.Code);
        Assert.Contains("offline", finding.Message, StringComparison.OrdinalIgnoreCase);
        Assert.Equal(0, result.CheckedArtifacts);
        Assert.Equal(requestsBefore, server.Requests.Count);
    }

    [Fact]
    public void IndexVerifier_OfflineVerifyPathPackageFileReportsRemoteGapWithoutHttp()
    {
        using var fixture = new Fixture();
        fixture.AddSei(
            "hello",
            new VersionFixture
            {
                Version = "1.0.0",
                Artifacts = [new ArtifactFixture { Files = { ["hello.txt"] = "hello" } }],
            }
        );
        fixture.WriteConfig("win-x64");
        using var server = PointArtifactAtLoopback(fixture);
        var packagePath = Path.Combine(fixture.Root, "sei-index.json");
        File.Copy(
            Path.Combine(fixture.SourceDirectory, "sei", "hello.json"),
            packagePath
        );
        var requestsBefore = server.Requests.Count;

        var result = IndexVerifier.VerifyPath(
            packagePath,
            checkArtifacts: true,
            offline: true
        );

        var finding = Assert.Single(result.Findings);
        Assert.Equal("error", finding.Severity);
        Assert.Equal("artifact-offline", finding.Code);
        Assert.Equal(0, result.CheckedArtifacts);
        Assert.Equal(requestsBefore, server.Requests.Count);
    }

    [Fact]
    public void IndexVerifier_OfflineCheckArtifactsStillChecksLocalArtifacts()
    {
        using var fixture = new Fixture();
        fixture.AddSei(
            "hello",
            new VersionFixture
            {
                Version = "1.0.0",
                Artifacts = [new ArtifactFixture { Files = { ["hello.txt"] = "hello" } }],
            }
        );
        fixture.WriteConfig("win-x64");

        var result = IndexVerifier.Verify(
            fixture.SourceDirectory,
            checkArtifacts: true,
            offline: true
        );

        Assert.Empty(result.Findings);
        Assert.Equal(1, result.CheckedArtifacts);
    }

    [Fact]
    public void IndexVerifier_OfflineCheckArtifactsChecksLocalAndReportsRemoteGap()
    {
        using var fixture = new Fixture();
        fixture.AddSei(
            "hello",
            new VersionFixture
            {
                Version = "1.0.0",
                Artifacts = [new ArtifactFixture { Files = { ["hello.txt"] = "v1" } }],
            },
            new VersionFixture
            {
                Version = "2.0.0",
                Artifacts = [new ArtifactFixture { Files = { ["hello.txt"] = "v2" } }],
            }
        );
        fixture.WriteConfig("win-x64");
        using var server = new TestHttpServer(fixture.SourceDirectory);
        var seiPath = Path.Combine(fixture.SourceDirectory, "sei", "hello.json");
        var sei = JsonSerializer.Deserialize(
            File.ReadAllBytes(seiPath),
            SeikoJsonContext.Default.SeiIndex
        )!;
        var remote = sei.Versions[1].Artifacts[0].Source!;
        remote.Url = server.BaseUrl + "artifacts/" + Path.GetFileName(remote.Url);
        File.WriteAllBytes(
            seiPath,
            JsonSerializer.SerializeToUtf8Bytes(sei, SeikoJsonContext.Default.SeiIndex)
        );
        fixture.RefreshCatalog();
        var requestsBefore = server.Requests.Count;

        var result = IndexVerifier.Verify(
            fixture.SourceDirectory,
            checkArtifacts: true,
            offline: true
        );

        var finding = Assert.Single(result.Findings);
        Assert.Equal("artifact-offline", finding.Code);
        Assert.Contains("2.0.0", finding.Message);
        Assert.Equal(1, result.CheckedArtifacts);
        Assert.Equal(requestsBefore, server.Requests.Count);
    }

    [Fact]
    public void IndexVerifier_OnlineCheckArtifactsStillDownloadsFromHttp()
    {
        using var fixture = new Fixture();
        fixture.AddSei(
            "hello",
            new VersionFixture
            {
                Version = "1.0.0",
                Artifacts = [new ArtifactFixture { Files = { ["hello.txt"] = "hello" } }],
            }
        );
        fixture.WriteConfig("win-x64");
        using var server = PointArtifactAtLoopback(fixture);
        var requestsBefore = server.Requests.Count;

        var result = IndexVerifier.Verify(fixture.SourceDirectory, checkArtifacts: true);

        Assert.Empty(result.Findings);
        Assert.Equal(1, result.CheckedArtifacts);
        Assert.Contains(
            server.Requests.Skip(requestsBefore),
            request =>
                request.Method == "GET"
                && request.Path.Contains("artifacts/", StringComparison.Ordinal)
        );
    }

    [Fact]
    public void McpToolsList_IndexVerifySchemaIncludesOffline()
    {
        using var fixture = new Fixture();
        fixture.WriteConfig("win-x64");
        var server = new SeikoMcpServer(fixture.Root, allowMutations: false);

        var response = JsonNode.Parse(
            server.Handle("""{"jsonrpc":"2.0","id":1,"method":"tools/list"}""")!
        )!;
        var tool = response["result"]!["tools"]!
            .AsArray()
            .Single(node => node!["name"]!.GetValue<string>() == "index_verify")!;
        var properties = tool["inputSchema"]!["properties"]!.AsObject();

        Assert.True(properties.ContainsKey("offline"));
        Assert.Equal("boolean", properties["offline"]!["type"]!.GetValue<string>());
    }

    private static void CopyIndexToMirror(string sourceDirectory)
    {
        var mirror = Path.Combine(sourceDirectory, "mirror");
        Directory.CreateDirectory(Path.Combine(mirror, "sei"));
        Directory.CreateDirectory(Path.Combine(mirror, "artifacts"));
        File.Copy(
            Path.Combine(sourceDirectory, "index.json"),
            Path.Combine(mirror, "index.json")
        );
        File.Copy(
            Path.Combine(sourceDirectory, "catalog.json"),
            Path.Combine(mirror, "catalog.json")
        );
        foreach (
            var file in Directory.EnumerateFiles(Path.Combine(sourceDirectory, "sei"), "*.json")
        )
        {
            File.Copy(file, Path.Combine(mirror, "sei", Path.GetFileName(file)));
        }

        foreach (
            var file in Directory.EnumerateFiles(Path.Combine(sourceDirectory, "artifacts"))
        )
        {
            File.Copy(file, Path.Combine(mirror, "artifacts", Path.GetFileName(file)));
        }
    }

    private static TestHttpServer PointArtifactAtLoopback(Fixture fixture)
    {
        var server = new TestHttpServer(fixture.SourceDirectory);
        var seiPath = Path.Combine(fixture.SourceDirectory, "sei", "hello.json");
        var sei = JsonSerializer.Deserialize(
            File.ReadAllBytes(seiPath),
            SeikoJsonContext.Default.SeiIndex
        )!;
        var source = sei.Versions[0].Artifacts[0].Source!;
        source.Url = server.BaseUrl + "artifacts/" + Path.GetFileName(source.Url);
        File.WriteAllBytes(
            seiPath,
            JsonSerializer.SerializeToUtf8Bytes(sei, SeikoJsonContext.Default.SeiIndex)
        );
        fixture.RefreshCatalog();
        return server;
    }

    private static string TreeSignature(string root)
    {
        var entries = new List<string>();
        foreach (
            var path in Directory
                .EnumerateFileSystemEntries(root, "*", SearchOption.AllDirectories)
                .OrderBy(path => path, StringComparer.Ordinal)
        )
        {
            var relative = Path.GetRelativePath(root, path).Replace('\\', '/');
            var value = Directory.Exists(path)
                ? "dir"
                : Convert.ToHexString(SHA256.HashData(File.ReadAllBytes(path)));
            entries.Add(relative + "=" + value);
        }

        return string.Join("\n", entries);
    }

    private sealed class HttpRollbackHarness : IDisposable
    {
        private readonly TestHttpServer _server;

        public HttpRollbackHarness()
        {
            Fixture = new Fixture();
            Fixture.AddSei(
                "hello",
                new VersionFixture
                {
                    Version = "1.0.0",
                    Artifacts = [new ArtifactFixture { Files = { ["hello.txt"] = "v1" } }],
                },
                new VersionFixture
                {
                    Version = "2.0.0",
                    Artifacts = [new ArtifactFixture { Files = { ["hello.txt"] = "v2" } }],
                }
            );
            _server = new TestHttpServer(Fixture.SourceDirectory);
            Fixture.WriteHttpConfig(
                _server.BaseUrl,
                "win-x64",
                new SpecFixture("hello", "[1.0.0]")
            );
            Client.Sync(Fixture.Root, Fixture.StoreDirectory);
            Fixture.WriteHttpConfig(
                _server.BaseUrl,
                "win-x64",
                new SpecFixture("hello", "[2.0.0]")
            );
            Client.Sync(Fixture.Root, Fixture.StoreDirectory);
            var versionOneLock = LockFile.Read(
                Path.Combine(Fixture.Root, ".seiko", "generations", "1", "lock.json")
            )!;
            VersionOneSha = versionOneLock.Sei.Single().Artifact.Sha256;
        }

        public Fixture Fixture { get; }
        public SeikoClient Client { get; } = new();
        public string VersionOneSha { get; }
        public IReadOnlyList<(string Method, string Path)> Requests => _server.Requests;
        public int RequestCount => _server.Requests.Count;

        public void RemoveVersionOneArtifact() =>
            Directory.Delete(Path.Combine(Fixture.StoreDirectory, VersionOneSha), recursive: true);

        public void RemoveVersionOneStoreMetadata() =>
            File.Delete(Path.Combine(Fixture.StoreDirectory, ".meta", VersionOneSha + ".json"));

        public void RemoveMetadataCache() =>
            Directory.Delete(Path.Combine(Fixture.StoreDirectory, ".metadata"), recursive: true);

        public void Dispose()
        {
            _server.Dispose();
            Fixture.Dispose();
        }
    }
}

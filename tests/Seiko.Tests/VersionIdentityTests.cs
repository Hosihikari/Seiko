using System.Text.Json;
using System.Text.Json.Nodes;
using Xunit;
using static Seiko.Tests.TestMcp;

namespace Seiko.Tests;

public sealed class VersionIdentityTests
{
    private static Fixture ReportFixture()
    {
        var fixture = new Fixture();
        fixture.AddSei(
            "north",
            new VersionFixture
            {
                Version = "1.2",
                Artifacts = [new ArtifactFixture { Files = { ["north.txt"] = "north" } }],
            }
        );
        fixture.AddSei(
            "south",
            new VersionFixture
            {
                Version = "1.0.0+build.4",
                Artifacts = [new ArtifactFixture { Files = { ["south.txt"] = "south" } }],
            }
        );
        fixture.AddSei(
            "east",
            new VersionFixture
            {
                Version = "1.0.0",
                Artifacts = [new ArtifactFixture { Files = { ["east-1.txt"] = "east 1" } }],
            },
            new VersionFixture
            {
                Version = "2.0.0",
                Artifacts = [new ArtifactFixture { Files = { ["east-2.txt"] = "east 2" } }],
            }
        );
        fixture.WriteConfig(
            "win-x64",
            new SpecFixture("north"),
            new SpecFixture("south"),
            new SpecFixture("east")
        );
        new SeikoClient().Sync(fixture.Root, fixture.StoreDirectory);
        var locked = new SeikoClient()
            .ReadLock(fixture.Root)!
            .Sei.ToDictionary(sei => sei.Name, StringComparer.Ordinal);
        Assert.Equal("1.2.0", locked["north"].Version);
        Assert.Equal("1.0.0", locked["south"].Version);
        Assert.Equal("2.0.0", locked["east"].Version);
        return fixture;
    }

    private static void SetAdvisory(Fixture fixture, string name, string version)
    {
        var path = Path.Combine(fixture.SourceDirectory, "sei", name + ".json");
        var index = JsonSerializer.Deserialize<SeiIndex>(
            File.ReadAllBytes(path),
            SeikoJsonContext.Default.SeiIndex
        )!;
        index.Versions.Single(entry => entry.Version == version).Advisory = new AdvisoryInfo
        {
            Severity = "low",
        };
        File.WriteAllBytes(
            path,
            JsonSerializer.SerializeToUtf8Bytes(index, SeikoJsonContext.Default.SeiIndex)
        );
        fixture.RefreshCatalog();
    }

    private static void AssertReportAudit(AuditResult result)
    {
        Assert.Empty(result.Unknown);
        Assert.Equal(3, result.Findings.Count);
        var byName = result.Findings.ToDictionary(
            finding => finding.Name,
            StringComparer.Ordinal
        );
        Assert.Equal("1.2.0", byName["north"].Version);
        Assert.Equal("1.0.0", byName["south"].Version);
        Assert.Equal("2.0.0", byName["east"].Version);
        Assert.All(result.Findings, finding => Assert.Equal("advisory", finding.Kind));
        Assert.Null(byName["north"].Fix);
        Assert.Null(byName["south"].Fix);
        Assert.Null(byName["east"].Fix);
    }

    private static void AssertReportFindings(JsonNode data)
    {
        Assert.Empty(data["unknown"]!.AsArray());
        var findings = data["findings"]!.AsArray();
        Assert.Equal(3, findings.Count);
        var byName = findings.ToDictionary(
            finding => finding!["name"]!.GetValue<string>(),
            finding => finding!.AsObject(),
            StringComparer.Ordinal
        );
        Assert.Equal("1.2.0", byName["north"]["version"]!.GetValue<string>());
        Assert.Equal("1.0.0", byName["south"]["version"]!.GetValue<string>());
        Assert.Equal("2.0.0", byName["east"]["version"]!.GetValue<string>());
        Assert.All(
            byName.Values,
            finding => Assert.Equal("advisory", finding["kind"]!.GetValue<string>())
        );
        Assert.Null(byName["north"]["fix"]);
        Assert.Null(byName["south"]["fix"]);
        Assert.Null(byName["east"]["fix"]);
    }

    [Fact]
    public void Audit_RecognizesNormalizedAndMetadataLockedVersions()
    {
        using var fixture = ReportFixture();

        var result = new SeikoClient().Audit(fixture.Root, storeRoot: fixture.StoreDirectory);

        Assert.Empty(result.Findings);
        Assert.Empty(result.Unknown);
    }

    [Fact]
    public void Audit_LocatesRawIndexVersionsAndNeverSuggestsADowngrade()
    {
        using var fixture = ReportFixture();
        SetAdvisory(fixture, "north", "1.2");
        SetAdvisory(fixture, "south", "1.0.0+build.4");
        SetAdvisory(fixture, "east", "2.0.0");

        var result = new SeikoClient().Audit(fixture.Root, storeRoot: fixture.StoreDirectory);

        AssertReportAudit(result);
    }

    [Fact]
    public void Audit_DoesNotSuggestTheInstalledDeprecatedVersionAsItsFix()
    {
        using var fixture = new Fixture();
        fixture.AddSei(
            "solo",
            new VersionFixture { Version = "1.0.0", Artifacts = [new ArtifactFixture()] },
            new VersionFixture { Version = "2.0.0", Artifacts = [new ArtifactFixture()] }
        );
        fixture.WriteConfig("win-x64", new SpecFixture("solo"));
        var client = new SeikoClient();
        client.Sync(fixture.Root, fixture.StoreDirectory);
        var path = Path.Combine(fixture.SourceDirectory, "sei", "solo.json");
        var index = JsonSerializer.Deserialize<SeiIndex>(
            File.ReadAllBytes(path),
            SeikoJsonContext.Default.SeiIndex
        )!;
        index.Versions.Single(entry => entry.Version == "2.0.0").Deprecated = "use a newer line";
        File.WriteAllBytes(
            path,
            JsonSerializer.SerializeToUtf8Bytes(index, SeikoJsonContext.Default.SeiIndex)
        );
        fixture.RefreshCatalog();

        var finding = Assert.Single(
            client.Audit(fixture.Root, storeRoot: fixture.StoreDirectory).Findings
        );

        Assert.Equal("deprecated", finding.Kind);
        Assert.Equal("2.0.0", finding.Version);
        Assert.Null(finding.Fix);
    }

    [Fact]
    public void Audit_SuggestsOnlyTheHighestSemanticallyGreaterCleanVersion()
    {
        using var fixture = new Fixture();
        fixture.AddSei(
            "solo",
            new VersionFixture { Version = "1.0.0", Artifacts = [new ArtifactFixture()] },
            new VersionFixture
            {
                Version = "1.5.0",
                Artifacts = [new ArtifactFixture()],
                Yanked = true,
            },
            new VersionFixture
            {
                Version = "2.0.0",
                Artifacts = [new ArtifactFixture()],
                Advisory = new AdvisoryInfo { Severity = "high" },
            },
            new VersionFixture
            {
                Version = "2.0.0-beta.2",
                Artifacts = [new ArtifactFixture()],
            },
            new VersionFixture { Version = "2.0.0-beta.1", Artifacts = [new ArtifactFixture()] }
        );
        fixture.WriteConfig("win-x64", new SpecFixture("solo", "[1.0.0]"));
        var client = new SeikoClient();
        client.Sync(fixture.Root, fixture.StoreDirectory);
        SetAdvisory(fixture, "solo", "1.0.0");

        var finding = Assert.Single(
            client.Audit(fixture.Root, storeRoot: fixture.StoreDirectory).Findings
        );

        Assert.Equal("2.0.0-beta.2", finding.Fix);
    }

    [Fact]
    public void Audit_DoesNotSuggestLowerPrereleaseVersionsAsAFix()
    {
        using var fixture = new Fixture();
        fixture.AddSei(
            "solo",
            new VersionFixture { Version = "1.0.0", Artifacts = [new ArtifactFixture()] },
            new VersionFixture { Version = "2.0.0-beta.1", Artifacts = [new ArtifactFixture()] },
            new VersionFixture { Version = "2.0.0-beta.2", Artifacts = [new ArtifactFixture()] }
        );
        fixture.WriteConfig("win-x64", new SpecFixture("solo", "[2.0.0-beta.2]"));
        var client = new SeikoClient();
        client.Sync(fixture.Root, fixture.StoreDirectory);
        SetAdvisory(fixture, "solo", "2.0.0-beta.2");

        var finding = Assert.Single(
            client.Audit(fixture.Root, storeRoot: fixture.StoreDirectory).Findings
        );

        Assert.Equal("2.0.0-beta.2", finding.Version);
        Assert.Null(finding.Fix);
    }

    [Fact]
    public void CliAudit_ReportsRawIndexVersionsWithoutUnknownOrDowngradeFix()
    {
        using var fixture = ReportFixture();
        var environment = new Dictionary<string, string>
        {
            ["SEIKO_STORE"] = fixture.StoreDirectory,
        };
        var clean = Cli.Run(
            ["audit", "--root", fixture.Root, "--json", "--quiet"],
            environment
        );
        Assert.True(
            clean.ExitCode == 0,
            $"exit {clean.ExitCode}\nstderr:\n{clean.Stderr}\nstdout:\n{clean.Stdout}"
        );
        var cleanData = JsonNode.Parse(clean.Stdout)!["data"]!;
        Assert.Empty(cleanData["findings"]!.AsArray());
        Assert.Empty(cleanData["unknown"]!.AsArray());

        SetAdvisory(fixture, "north", "1.2");
        SetAdvisory(fixture, "south", "1.0.0+build.4");
        SetAdvisory(fixture, "east", "2.0.0");
        var (stdout, stderr, exitCode) = Cli.Run(
            ["audit", "--root", fixture.Root, "--json", "--quiet"],
            environment
        );

        Assert.True(exitCode == 0, $"exit {exitCode}\nstderr:\n{stderr}\nstdout:\n{stdout}");
        AssertReportFindings(JsonNode.Parse(stdout)!["data"]!);
    }

    [Fact]
    public void RealMcpAudit_OfflineReportsRawIndexVersionsWithoutUnknownOrDowngradeFix()
    {
        using var fixture = ReportFixture();
        using var mcp = new McpProcess([]);
        var arguments = new JsonObject
        {
            ["root"] = fixture.Root,
            ["store"] = fixture.StoreDirectory,
            ["offline"] = true,
        };
        var cleanResult = mcp.Call("audit", arguments.DeepClone().AsObject());
        Assert.False(cleanResult["isError"]!.GetValue<bool>(), ToolText(cleanResult));
        var clean = JsonNode.Parse(ToolText(cleanResult))!;
        Assert.Empty(clean["findings"]!.AsArray());
        Assert.Empty(clean["unknown"]!.AsArray());

        SetAdvisory(fixture, "north", "1.2");
        SetAdvisory(fixture, "south", "1.0.0+build.4");
        SetAdvisory(fixture, "east", "2.0.0");
        var result = mcp.Call("audit", arguments);
        Assert.False(result["isError"]!.GetValue<bool>(), ToolText(result));

        AssertReportFindings(JsonNode.Parse(ToolText(result))!);
    }

    [Fact]
    public void CliInfo_ShowsNonCanonicalInstalledVersionEvenWhenNotLatest()
    {
        using var fixture = new Fixture();
        fixture.AddSei(
            "north",
            new VersionFixture
            {
                Version = "1.2",
                Artifacts = [new ArtifactFixture { Files = { ["north.txt"] = "north" } }],
            },
            new VersionFixture
            {
                Version = "2.0.0",
                Artifacts = [new ArtifactFixture { Files = { ["north-2.txt"] = "north 2" } }],
            }
        );
        fixture.WriteConfig("win-x64", new SpecFixture("north", "[1.2]"));
        new SeikoClient().Sync(fixture.Root, fixture.StoreDirectory);

        var (stdout, stderr, exitCode) = Cli.Run(
            ["info", "north", "--root", fixture.Root],
            new Dictionary<string, string> { ["SEIKO_STORE"] = fixture.StoreDirectory }
        );

        Assert.True(exitCode == 0, $"exit {exitCode}\nstderr:\n{stderr}\nstdout:\n{stdout}");
        Assert.Contains("1.2 installed", stdout);
    }

    [Fact]
    public void SyncPreview_KeepsSemanticallyEqualLockedVersion()
    {
        using var fixture = new Fixture();
        fixture.AddSei(
            "hello",
            new VersionFixture
            {
                Version = "1.2.0",
                Artifacts = [new ArtifactFixture { Files = { ["hello.txt"] = "hello" } }],
            }
        );
        fixture.WriteConfig("win-x64", new SpecFixture("hello", "[1.2.0]"));
        var client = new SeikoClient();
        client.Sync(fixture.Root, fixture.StoreDirectory);
        var path = Path.Combine(fixture.Root, "seiko.lock");
        var lockFile = LockFile.Read(path)!;
        lockFile.Sei.Single().Version = "1.2";
        LockFile.Write(path, lockFile);

        var result = client.Sync(fixture.Root, fixture.StoreDirectory, dryRun: true);

        var change = Assert.Single(result.Preview!.Changes);
        Assert.Equal("keep", change.Action);
    }

    [Fact]
    public void LockCompare_TreatsNormalizedAndMetadataVersionsAsEqual()
    {
        var sha = new string('a', 64);
        var existing = new SeikoLock
        {
            Target = new PlatformInfo { Rid = "win-x64" },
            Sources = ["local"],
            Sei =
            [
                new LockedSei
                {
                    Name = "hello",
                    Version = "1.2",
                    Source = "local",
                    Direct = true,
                    Artifact = new LockedArtifact { Sha256 = sha },
                },
            ],
        };
        var resolved = new SeikoLock
        {
            Target = new PlatformInfo { Rid = "win-x64" },
            Sources = ["local"],
            Sei =
            [
                new LockedSei
                {
                    Name = "hello",
                    Version = "1.2.0+build.4",
                    Source = "local",
                    Direct = true,
                    Artifact = new LockedArtifact { Sha256 = sha },
                },
            ],
        };

        Assert.Null(LockReplay.Compare(existing, resolved));
    }

    [Theory]
    [InlineData(SyncMode.Locked)]
    [InlineData(SyncMode.Frozen)]
    public void Sync_AcceptsSemanticallyEquivalentRelationRangeSpelling(SyncMode mode)
    {
        using var fixture = new Fixture();
        fixture.AddSei(
            "dep",
            new VersionFixture
            {
                Version = "1.5.0",
                Artifacts = [new ArtifactFixture { Files = { ["dep.txt"] = "dep" } }],
            }
        );
        fixture.AddSei(
            "app",
            new VersionFixture
            {
                Version = "1.0.0",
                Dependencies = [new DepFixture("dep", "[1.0,2.0)")],
                Artifacts = [new ArtifactFixture { Files = { ["app.txt"] = "app" } }],
            }
        );
        fixture.WriteConfig("win-x64", new SpecFixture("app", "[1.0.0]"));
        var client = new SeikoClient();
        client.Sync(fixture.Root, fixture.StoreDirectory);

        var path = Path.Combine(fixture.SourceDirectory, "sei", "app.json");
        var index = JsonSerializer.Deserialize<SeiIndex>(
            File.ReadAllBytes(path),
            SeikoJsonContext.Default.SeiIndex
        )!;
        index.Versions.Single().Dependencies[0] = new SeiDependency
        {
            Name = "dep",
            Version = "[1.0.0, 2.0.0)",
        };
        File.WriteAllBytes(
            path,
            JsonSerializer.SerializeToUtf8Bytes(index, SeikoJsonContext.Default.SeiIndex)
        );
        fixture.RefreshCatalog();

        var result = client.Sync(fixture.Root, fixture.StoreDirectory, mode: mode);

        Assert.Equal(2, result.SeiInstalled);
        var verify = IndexVerifier.Verify(fixture.SourceDirectory, checkArtifacts: true);
        Assert.DoesNotContain(
            verify.Findings,
            finding => finding.Code == "manifest-mismatch"
        );
    }

    [Theory]
    [InlineData(SyncMode.Locked)]
    [InlineData(SyncMode.Frozen)]
    public void Sync_AcceptsPrereleaseCaseEquivalentRelationRangeSpelling(SyncMode mode)
    {
        using var fixture = new Fixture();
        fixture.AddSei(
            "dep",
            new VersionFixture
            {
                Version = "1.0.0-beta",
                Artifacts = [new ArtifactFixture { Files = { ["dep.txt"] = "dep" } }],
            }
        );
        fixture.AddSei(
            "app",
            new VersionFixture
            {
                Version = "1.0.0",
                Dependencies = [new DepFixture("dep", "[1.0.0-beta]")],
                Artifacts = [new ArtifactFixture { Files = { ["app.txt"] = "app" } }],
            }
        );
        fixture.WriteConfig("win-x64", new SpecFixture("app", "[1.0.0]"));
        var client = new SeikoClient();
        client.Sync(fixture.Root, fixture.StoreDirectory);

        var path = Path.Combine(fixture.SourceDirectory, "sei", "app.json");
        var index = JsonSerializer.Deserialize<SeiIndex>(
            File.ReadAllBytes(path),
            SeikoJsonContext.Default.SeiIndex
        )!;
        index.Versions.Single().Dependencies[0] = new SeiDependency
        {
            Name = "dep",
            Version = "[1.0.0-BETA]",
        };
        File.WriteAllBytes(
            path,
            JsonSerializer.SerializeToUtf8Bytes(index, SeikoJsonContext.Default.SeiIndex)
        );
        fixture.RefreshCatalog();

        var result = client.Sync(fixture.Root, fixture.StoreDirectory, mode: mode);

        Assert.Equal(2, result.SeiInstalled);
        var verify = IndexVerifier.Verify(fixture.SourceDirectory, checkArtifacts: true);
        Assert.DoesNotContain(
            verify.Findings,
            finding => finding.Code == "manifest-mismatch"
        );
    }

    [Fact]
    public void CliSyncLocked_AcceptsPrereleaseCaseEquivalentRelationRangeSpelling()
    {
        using var fixture = new Fixture();
        fixture.AddSei(
            "dep",
            new VersionFixture
            {
                Version = "1.0.0-beta",
                Artifacts = [new ArtifactFixture { Files = { ["dep.txt"] = "dep" } }],
            }
        );
        fixture.AddSei(
            "app",
            new VersionFixture
            {
                Version = "1.0.0",
                Dependencies = [new DepFixture("dep", "[1.0.0-beta]")],
                Artifacts = [new ArtifactFixture { Files = { ["app.txt"] = "app" } }],
            }
        );
        fixture.WriteConfig("win-x64", new SpecFixture("app", "[1.0.0]"));
        new SeikoClient().Sync(fixture.Root, fixture.StoreDirectory);
        var path = Path.Combine(fixture.SourceDirectory, "sei", "app.json");
        var index = JsonSerializer.Deserialize<SeiIndex>(
            File.ReadAllBytes(path),
            SeikoJsonContext.Default.SeiIndex
        )!;
        index.Versions.Single().Dependencies[0] = new SeiDependency
        {
            Name = "dep",
            Version = "[1.0.0-BETA]",
        };
        File.WriteAllBytes(
            path,
            JsonSerializer.SerializeToUtf8Bytes(index, SeikoJsonContext.Default.SeiIndex)
        );
        fixture.RefreshCatalog();

        var (stdout, stderr, exitCode) = Cli.Run([
            "sync",
            "--locked",
            "--json",
            "--quiet",
            "--root",
            fixture.Root,
            "--store",
            fixture.StoreDirectory,
        ]);

        Assert.True(exitCode == 0, $"exit {exitCode}\nstderr:\n{stderr}\nstdout:\n{stdout}");
    }

    [Theory]
    [InlineData("1.2", "1.2.0")]
    [InlineData("01.02.003", "1.2.3")]
    [InlineData("1.0.0+build.4", "1.0.0")]
    [InlineData("1.0.0+build.4", "1.0.0+build.5")]
    [InlineData("1.0.0-beta.1", "1.0.0-beta.1")]
    [InlineData("1.0.0-beta", "1.0.0-BETA")]
    [InlineData("not-a-version", "not-a-version")]
    public void Equivalent_UsesNuGetSemanticVersionIdentity(string left, string right)
    {
        Assert.True(VersionIdentity.Equivalent(left, right));
    }

    [Theory]
    [InlineData("1.0.0-beta.1", "1.0.0-beta.2")]
    [InlineData("1.0.0-beta.2", "1.0.0")]
    [InlineData("1.0.0-beta", "1.0.0-alpha")]
    [InlineData("1.0.0", "1.0.1")]
    [InlineData("1.0.0", null)]
    [InlineData("not-a-version", "1.0.0")]
    public void Equivalent_KeepsDistinctVersionIdentity(string? left, string? right)
    {
        Assert.False(VersionIdentity.Equivalent(left, right));
    }

    [Fact]
    public void Equivalent_ComparesParsedVersionAndTextWithoutObjectCoercion()
    {
        var installed = NuGet.Versioning.NuGetVersion.Parse("2.0.0");

        Assert.True(VersionIdentity.Equivalent("2.0.0+build.9", installed));
        Assert.True(VersionIdentity.Equivalent("2.0", installed));
        Assert.False(VersionIdentity.Equivalent("1.0.0", installed));
        Assert.False(
            VersionIdentity.Equivalent(NuGet.Versioning.NuGetVersion.Parse("1.0.0"), installed)
        );
    }

    [Theory]
    [InlineData(null, "*")]
    [InlineData("", "*")]
    [InlineData(" * ", "*")]
    [InlineData("[1.0,2.0)", "[1.0.0, 2.0.0)")]
    [InlineData("1.0", "1.0.0")]
    [InlineData("[1.0]", "[1.0.0]")]
    [InlineData("[1.0.0-beta]", "[1.0.0-BETA]")]
    [InlineData("[1.0.0-beta,2.0.0)", "[1.0.0-BETA, 2.0.0)")]
    [InlineData("not-a-range", "not-a-range")]
    public void RangeEquivalent_UsesNormalizedRangeIdentity(string? left, string? right)
    {
        Assert.True(VersionIdentity.RangeEquivalent(left, right));
        Assert.Equal(VersionIdentity.RangeKey(left), VersionIdentity.RangeKey(right));
    }

    [Theory]
    [InlineData("[1.0]", "[1.0,2.0)")]
    [InlineData("1.0", "[1.0]")]
    [InlineData("[1.0,2.0)", "[1.0,3.0)")]
    [InlineData("[1.0.0-beta]", "[1.0.0-alpha]")]
    [InlineData("[1.0.0-beta]", "[1.0.0-BETA.1]")]
    [InlineData("not-a-range", "*")]
    public void RangeEquivalent_KeepsDistinctRanges(string left, string right)
    {
        Assert.False(VersionIdentity.RangeEquivalent(left, right));
        Assert.NotEqual(VersionIdentity.RangeKey(left), VersionIdentity.RangeKey(right));
    }
}

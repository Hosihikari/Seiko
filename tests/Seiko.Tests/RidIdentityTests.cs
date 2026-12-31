using Xunit;

namespace Seiko.Tests;

public sealed class RidIdentityTests
{
    private static void AddHello(
        Fixture fixture,
        string? rid,
        string content,
        string version = "1.0.0"
    )
    {
        fixture.AddSei(
            "hello",
            new VersionFixture
            {
                Version = version,
                Artifacts =
                [
                    new ArtifactFixture
                    {
                        Rid = rid,
                        Files = { ["hello.txt"] = content },
                    },
                ],
            }
        );
    }

    private static void WriteTwoSources(
        Fixture first,
        Fixture second,
        string targetRid,
        SpecFixture spec
    )
    {
        // Both roots' source indexes must exist even when the second has no
        // package yet; later writes replace its index as the package appears.
        second.WriteConfig(targetRid);
        first.WriteConfig(targetRid);
        var firstIndex = Path.Combine(first.SourceDirectory, "index.json").Replace('\\', '/');
        var secondIndex = Path.Combine(second.SourceDirectory, "index.json").Replace('\\', '/');
        first.WriteSourcesConfig(
            [
                Fixture.SourceBlock("first", firstIndex),
                Fixture.SourceBlock("second", secondIndex),
            ],
            targetRid,
            spec
        );
    }

    [Theory]
    [InlineData("win-x64", "win-x64", "WIN-X64")]
    [InlineData("win-x64", "WIN-X64", "win-x64")]
    [InlineData("WIN-X64", "win-x64", "WIN-X64")]
    [InlineData("WIN-X64", "WIN-X64", "win-x64")]
    public void Sync_RejectsDigestDifferenceAcrossSourcesWhenRidsDifferOnlyByCase(
        string targetRid,
        string firstRid,
        string secondRid
    )
    {
        using var first = new Fixture();
        using var second = new Fixture();
        AddHello(first, firstRid, "first");
        AddHello(second, secondRid, "second");
        WriteTwoSources(first, second, targetRid, new SpecFixture("hello", "[1.0.0]"));

        var error = Assert.Throws<SeikoException>(() =>
            new SeikoClient().Sync(first.Root, first.StoreDirectory)
        );

        Assert.Equal("checksum", error.Code);
        Assert.Contains("differs between", error.Message);
    }

    [Fact]
    public void Frozen_RejectsDigestDifferenceAcrossSourcesWhenRidsDifferOnlyByCase()
    {
        using var first = new Fixture();
        using var second = new Fixture();
        AddHello(first, "win-x64", "first");
        WriteTwoSources(first, second, "win-x64", new SpecFixture("hello", "[1.0.0]"));
        var client = new SeikoClient();
        client.Sync(first.Root, first.StoreDirectory);

        AddHello(second, "WIN-X64", "second");
        second.WriteConfig("win-x64");

        var error = Assert.Throws<SeikoException>(() =>
            client.Sync(first.Root, first.StoreDirectory, mode: SyncMode.Frozen)
        );

        Assert.Equal("checksum", error.Code);
        Assert.Contains("differs between", error.Message);
    }

    [Fact]
    public void Locked_RejectsDigestDifferenceAcrossSourcesWhenRidsDifferOnlyByCase()
    {
        using var first = new Fixture();
        using var second = new Fixture();
        AddHello(first, "win-x64", "first");
        WriteTwoSources(first, second, "win-x64", new SpecFixture("hello", "[1.0.0]"));
        var client = new SeikoClient();
        client.Sync(first.Root, first.StoreDirectory);

        AddHello(second, "WIN-X64", "second");
        second.WriteConfig("win-x64");

        var error = Assert.Throws<SeikoException>(() =>
            client.Sync(first.Root, first.StoreDirectory, mode: SyncMode.Locked)
        );

        Assert.Equal("checksum", error.Code);
        Assert.Contains("differs between", error.Message);
    }

    [Fact]
    public void Update_RejectsDigestDifferenceAcrossSourcesWhenRidsDifferOnlyByCase()
    {
        using var first = new Fixture();
        using var second = new Fixture();
        AddHello(first, "win-x64", "first");
        AddHello(second, "WIN-X64", "second");
        WriteTwoSources(first, second, "win-x64", new SpecFixture("hello", "[1.0.0]"));

        var error = Assert.Throws<SeikoException>(() =>
            new SeikoClient().Update(first.Root, storeRoot: first.StoreDirectory)
        );

        Assert.Equal("checksum", error.Code);
        Assert.Contains("differs between", error.Message);
    }

    [Fact]
    public void Update_ReportsAmbiguityAfterMergingCaseEquivalentRidArtifacts()
    {
        using var fixture = new Fixture();
        AddHello(fixture, null, "one");
        fixture.AddSei(
            "hello",
            new VersionFixture
            {
                Version = "2.0.0",
                Artifacts =
                [
                    new ArtifactFixture
                    {
                        Rid = "win-x64",
                        Files = { ["hello.txt"] = "two-a" },
                    },
                    new ArtifactFixture
                    {
                        Rid = "WIN-X64",
                        Files = { ["hello.txt"] = "two-b" },
                    },
                ],
            }
        );
        fixture.WriteConfig("win-x64", new SpecFixture("hello", "[1.0.0]"));
        var client = new SeikoClient();
        client.Sync(fixture.Root, fixture.StoreDirectory);

        var error = Assert.Throws<SeikoException>(() =>
            client.Update(fixture.Root, "hello", latest: true, storeRoot: fixture.StoreDirectory)
        );

        Assert.Equal("resolve", error.Code);
        Assert.Contains("ambiguous artifact", error.Message);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void IndexVerify_ReportsAmbiguousArtifactsWhenRidsDifferOnlyByCase(bool checkArtifacts)
    {
        using var fixture = new Fixture();
        fixture.AddSei(
            "hello",
            new VersionFixture
            {
                Version = "1.0.0",
                Artifacts =
                [
                    new ArtifactFixture
                    {
                        Rid = "win-x64",
                        Files = { ["a.txt"] = "a" },
                    },
                    new ArtifactFixture
                    {
                        Rid = "WIN-X64",
                        Files = { ["b.txt"] = "b" },
                    },
                ],
            }
        );
        fixture.WriteConfig("win-x64");

        var result = IndexVerifier.Verify(fixture.SourceDirectory, checkArtifacts: checkArtifacts);

        Assert.Contains(result.Findings, finding => finding.Code == "artifact-ambiguous");
    }

    [Fact]
    public void CliIndexVerifyCheckArtifactsReportsCaseEquivalentRids()
    {
        using var fixture = new Fixture();
        fixture.AddSei(
            "hello",
            new VersionFixture
            {
                Version = "1.0.0",
                Artifacts =
                [
                    new ArtifactFixture
                    {
                        Rid = "win-x64",
                        Files = { ["a.txt"] = "a" },
                    },
                    new ArtifactFixture
                    {
                        Rid = "WIN-X64",
                        Files = { ["b.txt"] = "b" },
                    },
                ],
            }
        );
        fixture.WriteConfig("win-x64");

        var (stdout, stderr, exitCode) = Cli.Run([
            "index",
            "verify",
            fixture.SourceDirectory,
            "--check-artifacts",
            "--json",
            "--quiet",
        ]);

        Assert.Equal(1, exitCode);
        Assert.Contains("artifact-ambiguous", stdout, StringComparison.Ordinal);
        Assert.True(string.IsNullOrEmpty(stderr), stderr);
    }

    [Fact]
    public void OfflineLocked_RejectsDigestDifferenceAcrossSourcesWhenRidsDifferOnlyByCase()
    {
        using var first = new Fixture();
        using var second = new Fixture();
        AddHello(first, "win-x64", "first");
        WriteTwoSources(first, second, "win-x64", new SpecFixture("hello", "[1.0.0]"));
        var client = new SeikoClient();
        client.Sync(first.Root, first.StoreDirectory);

        AddHello(second, "WIN-X64", "second");
        second.WriteConfig("win-x64");

        var error = Assert.Throws<SeikoException>(() =>
            client.Sync(first.Root, first.StoreDirectory, mode: SyncMode.Locked, offline: true)
        );

        Assert.Equal("checksum", error.Code);
        Assert.Contains("differs between", error.Message);
    }

    [Fact]
    public void OfflineFrozen_RejectsDigestDifferenceAcrossSourcesWhenRidsDifferOnlyByCase()
    {
        using var first = new Fixture();
        using var second = new Fixture();
        AddHello(first, "win-x64", "first");
        WriteTwoSources(first, second, "win-x64", new SpecFixture("hello", "[1.0.0]"));
        var client = new SeikoClient();
        client.Sync(first.Root, first.StoreDirectory);

        AddHello(second, "WIN-X64", "second");
        second.WriteConfig("win-x64");

        var error = Assert.Throws<SeikoException>(() =>
            client.Sync(first.Root, first.StoreDirectory, mode: SyncMode.Frozen, offline: true)
        );

        Assert.Equal("checksum", error.Code);
        Assert.Contains("differs between", error.Message);
    }

    [Fact]
    public void OfflineLockedHttp_RejectsDigestDifferenceAcrossSourcesWhenRidsDifferOnlyByCase()
    {
        using var first = new Fixture();
        using var second = new Fixture();
        using var firstServer = new TestHttpServer(first.SourceDirectory);
        using var secondServer = new TestHttpServer(second.SourceDirectory);
        AddHello(first, "win-x64", "first");
        AddHello(second, "WIN-X64", "second");
        var store = first.StoreDirectory;
        var client = new SeikoClient();
        first.WriteSourcesConfig(
            [
                Fixture.SourceBlock(
                    "first",
                    firstServer.BaseUrl.TrimEnd('/') + "/index.json"
                ),
            ],
            "win-x64",
            new SpecFixture("hello", "[1.0.0]")
        );
        client.Sync(first.Root, store);
        second.WriteHttpConfig(
            secondServer.BaseUrl,
            "win-x64",
            new SpecFixture("hello", "[1.0.0]")
        );
        client.Sync(second.Root, store);
        first.WriteSourcesConfig(
            [
                Fixture.SourceBlock(
                    "first",
                    firstServer.BaseUrl.TrimEnd('/') + "/index.json"
                ),
                Fixture.SourceBlock(
                    "second",
                    secondServer.BaseUrl.TrimEnd('/') + "/index.json"
                ),
            ],
            "win-x64",
            new SpecFixture("hello", "[1.0.0]")
        );

        var error = Assert.Throws<SeikoException>(() =>
            client.Sync(first.Root, store, mode: SyncMode.Locked, offline: true)
        );

        Assert.Equal("checksum", error.Code);
        Assert.Contains("differs between", error.Message);
    }

    [Fact]
    public void OfflineFrozenHttp_RejectsDigestDifferenceAcrossSourcesWhenRidsDifferOnlyByCase()
    {
        using var first = new Fixture();
        using var second = new Fixture();
        using var firstServer = new TestHttpServer(first.SourceDirectory);
        using var secondServer = new TestHttpServer(second.SourceDirectory);
        AddHello(first, "win-x64", "first");
        AddHello(second, "WIN-X64", "second");
        var store = first.StoreDirectory;
        var client = new SeikoClient();
        first.WriteSourcesConfig(
            [
                Fixture.SourceBlock(
                    "first",
                    firstServer.BaseUrl.TrimEnd('/') + "/index.json"
                ),
            ],
            "win-x64",
            new SpecFixture("hello", "[1.0.0]")
        );
        client.Sync(first.Root, store);
        second.WriteHttpConfig(
            secondServer.BaseUrl,
            "win-x64",
            new SpecFixture("hello", "[1.0.0]")
        );
        client.Sync(second.Root, store);
        first.WriteSourcesConfig(
            [
                Fixture.SourceBlock(
                    "first",
                    firstServer.BaseUrl.TrimEnd('/') + "/index.json"
                ),
                Fixture.SourceBlock(
                    "second",
                    secondServer.BaseUrl.TrimEnd('/') + "/index.json"
                ),
            ],
            "win-x64",
            new SpecFixture("hello", "[1.0.0]")
        );

        var error = Assert.Throws<SeikoException>(() =>
            client.Sync(first.Root, store, mode: SyncMode.Frozen, offline: true)
        );

        Assert.Equal("checksum", error.Code);
        Assert.Contains("differs between", error.Message);
    }

    [Fact]
    public void Frozen_AcceptsEquivalentTargetRidCasing()
    {
        using var fixture = new Fixture();
        AddHello(fixture, "win-x64", "first");
        fixture.WriteConfig("win-x64", new SpecFixture("hello", "[1.0.0]"));
        var client = new SeikoClient();
        client.Sync(fixture.Root, fixture.StoreDirectory);

        fixture.WriteConfig("WIN-X64", new SpecFixture("hello", "[1.0.0]"));
        var result = client.Sync(fixture.Root, fixture.StoreDirectory, mode: SyncMode.Frozen);

        Assert.Equal(1, result.SeiInstalled);
    }

    [Fact]
    public void Locked_AcceptsEquivalentTargetRidCasing()
    {
        using var fixture = new Fixture();
        AddHello(fixture, "win-x64", "first");
        fixture.WriteConfig("win-x64", new SpecFixture("hello", "[1.0.0]"));
        var client = new SeikoClient();
        client.Sync(fixture.Root, fixture.StoreDirectory);

        fixture.WriteConfig("WIN-X64", new SpecFixture("hello", "[1.0.0]"));
        var result = client.Sync(fixture.Root, fixture.StoreDirectory, mode: SyncMode.Locked);

        Assert.Equal(1, result.SeiInstalled);
    }

    [Fact]
    public void Sync_MatchesExplicitWildcardArtifactRid()
    {
        using var fixture = new Fixture();
        AddHello(fixture, "*", "wildcard");
        fixture.WriteConfig("win-x64", new SpecFixture("hello", "[1.0.0]"));

        new SeikoClient().Sync(fixture.Root, fixture.StoreDirectory);

        Assert.Equal("wildcard", File.ReadAllText(Path.Combine(fixture.Root, "hello.txt")));
    }

    [Fact]
    public void Sync_RejectsOriginSelectorsWhoseRidsDifferOnlyByCase()
    {
        using var fixture = new Fixture();
        fixture.WriteConfig("win-x64");
        fixture.WriteOrigin(
            "hello",
            "1.0.0",
            "hello.txt",
            "one",
            rid: "win-x64",
            fileName: "hello-one.sei"
        );
        fixture.WriteOrigin(
            "hello",
            "1.0.0",
            "hello.txt",
            "two",
            rid: "win-x64",
            fileName: "hello-two.sei"
        );
        var configPath = Path.Combine(fixture.Root, "seiko.conf");
        var text = File.ReadAllText(configPath);
        File.WriteAllText(
            configPath,
            text.Replace(
                "sei = []",
                "origin = [ { name = \"hello\", paths = [\"dist/hello-one.sei\", \"dist/hello-two.sei\"], "
                    + "selectors = [ { rid = \"win-x64\" }, { rid = \"WIN-X64\" } ] } ]\n"
                    + "sei = [ { name = \"hello\", version = \"[1.0.0]\" } ]",
                StringComparison.Ordinal
            )
        );

        var error = Assert.Throws<SeikoException>(() =>
            new SeikoClient().Sync(fixture.Root, fixture.StoreDirectory)
        );

        Assert.Equal("resolve", error.Code);
        Assert.Contains("same condition", error.Message);
    }
}

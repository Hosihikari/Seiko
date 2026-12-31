using System.Text.Json;
using System.Text.Json.Nodes;
using Seiko.McpServer;
using Xunit;

namespace Seiko.Tests;

public sealed class AddSpecMergeTests
{
    private static Fixture FixtureWithUserlib()
    {
        var fixture = new Fixture();
        fixture.AddSei(
            "userlib",
            new VersionFixture
            {
                Version = "1.2.0",
                Artifacts =
                [
                    new ArtifactFixture { Files = { ["userlib.txt"] = "userlib-1.2.0" } },
                ],
            },
            new VersionFixture
            {
                Version = "1.3.0",
                Artifacts =
                [
                    new ArtifactFixture { Files = { ["userlib.txt"] = "userlib-1.3.0" } },
                ],
            }
        );
        fixture.WriteConfig("win-x64");
        return fixture;
    }

    private static void AssertUserlib(Fixture fixture, string version, string? range)
    {
        var locked = Assert.Single(
            new SeikoClient().ReadLock(fixture.Root)!.Sei,
            sei => sei.Name == "userlib"
        );
        Assert.Equal(version, locked.Version);
        var spec = Assert.Single(
            ConfigLoader.Load(fixture.Root).Sei,
            item => item.Name == "userlib"
        );
        Assert.Equal(range, spec.Version);
        Assert.Equal(
            $"userlib-{version}",
            File.ReadAllText(Path.Combine(fixture.Root, "userlib.txt"))
        );
    }

    [Fact]
    public void AddMany_BareThenExactKeepsExactRangeAndVersion()
    {
        using var fixture = FixtureWithUserlib();

        new SeikoClient().AddMany(
            fixture.Root,
            ["userlib", "userlib@[1.2.0]"],
            storeRoot: fixture.StoreDirectory
        );

        AssertUserlib(fixture, "1.2.0", "[1.2.0]");
    }

    [Fact]
    public void AddMany_ExactThenBareKeepsExactRangeAndVersion()
    {
        using var fixture = FixtureWithUserlib();

        new SeikoClient().AddMany(
            fixture.Root,
            ["userlib@[1.2.0]", "userlib"],
            storeRoot: fixture.StoreDirectory
        );

        AssertUserlib(fixture, "1.2.0", "[1.2.0]");
    }

    [Fact]
    public void AddMany_RepeatedBareThenExactKeepsExactRangeAndVersion()
    {
        using var fixture = FixtureWithUserlib();

        new SeikoClient().AddMany(
            fixture.Root,
            ["userlib", "userlib", "userlib@[1.2.0]"],
            storeRoot: fixture.StoreDirectory
        );

        AssertUserlib(fixture, "1.2.0", "[1.2.0]");
    }

    [Fact]
    public void AddMany_BareThenExactThenBareKeepsExactRangeAndVersion()
    {
        using var fixture = FixtureWithUserlib();

        new SeikoClient().AddMany(
            fixture.Root,
            ["userlib", "userlib@[1.2.0]", "userlib"],
            storeRoot: fixture.StoreDirectory
        );

        AssertUserlib(fixture, "1.2.0", "[1.2.0]");
    }

    [Fact]
    public void AddMany_MixedExplicitDuplicateAndBareOnlyHandleEachName()
    {
        using var fixture = FixtureWithUserlib();
        fixture.AddSei(
            "other",
            new VersionFixture
            {
                Version = "1.2.0",
                Artifacts = [new ArtifactFixture { Files = { ["other.txt"] = "other-1.2.0" } }],
            },
            new VersionFixture
            {
                Version = "1.3.0",
                Artifacts = [new ArtifactFixture { Files = { ["other.txt"] = "other-1.3.0" } }],
            }
        );

        new SeikoClient().AddMany(
            fixture.Root,
            ["userlib", "userlib@[1.2.0]", "other"],
            storeRoot: fixture.StoreDirectory
        );

        AssertUserlib(fixture, "1.2.0", "[1.2.0]");
        var other = Assert.Single(
            ConfigLoader.Load(fixture.Root).Sei,
            spec => spec.Name == "other"
        );
        Assert.Equal("[1.3.0,2.0.0)", other.Version);
        Assert.Equal(
            "1.3.0",
            Assert.Single(
                new SeikoClient().ReadLock(fixture.Root)!.Sei,
                sei => sei.Name == "other"
            ).Version
        );
        Assert.Equal(
            "other-1.3.0",
            File.ReadAllText(Path.Combine(fixture.Root, "other.txt"))
        );
    }

    [Fact]
    public void AddMany_BareOnExistingUnversionedDeclarationKeepsUnboundedRange()
    {
        using var fixture = FixtureWithUserlib();
        fixture.WriteConfig("win-x64", new SpecFixture("userlib"));
        var client = new SeikoClient();
        client.Sync(fixture.Root, fixture.StoreDirectory);

        client.AddMany(fixture.Root, ["userlib"], storeRoot: fixture.StoreDirectory);

        AssertUserlib(fixture, "1.3.0", null);
    }

    [Fact]
    public void AddMany_PathThenExplicitKeepsExactRangeAndOrigin()
    {
        using var fixture = FixtureWithUserlib();
        var origin = fixture.WriteOrigin(
            "userlib",
            "1.2.0",
            "origin-userlib.txt",
            "origin-1.2.0"
        );

        new SeikoClient().AddMany(
            fixture.Root,
            [fixture.Rel(origin), "userlib@[1.2.0]"],
            storeRoot: fixture.StoreDirectory
        );

        var spec = Assert.Single(ConfigLoader.Load(fixture.Root).Sei);
        Assert.Equal("[1.2.0]", spec.Version);
        Assert.Single(ConfigLoader.Load(fixture.Root).Origin);
        var locked = Assert.Single(new SeikoClient().ReadLock(fixture.Root)!.Sei);
        Assert.Equal("origin", locked.Source);
        Assert.Equal("1.2.0", locked.Version);
        Assert.Equal(
            "origin-1.2.0",
            File.ReadAllText(Path.Combine(fixture.Root, "origin-userlib.txt"))
        );
    }

    [Fact]
    public void AddMany_PathThenBareClearsOriginAndAppliesDefaultRange()
    {
        using var fixture = FixtureWithUserlib();
        var origin = fixture.WriteOrigin(
            "userlib",
            "1.2.0",
            "origin-userlib.txt",
            "origin-1.2.0"
        );

        new SeikoClient().AddMany(
            fixture.Root,
            [fixture.Rel(origin), "userlib"],
            storeRoot: fixture.StoreDirectory
        );

        Assert.Empty(ConfigLoader.Load(fixture.Root).Origin);
        AssertUserlib(fixture, "1.3.0", "[1.3.0,2.0.0)");
    }

    [Fact]
    public void AddMany_BareThenExactWithRemoveKeepsExactSelection()
    {
        using var fixture = FixtureWithUserlib();
        fixture.AddSei(
            "other",
            new VersionFixture
            {
                Version = "1.0.0",
                Artifacts = [new ArtifactFixture { Files = { ["other.txt"] = "other" } }],
            }
        );
        fixture.WriteConfig("win-x64", new SpecFixture("other", "[1.0.0]"));
        var client = new SeikoClient();
        client.Sync(fixture.Root, fixture.StoreDirectory);

        var preview = client.AddMany(
            fixture.Root,
            ["userlib", "userlib@[1.2.0]"],
            remove: ["other"],
            storeRoot: fixture.StoreDirectory,
            dryRun: true
        );
        var changes = preview.Preview!.Changes;
        Assert.Equal(
            "1.2.0",
            Assert.Single(changes, change => change.Name == "userlib").To
        );
        Assert.Contains(
            changes,
            change => change.Name == "other" && change.Action == "remove"
        );
        Assert.Contains(ConfigLoader.Load(fixture.Root).Sei, spec => spec.Name == "other");
        Assert.Contains(client.ReadLock(fixture.Root)!.Sei, sei => sei.Name == "other");

        client.AddMany(
            fixture.Root,
            ["userlib", "userlib@[1.2.0]"],
            remove: ["other"],
            storeRoot: fixture.StoreDirectory
        );

        AssertUserlib(fixture, "1.2.0", "[1.2.0]");
        Assert.DoesNotContain(client.ReadLock(fixture.Root)!.Sei, sei => sei.Name == "other");
        Assert.DoesNotContain(ConfigLoader.Load(fixture.Root).Sei, spec => spec.Name == "other");
        Assert.False(File.Exists(Path.Combine(fixture.Root, "other.txt")));
    }

    [Fact]
    public void AddMany_BareRepeatOnExistingExactRangePreservesRange()
    {
        using var fixture = FixtureWithUserlib();
        var client = new SeikoClient();
        client.Add(fixture.Root, "userlib@[1.2.0]", storeRoot: fixture.StoreDirectory);

        client.AddMany(
            fixture.Root,
            ["userlib", "userlib"],
            storeRoot: fixture.StoreDirectory
        );

        AssertUserlib(fixture, "1.2.0", "[1.2.0]");
    }

    [Fact]
    public void AddMany_ExactThenBareThenDifferentExactUsesLastExplicit()
    {
        using var fixture = FixtureWithUserlib();

        new SeikoClient().AddMany(
            fixture.Root,
            ["userlib@[1.2.0]", "userlib", "userlib@[1.3.0]"],
            storeRoot: fixture.StoreDirectory
        );

        AssertUserlib(fixture, "1.3.0", "[1.3.0]");
    }

    [Fact]
    public void AddMany_BareThenExactPreviewMatchesActual()
    {
        using var previewFixture = FixtureWithUserlib();
        var preview = new SeikoClient().AddMany(
            previewFixture.Root,
            ["userlib", "userlib@[1.2.0]"],
            storeRoot: previewFixture.StoreDirectory,
            dryRun: true
        );

        var planned = Assert.Single(
            preview.Preview!.Changes,
            change => change.Name == "userlib"
        );
        Assert.Equal("1.2.0", planned.To);
        Assert.Empty(ConfigLoader.Load(previewFixture.Root).Sei);
        Assert.Null(new SeikoClient().ReadLock(previewFixture.Root));

        using var actualFixture = FixtureWithUserlib();
        new SeikoClient().AddMany(
            actualFixture.Root,
            ["userlib", "userlib@[1.2.0]"],
            storeRoot: actualFixture.StoreDirectory
        );

        AssertUserlib(actualFixture, "1.2.0", "[1.2.0]");
    }

    [Fact]
    public void CliAdd_BareThenExactKeepsExactVersionAndRange()
    {
        using var fixture = FixtureWithUserlib();

        var (dryStdout, dryStderr, dryExitCode) = Cli.Run([
            "add",
            "userlib",
            "userlib@[1.2.0]",
            "--root",
            fixture.Root,
            "--store",
            fixture.StoreDirectory,
            "--dry-run",
            "--json",
            "--quiet",
        ]);
        Assert.True(dryExitCode == 0, dryStderr);
        using (var document = JsonDocument.Parse(dryStdout))
        {
            var changes = document.RootElement.GetProperty("data").GetProperty("lockChanges");
            var planned = Assert.Single(
                changes.EnumerateArray(),
                change => change.GetProperty("name").GetString() == "userlib"
            );
            Assert.Equal("1.2.0", planned.GetProperty("to").GetString());
        }
        Assert.Empty(ConfigLoader.Load(fixture.Root).Sei);
        Assert.Null(new SeikoClient().ReadLock(fixture.Root));

        var (stdout, stderr, exitCode) = Cli.Run([
            "add",
            "userlib",
            "userlib@[1.2.0]",
            "--root",
            fixture.Root,
            "--store",
            fixture.StoreDirectory,
            "--json",
            "--quiet",
        ]);

        Assert.True(exitCode == 0, stdout + stderr);
        AssertUserlib(fixture, "1.2.0", "[1.2.0]");
    }

    [Fact]
    public void McpAdd_BareThenExactKeepsExactVersionAndRange()
    {
        using var fixture = FixtureWithUserlib();
        var server = new SeikoMcpServer(fixture.Root, allowMutations: true);

        var dry = TestMcp.CallTool(
            server,
            "add",
            new JsonObject
            {
                ["root"] = fixture.Root,
                ["store"] = fixture.StoreDirectory,
                ["specs"] = new JsonArray("userlib", "userlib@[1.2.0]"),
                ["dryRun"] = true,
            }
        );
        Assert.False(dry["isError"]!.GetValue<bool>(), TestMcp.ToolText(dry));
        Assert.Empty(ConfigLoader.Load(fixture.Root).Sei);
        Assert.Null(new SeikoClient().ReadLock(fixture.Root));

        var result = TestMcp.CallTool(
            server,
            "add",
            new JsonObject
            {
                ["root"] = fixture.Root,
                ["store"] = fixture.StoreDirectory,
                ["specs"] = new JsonArray("userlib", "userlib@[1.2.0]"),
            }
        );
        Assert.False(result["isError"]!.GetValue<bool>(), TestMcp.ToolText(result));
        AssertUserlib(fixture, "1.2.0", "[1.2.0]");
    }
}

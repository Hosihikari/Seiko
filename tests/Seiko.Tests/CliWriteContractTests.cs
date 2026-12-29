using System.Text.Json.Nodes;
using Xunit;

namespace Seiko.Tests;

public sealed class CliWriteContractTests
{
    [Fact]
    public void CliDoctor_OnlyCleanDeletesLeftovers()
    {
        using var fixture = new Fixture();
        fixture.WriteConfig("win-x64");
        var partial = Path.Combine(fixture.StoreDirectory, ".partial", "demo.part");
        Directory.CreateDirectory(Path.GetDirectoryName(partial)!);
        File.WriteAllText(partial, "resume-me");

        var (reportOut, reportErr, reportCode) = Cli.Run([
            "doctor",
            "--root",
            fixture.Root,
            "--store",
            fixture.StoreDirectory,
            "--json",
            "--quiet",
        ]);
        Assert.True(reportCode == 0, $"exit {reportCode}\nstderr:\n{reportErr}\nstdout:\n{reportOut}");
        Assert.Equal("resume-me", File.ReadAllText(partial));
        var report = JsonNode.Parse(reportOut)!["data"]!.AsObject();
        Assert.Contains(report["findings"]!.AsArray(), finding =>
            finding!["code"]!.GetValue<string>() == "partial"
        );
        Assert.Equal(0, report["cleanCount"]!.GetValue<int>());

        var (cleanOut, cleanErr, cleanCode) = Cli.Run([
            "doctor",
            "--clean",
            "--root",
            fixture.Root,
            "--store",
            fixture.StoreDirectory,
            "--json",
            "--quiet",
        ]);
        Assert.True(cleanCode == 0, $"exit {cleanCode}\nstderr:\n{cleanErr}\nstdout:\n{cleanOut}");
        Assert.False(File.Exists(partial));
        Assert.Equal(1, JsonNode.Parse(cleanOut)!["data"]!["cleanCount"]!.GetValue<int>());
    }

    [Fact]
    public void CliIndexCatalog_WriteAndCheckShareTheSameCatalog()
    {
        using var fixture = new Fixture();
        fixture.AddSei(
            "hello",
            new VersionFixture
            {
                Version = "1.0.0",
                Artifacts = [new ArtifactFixture()],
            }
        );
        var catalog = Path.Combine(fixture.SourceDirectory, "catalog.json");
        File.WriteAllText(catalog, "sentinel-catalog");

        var (checkOut, checkErr, checkCode) = Cli.Run([
            "index",
            "catalog",
            fixture.SourceDirectory,
            "--check",
            "--json",
            "--quiet",
        ]);
        Assert.True(checkCode == 1, $"exit {checkCode}\nstderr:\n{checkErr}\nstdout:\n{checkOut}");
        Assert.Equal("sentinel-catalog", File.ReadAllText(catalog));
        var stale = JsonNode.Parse(checkOut)!["data"]!.AsObject();
        Assert.True(stale["stale"]!.GetValue<bool>());
        Assert.False(stale["wrote"]!.GetValue<bool>());

        var (writeOut, writeErr, writeCode) = Cli.Run([
            "index",
            "catalog",
            fixture.SourceDirectory,
            "--json",
            "--quiet",
        ]);
        Assert.True(
            writeCode == 0,
            $"exit {writeCode}\nstderr:\n{writeErr}\nstdout:\n{writeOut}"
        );
        var written = JsonNode.Parse(writeOut)!["data"]!.AsObject();
        Assert.True(written["stale"]!.GetValue<bool>());
        Assert.True(written["wrote"]!.GetValue<bool>());
        Assert.NotNull(CatalogFile.TryRead(catalog));
        Assert.Single(CatalogFile.TryRead(catalog)!.Sei);

        var (freshOut, freshErr, freshCode) = Cli.Run([
            "index",
            "catalog",
            fixture.SourceDirectory,
            "--check",
            "--json",
            "--quiet",
        ]);
        Assert.True(
            freshCode == 0,
            $"exit {freshCode}\nstderr:\n{freshErr}\nstdout:\n{freshOut}"
        );
        var fresh = JsonNode.Parse(freshOut)!["data"]!.AsObject();
        Assert.False(fresh["stale"]!.GetValue<bool>());
        Assert.False(fresh["wrote"]!.GetValue<bool>());
    }

    [Fact]
    public void CliDryRun_AllPreviewCommandsLeaveTheFixtureUnchanged()
    {
        using var scenario = WriteScenario.Create();
        var fixture = scenario.Fixture;
        var before = scenario.Signature();
        string[][] commands =
        [
            [
                "add",
                "extra",
                "--dry-run",
                "--json",
                "--quiet",
                "--root",
                fixture.Root,
                "--store",
                fixture.StoreDirectory,
            ],
            [
                "remove",
                "hello",
                "--dry-run",
                "--json",
                "--quiet",
                "--root",
                fixture.Root,
                "--store",
                fixture.StoreDirectory,
            ],
            [
                "update",
                "hello",
                "--dry-run",
                "--json",
                "--quiet",
                "--root",
                fixture.Root,
                "--store",
                fixture.StoreDirectory,
            ],
            [
                "sync",
                "--dry-run",
                "--json",
                "--quiet",
                "--root",
                fixture.Root,
                "--store",
                fixture.StoreDirectory,
            ],
            [
                "rollback",
                "--to",
                "1",
                "--dry-run",
                "--json",
                "--quiet",
                "--root",
                fixture.Root,
                "--store",
                fixture.StoreDirectory,
            ],
        ];

        foreach (var command in commands)
        {
            var (stdout, stderr, exitCode) = Cli.Run(command);
            Assert.True(
                exitCode == 0,
                $"{string.Join(' ', command)}: exit {exitCode}\nstderr:\n{stderr}\nstdout:\n{stdout}"
            );
            Assert.True(
                string.IsNullOrEmpty(stderr),
                $"{string.Join(' ', command)}: stderr:\n{stderr}"
            );
        }

        Assert.Equal(before, scenario.Signature());
        Assert.False(Directory.Exists(scenario.FreshRoot));
    }
}

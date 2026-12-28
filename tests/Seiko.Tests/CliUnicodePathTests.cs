using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using Xunit;

namespace Seiko.Tests;

public sealed class CliUnicodePathTests
{
    [Fact]
    public void CliAdd_FromIndexRejectsNormalizationEquivalentPaths()
    {
        using var fixture = DuplicateIndexFixture();

        var (stdout, stderr, exitCode) = Cli.Run([
            "add",
            "uni",
            "--root",
            fixture.Root,
            "--store",
            fixture.StoreDirectory,
            "--json",
            "--quiet",
        ]);

        AssertCliConflict(stdout, stderr, exitCode);
        Assert.False(File.Exists(Path.Combine(fixture.Root, "caf\u00e9.txt")));
        Assert.False(File.Exists(Path.Combine(fixture.Root, "cafe\u0301.txt")));
    }

    [Fact]
    public void CliAdd_FromOriginRejectsNormalizationEquivalentPaths()
    {
        using var fixture = new Fixture();
        fixture.WriteConfig("win-x64");
        var path = WriteDuplicateOrigin(fixture, "uni");

        var (stdout, stderr, exitCode) = Cli.Run([
            "add",
            fixture.Rel(path),
            "--root",
            fixture.Root,
            "--store",
            fixture.StoreDirectory,
            "--json",
            "--quiet",
        ]);

        AssertCliConflict(stdout, stderr, exitCode);
        Assert.False(File.Exists(Path.Combine(fixture.Root, "caf\u00e9.txt")));
        Assert.False(File.Exists(Path.Combine(fixture.Root, "cafe\u0301.txt")));
    }

    [Fact]
    public void CliSyncFrozenRejectsNormalizationEquivalentPaths()
    {
        using var fixture = DuplicateIndexFixture(withSpec: true);
        WriteLock(fixture, "uni");

        var (stdout, stderr, exitCode) = Cli.Run([
            "sync",
            "--frozen",
            "--root",
            fixture.Root,
            "--store",
            fixture.StoreDirectory,
            "--json",
            "--quiet",
        ]);

        AssertCliConflict(stdout, stderr, exitCode);
    }

    [Fact]
    public void CliIndexVerifyRejectsNormalizationEquivalentArtifactPaths()
    {
        using var fixture = DuplicateIndexFixture();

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
        var data = JsonNode.Parse(stdout)!["data"]!.AsObject();
        Assert.Equal(1, data["errors"]!.GetValue<int>());
        Assert.Contains(
            data["findings"]!.AsArray(),
            finding =>
                finding!["code"]!.GetValue<string>() == "artifact-path"
                && finding["message"]!
                    .GetValue<string>()
                    .Contains("Unicode normalization", StringComparison.Ordinal)
        );
    }

    [Fact]
    public void CliAdd_AcceptsCanonicallyDistinctUnicodePaths()
    {
        using var fixture = new Fixture();
        fixture.AddSei(
            "uni",
            new VersionFixture
            {
                Version = "1.0.0",
                Artifacts =
                [
                    new ArtifactFixture
                    {
                        Files =
                        {
                            ["caf\u00e9.txt"] = "nfc",
                            ["cafe.txt"] = "plain",
                            ["\ufb01.txt"] = "ligature",
                            ["fi.txt"] = "ascii",
                        },
                    },
                ],
            }
        );
        fixture.WriteConfig("win-x64");

        var (stdout, stderr, exitCode) = Cli.Run([
            "add",
            "uni",
            "--root",
            fixture.Root,
            "--store",
            fixture.StoreDirectory,
            "--json",
            "--quiet",
        ]);

        Assert.True(exitCode == 0, $"exit {exitCode}\nstderr:\n{stderr}\nstdout:\n{stdout}");
        Assert.Equal(
            "nfc",
            File.ReadAllText(Path.Combine(fixture.Root, "caf\u00e9.txt"))
        );
        Assert.Equal("plain", File.ReadAllText(Path.Combine(fixture.Root, "cafe.txt")));
        Assert.Equal(
            "ligature",
            File.ReadAllText(Path.Combine(fixture.Root, "\ufb01.txt"))
        );
        Assert.Equal("ascii", File.ReadAllText(Path.Combine(fixture.Root, "fi.txt")));
    }

    private static Fixture DuplicateIndexFixture(bool withSpec = false)
    {
        var fixture = new Fixture();
        fixture.AddSei(
            "uni",
            new VersionFixture
            {
                Version = "1.0.0",
                Artifacts =
                [
                    new ArtifactFixture
                    {
                        Files =
                        {
                            ["caf\u00e9.txt"] = "nfc",
                            ["cafe\u0301.txt"] = "nfd",
                        },
                    },
                ],
            }
        );
        if (withSpec)
        {
            fixture.WriteConfig("win-x64", new SpecFixture("uni", "[1.0.0]"));
        }
        else
        {
            fixture.WriteConfig("win-x64");
        }

        return fixture;
    }

    private static string WriteDuplicateOrigin(Fixture fixture, string name)
    {
        var manifest = new SeiManifest
        {
            SchemaVersion = SeiManifest.CurrentSchemaVersion,
            Name = name,
            Version = "1.0.0",
            Artifact = new ArtifactManifest { Layout = "root" },
        };
        var bytes = JsonSerializer.SerializeToUtf8Bytes(
            manifest,
            SeikoJsonContext.Default.SeiManifest
        );
        var archive = Fixture.Zip(
            new Dictionary<string, byte[]>(StringComparer.Ordinal)
            {
                ["sei.json"] = bytes,
                ["caf\u00e9.txt"] = Encoding.UTF8.GetBytes("nfc"),
                ["cafe\u0301.txt"] = Encoding.UTF8.GetBytes("nfd"),
            }
        );
        var directory = Path.Combine(fixture.Root, "dist");
        Directory.CreateDirectory(directory);
        File.WriteAllBytes(Path.Combine(directory, name + ".sei"), archive);
        return Path.Combine("dist", name + ".sei");
    }

    private static void WriteLock(Fixture fixture, string name)
    {
        var index = JsonSerializer.Deserialize<SeiIndex>(
            File.ReadAllBytes(Path.Combine(fixture.SourceDirectory, "sei", name + ".json")),
            SeikoJsonContext.Default.SeiIndex
        )!;
        var artifact = index.Versions.Single().Artifacts.Single();
        LockFile.Write(
            Path.Combine(fixture.Root, "seiko.lock.json"),
            new SeikoLock
            {
                Target = new PlatformInfo { Rid = "win-x64" },
                Sources = ["local"],
                Sei =
                [
                    new LockedSei
                    {
                        Name = name,
                        Version = "1.0.0",
                        Source = "local",
                        Direct = true,
                        Artifact = new LockedArtifact
                        {
                            Sha256 = artifact.Source.Sha256,
                            Rid = artifact.Rid,
                        },
                    },
                ],
            }
        );
    }

    private static void AssertCliConflict(string stdout, string stderr, int exitCode)
    {
        Assert.True(exitCode == 1, $"exit {exitCode}\nstderr:\n{stderr}\nstdout:\n{stdout}");
        var envelope = JsonNode.Parse(stdout)!.AsObject();
        var error = envelope["error"]!.AsObject();
        Assert.Equal("io", error["code"]!.GetValue<string>());
        Assert.Contains(
            "Unicode normalization",
            error["message"]!.GetValue<string>(),
            StringComparison.Ordinal
        );
    }
}

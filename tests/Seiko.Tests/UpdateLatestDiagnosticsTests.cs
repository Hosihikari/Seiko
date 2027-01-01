using Xunit;

namespace Seiko.Tests;

// I06: strict latest failures that stop before the coverage comparison still
// name every blocking platform and keep the solver's original reason.
public sealed class UpdateLatestDiagnosticsTests
{
    private static Fixture ExplicitTargetConflictFixture()
    {
        var fixture = new Fixture();
        fixture.AddSei(
            "alpha",
            new VersionFixture
            {
                Version = "1.0.0",
                Artifacts =
                [
                    new ArtifactFixture
                    {
                        Rid = "win-x64",
                        Files = { ["alpha.txt"] = "one-win" },
                    },
                    new ArtifactFixture
                    {
                        Rid = "linux-x64",
                        Files = { ["alpha.txt"] = "one-linux" },
                    },
                ],
            },
            new VersionFixture
            {
                Version = "2.0.0",
                Artifacts =
                [
                    new ArtifactFixture
                    {
                        Rid = "win-x64",
                        Files = { ["alpha.txt"] = "two-win" },
                    },
                    new ArtifactFixture
                    {
                        Rid = "linux-x64",
                        Files = { ["alpha.txt"] = "two-linux" },
                        Conflicts = [new DepFixture("beta", "[1.0.0]")],
                    },
                ],
            }
        );
        fixture.AddSei(
            "beta",
            new VersionFixture
            {
                Version = "1.0.0",
                Artifacts = [new ArtifactFixture { Files = { ["beta.txt"] = "beta" } }],
            }
        );
        fixture.WriteConfig(
            "win-x64",
            new SpecFixture("alpha", "*"),
            new SpecFixture("beta", "[1.0.0]")
        );
        new SeikoClient().Lock(
            fixture.Root,
            fixture.StoreDirectory,
            rids: ["win-x64", "linux-x64"]
        );
        return fixture;
    }

    [Fact]
    public void UpdateLatest_ExplicitTargetConflict_ReportsBlockingRidAndOriginalReason()
    {
        using var fixture = ExplicitTargetConflictFixture();
        var configPath = Path.Combine(fixture.Root, "seiko.conf");
        var lockPath = Path.Combine(fixture.Root, "seiko.lock");
        var configBefore = File.ReadAllBytes(configPath);
        var lockBefore = File.ReadAllBytes(lockPath);

        var error = Assert.Throws<SeikoException>(() =>
            new SeikoClient().Update(
                fixture.Root,
                "alpha",
                latest: true,
                storeRoot: fixture.StoreDirectory
            )
        );

        Assert.Equal("resolve", error.Code);
        Assert.Contains(
            "explicit target platform 'linux-x64' has no solution: "
                + "artifact conflict: alpha 2.0.0 cannot coexist with beta 1.0.0",
            error.Message
        );
        Assert.Equal(configBefore, File.ReadAllBytes(configPath));
        Assert.Equal(lockBefore, File.ReadAllBytes(lockPath));
    }

    [Fact]
    public void CliUpdateLatest_ExplicitTargetConflict_ErrorNamesBlockingRidAndReason()
    {
        using var fixture = ExplicitTargetConflictFixture();

        var (_, stderr, exitCode) = Cli.Run([
            "update",
            "alpha",
            "--latest",
            "--root",
            fixture.Root,
            "--store",
            fixture.StoreDirectory,
            "--quiet",
        ]);

        Assert.Equal(1, exitCode);
        Assert.Contains(
            "explicit target platform 'linux-x64' has no solution: "
                + "artifact conflict: alpha 2.0.0 cannot coexist with beta 1.0.0",
            stderr
        );
    }

    [Fact]
    public void UpdateLatest_AllPlatformsUnsolvable_ReportsEveryBlockingRidAndReason()
    {
        using var fixture = new Fixture();
        fixture.AddSei(
            "alpha",
            new VersionFixture
            {
                Version = "1.0.0",
                Artifacts =
                [
                    new ArtifactFixture
                    {
                        Rid = "win-x64",
                        Files = { ["alpha.txt"] = "one-win" },
                    },
                    new ArtifactFixture
                    {
                        Rid = "linux-x64",
                        Files = { ["alpha.txt"] = "one-linux" },
                    },
                ],
            },
            new VersionFixture
            {
                Version = "2.0.0",
                Artifacts =
                [
                    new ArtifactFixture
                    {
                        Rid = "win-x64",
                        Files = { ["alpha.txt"] = "two-win" },
                        Conflicts = [new DepFixture("beta", "[1.0.0]")],
                    },
                    new ArtifactFixture
                    {
                        Rid = "linux-x64",
                        Files = { ["alpha.txt"] = "two-linux" },
                        Conflicts = [new DepFixture("gamma", "[1.0.0]")],
                    },
                ],
            }
        );
        foreach (var name in new[] { "beta", "gamma" })
        {
            fixture.AddSei(
                name,
                new VersionFixture
                {
                    Version = "1.0.0",
                    Artifacts =
                    [
                        new ArtifactFixture
                        {
                            Files = { [name + ".txt"] = name },
                        },
                    ],
                }
            );
        }
        fixture.WriteConfig(
            "win-x64",
            new SpecFixture("alpha", "*"),
            new SpecFixture("beta", "[1.0.0]"),
            new SpecFixture("gamma", "[1.0.0]")
        );
        new SeikoClient().Lock(fixture.Root, fixture.StoreDirectory);

        var error = Assert.Throws<SeikoException>(() =>
            new SeikoClient().Update(
                fixture.Root,
                "alpha",
                latest: true,
                storeRoot: fixture.StoreDirectory
            )
        );

        Assert.Equal("resolve", error.Code);
        Assert.Contains(
            "linux-x64: artifact conflict: alpha 2.0.0 cannot coexist with gamma 1.0.0",
            error.Message
        );
        Assert.Contains(
            "win-x64: artifact conflict: alpha 2.0.0 cannot coexist with beta 1.0.0",
            error.Message
        );
        Assert.Contains("Other: no artifact of alpha 2.0.0 matches rid 'Other'", error.Message);
    }

    [Fact]
    public void UpdateLatest_ExplicitMultiTargetConflict_ReportsEveryBlockingRidAndReason()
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
                        Rid = "linux-x64",
                        Files = { ["demo.txt"] = "one-linux" },
                    },
                    new ArtifactFixture
                    {
                        Rid = "win-x64",
                        Files = { ["demo.txt"] = "one-win" },
                    },
                ],
            },
            new VersionFixture
            {
                Version = "2.0.0",
                Artifacts =
                [
                    new ArtifactFixture
                    {
                        Rid = "linux-x64",
                        Files = { ["demo.txt"] = "two-linux" },
                        Dependencies = [new DepFixture("helper-linux", "[2.0.0]")],
                    },
                    new ArtifactFixture
                    {
                        Rid = "win-x64",
                        Files = { ["demo.txt"] = "two-win" },
                        Dependencies = [new DepFixture("helper-win", "[2.0.0]")],
                    },
                ],
            }
        );
        foreach (var name in new[] { "helper-linux", "helper-win" })
        {
            fixture.AddSei(
                name,
                new VersionFixture
                {
                    Version = "1.0.0",
                    Artifacts =
                    [
                        new ArtifactFixture
                        {
                            Files = { [name + ".txt"] = name },
                        },
                    ],
                }
            );
        }
        fixture.WriteConfig("win-x64", new SpecFixture("demo", "[1.0.0]"));
        var client = new SeikoClient();
        client.Lock(fixture.Root, fixture.StoreDirectory, rids: ["linux-x64", "win-x64"]);
        var configPath = Path.Combine(fixture.Root, "seiko.conf");
        var lockPath = Path.Combine(fixture.Root, "seiko.lock");
        var configBefore = File.ReadAllBytes(configPath);
        var lockBefore = File.ReadAllBytes(lockPath);

        var error = Assert.Throws<SeikoException>(() =>
            client.Update(
                fixture.Root,
                "demo",
                latest: true,
                storeRoot: fixture.StoreDirectory
            )
        );

        Assert.Equal("resolve", error.Code);
        Assert.Contains(
            "explicit target platform 'linux-x64' has no solution: "
                + "version conflict for helper-linux",
            error.Message
        );
        Assert.Contains(
            "explicit target platform 'win-x64' has no solution: "
                + "version conflict for helper-win",
            error.Message
        );
        Assert.Equal("hint.resolve", error.HintKey);
        Assert.Equal(configBefore, File.ReadAllBytes(configPath));
        Assert.Equal(lockBefore, File.ReadAllBytes(lockPath));
    }
}

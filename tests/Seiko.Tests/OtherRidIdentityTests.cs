using Xunit;

namespace Seiko.Tests;

// I07: a real concrete RID named "other" and the abstract Other category are
// distinct platform identities in audit grouping, lock previews and human
// output.
public sealed class OtherRidIdentityTests
{
    private static Fixture OtherIdentityFixture()
    {
        var fixture = new Fixture();
        fixture.AddSei(
            "demo",
            new VersionFixture
            {
                Version = "1.0.0",
                Advisory = new AdvisoryInfo { Severity = "high" },
                Artifacts =
                [
                    new ArtifactFixture
                    {
                        Files = { ["demo.txt"] = "any-one" },
                        Dependencies = [new DepFixture("shared", "*")],
                    },
                    new ArtifactFixture
                    {
                        Rid = "other",
                        Files = { ["demo.txt"] = "other-one" },
                        Dependencies =
                        [
                            new DepFixture("shared", "*"),
                            new DepFixture("only", "*"),
                        ],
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
                        Files = { ["demo.txt"] = "any-two" },
                        Dependencies = [new DepFixture("shared", "*")],
                    },
                    new ArtifactFixture
                    {
                        Rid = "other",
                        Files = { ["demo.txt"] = "other-two" },
                        Dependencies =
                        [
                            new DepFixture("shared", "*"),
                            new DepFixture("only", "*"),
                        ],
                    },
                ],
            }
        );
        foreach (var name in new[] { "shared", "only" })
        {
            fixture.AddSei(
                name,
                new VersionFixture
                {
                    Version = "1.0.0",
                    Artifacts =
                    [
                        new ArtifactFixture { Files = { [name + ".txt"] = name } },
                    ],
                }
            );
        }
        fixture.WriteConfig("win-x64", new SpecFixture("demo", "[1.0.0]"));
        new SeikoClient().Sync(fixture.Root, fixture.StoreDirectory);
        var lockFile = Seiko.LockV3.LockFile.Read(
            Path.Combine(fixture.Root, "seiko.lock")
        )!;
        Assert.Equal(["other"], lockFile.Coverage!.Supported);
        Assert.True(lockFile.Coverage.Other);
        return fixture;
    }

    private static (string Stdout, string Stderr, int ExitCode) RunCli(
        Fixture fixture,
        params string[] args
    ) =>
        Cli.Run(
            args.Concat(["--quiet"]).ToArray(),
            new Dictionary<string, string> { ["SEIKO_STORE"] = fixture.StoreDirectory }
        );

    [Fact]
    public void Audit_KeepsConcreteRidOtherSeparateFromAbstractOther()
    {
        using var fixture = OtherIdentityFixture();

        var result = new SeikoClient().AuditQuery(
            fixture.Root,
            storeRoot: fixture.StoreDirectory
        );

        var finding = Assert.Single(result.Findings);
        Assert.Equal("demo", finding.Name);
        Assert.Equal(["other", "Other"], finding.Platforms);
    }

    [Fact]
    public void LockPreview_KeepsConcreteRidOtherSeparateFromAbstractOther()
    {
        using var fixture = OtherIdentityFixture();
        fixture.WriteConfig("win-x64", new SpecFixture("demo", "[2.0.0]"));
        var client = new SeikoClient();

        var preview = client.Lock(
            fixture.Root,
            fixture.StoreDirectory,
            dryRun: true
        );

        var platforms = preview
            .LockChanges.Where(change => change.Action == "update" && change.Name == "demo")
            .Select(change => change.Platform!)
            .OrderBy(platform => platform, StringComparer.Ordinal)
            .ToArray();
        Assert.Equal(["Other", "other"], platforms);

        var (human, stderr, exitCode) = RunCli(
            fixture,
            "lock",
            "--dry-run",
            "--root",
            fixture.Root,
            "--store",
            fixture.StoreDirectory
        );
        Assert.Equal(0, exitCode);
        Assert.True(string.IsNullOrEmpty(stderr), stderr);
        var lines = human.Split('\n');
        Assert.Contains(
            lines,
            line => line.TrimStart().StartsWith("Other ", StringComparison.Ordinal)
        );
        Assert.Contains(
            lines,
            line => line.TrimStart().StartsWith("other ", StringComparison.Ordinal)
        );
    }

    [Fact]
    public void HumanAllPlatformOutputs_KeepConcreteRidOtherSeparateFromAbstractOther()
    {
        using var fixture = OtherIdentityFixture();

        var (list, listErr, listExit) = RunCli(
            fixture,
            "list",
            "--root",
            fixture.Root,
            "--all-platforms"
        );
        Assert.Equal(0, listExit);
        Assert.True(string.IsNullOrEmpty(listErr), listErr);
        Assert.Equal(1, list.Split('\n').Count(line => line.Trim() == "[other]"));
        Assert.Equal(1, list.Split('\n').Count(line => line.Trim() == "[Other]"));

        var (tree, treeErr, treeExit) = RunCli(
            fixture,
            "tree",
            "--root",
            fixture.Root,
            "--all-platforms"
        );
        Assert.Equal(0, treeExit);
        Assert.True(string.IsNullOrEmpty(treeErr), treeErr);
        Assert.Equal(1, tree.Split('\n').Count(line => line.Trim() == "[other]"));
        Assert.Equal(1, tree.Split('\n').Count(line => line.Trim() == "[Other]"));

        var (why, whyErr, whyExit) = RunCli(
            fixture,
            "why",
            "shared",
            "--root",
            fixture.Root,
            "--all-platforms"
        );
        Assert.Equal(0, whyExit);
        Assert.True(string.IsNullOrEmpty(whyErr), whyErr);
        Assert.Contains("[other, Other]", why);

        var (outdated, outdatedErr, outdatedExit) = RunCli(
            fixture,
            "outdated",
            "--root",
            fixture.Root,
            "--all-platforms"
        );
        Assert.Equal(0, outdatedExit);
        Assert.True(string.IsNullOrEmpty(outdatedErr), outdatedErr);
        Assert.Equal(1, outdated.Split('\n').Count(line => line.Trim() == "[other]"));
        Assert.Equal(1, outdated.Split('\n').Count(line => line.Trim() == "[Other]"));
    }
}

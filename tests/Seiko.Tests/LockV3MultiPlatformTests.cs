using System.Text;
using Seiko.LockV3;
using Xunit;
using V3 = Seiko.LockV3;
using V2Lock = Seiko.SeikoLock;

namespace Seiko.Tests;

public sealed class LockV3MultiPlatformTests
{
    [Fact]
    public void WildcardProject_OmitsTargetAndCoverage()
    {
        using var fixture = new Fixture();
        fixture.AddSei(
            "demo",
            Version(
                "1.0.0",
                Art(content: "base")
            )
        );
        fixture.WriteConfig("win-x64", new SpecFixture("demo"));

        var result = Resolve(fixture);

        Assert.Null(result.Lock.Target);
        Assert.Null(result.Lock.Coverage);
        Assert.Equal(["demo"], result.Lock.Direct);
        var demo = Assert.Single(result.Lock.Sei);
        Assert.Equal("demo", demo.Name);
        Assert.Equal("1.0.0", demo.Version);
        Assert.Equal("local", demo.Source);
        var artifact = Assert.Single(demo.Artifacts);
        Assert.Null(artifact.Rid);
        Assert.Null(artifact.When);
        Assert.Equal(
            result.Find(ResolutionTarget.Other)!.Resolved.Single().Artifact.Source.Sha256.ToLowerInvariant(),
            artifact.Sha256
        );
        var other = Assert.Single(result.Platforms);
        Assert.Equal(ResolutionTarget.Other, other.Target);
        Assert.True(other.Supported);
        Assert.True(result.Lock.Slice("win-x64").Supported);
        Assert.True(result.Lock.Slice(ResolutionTarget.Other).Supported);

        var first = V3.LockFile.Serialize(result.Lock);
        var second = V3.LockFile.Serialize(V3.LockFile.Parse(first));
        Assert.Equal(first, second);
        Assert.DoesNotContain("\r", first);
    }

    [Fact]
    public void EquivalentRidSpellings_AreNormalizedAndDeduplicated()
    {
        using var fixture = new Fixture();
        fixture.AddSei(
            "demo",
            Version("1.0.0", Art(" WIN-X64 ", "win"))
        );
        fixture.WriteConfig("win-x64", new SpecFixture("demo"));

        var result = Resolve(fixture);

        var coverage = Assert.IsType<V3.LockCoverage>(result.Lock.Coverage);
        Assert.Equal(["win-x64"], coverage.Supported);
        Assert.False(coverage.Other);
        Assert.Equal(1, result.Platforms.Count(p => !p.Target.IsOther));
        var artifact = Assert.Single(result.Lock.Sei.Single().Artifacts);
        Assert.Equal("win-x64", artifact.Rid);
        Assert.Null(artifact.When);
        Assert.True(result.Lock.Slice("WIN-X64").Supported);
    }

    [Fact]
    public void SameVersion_SelectsConcreteArtifactPerPlatform_WithOtherWildcard()
    {
        using var fixture = new Fixture();
        fixture.AddSei(
            "demo",
            Version(
                "1.0.0",
                Art(content: "any"),
                Art("linux-x64", "linux"),
                Art("win-x64", "win")
            )
        );
        fixture.WriteConfig("win-x64", new SpecFixture("demo"));

        var result = Resolve(fixture);

        Assert.Null(result.Lock.Target);
        var coverage = Assert.IsType<V3.LockCoverage>(result.Lock.Coverage);
        Assert.Equal(["linux-x64", "win-x64"], coverage.Supported);
        Assert.Empty(coverage.Unsupported);
        Assert.True(coverage.Other);

        var other = result.Find(ResolutionTarget.Other)!;
        var linux = result.Find("linux-x64")!;
        var win = result.Find("win-x64")!;
        Assert.True(other.Supported);
        Assert.True(linux.Supported);
        Assert.True(win.Supported);
        Assert.Equal("any", ArtifactContent(fixture, other));
        Assert.Equal("linux", ArtifactContent(fixture, linux));
        Assert.Equal("win", ArtifactContent(fixture, win));

        var demo = Assert.Single(result.Lock.Sei);
        Assert.Equal(3, demo.Artifacts.Count);
        var wildcard = demo.Artifacts.Single(a => a.Rid is null);
        Assert.Equal(new V3.LockWhen { Other = true }.Other, wildcard.When!.Other);
        Assert.Empty(wildcard.When.Rids);
        Assert.Equal(
            other.Resolved.Single().Artifact.Source.Sha256.ToLowerInvariant(),
            wildcard.Sha256
        );

        var linuxArtifact = demo.Artifacts.Single(a => a.Rid == "linux-x64");
        Assert.Null(linuxArtifact.When);
        Assert.Equal(
            linux.Resolved.Single().Artifact.Source.Sha256.ToLowerInvariant(),
            linuxArtifact.Sha256
        );
        var winArtifact = demo.Artifacts.Single(a => a.Rid == "win-x64");
        Assert.Null(winArtifact.When);
        Assert.Equal(
            win.Resolved.Single().Artifact.Source.Sha256.ToLowerInvariant(),
            winArtifact.Sha256
        );

        Assert.Equal(
            winArtifact.Sha256,
            result.Lock.Slice("win-x64").Find("demo")!.Artifact.Sha256
        );
        Assert.Equal(
            linuxArtifact.Sha256,
            result.Lock.Slice("linux-x64").Find("demo")!.Artifact.Sha256
        );
        Assert.Equal(
            wildcard.Sha256,
            result.Lock.Slice(ResolutionTarget.Other).Find("demo")!.Artifact.Sha256
        );
        Assert.Equal(
            wildcard.Sha256,
            result.Lock.Slice("freebsd-x64").Find("demo")!.Artifact.Sha256
        );
        Assert.Equal(
            V3.LockFile.Serialize(result.Lock),
            V3.LockFile.Serialize(Resolve(fixture).Lock)
        );
    }

    [Fact]
    public void ConcreteOnlyArtifacts_MakeOtherAndUnnamedPlatformsUnsupported()
    {
        using var fixture = new Fixture();
        fixture.AddSei(
            "demo",
            Version(
                "1.0.0",
                Art("linux-x64", "linux"),
                Art("win-x64", "win")
            )
        );
        fixture.WriteConfig("win-x64", new SpecFixture("demo"));

        var result = Resolve(fixture);

        Assert.Null(result.Lock.Target);
        var coverage = Assert.IsType<V3.LockCoverage>(result.Lock.Coverage);
        Assert.Equal(["linux-x64", "win-x64"], coverage.Supported);
        Assert.Empty(coverage.Unsupported);
        Assert.False(coverage.Other);
        var other = result.Find(ResolutionTarget.Other)!;
        Assert.False(other.Supported);
        Assert.NotNull(other.Problem);
        Assert.True(result.Lock.Slice("linux-x64").Supported);
        Assert.True(result.Lock.Slice("win-x64").Supported);
        Assert.False(result.Lock.Slice(ResolutionTarget.Other).Supported);
        Assert.False(result.Lock.Slice("osx-arm64").Supported);

        var demo = Assert.Single(result.Lock.Sei);
        Assert.All(demo.Artifacts, artifact => Assert.Null(artifact.When));
        Assert.Equal(2, demo.Artifacts.Count);
    }

    [Fact]
    public void Composer_OmittedWhenSpansOnlySolvedPlatforms()
    {
        using var fixture = new Fixture();
        fixture.AddSei(
            "native",
            Version("1.0.0", Art("win-x64", "native"))
        );
        fixture.AddSei(
            "demo",
            Version(
                "1.0.0",
                Art(
                    content: "any",
                    dependencies: [new DepFixture("native", "[1.0.0]")]
                )
            )
        );
        fixture.WriteConfig("win-x64", new SpecFixture("demo"));

        var result = Resolve(fixture);

        var coverage = Assert.IsType<V3.LockCoverage>(result.Lock.Coverage);
        Assert.Equal(["win-x64"], coverage.Supported);
        Assert.False(coverage.Other);
        var demo = result.Lock.Sei.Single(item => item.Name == "demo");
        var wildcard = Assert.Single(demo.Artifacts);
        Assert.Null(wildcard.Rid);
        Assert.Null(wildcard.When);
        Assert.True(result.Lock.Slice("win-x64").Supported);
        Assert.False(result.Lock.Slice(V3.ResolutionTarget.Other).Supported);

        using var wildcardFixture = new Fixture();
        wildcardFixture.AddSei("demo", Version("1.0.0", Art(content: "any")));
        wildcardFixture.WriteConfig("win-x64", new SpecFixture("demo"));
        var universal = Resolve(wildcardFixture);
        var other = universal.Find(V3.ResolutionTarget.Other)!;
        var composed = V3.LockComposer.Compose(
            ConfigLoader.Load(wildcardFixture.Root).Sei,
            target: null,
            new V3.LockCoverage
            {
                Unsupported = ["linux-x64"],
                Other = true,
            },
            [new V3.ComposedPlatform(V3.ResolutionTarget.Other, other.Resolved)]
        );
        var composedWildcard = Assert.Single(Assert.Single(composed.Sei).Artifacts);
        Assert.Null(composedWildcard.When);
        Assert.True(composed.Slice("win-x64").Supported);
        Assert.False(composed.Slice("linux-x64").Supported);
        Assert.True(composed.Slice(V3.ResolutionTarget.Other).Supported);
    }

    [Fact]
    public void ExplicitTargets_AreCanonicalizedAndExcludeOutsidePlatforms()
    {
        using var fixture = new Fixture();
        fixture.AddSei(
            "demo",
            Version(
                "1.0.0",
                Art(content: "any"),
                Art("linux-x64", "linux"),
                Art("win-x64", "win")
            )
        );
        fixture.WriteConfig("win-x64", new SpecFixture("demo"));

        var result = Resolve(fixture, explicitRids: [" WIN-X64 ", "win-x64"]);

        Assert.NotNull(result.Lock.Target);
        Assert.Equal(["win-x64"], result.Lock.Target!.Rids);
        Assert.Null(result.Lock.Coverage);
        Assert.Equal("local", result.Lock.Sei.Single().Source);
        var artifact = Assert.Single(result.Lock.Sei.Single().Artifacts);
        Assert.Equal("win-x64", artifact.Rid);
        Assert.Null(artifact.When);

        var slice = result.Lock.Slice("win-x64");
        Assert.True(slice.Supported);
        Assert.Equal(
            result.Find("win-x64")!.Resolved.Single().Artifact.Source.Sha256.ToLowerInvariant(),
            slice.Find("demo")!.Artifact.Sha256
        );
        var outside = Assert.Throws<SeikoException>(() => result.Lock.Slice("linux-x64"));
        Assert.Equal("lock", outside.Code);
    }

    [Fact]
    public void ExplicitTarget_UnsupportedPlatformFails()
    {
        using var fixture = new Fixture();
        fixture.AddSei("demo", Version("1.0.0", Art("win-x64", "win")));
        fixture.WriteConfig("win-x64", new SpecFixture("demo"));

        var error = Assert.Throws<SeikoException>(() =>
            Resolve(fixture, explicitRids: ["win-x64", "linux-x64"])
        );

        Assert.Equal("resolve", error.Code);
        Assert.Contains("linux-x64", error.Message);
    }

    [Fact]
    public void ConcreteArtifact_BeatsOldLockWildcardPreference()
    {
        using var fixture = new Fixture();
        fixture.AddSei(
            "demo",
            Version(
                "1.0.0",
                Art(content: "any"),
                Art("win-x64", "win")
            )
        );
        fixture.WriteConfig("win-x64", new SpecFixture("demo"));

        var first = Resolve(fixture);
        var wildcard = first.Find(ResolutionTarget.Other)!.Resolved.Single();
        var oldLock = new V3.SeikoLock
        {
            Direct = ["demo"],
            Sei =
            [
                LockV3Fixture.Package(
                    "demo",
                    artifacts:
                    [
                        LockV3Fixture.Artifact(
                            sha: wildcard.Artifact.Source.Sha256.ToLowerInvariant()
                        ),
                    ]
                ),
            ],
        };

        var result = Resolve(fixture, existingLock: oldLock);

        var coverage = Assert.IsType<V3.LockCoverage>(result.Lock.Coverage);
        Assert.Equal(["win-x64"], coverage.Supported);
        Assert.True(coverage.Other);
        Assert.Equal(
            "win",
            ArtifactContent(fixture, result.Find("win-x64")!)
        );
        Assert.NotEqual(
            wildcard.Artifact.Source.Sha256.ToLowerInvariant(),
            result.Lock.Slice("win-x64").Find("demo")!.Artifact.Sha256
        );
        Assert.Equal(
            wildcard.Artifact.Source.Sha256.ToLowerInvariant(),
            result.Lock.Slice(ResolutionTarget.Other).Find("demo")!.Artifact.Sha256
        );
    }

    [Fact]
    public void ConcreteArtifact_FallsBackToWildcardWhenGraphIsUnsolvable()
    {
        using var fixture = new Fixture();
        fixture.AddSei(
            "lib",
            Version("2.0.0", Art(content: "lib2"))
        );
        fixture.AddSei(
            "demo",
            Version(
                "1.0.0",
                Art(content: "any"),
                Art("win-x64", "win", dependencies: [new DepFixture("lib", "[1.0.0]")])
            )
        );
        fixture.WriteConfig(
            "win-x64",
            new SpecFixture("demo"),
            new SpecFixture("lib")
        );

        var result = Resolve(fixture);

        Assert.Null(result.Lock.Coverage);
        Assert.True(result.Find("win-x64")!.Supported);
        Assert.Equal("any", ArtifactContent(fixture, result.Find("win-x64")!, "demo"));
        Assert.Equal("any", ArtifactContent(fixture, result.Find(ResolutionTarget.Other)!, "demo"));
    }

    [Fact]
    public void ConcreteArtifact_FallsBackWhenTransitiveArtifactIsMissingForTarget()
    {
        using var fixture = new Fixture();
        fixture.AddSei(
            "lib",
            Version("2.0.0", Art("linux-x64", "lib-linux"))
        );
        fixture.AddSei(
            "demo",
            Version(
                "1.0.0",
                Art(content: "any"),
                Art("win-x64", "win", dependencies: [new DepFixture("lib", "[2.0.0]")])
            )
        );
        fixture.WriteConfig("win-x64", new SpecFixture("demo"));

        var result = Resolve(fixture);

        Assert.Null(result.Lock.Coverage);
        Assert.True(result.Find("win-x64")!.Supported);
        Assert.Equal("any", ArtifactContent(fixture, result.Find("win-x64")!));
        Assert.Equal("any", ArtifactContent(fixture, result.Find(ResolutionTarget.Other)!));
        Assert.DoesNotContain(result.Lock.Sei, item => item.Name == "lib");
    }

    [Fact]
    public void ConcreteAmbiguity_DoesNotFallBackToWildcard()
    {
        using var fixture = new Fixture();
        fixture.AddSei(
            "demo",
            Version(
                "1.0.0",
                Art(content: "any"),
                Art("win-x64", "win-a"),
                Art("win-x64", "win-b")
            )
        );
        fixture.WriteConfig("win-x64", new SpecFixture("demo"));

        var error = Assert.Throws<SeikoException>(() => Resolve(fixture));

        Assert.Equal("resolve", error.Code);
        Assert.Contains("ambiguous", error.Message);
        Assert.Contains("demo", error.Message);
    }

    [Fact]
    public void Origin_ConcreteSelectorBeatsWildcardSelector()
    {
        using var fixture = new Fixture();
        fixture.WriteConfig("win-x64", new SpecFixture("demo"));
        fixture.WriteOrigin(
            "demo",
            "1.0.0",
            "bin/demo.txt",
            "selective",
            rid: "win-x64",
            fileName: "demo-win.sei"
        );
        fixture.WriteOrigin(
            "demo",
            "1.0.0",
            "bin/demo.txt",
            "generic",
            rid: null,
            fileName: "demo-any.sei"
        );
        WriteOriginConfig(
            fixture,
            "demo",
            ["dist/demo-win.sei", "dist/demo-any.sei"],
            ["{ rid = \"win-x64\" }", "{ rid = \"*\" }"],
            new SpecFixture("demo")
        );

        var result = Resolve(fixture);

        var coverage = Assert.IsType<V3.LockCoverage>(result.Lock.Coverage);
        Assert.Equal(["win-x64"], coverage.Supported);
        Assert.True(coverage.Other);
        Assert.Equal(
            "dist/demo-win.sei",
            Normalize(result.Find("win-x64")!.Resolved.Single().Artifact.OriginPath!)
        );
        Assert.Equal(
            "dist/demo-any.sei",
            Normalize(result.Find(ResolutionTarget.Other)!.Resolved.Single().Artifact.OriginPath!)
        );

        var winArtifact = result.Lock.Sei.Single().Artifacts.Single(a => a.Rid == "win-x64");
        Assert.Equal("dist/demo-win.sei", winArtifact.OriginPath);
        Assert.Null(winArtifact.When);
        var wildcard = result.Lock.Sei.Single().Artifacts.Single(a => a.Rid is null);
        Assert.Equal("dist/demo-any.sei", wildcard.OriginPath);
        Assert.True(wildcard.When!.Other);
        Assert.Empty(wildcard.When.Rids);
        Assert.Equal(
            "dist/demo-win.sei",
            result.Lock.Slice("win-x64").Find("demo")!.Artifact.OriginPath
        );
        Assert.Equal(
            "dist/demo-any.sei",
            result.Lock.Slice(ResolutionTarget.Other).Find("demo")!.Artifact.OriginPath
        );
    }

    [Fact]
    public void Origin_ConcreteSelectorBeatsArtifactRidSpecificityOfWildcardSelector()
    {
        using var fixture = new Fixture();
        fixture.WriteConfig("win-x64", new SpecFixture("demo"));
        // Concrete selector rank wins even though its manifest artifact is
        // wildcard while the wildcard selector's manifest names win-x64.
        fixture.WriteOrigin(
            "demo",
            "1.0.0",
            "bin/demo.txt",
            "concrete-selector",
            rid: null,
            fileName: "demo-win.sei"
        );
        fixture.WriteOrigin(
            "demo",
            "1.0.0",
            "bin/demo.txt",
            "wildcard-selector",
            rid: "win-x64",
            fileName: "demo-any.sei"
        );
        WriteOriginConfig(
            fixture,
            "demo",
            ["dist/demo-win.sei", "dist/demo-any.sei"],
            ["{ rid = \"win-x64\" }", "{ rid = \"*\" }"],
            new SpecFixture("demo")
        );

        var result = Resolve(fixture);

        var coverage = Assert.IsType<V3.LockCoverage>(result.Lock.Coverage);
        Assert.Equal(["win-x64"], coverage.Supported);
        Assert.False(coverage.Other);
        Assert.Equal(
            "dist/demo-win.sei",
            Normalize(result.Find("win-x64")!.Resolved.Single().Artifact.OriginPath!)
        );
        Assert.False(result.Find(ResolutionTarget.Other)!.Supported);
        var artifact = Assert.Single(result.Lock.Sei.Single().Artifacts);
        Assert.Null(artifact.Rid);
        Assert.Equal("dist/demo-win.sei", artifact.OriginPath);
        Assert.Null(artifact.When);
    }

    [Fact]
    public void Origin_PreferredConcreteSelectorFallsBackWhenGraphIsUnsolvable()
    {
        using var fixture = new Fixture();
        fixture.AddSei("lib", Version("2.0.0", Art(content: "lib")));
        fixture.WriteConfig("win-x64", new SpecFixture("demo"), new SpecFixture("lib"));
        fixture.WriteOrigin(
            "demo",
            "1.0.0",
            "bin/demo.txt",
            "selective",
            rid: "win-x64",
            fileName: "demo-win.sei",
            artifactPrerequisites: [("lib", "[1.0.0]")]
        );
        fixture.WriteOrigin(
            "demo",
            "1.0.0",
            "bin/demo.txt",
            "generic",
            rid: null,
            fileName: "demo-any.sei"
        );
        WriteOriginConfig(
            fixture,
            "demo",
            ["dist/demo-win.sei", "dist/demo-any.sei"],
            ["{ rid = \"win-x64\" }", "{ rid = \"*\" }"],
            new SpecFixture("demo"),
            new SpecFixture("lib")
        );

        var result = Resolve(fixture);

        Assert.Null(result.Lock.Coverage);
        Assert.True(result.Find("win-x64")!.Supported);
        Assert.Equal(
            "dist/demo-any.sei",
            Normalize(result.Find("win-x64")!.Resolved.Single(a => a.Name == "demo").Artifact.OriginPath!)
        );
        Assert.Equal(
            "dist/demo-any.sei",
            result.Lock.Slice("win-x64").Find("demo")!.Artifact.OriginPath
        );
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void Origin_SameVersionFilesBindVersionRelationsToTheirOwnArtifact(
        bool concreteFirst
    )
    {
        using var fixture = new Fixture();
        fixture.AddSei("common", Version("1.0.0", Art(content: "common")));
        fixture.AddSei("win-runtime", Version("1.0.0", Art(content: "win-runtime")));
        fixture.WriteConfig("win-x64", new SpecFixture("demo"));
        fixture.WriteOrigin(
            "demo",
            "1.0.0",
            "bin/demo.txt",
            "any",
            rid: null,
            fileName: "demo-any.sei",
            dependencies: [("common", "[1.0.0]")]
        );
        fixture.WriteOrigin(
            "demo",
            "1.0.0",
            "bin/demo.txt",
            "win",
            rid: null,
            fileName: "demo-win.sei",
            dependencies: [("win-runtime", "[1.0.0]")]
        );
        WriteOriginConfig(
            fixture,
            "demo",
            concreteFirst
                ? ["dist/demo-win.sei", "dist/demo-any.sei"]
                : ["dist/demo-any.sei", "dist/demo-win.sei"],
            concreteFirst
                ? ["{ rid = \"win-x64\" }", "{ rid = \"*\" }"]
                : ["{ rid = \"*\" }", "{ rid = \"win-x64\" }"],
            new SpecFixture("demo")
        );

        var result = Resolve(fixture);

        var coverage = Assert.IsType<V3.LockCoverage>(result.Lock.Coverage);
        Assert.Equal(["win-x64"], coverage.Supported);
        Assert.Empty(coverage.Unsupported);
        Assert.True(coverage.Other);

        var win = result.Find("win-x64")!;
        Assert.True(win.Supported);
        Assert.Equal(
            "dist/demo-win.sei",
            Normalize(win.Resolved.Single(item => item.Name == "demo").Artifact.OriginPath!)
        );
        Assert.Equal(
            ["win-runtime"],
            win.Resolved
                .Single(item => item.Name == "demo")
                .Entry.Dependencies.Select(item => item.Name)
        );
        var winDemo = result.Lock.Slice("win-x64").Find("demo")!;
        Assert.Equal("dist/demo-win.sei", winDemo.Artifact.OriginPath);
        Assert.Equal(["win-runtime"], winDemo.Dependencies.Select(item => item.Name));
        Assert.NotNull(result.Lock.Slice("win-x64").Find("win-runtime"));
        Assert.Null(result.Lock.Slice("win-x64").Find("common"));

        var other = result.Find(ResolutionTarget.Other)!;
        Assert.True(other.Supported);
        Assert.Equal(
            "dist/demo-any.sei",
            Normalize(other.Resolved.Single(item => item.Name == "demo").Artifact.OriginPath!)
        );
        Assert.Equal(
            ["common"],
            other.Resolved
                .Single(item => item.Name == "demo")
                .Entry.Dependencies.Select(item => item.Name)
        );
        var otherDemo = result.Lock.Slice(ResolutionTarget.Other).Find("demo")!;
        Assert.Equal("dist/demo-any.sei", otherDemo.Artifact.OriginPath);
        Assert.Equal(["common"], otherDemo.Dependencies.Select(item => item.Name));
        Assert.NotNull(result.Lock.Slice(ResolutionTarget.Other).Find("common"));
        Assert.Null(result.Lock.Slice(ResolutionTarget.Other).Find("win-runtime"));

        // Version-level relations differ between the two files, so the lock
        // carries one node per manifest instead of one shared version node.
        var demoNodes = result.Lock.Sei.Where(item => item.Name == "demo").ToList();
        Assert.Equal(2, demoNodes.Count);
        Assert.Contains(
            demoNodes,
            node =>
                node.Dependencies.Select(item => item.Name).SequenceEqual(["win-runtime"])
                && node.Artifacts.Single().OriginPath == "dist/demo-win.sei"
        );
        Assert.Contains(
            demoNodes,
            node =>
                node.Dependencies.Select(item => item.Name).SequenceEqual(["common"])
                && node.Artifacts.Single().OriginPath == "dist/demo-any.sei"
        );
    }

    [Fact]
    public void Origin_ConcreteVersionDependencyUnsolvable_FallsBackToWildcardFile()
    {
        using var fixture = new Fixture();
        fixture.AddSei("dep", Version("2.0.0", Art(content: "dep")));
        fixture.WriteConfig("win-x64", new SpecFixture("demo"), new SpecFixture("dep"));
        // The concrete file's manifest cannot resolve its version dependency,
        // so win-x64 falls back to the wildcard file's own manifest instead of
        // inheriting the concrete manifest's relations.
        fixture.WriteOrigin(
            "demo",
            "1.0.0",
            "bin/demo.txt",
            "win",
            rid: null,
            fileName: "demo-win.sei",
            dependencies: [("dep", "[1.0.0]")]
        );
        fixture.WriteOrigin(
            "demo",
            "1.0.0",
            "bin/demo.txt",
            "any",
            rid: null,
            fileName: "demo-any.sei"
        );
        WriteOriginConfig(
            fixture,
            "demo",
            ["dist/demo-win.sei", "dist/demo-any.sei"],
            ["{ rid = \"win-x64\" }", "{ rid = \"*\" }"],
            new SpecFixture("demo"),
            new SpecFixture("dep")
        );

        var result = Resolve(fixture);

        Assert.Null(result.Lock.Coverage);
        Assert.True(result.Find("win-x64")!.Supported);
        Assert.True(result.Find(ResolutionTarget.Other)!.Supported);
        Assert.Equal(
            "dist/demo-any.sei",
            Normalize(result.Find("win-x64")!.Resolved.Single(item => item.Name == "demo").Artifact.OriginPath!)
        );
        var demo = result.Lock.Sei.Single(item => item.Name == "demo");
        Assert.Empty(demo.Dependencies);
        var artifact = Assert.Single(demo.Artifacts);
        Assert.Null(artifact.Rid);
        Assert.Null(artifact.When);
        Assert.Equal("dist/demo-any.sei", artifact.OriginPath);
        Assert.Equal(
            "dist/demo-any.sei",
            result.Lock.Slice("win-x64").Find("demo")!.Artifact.OriginPath
        );
        var serialized = V3.LockFile.Serialize(result.Lock);
        Assert.Equal(serialized, V3.LockFile.Serialize(V3.LockFile.Parse(serialized)));
    }

    [Fact]
    public void Origin_ManifestAndDigestsAreReadOnceAcrossPlatforms()
    {
        using var fixture = new Fixture();
        fixture.WriteConfig("win-x64", new SpecFixture("demo"));
        fixture.WriteOrigin(
            "demo",
            "1.0.0",
            "bin/demo.txt",
            "win",
            rid: "win-x64",
            fileName: "demo-win.sei"
        );
        fixture.WriteOrigin(
            "demo",
            "1.0.0",
            "bin/demo.txt",
            "linux",
            rid: "linux-x64",
            fileName: "demo-linux.sei"
        );
        WriteOriginConfig(
            fixture,
            "demo",
            ["dist/demo-win.sei", "dist/demo-linux.sei"],
            ["{ rid = \"win-x64\" }", "{ rid = \"linux-x64\" }"],
            new SpecFixture("demo")
        );

        var budget = new ResolutionBudget();
        var result = Resolve(fixture, budget: budget);

        var coverage = Assert.IsType<V3.LockCoverage>(result.Lock.Coverage);
        Assert.Equal(["linux-x64", "win-x64"], coverage.Supported);
        Assert.False(coverage.Other);
        Assert.Equal(2, budget.MetadataReads);
    }

    [Fact]
    public void Discovery_ScansUnselectedVersionsAndFoldsEquivalentPlatforms()
    {
        using var fixture = new Fixture();
        fixture.AddSei(
            "demo",
            Version("1.0.0", Art("osx-arm64", "old")),
            Version("2.0.0", Art(content: "current"))
        );
        fixture.WriteConfig("win-x64", new SpecFixture("demo"));

        var result = Resolve(fixture);

        Assert.Null(result.Lock.Coverage);
        var osx = result.Find("osx-arm64");
        Assert.NotNull(osx);
        Assert.True(osx!.Supported);
        Assert.Equal("current", ArtifactContent(fixture, osx));
        Assert.Single(result.Lock.Sei.Single().Artifacts);
        Assert.Null(result.Lock.Sei.Single().Artifacts[0].When);
    }

    [Fact]
    public void Discovery_ScansUnselectedDependencyGroups()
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
                        Files = Files("demo"),
                        DependencyGroups =
                        [
                            new GroupFixture(),
                            new GroupFixture(
                                Prerequisites: [new DepFixture("gate", "[2.0.0]")],
                                Dependencies: [new DepFixture("tool", "[1.0.0]")]
                            ),
                        ],
                    },
                ],
            }
        );
        fixture.AddSei("gate", Version("1.0.0", Art(content: "gate1")));
        fixture.AddSei(
            "tool",
            Version(
                "1.0.0",
                Art(content: "tool-any"),
                Art("linux-arm64", "tool-linux-arm64")
            )
        );
        fixture.WriteConfig("win-x64", new SpecFixture("demo"));

        var result = Resolve(fixture);

        var linuxArm = result.Find("linux-arm64");
        Assert.NotNull(linuxArm);
        Assert.True(linuxArm!.Supported);
        // tool is only in the unselected group, so the final graph still has
        // just demo; finding the platform proves discovery walked the group.
        Assert.Equal(["demo"], result.Lock.Sei.Select(item => item.Name).ToArray());
    }

    [Fact]
    public void Discovery_SkipsDependenciesOfVersionsExcludedByConstraint()
    {
        using var fixture = new Fixture();
        fixture.AddSei(
            "demo",
            Version(
                "1.0.0",
                Art(
                    "osx-arm64",
                    "old",
                    dependencies: [new DepFixture("unreachable", "[1.0.0]")]
                )
            ),
            Version("2.0.0", Art(content: "current"))
        );
        fixture.AddSei(
            "unreachable",
            Version("1.0.0", Art("linux-arm64", "old"))
        );
        fixture.WriteConfig("win-x64", new SpecFixture("demo", "[2.0.0]"));
        var budget = new ResolutionBudget(maxMetadataReads: 1);

        var result = Resolve(fixture, budget: budget);

        Assert.Null(result.Find("osx-arm64"));
        Assert.Null(result.Find("linux-arm64"));
        Assert.Equal(1, budget.MetadataReads);
        Assert.Null(result.Lock.Coverage);
        Assert.Equal("2.0.0", Assert.Single(result.Lock.Sei).Version);
    }

    [Fact]
    public void Discovery_FiltersTransitiveDependenciesByVersionRange()
    {
        using var fixture = new Fixture();
        fixture.AddSei(
            "demo",
            Version(
                "1.0.0",
                Art(
                    content: "demo",
                    dependencies: [new DepFixture("lib", "[1.0.0]")]
                )
            )
        );
        fixture.AddSei(
            "lib",
            Version("1.0.0", Art(content: "lib1")),
            Version(
                "2.0.0",
                Art(
                    "win-arm64",
                    "lib2",
                    dependencies: [new DepFixture("unreachable", "[1.0.0]")]
                )
            )
        );
        fixture.AddSei(
            "unreachable",
            Version("1.0.0", Art("linux-arm64", "old"))
        );
        fixture.WriteConfig("win-x64", new SpecFixture("demo"));
        var budget = new ResolutionBudget(maxMetadataReads: 2);

        var result = Resolve(fixture, budget: budget);

        Assert.Null(result.Find("win-arm64"));
        Assert.Null(result.Find("linux-arm64"));
        Assert.Equal(2, budget.MetadataReads);
        Assert.Null(result.Lock.Coverage);
        Assert.Equal(
            ["demo", "lib"],
            result.Lock.Sei.Select(item => item.Name).OrderBy(name => name).ToArray()
        );
        Assert.Equal("1.0.0", result.Lock.Sei.Single(item => item.Name == "lib").Version);
    }

    [Theory]
    [InlineData("[2.0.0]")]
    [InlineData("[1.5.0,3.0.0)")]
    public void Discovery_KeepsDirectConstraintWhenTransitiveRequirementIsWider(
        string declaration
    )
    {
        using var fixture = new Fixture();
        fixture.AddSei(
            "alpha",
            new VersionFixture
            {
                Version = "1.0.0",
                Dependencies = [new DepFixture("ghost", "[1.0.0]")],
                Artifacts = [Art("linux-arm64", "old")],
            },
            Version("2.0.0", Art(content: "current"))
        );
        fixture.AddSei(
            "beta",
            new VersionFixture
            {
                Version = "1.0.0",
                Dependencies = [new DepFixture("alpha", "*")],
                Artifacts = [Art(content: "beta")],
            }
        );
        fixture.AddSei("ghost", Version("1.0.0", Art("osx-arm64", "ghost")));
        fixture.WriteConfig(
            "win-x64",
            new SpecFixture("alpha", declaration),
            new SpecFixture("beta", "[1.0.0]")
        );
        var budget = new ResolutionBudget(maxMetadataReads: 2);

        var result = Resolve(fixture, budget: budget);

        Assert.Null(result.Find("osx-arm64"));
        Assert.Equal(2, budget.MetadataReads);
        Assert.Equal("2.0.0", result.Lock.Sei.Single(item => item.Name == "alpha").Version);
        Assert.Equal("1.0.0", result.Lock.Sei.Single(item => item.Name == "beta").Version);
    }

    [Fact]
    public void Discovery_DoesNotIntersectRequirementsOfAlternativeBranches()
    {
        using var fixture = new Fixture();
        fixture.AddSei(
            "root",
            Version(
                "1.0.0",
                Art(
                    content: "root1",
                    dependencies: [new DepFixture("shared", "[1.0.0]")]
                )
            ),
            Version(
                "2.0.0",
                Art(
                    content: "root2",
                    dependencies: [new DepFixture("shared", "[2.0.0]")]
                )
            )
        );
        fixture.AddSei(
            "shared",
            Version("1.0.0", Art("linux-arm64", "shared1")),
            Version("2.0.0", Art("osx-arm64", "shared2"))
        );
        fixture.WriteConfig("win-x64", new SpecFixture("root"));

        var result = Resolve(fixture);

        Assert.NotNull(result.Find("linux-arm64"));
        Assert.NotNull(result.Find("osx-arm64"));
    }

    [Fact]
    public void Discovery_FollowsDependenciesOfUnselectedCandidateVersions()
    {
        using var fixture = new Fixture();
        fixture.AddSei(
            "demo",
            Version(
                "1.0.0",
                Art(
                    content: "old",
                    dependencies: [new DepFixture("tool", "[1.0.0]")]
                )
            ),
            Version("2.0.0", Art(content: "current"))
        );
        fixture.AddSei(
            "tool",
            Version(
                "1.0.0",
                Art(content: "tool-any"),
                Art("linux-arm64", "tool-linux")
            )
        );
        fixture.WriteConfig("win-x64", new SpecFixture("demo"));
        var budget = new ResolutionBudget();

        var result = Resolve(fixture, budget: budget);

        Assert.NotNull(result.Find("linux-arm64"));
        Assert.True(result.Find("linux-arm64")!.Supported);
        Assert.Equal(2, budget.MetadataReads);
        Assert.Null(result.Lock.Coverage);
        Assert.Equal("2.0.0", Assert.Single(result.Lock.Sei).Version);
    }

    [Fact]
    public void Discovery_DoesNotReadNonDependencyRelationTargets()
    {
        using var fixture = new Fixture();
        fixture.AddSei(
            "demo",
            Version(
                "1.0.0",
                Art(content: "demo", dependencies: [new DepFixture("dep", "[1.0.0]")])
            )
        );
        fixture.AddSei(
            "dep",
            new VersionFixture
            {
                Version = "2.0.0",
                Prerequisites = [new DepFixture("pre", "*")],
                Artifacts = [Art(content: "dep2")],
            },
            new VersionFixture
            {
                Version = "1.0.0",
                OptionalPeers = [new DepFixture("peer", "*")],
                Conflicts = [new DepFixture("conflict", "*")],
                Artifacts =
                [
                    new ArtifactFixture
                    {
                        Files = Files("dep1"),
                        OptionalPeers = [new DepFixture("artifact-peer", "*")],
                        Conflicts = [new DepFixture("artifact-conflict", "*")],
                        DependencyGroups =
                        [
                            new GroupFixture(
                                OptionalPeers: [new DepFixture("group-peer", "*")],
                                Conflicts: [new DepFixture("group-conflict", "*")]
                            ),
                        ],
                    },
                ],
            }
        );
        foreach (
            var name in new[]
            {
                "pre",
                "peer",
                "conflict",
                "artifact-peer",
                "artifact-conflict",
                "group-peer",
                "group-conflict",
            }
        )
        {
            fixture.AddSei(name, Version("1.0.0", Art(content: name)));
        }

        fixture.WriteConfig("win-x64", new SpecFixture("demo"));
        var budget = new ResolutionBudget();

        var result = Resolve(fixture, budget: budget);

        Assert.Null(result.Lock.Coverage);
        Assert.Equal(
            ["demo", "dep"],
            result.Lock.Sei.Select(item => item.Name).OrderBy(name => name).ToArray()
        );
        Assert.Equal("1.0.0", result.Lock.Sei.Single(item => item.Name == "dep").Version);
        Assert.Equal(2, budget.MetadataReads);
    }

    [Fact]
    public void OriginDiscovery_FollowsDependencies()
    {
        using var fixture = new Fixture();
        fixture.AddSei(
            "tool",
            Version(
                "1.0.0",
                Art(content: "tool-any"),
                Art("linux-arm64", "tool-linux")
            )
        );
        fixture.WriteConfig("win-x64", new SpecFixture("demo"));
        fixture.WriteOrigin(
            "demo",
            "1.0.0",
            "bin/demo.txt",
            "demo",
            dependencies: [("tool", "[1.0.0]")]
        );
        WriteOriginConfig(
            fixture,
            "demo",
            ["dist/demo.sei"],
            ["{ rid = \"*\" }"],
            new SpecFixture("demo")
        );

        var result = Resolve(fixture);

        var linux = result.Find("linux-arm64");
        Assert.NotNull(linux);
        Assert.True(linux!.Supported);
        Assert.Equal("tool-linux", ArtifactContent(fixture, linux, "tool"));
    }

    [Fact]
    public void Discovery_FindsTransitivePlatformForkAndPreservesCoverage()
    {
        using var fixture = new Fixture();
        fixture.AddSei(
            "demo",
            Version(
                "1.0.0",
                Art(content: "demo", dependencies: [new DepFixture("mid", "[1.0.0]")])
            )
        );
        fixture.AddSei(
            "mid",
            Version(
                "1.0.0",
                Art(content: "mid-any"),
                Art("win-arm64", "mid-win-arm64")
            )
        );
        fixture.WriteConfig("win-x64", new SpecFixture("demo"));

        var result = Resolve(fixture);

        var coverage = Assert.IsType<V3.LockCoverage>(result.Lock.Coverage);
        Assert.Equal(["win-arm64"], coverage.Supported);
        Assert.True(coverage.Other);
        var winArm = result.Find("win-arm64")!;
        Assert.True(winArm.Supported);
        Assert.Equal("mid-win-arm64", ArtifactContent(fixture, winArm, "mid"));
        var mid = result.Lock.Sei.Single(item => item.Name == "mid");
        Assert.Equal(2, mid.Artifacts.Count);
        Assert.True(mid.Artifacts.Single(a => a.Rid is null).When!.Other);
        Assert.Null(mid.Artifacts.Single(a => a.Rid == "win-arm64").When);
    }

    [Fact]
    public void ExistingLockSeedsRids_UnlessRegenerating()
    {
        using var fixture = new Fixture();
        fixture.AddSei("demo", Version("1.0.0", Art(content: "any")));
        fixture.WriteConfig("win-x64", new SpecFixture("demo"));
        var first = Resolve(fixture);
        var seeded = new V3.SeikoLock
        {
            Target = first.Lock.Target,
            Coverage = new V3.LockCoverage
            {
                Supported = ["plan9-x64"],
                Other = true,
            },
            Direct = first.Lock.Direct,
            Sei = first.Lock.Sei,
        };

        var withSeed = Resolve(fixture, existingLock: seeded);
        Assert.NotNull(withSeed.Find("plan9-x64"));
        Assert.Null(withSeed.Lock.Coverage);

        var regenerated = Resolve(fixture, existingLock: seeded, regenerate: true);
        Assert.Null(regenerated.Find("plan9-x64"));
    }

    [Fact]
    public void Budget_DiscoveredRids_ReportsResolveFailure()
    {
        using var fixture = new Fixture();
        fixture.AddSei(
            "demo",
            Version(
                "1.0.0",
                Art(content: "any"),
                Art("linux-x64", "linux"),
                Art("win-x64", "win")
            )
        );
        fixture.WriteConfig("win-x64", new SpecFixture("demo"));

        var error = Assert.Throws<SeikoException>(() =>
            Resolve(fixture, budget: new ResolutionBudget(maxDiscoveredRids: 1))
        );

        Assert.Equal("resolve", error.Code);
        Assert.Contains("resolution budget exceeded for discovered RIDs", error.Message);
    }

    [Fact]
    public void Budget_MetadataReadsAndBytes_ReportResolveFailure()
    {
        using var fixture = new Fixture();
        fixture.AddSei(
            "demo",
            Version(
                "1.0.0",
                Art(content: "demo", dependencies: [new DepFixture("lib", "[1.0.0]")])
            )
        );
        fixture.AddSei("lib", Version("1.0.0", Art(content: "lib")));
        fixture.WriteConfig("win-x64", new SpecFixture("demo"));

        var reads = Assert.Throws<SeikoException>(() =>
            Resolve(fixture, budget: new ResolutionBudget(maxMetadataReads: 1))
        );
        Assert.Equal("resolve", reads.Code);
        Assert.Contains("resolution budget exceeded for metadata reads", reads.Message);

        var bytes = Assert.Throws<SeikoException>(() =>
            Resolve(fixture, budget: new ResolutionBudget(maxMetadataBytes: 1))
        );
        Assert.Equal("resolve", bytes.Code);
        Assert.Contains("resolution budget exceeded for metadata bytes", bytes.Message);
    }

    [Fact]
    public void Budget_SearchWork_ReportsResolveFailure_NotUnsupported()
    {
        using var fixture = new Fixture();
        fixture.AddSei("demo", Version("1.0.0", Art("win-x64", "win")));
        fixture.WriteConfig("win-x64", new SpecFixture("demo"));

        var error = Assert.Throws<SeikoException>(() =>
            Resolve(fixture, budget: new ResolutionBudget(maxSearchWork: 1))
        );

        Assert.Equal("resolve", error.Code);
        Assert.Contains("resolution budget exceeded for search work", error.Message);
    }

    [Fact]
    public void Budget_LockNodesAndArtifacts_ReportResolveFailure()
    {
        using var fixture = new Fixture();
        fixture.AddSei(
            "lib",
            Version("1.0.0", Art(content: "lib"))
        );
        fixture.AddSei(
            "demo",
            Version(
                "1.0.0",
                Art(content: "demo", dependencies: [new DepFixture("lib", "[1.0.0]")]),
                Art("win-x64", "demo-win")
            )
        );
        fixture.WriteConfig("win-x64", new SpecFixture("demo"));

        var nodes = Assert.Throws<SeikoException>(() =>
            Resolve(fixture, budget: new ResolutionBudget(maxLockNodes: 1))
        );
        Assert.Equal("resolve", nodes.Code);
        Assert.Contains("resolution budget exceeded for lock nodes", nodes.Message);

        var artifacts = Assert.Throws<SeikoException>(() =>
            Resolve(fixture, budget: new ResolutionBudget(maxLockArtifacts: 1))
        );
        Assert.Equal("resolve", artifacts.Code);
        Assert.Contains(
            "resolution budget exceeded for lock artifact variants",
            artifacts.Message
        );
    }

    [Fact]
    public void SharedMetadataSource_CachesHitsAndMisses_ButNotErrors()
    {
        using var fixture = new Fixture();
        fixture.AddSei("demo", Version("1.0.0", Art(content: "demo")));
        fixture.WriteConfig("win-x64", new SpecFixture("demo"));
        var config = ConfigLoader.Load(fixture.Root);
        var inner = new CountingSource(new LocalSource(config.Sources[0], fixture.Root))
        {
            ThrowOnceFor = "demo",
        };
        var budget = new ResolutionBudget();
        var wrapper = new SharedMetadataSource(inner, budget);

        Assert.Throws<SeikoException>(() => wrapper.GetSei("demo"));
        Assert.NotNull(wrapper.GetSei("demo"));
        Assert.NotNull(wrapper.GetSei("demo"));
        Assert.Null(wrapper.GetSei("missing"));
        Assert.Null(wrapper.GetSei("missing"));
        Assert.Equal(2, inner.Reads["demo"]);
        Assert.Equal(1, inner.Reads["missing"]);
        // The failed read did not consume metadata budget and is not cached.
        Assert.Equal(2, budget.MetadataReads);
    }

    [Fact]
    public void SharedSourceSnapshot_ReadsEachNameOnceAcrossPlatforms()
    {
        using var fixture = new Fixture();
        fixture.AddSei(
            "demo",
            Version(
                "1.0.0",
                Art(content: "demo", dependencies: [new DepFixture("ghost", "[1.0.0]")])
            ),
            Version(
                "2.0.0",
                Art(content: "any"),
                Art("linux-x64", "linux"),
                Art("win-x64", "win")
            )
        );
        fixture.WriteConfig("win-x64", new SpecFixture("demo"));
        var config = ConfigLoader.Load(fixture.Root);
        var tracked = new CountingSource(new LocalSource(config.Sources[0], fixture.Root));

        using var session = new DownloadSession(1, CancellationToken.None);
        using var resolver = new MultiPlatformResolver(
            [tracked],
            [],
            fixture.Root,
            fixture.StoreDirectory,
            new ResolutionBudget()
        );
        var result = resolver.Resolve(config.Sei);

        Assert.Equal(["linux-x64", "win-x64"], result.Lock.Coverage!.Supported);
        Assert.Equal(1, tracked.Reads["demo"]);
        Assert.Equal(1, tracked.Reads["ghost"]);
    }

    [Fact]
    public void LockSourceSet_ProbeThenFullSolve_SharesImmutableMetadataView()
    {
        using var fixture = new Fixture();
        fixture.AddSei("demo", Version("1.0.0", Art("win-x64", "one")));
        fixture.WriteConfig("win-x64", new SpecFixture("demo"));
        var config = ConfigLoader.Load(fixture.Root);
        using var session = new DownloadSession(1, CancellationToken.None);
        using var sources = LockSourceSet.Open(
            config,
            fixture.Root,
            proxy: null,
            session,
            fixture.StoreDirectory,
            offline: false,
            forbidRemoteMetadata: false
        );
        var target = ResolutionTarget.Concrete("win-x64");
        using (var probeResolver = sources.NewResolver())
        {
            var probe = probeResolver.ResolvePlatform(config.Sei, target);
            Assert.True(probe.Supported);
            Assert.Equal("1.0.0", probe.Resolved.Single(item => item.Name == "demo").Version);
        }

        fixture.AddSei("demo", Version("2.0.0", Art("win-x64", "two")));

        using var fullResolver = sources.NewResolver();
        var full = fullResolver.Resolve(config.Sei, explicitRids: ["win-x64"]);
        Assert.Equal("1.0.0", full.Lock.Slice("win-x64").Find("demo")!.Version);
    }

    [Fact]
    public void MultiPlatformResolver_ResolvePlatformThenResolve_CumulatesBudget()
    {
        using var fixture = new Fixture();
        fixture.AddSei("demo", Version("1.0.0", Art("win-x64", "demo")));
        fixture.WriteConfig("win-x64", new SpecFixture("demo"));
        var config = ConfigLoader.Load(fixture.Root);
        var target = ResolutionTarget.Concrete("win-x64");

        long probeWork;
        using (var session = new DownloadSession(1, CancellationToken.None))
        using (
            var measured = new MultiPlatformResolver(
                config,
                fixture.Root,
                session,
                storeRoot: fixture.StoreDirectory,
                budget: new ResolutionBudget()
            )
        )
        {
            var probe = measured.ResolvePlatform(config.Sei, target);
            Assert.True(probe.Supported);
            probeWork = measured.Budget.SearchWork;
            Assert.True(probeWork > 0);
        }

        using var probeSession = new DownloadSession(1, CancellationToken.None);
        using var resolver = new MultiPlatformResolver(
            config,
            fixture.Root,
            probeSession,
            storeRoot: fixture.StoreDirectory,
            budget: new ResolutionBudget(maxSearchWork: probeWork)
        );
        var repeated = resolver.ResolvePlatform(config.Sei, target);
        Assert.True(repeated.Supported);
        Assert.Equal(probeWork, resolver.Budget.SearchWork);

        var error = Assert.Throws<SeikoException>(() =>
            resolver.Resolve(config.Sei, explicitRids: ["win-x64"])
        );
        Assert.Equal("resolve", error.Code);
        Assert.Contains("resolution budget exceeded for search work", error.Message);
        Assert.True(resolver.Budget.SearchWork > probeWork);
    }

    [Fact]
    public void OfflinePrecheck_SharesOperationMetadataReadsAndImmutableViewWithFormalResolve()
    {
        using var fixture = new Fixture();
        fixture.AddSei(
            "lib",
            Version("1.0.0", Art(content: "lib"))
        );
        fixture.AddSei(
            "demo",
            Version(
                "1.0.0",
                Art(
                    content: "demo",
                    dependencies: [new DepFixture("lib", "[1.0.0]")]
                )
            )
        );
        fixture.WriteConfig("win-x64", new SpecFixture("demo"));
        var config = ConfigLoader.Load(fixture.Root);
        var counting = new CountingSource(new LocalSource(config.Sources[0], fixture.Root));
        IReadOnlyList<ISeiSource> sources = [counting];
        var budget = new ResolutionBudget();
        var operation = new ResolutionOperation(budget);

        var precheck = OfflineMetadata.Verify(
            config,
            fixture.StoreDirectory,
            fixture.Root,
            config.Sei,
            rid: "win-x64",
            operation: operation,
            sharedSources: sources
        );
        precheck.ThrowIfAny();

        Assert.Equal(1, counting.Reads["demo"]);
        Assert.Equal(1, counting.Reads["lib"]);
        var metadataReads = budget.MetadataReads;
        var precheckWork = budget.SearchWork;
        Assert.True(metadataReads >= 2);
        Assert.True(precheckWork > 0);

        // A later source change cannot leak into the operation's immutable
        // view, and the formal resolve reads nothing a second time.
        fixture.AddSei("demo", Version("2.0.0", Art(content: "demo2")));

        using var resolver = new MultiPlatformResolver(
            operation.WrapAll(sources),
            config.Origin,
            fixture.Root,
            fixture.StoreDirectory,
            operation
        );
        var full = resolver.Resolve(config.Sei, explicitRids: ["win-x64"]);

        Assert.Equal(
            "1.0.0",
            full.Lock.Slice("win-x64").Find("demo")!.Version
        );
        Assert.Equal(1, counting.Reads["demo"]);
        Assert.Equal(1, counting.Reads["lib"]);
        Assert.Equal(metadataReads, budget.MetadataReads);
        Assert.True(budget.SearchWork > precheckWork);
    }

    [Fact]
    public void OfflinePrecheck_CumulativeBudgetIncludesPrecheckSearchWork()
    {
        using var fixture = new Fixture();
        fixture.AddSei("demo", Version("1.0.0", Art(content: "demo")));
        fixture.WriteConfig("win-x64", new SpecFixture("demo"));
        var config = ConfigLoader.Load(fixture.Root);

        ISeiSource[] NewSources() =>
            [new LocalSource(config.Sources[0], fixture.Root)];

        var measuredBudget = new ResolutionBudget();
        var measured = new ResolutionOperation(measuredBudget);
        OfflineMetadata
            .Verify(
                config,
                fixture.StoreDirectory,
                fixture.Root,
                config.Sei,
                rid: "win-x64",
                operation: measured,
                sharedSources: NewSources()
            )
            .ThrowIfAny();
        var precheckWork = measuredBudget.SearchWork;
        Assert.True(precheckWork > 0);

        var limitedBudget = new ResolutionBudget(maxSearchWork: precheckWork);
        var limited = new ResolutionOperation(limitedBudget);
        OfflineMetadata
            .Verify(
                config,
                fixture.StoreDirectory,
                fixture.Root,
                config.Sei,
                rid: "win-x64",
                operation: limited,
                sharedSources: NewSources()
            )
            .ThrowIfAny();
        Assert.Equal(precheckWork, limitedBudget.SearchWork);

        using var resolver = new MultiPlatformResolver(
            limited.WrapAll(NewSources()),
            config.Origin,
            fixture.Root,
            fixture.StoreDirectory,
            limited
        );
        var error = Assert.Throws<SeikoException>(() =>
            resolver.Resolve(config.Sei, explicitRids: ["win-x64"])
        );

        Assert.Equal("resolve", error.Code);
        Assert.Contains("resolution budget exceeded for search work", error.Message);
        Assert.True(limitedBudget.SearchWork > precheckWork);
    }

    [Fact]
    public void OfflinePrecheck_MetadataBudgetCoversPrecheckReads()
    {
        using var fixture = new Fixture();
        fixture.AddSei("lib", Version("1.0.0", Art(content: "lib")));
        fixture.AddSei(
            "demo",
            Version(
                "1.0.0",
                Art(
                    content: "demo",
                    dependencies: [new DepFixture("lib", "[1.0.0]")]
                )
            )
        );
        fixture.WriteConfig("win-x64", new SpecFixture("demo"));
        var config = ConfigLoader.Load(fixture.Root);
        var operation = new ResolutionOperation(new ResolutionBudget(maxMetadataReads: 1));

        var result = OfflineMetadata.Verify(
            config,
            fixture.StoreDirectory,
            fixture.Root,
            config.Sei,
            rid: "win-x64",
            operation: operation,
            sharedSources: [new LocalSource(config.Sources[0], fixture.Root)]
        );

        Assert.NotNull(result.Failure);
        Assert.Equal("resolve", result.Failure!.Code);
        Assert.Contains("resolution budget exceeded for metadata reads", result.Failure.Message);
        Assert.True(operation.Budget.MetadataReads >= 2);
    }

    [Fact]
    public void OfflinePrecheck_PlaceholderStaysInProbeAndNotInSharedSource()
    {
        using var fixture = new Fixture();
        using var server = new TestHttpServer(fixture.SourceDirectory);
        fixture.AddSei("a", Version("1.0.0", Art(content: "a")));
        fixture.WriteHttpConfig(server.BaseUrl, "win-x64", new SpecFixture("a", "[1.0.0]"));
        var config = ConfigLoader.Load(fixture.Root);
        using var session = new DownloadSession(1, CancellationToken.None);
        var http = new HttpSource(
            config.Sources[0],
            proxy: null,
            session,
            fixture.StoreDirectory,
            offline: true
        );
        var operation = new ResolutionOperation();

        var result = OfflineMetadata.Verify(
            config,
            fixture.StoreDirectory,
            fixture.Root,
            config.Sei,
            rid: "win-x64",
            operation: operation,
            sharedSources: [http]
        );

        Assert.Equal(["sei/a.json from source 'http'"], result.Missing.ToArray());
        var shared = Assert.IsType<SharedMetadataSource>(operation.Wrap(http));
        var error = Assert.Throws<SeikoException>(() => shared.GetSei("a"));
        Assert.Contains("offline: metadata for a is not cached", error.Message);
    }

    [Fact]
    public void OfflinePrecheck_DoesNotStampProbeShadowOntoSharedIndex()
    {
        using var fixture = new Fixture();
        using var server = new TestHttpServer(fixture.SourceDirectory);
        fixture.AddSei("a", Version("1.0.0", Art(content: "a")));
        var localIndex = Path.Combine(fixture.SourceDirectory, "index.json").Replace('\\', '/');
        fixture.WriteSourcesConfig(
            [
                Fixture.SourceBlock("http", server.BaseUrl + "index.json"),
                Fixture.SourceBlock("local", localIndex),
            ],
            "win-x64",
            new SpecFixture("a", "[1.0.0]")
        );
        var config = ConfigLoader.Load(fixture.Root);
        using var session = new DownloadSession(1, CancellationToken.None);
        var http = new HttpSource(
            config.Sources[0],
            proxy: null,
            session,
            fixture.StoreDirectory,
            offline: true
        );
        var local = new LocalSource(config.Sources[1], fixture.Root);
        var operation = new ResolutionOperation();

        var result = OfflineMetadata.Verify(
            config,
            fixture.StoreDirectory,
            fixture.Root,
            config.Sei,
            rid: "win-x64",
            operation: operation,
            sharedSources: [http, local]
        );

        Assert.Equal(["sei/a.json from source 'http'"], result.Missing.ToArray());
        var sharedLocal = Assert.IsType<SharedMetadataSource>(operation.Wrap(local));
        var cached = sharedLocal.GetSei("a");
        Assert.NotNull(cached);
        Assert.False(cached!.ProbeShadowed);
    }

    [Fact]
    public void Differential_SliceResolveAll_MatchesSingleRidResolve()
    {
        using var fixture = new Fixture();
        var demoArtifacts = new List<ArtifactFixture>
        {
            Art(
                content: "any",
                dependencies: [new DepFixture("fork", "[2.0.0]")]
            ),
            Art(
                "win-x64",
                "win",
                dependencies:
                [
                    new DepFixture("native", "[1.0.0]"),
                    new DepFixture("fork", "[1.0.0]"),
                ]
            ),
            Art(
                "linux-x64",
                "linux",
                dependencies:
                [
                    new DepFixture("unixlib", "[1.0.0]"),
                    new DepFixture("fork", "[1.0.0]"),
                ]
            ),
        };
        fixture.AddSei("demo", Version("1.0.0", [.. demoArtifacts]));
        fixture.AddSei(
            "fork",
            Version("2.0.0", Art(content: "fork2")),
            Version("1.0.0", Art(content: "fork1"))
        );
        fixture.AddSei("native", Version("1.0.0", Art(content: "native")));
        fixture.AddSei("unixlib", Version("1.0.0", Art(content: "unixlib")));
        fixture.WriteConfig("win-x64", new SpecFixture("demo"));

        var result = Resolve(fixture);
        var coverage = Assert.IsType<V3.LockCoverage>(result.Lock.Coverage);
        Assert.Equal(["linux-x64", "win-x64"], coverage.Supported);
        Assert.True(coverage.Other);
        Assert.Equal(2, result.Lock.Sei.Count(item => item.Name == "fork"));

        var targets = new ResolutionTarget[]
        {
            ResolutionTarget.Concrete("linux-x64"),
            ResolutionTarget.Concrete("win-x64"),
            ResolutionTarget.Concrete("freebsd-x64"),
            ResolutionTarget.Other,
        };
        foreach (var target in targets)
        {
            AssertDifferential(fixture, result.Lock, result.Lock, target, updateNames: null);
        }

        var explicitResult = Resolve(
            fixture,
            explicitRids: ["win-x64", "linux-x64"]
        );
        Assert.Equal(["linux-x64", "win-x64"], explicitResult.Lock.Target!.Rids);
        Assert.Null(explicitResult.Lock.Coverage);
        foreach (var target in new[]
        {
            ResolutionTarget.Concrete("win-x64"),
            ResolutionTarget.Concrete("linux-x64"),
        })
        {
            AssertDifferential(
                fixture,
                null,
                explicitResult.Lock,
                target,
                updateNames: null
            );
        }
    }

    [Fact]
    public void SameArtifact_DifferentDependencyGroupsPerPlatform_MergeByGroup()
    {
        using var fixture = new Fixture();
        fixture.AddSei("winpkg", Version("1.0.0", Art(content: "winpkg")));
        fixture.AddSei("liba", Version("1.0.0", Art(content: "liba")));
        fixture.AddSei("libb", Version("1.0.0", Art(content: "libb")));
        fixture.AddSei(
            "carrier",
            Version(
                "1.0.0",
                Art(content: "carrier-any"),
                Art("win-x64", "carrier-win", dependencies: [new DepFixture("winpkg", "[1.0.0]")])
            )
        );
        fixture.AddSei(
            "demo",
            new VersionFixture
            {
                Version = "1.0.0",
                Artifacts =
                [
                    new ArtifactFixture
                    {
                        Files = Files("demo"),
                        DependencyGroups =
                        [
                            new GroupFixture(
                                Dependencies: [new DepFixture("liba", "[1.0.0]")]
                            ),
                            new GroupFixture(
                                Prerequisites: [new DepFixture("winpkg", "[1.0.0]")],
                                Dependencies: [new DepFixture("libb", "[1.0.0]")]
                            ),
                        ],
                    },
                ],
            }
        );
        fixture.WriteConfig(
            "win-x64",
            new SpecFixture("demo"),
            new SpecFixture("carrier")
        );

        var result = Resolve(fixture);

        var coverage = Assert.IsType<V3.LockCoverage>(result.Lock.Coverage);
        Assert.Equal(["win-x64"], coverage.Supported);
        Assert.True(coverage.Other);
        var demo = result.Lock.Sei.Single(item => item.Name == "demo");
        Assert.Equal(2, demo.Artifacts.Count);
        var winVariant = demo.Artifacts.Single(a => a.Group == 1);
        Assert.Equal(["win-x64"], winVariant.When!.Rids);
        Assert.False(winVariant.When.Other);
        Assert.Equal(
            ["libb@[1.0.0]"],
            winVariant.Dependencies.Select(V3.LockRelations.Encode).ToArray()
        );
        var otherVariant = demo.Artifacts.Single(a => a.Group == 0);
        Assert.Empty(otherVariant.When!.Rids);
        Assert.True(otherVariant.When.Other);
        Assert.Equal(
            ["liba@[1.0.0]"],
            otherVariant.Dependencies.Select(V3.LockRelations.Encode).ToArray()
        );

        var winSlice = result.Lock.Slice("win-x64");
        Assert.Equal(1, winSlice.Find("demo")!.Artifact.Group);
        Assert.NotNull(winSlice.Find("libb"));
        Assert.Null(winSlice.Find("liba"));
        var otherSlice = result.Lock.Slice("freebsd-x64");
        Assert.Equal(0, otherSlice.Find("demo")!.Artifact.Group);
        Assert.NotNull(otherSlice.Find("liba"));
        Assert.Null(otherSlice.Find("libb"));

        foreach (var target in new[]
        {
            ResolutionTarget.Concrete("win-x64"),
            ResolutionTarget.Concrete("freebsd-x64"),
            ResolutionTarget.Other,
        })
        {
            AssertDifferential(fixture, null, result.Lock, target, updateNames: null);
        }
    }

    [Fact]
    public void Differential_WithOldLockPreference_AndUpdateNames_MatchesSingleRidResolve()
    {
        using var fixture = new Fixture();
        fixture.AddSei("lib", Version("1.0.0", Art(content: "lib1")));
        fixture.AddSei(
            "demo",
            Version(
                "1.0.0",
                Art(content: "demo", dependencies: [new DepFixture("lib", "*")])
            )
        );
        fixture.WriteConfig("win-x64", new SpecFixture("demo"));
        var first = Resolve(fixture);
        var oldLock = first.Lock;

        fixture.AddSei("lib", Version("2.0.0", Art(content: "lib2")));

        var kept = Resolve(fixture, existingLock: oldLock);
        foreach (var target in new[]
        {
            ResolutionTarget.Concrete("win-x64"),
            ResolutionTarget.Other,
        })
        {
            Assert.Equal("1.0.0", kept.Lock.Slice(target).Find("lib")!.Version);
            AssertDifferential(fixture, oldLock, kept.Lock, target, updateNames: null);
        }

        var updated = Resolve(
            fixture,
            existingLock: oldLock,
            updateNames: new HashSet<string>(StringComparer.Ordinal) { "lib" }
        );
        foreach (var target in new[]
        {
            ResolutionTarget.Concrete("win-x64"),
            ResolutionTarget.Other,
        })
        {
            Assert.Equal("2.0.0", updated.Lock.Slice(target).Find("lib")!.Version);
            AssertDifferential(
                fixture,
                oldLock,
                updated.Lock,
                target,
                updateNames: new HashSet<string>(StringComparer.Ordinal) { "lib" }
            );
        }
    }

    [Fact]
    public void Differential_OriginMultiPlatform_MatchesSingleRidResolve()
    {
        using var fixture = new Fixture();
        fixture.WriteConfig("win-x64", new SpecFixture("demo"));
        fixture.WriteOrigin(
            "demo",
            "1.0.0",
            "bin/demo.txt",
            "win",
            rid: "win-x64",
            fileName: "demo-win.sei"
        );
        fixture.WriteOrigin(
            "demo",
            "1.0.0",
            "bin/demo.txt",
            "linux",
            rid: "linux-x64",
            fileName: "demo-linux.sei"
        );
        fixture.WriteOrigin(
            "demo",
            "1.0.0",
            "bin/demo.txt",
            "any",
            rid: null,
            fileName: "demo-any.sei"
        );
        WriteOriginConfig(
            fixture,
            "demo",
            ["dist/demo-win.sei", "dist/demo-linux.sei", "dist/demo-any.sei"],
            [
                "{ rid = \"win-x64\" }",
                "{ rid = \"linux-x64\" }",
                "{ rid = \"*\" }",
            ],
            new SpecFixture("demo")
        );

        var result = Resolve(fixture);
        var targets = new ResolutionTarget[]
        {
            ResolutionTarget.Concrete("linux-x64"),
            ResolutionTarget.Concrete("win-x64"),
            ResolutionTarget.Concrete("freebsd-x64"),
            ResolutionTarget.Other,
        };
        foreach (var target in targets)
        {
            AssertOriginDifferential(fixture, result.Lock, target);
        }
    }

    [Fact]
    public void LatestInstallable_AllowsConcreteAndOtherVersionFork()
    {
        using var fixture = new Fixture();
        fixture.AddSei(
            "demo",
            Version("2.0.0", Art("linux-x64", "linux2")),
            Version("1.0.0", Art(content: "any1"))
        );
        fixture.WriteConfig("win-x64", new SpecFixture("demo"));

        var strict = Resolve(fixture);
        Assert.Equal(["linux-x64"], strict.Lock.Coverage!.Supported);
        Assert.False(strict.Lock.Coverage!.Other);
        Assert.True(strict.Find("linux-x64")!.Supported);
        Assert.False(strict.Find(ResolutionTarget.Other)!.Supported);

        var latest = Resolve(fixture, latestInstallable: true);
        Assert.Equal(["linux-x64"], latest.Lock.Coverage!.Supported);
        Assert.True(latest.Lock.Coverage!.Other);
        Assert.Equal(
            "2.0.0",
            latest.Lock.Slice("linux-x64").Find("demo")!.Version
        );
        Assert.Equal(
            "1.0.0",
            latest.Lock.Slice(ResolutionTarget.Other).Find("demo")!.Version
        );
        Assert.Equal(
            "1.0.0",
            latest.Lock.Slice("win-x64").Find("demo")!.Version
        );
        Assert.Equal(2, latest.Lock.Sei.Count(item => item.Name == "demo"));
    }

    [Fact]
    public void AllowCritical_SelectsCriticalVersion_AndReportsItOnce()
    {
        using var fixture = new Fixture();
        fixture.AddSei(
            "demo",
            Version("1.0.0", Art(content: "any")),
            new VersionFixture
            {
                Version = "2.0.0",
                Advisory = new AdvisoryInfo { Severity = "critical" },
                Artifacts = [Art(content: "any2")],
            }
        );
        fixture.WriteConfig("win-x64", new SpecFixture("demo"));

        var allowed = Resolve(fixture, allowCritical: true);

        var warning = Assert.Single(allowed.Warnings);
        Assert.Equal("demo 2.0.0 is critical", warning);
        Assert.Equal(
            "2.0.0",
            allowed.Lock.Slice("win-x64").Find("demo")!.Version
        );
        Assert.Equal("2.0.0", allowed.Lock.Slice(ResolutionTarget.Other).Find("demo")!.Version);
    }

    [Fact]
    public void Warnings_AreMergedWithoutDuplicates()
    {
        using var fixture = new Fixture();
        fixture.AddSei(
            "demo",
            Version("1.0.0", Art(content: "any")),
            new VersionFixture
            {
                Version = "2.0.0",
                Advisory = new AdvisoryInfo { Severity = "critical" },
                Artifacts = [Art(content: "any2")],
            }
        );
        fixture.WriteConfig("win-x64", new SpecFixture("demo"));

        var result = Resolve(fixture);

        var warning = Assert.Single(result.Warnings);
        Assert.Contains("skipped critical version", warning);
        Assert.Contains("demo", warning);
        Assert.Equal("1.0.0", result.Lock.Slice("win-x64").Find("demo")!.Version);
        Assert.Equal("1.0.0", result.Lock.Slice(ResolutionTarget.Other).Find("demo")!.Version);
    }

    private static void AssertDifferential(
        Fixture fixture,
        V3.SeikoLock? existingLock,
        V3.SeikoLock generated,
        ResolutionTarget target,
        IReadOnlySet<string>? updateNames
    )
    {
        var config = ConfigLoader.Load(fixture.Root);
        using var session = new DownloadSession(1, CancellationToken.None);
        var sources = new List<ISeiSource>
        {
            new LocalSource(config.Sources[0], fixture.Root),
        };
        var single = new Resolver(
            sources,
            PreferenceFor(existingLock, target),
            target,
            allowPrerelease: false,
            updateNames: updateNames
        ).Resolve(config.Sei);
        var slice = generated.Slice(target);
        Assert.True(slice.Supported);
        Assert.Equal(SingleDecisions(single), SliceDecisions(slice));
    }

    private static void AssertOriginDifferential(
        Fixture fixture,
        V3.SeikoLock generated,
        ResolutionTarget target
    )
    {
        var config = ConfigLoader.Load(fixture.Root);
        using var session = new DownloadSession(1, CancellationToken.None);
        var rids = target.IsOther ? "*" : target.Rid!;
        var origin = new OriginSource(
            config.Origin,
            fixture.Root,
            rids,
            fixture.StoreDirectory
        );
        var single = new Resolver(
            [origin],
            existingLock: null,
            target,
            allowPrerelease: false
        ).Resolve(config.Sei);
        var slice = generated.Slice(target);
        Assert.True(slice.Supported);
        Assert.Equal(SingleDecisions(single), SliceDecisions(slice));
    }

    private static Dictionary<string, string> SingleDecisions(IReadOnlyList<ResolvedSei> resolved)
    {
        var result = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (var sei in resolved)
        {
            result[sei.Name] = Decision(
                sei.Name,
                LockComposer.NormalizedVersion(sei),
                sei.Source.Id,
                LockComposer.RelationsKey(sei.Entry.Dependencies, $"{sei.Name}.dependencies"),
                LockComposer.RelationsKey(sei.Entry.Prerequisites, $"{sei.Name}.prerequisites"),
                LockComposer.RelationsKey(sei.Entry.OptionalPeers, $"{sei.Name}.optionalPeers"),
                LockComposer.RelationsKey(sei.Entry.Conflicts, $"{sei.Name}.conflicts"),
                LockComposer.NormalizedArtifactRid(sei.Artifact.Rid),
                LockComposer.NormalizedSha(sei),
                sei.GroupIndex?.ToString(System.Globalization.CultureInfo.InvariantCulture),
                LockComposer.OriginPath(sei),
                LockComposer.RelationsKey(
                    DependencyGroups.Dependencies(sei.Artifact, sei.GroupIndex),
                    $"{sei.Name}.artifact.dependencies"
                ),
                LockComposer.RelationsKey(
                    DependencyGroups.Prerequisites(sei.Artifact, sei.GroupIndex),
                    $"{sei.Name}.artifact.prerequisites"
                ),
                LockComposer.RelationsKey(
                    DependencyGroups.OptionalPeers(sei.Artifact, sei.GroupIndex),
                    $"{sei.Name}.artifact.optionalPeers"
                ),
                LockComposer.RelationsKey(
                    DependencyGroups.Conflicts(sei.Artifact, sei.GroupIndex),
                    $"{sei.Name}.artifact.conflicts"
                )
            );
        }

        return result;
    }

    private static Dictionary<string, string> SliceDecisions(LockSlice slice)
    {
        var result = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (var package in slice.Packages)
        {
            var artifact = package.Artifact;
            result[package.Name] = Decision(
                package.Name,
                LockText.NormalizeVersion(package.Version, package.Name),
                package.Source,
                LockComposer.RelationsKey(package.Dependencies, $"{package.Name}.dependencies"),
                LockComposer.RelationsKey(package.Prerequisites, $"{package.Name}.prerequisites"),
                LockComposer.RelationsKey(package.OptionalPeers, $"{package.Name}.optionalPeers"),
                LockComposer.RelationsKey(package.Conflicts, $"{package.Name}.conflicts"),
                artifact.Rid is null ? null : LockText.NormalizeConcreteRid(artifact.Rid, "artifact rid"),
                artifact.Sha256.ToLowerInvariant(),
                artifact.Group?.ToString(System.Globalization.CultureInfo.InvariantCulture),
                artifact.OriginPath,
                LockComposer.RelationsKey(
                    artifact.Dependencies,
                    $"{package.Name}.artifact.dependencies"
                ),
                LockComposer.RelationsKey(
                    artifact.Prerequisites,
                    $"{package.Name}.artifact.prerequisites"
                ),
                LockComposer.RelationsKey(
                    artifact.OptionalPeers,
                    $"{package.Name}.artifact.optionalPeers"
                ),
                LockComposer.RelationsKey(
                    artifact.Conflicts,
                    $"{package.Name}.artifact.conflicts"
                )
            );
        }

        return result;
    }

    private static string Decision(params string?[] fields) =>
        string.Join("\u001f", fields.Select(field => field ?? ""));

    private static V2Lock? PreferenceFor(V3.SeikoLock? existingLock, ResolutionTarget target)
    {
        if (existingLock is null)
        {
            return null;
        }

        if (
            existingLock.Target is { } range
            && (target.IsOther || !range.Rids.Any(rid => LockText.RidEquivalent(rid, target.Rid)))
        )
        {
            return null;
        }

        var slice = existingLock.Slice(target);
        if (!slice.Supported)
        {
            return null;
        }

        var preference = new V2Lock
        {
            Target = new PlatformInfo { Rid = target.IsOther ? "" : target.Rid! },
        };
        foreach (var package in slice.Packages)
        {
            preference.Sei.Add(
                new Seiko.LockedSei
                {
                    Name = package.Name,
                    Version = package.Version,
                    Source = package.Source,
                    OriginPath = package.Artifact.OriginPath,
                    Dependencies = package.Package.Dependencies.ToList(),
                    Prerequisites = package.Package.Prerequisites.ToList(),
                    OptionalPeers = package.Package.OptionalPeers.ToList(),
                    Conflicts = package.Package.Conflicts.ToList(),
                    Artifact = new Seiko.LockedArtifact
                    {
                        Sha256 = package.Artifact.Sha256,
                        Rid = package.Artifact.Rid,
                        Group = package.Artifact.Group,
                        Dependencies = package.Artifact.Dependencies.ToList(),
                        Prerequisites = package.Artifact.Prerequisites.ToList(),
                        OptionalPeers = package.Artifact.OptionalPeers.ToList(),
                        Conflicts = package.Artifact.Conflicts.ToList(),
                    },
                }
            );
        }

        return preference;
    }

    private static MultiPlatformResolution Resolve(
        Fixture fixture,
        ResolutionBudget? budget = null,
        V3.SeikoLock? existingLock = null,
        IReadOnlyList<string>? explicitRids = null,
        IReadOnlySet<string>? updateNames = null,
        bool regenerate = false,
        bool allowPrerelease = false,
        bool latestInstallable = false,
        bool allowCritical = false
    )
    {
        var config = ConfigLoader.Load(fixture.Root);
        using var session = new DownloadSession(1, CancellationToken.None);
        using var resolver = new MultiPlatformResolver(
            config,
            fixture.Root,
            session,
            storeRoot: fixture.StoreDirectory,
            budget: budget
        );
        return resolver.Resolve(
            config.Sei,
            existingLock,
            explicitRids,
            allowPrerelease: allowPrerelease,
            updateNames: updateNames,
            latestInstallable: latestInstallable,
            allowCritical: allowCritical,
            regenerate: regenerate
        );
    }

    private static string ArtifactContent(
        Fixture fixture,
        PlatformResolution platform,
        string name = "demo"
    ) => ArtifactContent(fixture, platform.Resolved.Single(item => item.Name == name));

    private static string ArtifactContent(Fixture fixture, ResolvedSei resolved)
    {
        Assert.Equal("local", resolved.Source.Id);
        var sourcePath = resolved.Source.ResolveArtifact(resolved.Artifact.Source);
        using var archive = System.IO.Compression.ZipFile.OpenRead(sourcePath);
        var entry =
            archive.GetEntry("bin/demo.txt")
            ?? archive.Entries.First(item =>
                !item.FullName.EndsWith("sei.json", StringComparison.Ordinal)
            );
        using var reader = new StreamReader(entry.Open(), Encoding.UTF8);
        return reader.ReadToEnd();
    }

    private static VersionFixture Version(
        string version,
        params ArtifactFixture[] artifacts
    ) => new() { Version = version, Artifacts = [.. artifacts] };

    private static ArtifactFixture Art(
        string? rid = null,
        string content = "x",
        DepFixture[]? dependencies = null
    ) => new()
    {
        Rid = rid,
        Files = Files(content),
        Dependencies = [.. dependencies ?? []],
    };

    private static Dictionary<string, string> Files(string content) =>
        new(StringComparer.Ordinal) { ["bin/demo.txt"] = content };

    private static void WriteOriginConfig(
        Fixture fixture,
        string name,
        IReadOnlyList<string> paths,
        IReadOnlyList<string> selectors,
        params SpecFixture[] direct
    )
    {
        var config = Path.Combine(fixture.Root, "seiko.conf");
        var lines = File.ReadAllLines(config).ToList();
        lines.RemoveAll(line => line.StartsWith("origin =", StringComparison.Ordinal));
        var start = lines.FindIndex(line => line.StartsWith("sei =", StringComparison.Ordinal));
        if (start >= 0)
        {
            var end = lines[start].Contains(']', StringComparison.Ordinal)
                ? start
                : lines.FindIndex(start, line => line.TrimStart().StartsWith(']'));
            lines.RemoveRange(start, end - start + 1);
        }

        var quotedPaths = string.Join(", ", paths.Select(path => $"\"{path}\""));
        var selectorText = string.Join(", ", selectors);
        lines.Add(
            $"origin = [ {{ name = \"{name}\", paths = [{quotedPaths}], selectors = [{selectorText}] }} ]"
        );
        lines.Add(
            "sei = [ "
                + string.Join(
                    ", ",
                    direct.Select(spec =>
                        spec.Version is null
                            ? $"{{ name = \"{spec.Name}\" }}"
                            : $"{{ name = \"{spec.Name}\", version = \"{spec.Version}\" }}"
                    )
                )
                + " ]"
        );
        File.WriteAllText(config, string.Join('\n', lines) + "\n");
    }

    private static string Normalize(string path) => path.Replace('\\', '/').TrimStart('.', '/');

    private sealed class CountingSource : ISeiSource
    {
        private readonly ISeiSource _inner;

        public CountingSource(ISeiSource inner) => _inner = inner;

        public Dictionary<string, int> Reads { get; } = new(StringComparer.Ordinal);
        public string? ThrowOnceFor { get; set; }

        public string Id => _inner.Id;
        public IndexRoot Index => _inner.Index;
        public SeiCatalog? Catalog => _inner.Catalog;

        public SeiIndex? GetSei(string name)
        {
            Reads[name] = Reads.TryGetValue(name, out var count) ? count + 1 : 1;
            if (string.Equals(ThrowOnceFor, name, StringComparison.Ordinal))
            {
                ThrowOnceFor = null;
                throw new SeikoException("transient source failure", "source");
            }

            return _inner.GetSei(name);
        }

        public string ResolveArtifact(ArtifactLocation source) => _inner.ResolveArtifact(source);

        public Task DownloadAsync(
            string name,
            ArtifactLocation source,
            string directory,
            DownloadSession session,
            CancellationToken cancellationToken
        ) => _inner.DownloadAsync(name, source, directory, session, cancellationToken);
    }
}

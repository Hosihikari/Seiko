using System.Reflection;
using System.Runtime.CompilerServices;
using System.Text.Json;
using Xunit;
using V3 = Seiko.LockV3;
using static Seiko.Tests.LockV3Fixture;

namespace Seiko.Tests;

public sealed class LockV3ImmutabilityTests
{
    private static readonly Type[] ModelTypes =
    [
        typeof(V3.SeikoLock),
        typeof(V3.LockTarget),
        typeof(V3.LockCoverage),
        typeof(V3.LockedSei),
        typeof(V3.LockedArtifact),
        typeof(V3.LockWhen),
        typeof(SeiDependency),
        typeof(V3.LockSlice),
        typeof(V3.LockSlicePackage),
        typeof(V3.ResolutionTarget),
    ];

    private static bool IsInitOnly(PropertyInfo property) =>
        property.SetMethod!
            .ReturnParameter.GetRequiredCustomModifiers()
            .Contains(typeof(IsExternalInit));

    private static void AssertReadOnlyCollection<T>(IReadOnlyList<T> values, T replacement)
    {
        Assert.IsNotType<List<T>>(values);
        Assert.False(values is T[]);
        var before = values.ToArray();
        if (values is IList<T> list)
        {
            Assert.True(list.IsReadOnly);
            Assert.Throws<NotSupportedException>(() => list.Add(replacement));
            Assert.Throws<NotSupportedException>(() => list.Clear());
            if (list.Count > 0)
            {
                Assert.Throws<NotSupportedException>(() => list[0] = replacement);
                Assert.Throws<NotSupportedException>(() => list.RemoveAt(0));
            }
        }

        if (values is System.Collections.IList nonGeneric)
        {
            Assert.True(nonGeneric.IsReadOnly);
            Assert.Throws<NotSupportedException>(() => nonGeneric.Add(replacement));
        }

        Assert.Equal(before, values);
    }

    [Fact]
    public void PublicModelTypes_ExposeNoMutableSettersOrFields()
    {
        foreach (var type in ModelTypes)
        {
            Assert.Empty(type.GetFields(BindingFlags.Public | BindingFlags.Instance));
            foreach (var property in type.GetProperties(BindingFlags.Public | BindingFlags.Instance))
            {
                if (property.SetMethod is { IsPublic: true })
                {
                    Assert.True(
                        IsInitOnly(property),
                        $"{type.Name}.{property.Name} has a mutable public setter"
                    );
                }
            }
        }
    }

    [Fact]
    public void ConstructedDocument_CopiesCallerCollections()
    {
        var direct = new List<string> { "demo" };
        var lockFile = new V3.SeikoLock { Direct = direct };
        direct.Add("extra");
        Assert.Equal(["demo"], lockFile.Direct);

        var package = Package("demo");
        var packages = new List<V3.LockedSei> { package };
        var lockWithSei = new V3.SeikoLock { Sei = packages };
        packages.Clear();
        Assert.Same(package, Assert.Single(lockWithSei.Sei));

        var rids = new List<string> { "win-x64" };
        var target = new V3.LockTarget { Rids = rids };
        rids.Add("linux-x64");
        Assert.Equal(["win-x64"], target.Rids);

        var supported = new List<string> { "win-x64" };
        var unsupported = new List<string> { "linux-x64" };
        var coverage = new V3.LockCoverage
        {
            Supported = supported,
            Unsupported = unsupported,
        };
        supported.Add("osx-arm64");
        unsupported.Add("osx-arm64");
        Assert.Equal(["win-x64"], coverage.Supported);
        Assert.Equal(["linux-x64"], coverage.Unsupported);

        var whenRids = new List<string> { "win-x64" };
        var when = new V3.LockWhen { Rids = whenRids };
        whenRids.Add("linux-x64");
        Assert.Equal(["win-x64"], when.Rids);
    }

    [Fact]
    public void ConstructedNodesAndArtifacts_CopyCallerCollections()
    {
        var dependencies = new List<SeiDependency> { Rel("dep") };
        var prerequisites = new List<SeiDependency> { Rel("pre") };
        var optionalPeers = new List<SeiDependency> { Rel("peer") };
        var conflicts = new List<SeiDependency> { Rel("conflict") };
        var artifacts = new List<V3.LockedArtifact> { Artifact() };
        var package = new V3.LockedSei
        {
            Name = "demo",
            Version = "1.0.0",
            Source = "official",
            Dependencies = dependencies,
            Prerequisites = prerequisites,
            OptionalPeers = optionalPeers,
            Conflicts = conflicts,
            Artifacts = artifacts,
        };
        dependencies.Add(Rel("extra-dep"));
        prerequisites.Add(Rel("extra-pre"));
        optionalPeers.Add(Rel("extra-peer"));
        conflicts.Add(Rel("extra-conflict"));
        artifacts.Add(Artifact(sha: ShaB));
        Assert.Equal(["dep"], package.Dependencies.Select(relation => relation.Name));
        Assert.Equal(["pre"], package.Prerequisites.Select(relation => relation.Name));
        Assert.Equal(["peer"], package.OptionalPeers.Select(relation => relation.Name));
        Assert.Equal(["conflict"], package.Conflicts.Select(relation => relation.Name));
        Assert.Single(package.Artifacts);

        var artifactDependencies = new List<SeiDependency> { Rel("artifact-dep") };
        var artifactPrerequisites = new List<SeiDependency> { Rel("artifact-pre") };
        var artifactOptionalPeers = new List<SeiDependency> { Rel("artifact-peer") };
        var artifactConflicts = new List<SeiDependency> { Rel("artifact-conflict") };
        var artifact = new V3.LockedArtifact
        {
            Sha256 = ShaA,
            Dependencies = artifactDependencies,
            Prerequisites = artifactPrerequisites,
            OptionalPeers = artifactOptionalPeers,
            Conflicts = artifactConflicts,
        };
        artifactDependencies.Add(Rel("extra-dep"));
        artifactPrerequisites.Add(Rel("extra-pre"));
        artifactOptionalPeers.Add(Rel("extra-peer"));
        artifactConflicts.Add(Rel("extra-conflict"));
        Assert.Equal(["artifact-dep"], artifact.Dependencies.Select(relation => relation.Name));
        Assert.Equal(["artifact-pre"], artifact.Prerequisites.Select(relation => relation.Name));
        Assert.Equal(
            ["artifact-peer"],
            artifact.OptionalPeers.Select(relation => relation.Name)
        );
        Assert.Equal(["artifact-conflict"], artifact.Conflicts.Select(relation => relation.Name));
    }

    [Fact]
    public void ConstructedSlice_CopiesCallerPackages()
    {
        var package = Package("demo");
        var artifact = Artifact();
        var slicePackage = new V3.LockSlicePackage { Package = package, Artifact = artifact };
        var packages = new List<V3.LockSlicePackage> { slicePackage };
        var slice = new V3.LockSlice
        {
            Target = V3.ResolutionTarget.Concrete("win-x64"),
            Supported = true,
            Packages = packages,
        };

        packages.Clear();

        var retained = Assert.Single(slice.Packages);
        Assert.Same(slicePackage, retained);
        Assert.Same(package, retained.Package);
        Assert.Same(artifact, retained.Artifact);
    }

    [Fact]
    public void ParsedDocument_IsDeeplyReadOnlyAgainstCasts()
    {
        var value = V3.LockFile.Parse(V3.LockFile.Serialize(MultiPlatform()));
        var before = V3.LockFile.Serialize(value);
        var coverage = value.Coverage!;

        AssertReadOnlyCollection(value.Direct, "extra");
        AssertReadOnlyCollection(value.Sei, Package("extra"));
        AssertReadOnlyCollection(coverage.Supported, "osx-arm64");
        AssertReadOnlyCollection(coverage.Unsupported, "win-arm64");

        var demo = value.Sei.Single(item => item.Name == "demo");
        AssertReadOnlyCollection(demo.Dependencies, Rel("extra"));
        AssertReadOnlyCollection(demo.Prerequisites, Rel("extra"));
        AssertReadOnlyCollection(demo.OptionalPeers, Rel("extra"));
        AssertReadOnlyCollection(demo.Conflicts, Rel("extra"));
        AssertReadOnlyCollection(demo.Artifacts, Artifact(sha: ShaB));

        var win = demo.Artifacts.Single(item => item.Rid == "win-x64");
        AssertReadOnlyCollection(win.Dependencies, Rel("extra"));
        AssertReadOnlyCollection(win.Prerequisites, Rel("extra"));
        AssertReadOnlyCollection(win.OptionalPeers, Rel("extra"));
        AssertReadOnlyCollection(win.Conflicts, Rel("extra"));

        var conditional = demo.Artifacts.Single(item => item.When is not null);
        AssertReadOnlyCollection(conditional.When!.Rids, "win-x64");

        var slice = value.Slice("win-x64");
        AssertReadOnlyCollection(slice.Packages, slice.Packages[0]);

        var explicitLock = V3.LockFile.Parse(V3.LockFile.Serialize(ExplicitSingle()));
        AssertReadOnlyCollection(explicitLock.Target!.Rids, "linux-x64");

        Assert.Equal(before, V3.LockFile.Serialize(value));
    }

    [Fact]
    public void SystemTextJsonDeserialization_ProducesDeeplyImmutableDocument()
    {
        var original = MultiPlatform();
        var options = new JsonSerializerOptions(JsonSerializerDefaults.Web);
        var json = JsonSerializer.Serialize(original, options);
        var value = JsonSerializer.Deserialize<V3.SeikoLock>(json, options)!;
        var coverage = value.Coverage!;

        Assert.Equal(V3.LockFile.Serialize(original), V3.LockFile.Serialize(value));
        AssertReadOnlyCollection(value.Direct, "extra");
        AssertReadOnlyCollection(value.Sei, Package("extra"));
        AssertReadOnlyCollection(coverage.Supported, "osx-arm64");
        AssertReadOnlyCollection(coverage.Unsupported, "win-arm64");

        var demo = value.Sei.Single(item => item.Name == "demo");
        AssertReadOnlyCollection(demo.Dependencies, Rel("extra"));
        AssertReadOnlyCollection(demo.Prerequisites, Rel("extra"));
        AssertReadOnlyCollection(demo.OptionalPeers, Rel("extra"));
        AssertReadOnlyCollection(demo.Conflicts, Rel("extra"));
        AssertReadOnlyCollection(demo.Artifacts, Artifact(sha: ShaB));

        var win = demo.Artifacts.Single(item => item.Rid == "win-x64");
        AssertReadOnlyCollection(win.Dependencies, Rel("extra"));
        AssertReadOnlyCollection(win.Prerequisites, Rel("extra"));
        AssertReadOnlyCollection(win.OptionalPeers, Rel("extra"));
        AssertReadOnlyCollection(win.Conflicts, Rel("extra"));

        var conditional = demo.Artifacts.Single(item => item.When is not null);
        AssertReadOnlyCollection(conditional.When!.Rids, "win-x64");
    }

    [Fact]
    public void PublicRelationHelpers_ReturnReadOnlyCollections()
    {
        var canonical = V3.LockRelations.Canonicalize(
            [Rel("b"), Rel("a"), Rel("a", "[1.0.0]")],
            "test"
        );
        Assert.Equal(["a", "a", "b"], canonical.Select(relation => relation.Name));
        AssertReadOnlyCollection(canonical, Rel("extra"));

        var encoded = V3.LockRelations.EncodeAll([Rel("a")], "test");
        Assert.Equal(["a"], encoded);
        AssertReadOnlyCollection(encoded, "extra");
    }

    [Fact]
    public void ImmutableDocument_PreservesSerializationSortingAndSlicing()
    {
        var json = V3.LockFile.Serialize(MultiPlatform());
        var parsed = V3.LockFile.Parse(json);

        Assert.Equal(json, V3.LockFile.Serialize(parsed));
        Assert.Equal(["linux-x64", "win-x64"], parsed.Coverage!.Supported);
        Assert.Equal(["osx-arm64"], parsed.Coverage.Unsupported);
        Assert.True(parsed.Coverage.Other);

        var win = parsed.Slice("win-x64");
        Assert.True(win.Supported);
        Assert.Equal(["demo", "native-helper"], win.Packages.Select(package => package.Name));
        var demo = win.Find("demo")!;
        Assert.Equal("2.1.0", demo.Version);
        Assert.Equal(
            ["native-helper"],
            demo.ArtifactDependencies.Select(relation => relation.Name)
        );
    }
}

using System.Text.Json.Nodes;
using V3 = Seiko.LockV3;

namespace Seiko.Tests;

// Reusable valid v3 fixtures for format, slice and validator tests.
internal static class LockV3Fixture
{
    public const string ShaA = "aaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaa";
    public const string ShaB = "bbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbb";
    public const string ShaC = "cccccccccccccccccccccccccccccccccccccccccccccccccccccccccccccccc";
    public const string ShaD = "dddddddddddddddddddddddddddddddddddddddddddddddddddddddddddddddd";

    public static SeiDependency Rel(string name, string? version = null) =>
        new() { Name = name, Version = version };

    public static V3.LockedArtifact Artifact(
        string? rid = null,
        string sha = ShaA,
        int? group = null,
        V3.LockWhen? when = null,
        string? originPath = null,
        SeiDependency[]? dependencies = null,
        SeiDependency[]? prerequisites = null,
        SeiDependency[]? optionalPeers = null,
        SeiDependency[]? conflicts = null
    ) =>
        new()
        {
            Rid = rid,
            Sha256 = sha,
            Group = group,
            When = when,
            OriginPath = originPath,
            Dependencies = dependencies ?? [],
            Prerequisites = prerequisites ?? [],
            OptionalPeers = optionalPeers ?? [],
            Conflicts = conflicts ?? [],
        };

    public static V3.LockedSei Package(
        string name,
        string version = "1.0.0",
        string source = "official",
        V3.LockedArtifact[]? artifacts = null,
        SeiDependency[]? dependencies = null,
        SeiDependency[]? prerequisites = null,
        SeiDependency[]? optionalPeers = null,
        SeiDependency[]? conflicts = null
    ) =>
        new()
        {
            Name = name,
            Version = version,
            Source = source,
            Artifacts = artifacts ?? [Artifact()],
            Dependencies = dependencies ?? [],
            Prerequisites = prerequisites ?? [],
            OptionalPeers = optionalPeers ?? [],
            Conflicts = conflicts ?? [],
        };

    public static V3.SeikoLock UniversalSingle() =>
        new()
        {
            Direct = ["demo"],
            Sei = [Package("demo")],
        };

    public static V3.SeikoLock ExplicitSingle() =>
        new()
        {
            Target = new V3.LockTarget { Rids = ["win-x64"] },
            Direct = ["demo"],
            Sei = [Package("demo", artifacts: [Artifact("win-x64")])],
        };

    public static V3.SeikoLock MultiPlatform() =>
        new()
        {
            Coverage = new V3.LockCoverage
            {
                Supported = ["linux-x64", "win-x64"],
                Unsupported = ["osx-arm64"],
                Other = true,
            },
            Direct = ["demo"],
            Sei =
            [
                Package(
                    "demo",
                    "2.1.0",
                    artifacts:
                    [
                        Artifact(when: new V3.LockWhen { Other = true }, sha: ShaA),
                        Artifact("linux-x64", ShaB),
                        Artifact(
                            "win-x64",
                            ShaC,
                            group: 0,
                            dependencies: [Rel("native-helper", "[1.0.0,2.0.0)")]
                        ),
                    ]
                ),
                Package(
                    "native-helper",
                    "1.2.0",
                    artifacts: [Artifact("win-x64", ShaD)]
                ),
            ],
        };

    public static V3.SeikoLock Parse(V3.SeikoLock value) =>
        V3.LockFile.Parse(V3.LockFile.Serialize(value));

    public static string RawUniversal()
    {
        var root = new JsonObject
        {
            ["schemaVersion"] = 3,
            ["direct"] = new JsonArray("demo"),
            ["sei"] = new JsonArray(
                new JsonObject
                {
                    ["name"] = "demo",
                    ["version"] = "1.0.0",
                    ["source"] = "official",
                    ["artifacts"] = new JsonArray(
                        new JsonObject { ["sha256"] = ShaA }
                    ),
                }
            ),
        };
        return root.ToJsonString();
    }

    public static V3.SeikoLock Replace(
        V3.SeikoLock value,
        V3.LockTarget? target = null,
        bool clearTarget = false,
        V3.LockCoverage? coverage = null,
        bool clearCoverage = false,
        string[]? direct = null,
        V3.LockedSei[]? sei = null
    ) =>
        new()
        {
            SchemaVersion = value.SchemaVersion,
            Target = clearTarget ? null : target ?? value.Target,
            Coverage = clearCoverage ? null : coverage ?? value.Coverage,
            Direct = direct ?? value.Direct,
            Sei = sei ?? value.Sei,
        };
}

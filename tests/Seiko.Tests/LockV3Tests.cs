using System.Text.Json;
using System.Text.Json.Nodes;
using V3 = Seiko.LockV3;
using Xunit;
using static Seiko.Tests.LockV3Fixture;

namespace Seiko.Tests;

public sealed class LockV3Tests
{
    [Fact]
    public void CanonicalSerialization_NormalizesOrderSpellingAndRelations()
    {
        var json = $$"""
            {
              "sei": [
                {
                  "name": "demo",
                  "version": "1.0",
                  "source": "official",
                  "dependencies": [
                    "helper @ [1.0.0]",
                    "helper@[1.0.0]",
                    "helper"
                  ],
                  "artifacts": [
                    { "sha256": "{{new string('A', 64)}}" }
                  ]
                },
                {
                  "artifacts": [{ "sha256": "{{new string('B', 64)}}" }],
                  "source": "official",
                  "version": "1.0.0",
                  "name": "helper"
                }
              ],
              "direct": ["helper", "demo"],
              "target": { "rids": [" WIN-X64 ", "linux-x64"] },
              "schemaVersion": 3
            }
            """;

        var value = V3.LockFile.Parse(json);
        var text = V3.LockFile.Serialize(value);

        Assert.StartsWith("{\n  \"schemaVersion\": 3,", text);
        Assert.DoesNotContain("\r", text);
        Assert.Contains(
            """
              "target": {
                "rids": [
                  "linux-x64",
                  "win-x64"
                ]
              },
            """,
            text
        );
        Assert.Contains(
            """
              "direct": [
                "demo",
                "helper"
              ],
            """,
            text
        );
        Assert.Contains("\"version\": \"1.0.0\"", text);
        Assert.Contains("\"sha256\": \"" + ShaA + "\"", text);
        var demo = JsonNode.Parse(text)!["sei"]!.AsArray()
            .Single(node => node!["name"]!.GetValue<string>() == "demo")!;
        Assert.Equal(
            ["helper", "helper@[1.0.0]"],
            demo["dependencies"]!.AsArray().Select(node => node!.GetValue<string>())
        );
        Assert.True(
            text.IndexOf("\"name\": \"demo\"", StringComparison.Ordinal)
                < text.IndexOf("\"name\": \"helper\"", StringComparison.Ordinal)
        );
        Assert.Equal(text, V3.LockFile.Serialize(V3.LockFile.Parse(text)));
        Assert.False(text.Contains('\uFEFF'));
    }

    [Fact]
    public void CanonicalSerialization_IsByteStableForReorderedInput()
    {
        var canonical = V3.LockFile.Serialize(MultiPlatform());
        var reordered = V3.LockFile.Serialize(
            V3.LockFile.Parse(
                """
                {
                  "schemaVersion": 3,
                  "sei": [
                    {
                      "artifacts": [{ "rid": "win-x64", "sha256": "DDDDDDDDDDDDDDDDDDDDDDDDDDDDDDDDDDDDDDDDDDDDDDDDDDDDDDDDDDDDDDDD" }],
                      "version": "1.2",
                      "source": "official",
                      "name": "native-helper"
                    },
                    {
                      "artifacts": [
                        { "dependencies": ["native-helper @ [1.0.0, 2.0.0)"], "group": 0, "sha256": "CCCCCCCCCCCCCCCCCCCCCCCCCCCCCCCCCCCCCCCCCCCCCCCCCCCCCCCCCCCCCCCC", "rid": "WIN-X64" },
                        { "sha256": "BBBBBBBBBBBBBBBBBBBBBBBBBBBBBBBBBBBBBBBBBBBBBBBBBBBBBBBBBBBBBBBB", "rid": "linux-x64" },
                        { "when": { "other": true }, "sha256": "AAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAA" }
                      ],
                      "source": "official",
                      "version": "2.1",
                      "name": "demo"
                    }
                  ],
                  "coverage": {
                    "other": true,
                    "unsupported": ["OSX-ARM64"],
                    "supported": ["win-x64", "linux-x64"]
                  },
                  "direct": ["demo"]
                }
                """
            )
        );

        Assert.Equal(canonical, reordered);
        Assert.Contains("\"version\": \"1.2.0\"", reordered);
        Assert.Contains("\"version\": \"2.1.0\"", reordered);
        Assert.Contains("\"rid\": \"win-x64\"", reordered);
        Assert.Contains("\"group\": 0", reordered);
        var reorderedDemo = JsonNode.Parse(reordered)!["sei"]!.AsArray()
            .Single(node => node!["name"]!.GetValue<string>() == "demo")!;
        var win = reorderedDemo["artifacts"]!.AsArray()
            .Single(node => node!["rid"]?.GetValue<string>() == "win-x64")!;
        Assert.Equal(
            ["native-helper@[1.0.0,2.0.0)"],
            win["dependencies"]!.AsArray().Select(node => node!.GetValue<string>())
        );
    }

    [Fact]
    public void Read_ReturnsNullWhenMissing()
    {
        var path = Path.Combine(
            Path.GetTempPath(),
            "missing-seiko-" + Guid.NewGuid().ToString("N") + ".json"
        );
        Assert.Null(V3.LockFile.Read(path));
    }

    [Fact]
    public void Write_UsesUtf8WithoutBomAndCleansTempFile()
    {
        var directory = Path.Combine(
            Path.GetTempPath(),
            "seiko-lockv3-" + Guid.NewGuid().ToString("N")
        );
        Directory.CreateDirectory(directory);
        try
        {
            var path = Path.Combine(directory, "seiko.lock");
            V3.LockFile.Write(path, MultiPlatform());

            var bytes = File.ReadAllBytes(path);
            Assert.False(bytes.Length >= 3 && bytes[0] == 0xEF && bytes[1] == 0xBB && bytes[2] == 0xBF);
            Assert.DoesNotContain((byte)'\r', bytes);
            Assert.Equal(V3.LockFile.Serialize(MultiPlatform()), File.ReadAllText(path));
            Assert.Empty(Directory.GetFiles(directory, "*.tmp-*"));
            Assert.Equal(
                V3.LockFile.Serialize(MultiPlatform()),
                V3.LockFile.Serialize(V3.LockFile.Read(path)!)
            );
        }
        finally
        {
            Directory.Delete(directory, recursive: true);
        }
    }

    [Fact]
    public void Parse_AcceptsJsonWithUtf8Bom()
    {
        var bytes = new byte[] { 0xEF, 0xBB, 0xBF }
            .Concat(System.Text.Encoding.UTF8.GetBytes(RawUniversal()))
            .ToArray();
        var path = Path.Combine(
            Path.GetTempPath(),
            "bom-seiko-" + Guid.NewGuid().ToString("N") + ".json"
        );
        File.WriteAllBytes(path, bytes);
        try
        {
            var value = V3.LockFile.Read(path);
            Assert.NotNull(value);
            Assert.Equal(["demo"], value.Direct);
        }
        finally
        {
            File.Delete(path);
        }
    }

    [Theory]
    [InlineData("unknown field")]
    [InlineData("duplicate property")]
    [InlineData("duplicate nested property")]
    [InlineData("null field")]
    [InlineData("wrong type")]
    [InlineData("missing direct")]
    [InlineData("missing sei")]
    [InlineData("invalid sha")]
    [InlineData("invalid relation")]
    [InlineData("invalid rid")]
    [InlineData("duplicate rid")]
    [InlineData("target and coverage")]
    [InlineData("empty when")]
    [InlineData("unknown node field")]
    [InlineData("unknown artifact field")]
    [InlineData("negative group")]
    [InlineData("origin path missing")]
    [InlineData("origin path not allowed")]
    [InlineData("empty artifacts")]
    [InlineData("empty target rids")]
    [InlineData("empty coverage")]
    [InlineData("coverage overlap")]
    [InlineData("missing artifact sha")]
    [InlineData("unknown when field")]
    [InlineData("blank rid")]
    public void Parse_RejectsStrictViolations(string kind)
    {
        var json = kind switch
        {
            "unknown field" => Mutate(root => root["extra"] = true),
            "duplicate property" => RawUniversal()
                .Replace("\"schemaVersion\":3", "\"schemaVersion\":3,\"schemaVersion\":3"),
            "duplicate nested property" => RawUniversal()
                .Replace(
                    "\"source\":\"official\"",
                    "\"source\":\"official\",\"source\":\"official\""
                ),
            "null field" => Mutate(root => root["direct"] = null),
            "wrong type" => Mutate(root => root["direct"] = "demo"),
            "missing direct" => Mutate(root => root.Remove("direct")),
            "missing sei" => Mutate(root => root.Remove("sei")),
            "invalid sha" => Mutate(root => ArtifactNode(root)["sha256"] = "xyz"),
            "invalid relation" => Mutate(root =>
                PackageNode(root)["dependencies"] = new JsonArray("x=not-a-range")
            ),
            "invalid rid" => Mutate(root =>
                root["target"] = new JsonObject { ["rids"] = new JsonArray("*") }
            ),
            "duplicate rid" => Mutate(root =>
                root["target"] = new JsonObject
                {
                    ["rids"] = new JsonArray("win-x64", " WIN-X64 "),
                }
            ),
            "target and coverage" => Mutate(root =>
            {
                root["target"] = new JsonObject { ["rids"] = new JsonArray("win-x64") };
                root["coverage"] = new JsonObject { ["other"] = true };
            }),
            "empty when" => Mutate(root => ArtifactNode(root)["when"] = new JsonObject()),
            "unknown node field" => Mutate(root => PackageNode(root)["extra"] = 1),
            "unknown artifact field" => Mutate(root => ArtifactNode(root)["extra"] = 1),
            "negative group" => Mutate(root => ArtifactNode(root)["group"] = -1),
            "origin path missing" => Mutate(root => PackageNode(root)["source"] = "origin"),
            "origin path not allowed" => Mutate(root =>
                ArtifactNode(root)["originPath"] = "./x.sei"
            ),
            "empty artifacts" => Mutate(root =>
                PackageNode(root)["artifacts"] = new JsonArray()
            ),
            "empty target rids" => Mutate(root =>
                root["target"] = new JsonObject { ["rids"] = new JsonArray() }
            ),
            "empty coverage" => Mutate(root => root["coverage"] = new JsonObject()),
            "coverage overlap" => Mutate(root =>
                root["coverage"] = new JsonObject
                {
                    ["supported"] = new JsonArray("win-x64"),
                    ["unsupported"] = new JsonArray("WIN-X64"),
                }
            ),
            "missing artifact sha" => Mutate(root => ArtifactNode(root).Remove("sha256")),
            "unknown when field" => Mutate(root =>
                ArtifactNode(root)["when"] = new JsonObject { ["extra"] = true }
            ),
            "blank rid" => Mutate(root =>
                root["target"] = new JsonObject { ["rids"] = new JsonArray("  ") }
            ),
            _ => throw new InvalidOperationException(kind),
        };

        var error = Assert.Throws<SeikoException>(() => V3.LockFile.Parse(json));
        Assert.Equal("lock", error.Code);
        Assert.Contains("invalid lock file", error.Message);
    }

    [Fact]
    public void Parse_RejectsOldSchemaAsIo()
    {
        var json = RawUniversal().Replace("\"schemaVersion\":3", "\"schemaVersion\":2");
        var error = Assert.Throws<SeikoException>(() => V3.LockFile.Parse(json));
        Assert.Equal("io", error.Code);
        Assert.Contains("unsupported lock schemaVersion 2", error.Message);
    }

    [Fact]
    public void Parse_RejectsMissingSchemaVersion()
    {
        var json = RawUniversal().Replace("\"schemaVersion\":3,", "");
        var error = Assert.Throws<SeikoException>(() => V3.LockFile.Parse(json));
        Assert.Equal("lock", error.Code);
        Assert.Contains("schemaVersion", error.Message);
    }

    [Fact]
    public void Parse_RejectsMalformedJsonAndNonObjectRoot()
    {
        var malformed = Assert.Throws<SeikoException>(() => V3.LockFile.Parse("{"));
        Assert.Equal("lock", malformed.Code);

        var array = Assert.Throws<SeikoException>(() => V3.LockFile.Parse("[]"));
        Assert.Equal("lock", array.Code);
    }

    [Fact]
    public void Parse_NormalizesWildcardArtifactRidToOmitted()
    {
        var value = V3.LockFile.Parse(
            """
            {
              "schemaVersion": 3,
              "direct": ["demo"],
              "sei": [
                {
                  "name": "demo",
                  "version": "1.0.0",
                  "source": "official",
                  "artifacts": [
                    { "rid": " * ", "sha256": "aaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaa" }
                  ]
                }
              ]
            }
            """
        );
        Assert.Null(value.Sei[0].Artifacts[0].Rid);
        Assert.DoesNotContain("\"rid\"", V3.LockFile.Serialize(value));
    }

    [Fact]
    public void Relations_NormalizeAndDedupePerKindOnly()
    {
        Assert.Equal("demo", V3.LockRelations.Encode(Rel("demo")));
        Assert.Equal("demo", V3.LockRelations.Encode(Rel("demo", "*")));
        Assert.Equal("demo@[1.0.0]", V3.LockRelations.Encode(Rel("demo", "[1.0]")));
        Assert.Equal("demo", V3.LockRelations.Encode(Rel("demo", "  ")));

        Assert.True(V3.LockRelations.TryDecode(" demo @ [1.0, 2.0) ", out var relation, out _));
        Assert.Equal("demo", relation.Name);
        Assert.Equal("[1.0.0,2.0.0)", relation.Version);

        var canonical = V3.LockRelations.Canonicalize(
            [
                Rel("b", "[1.0.0]"),
                Rel("a", "2.0"),
                Rel("a", "[1.0.0, 2.0.0)"),
                Rel("a", "[1.0.0,2.0.0)"),
                Rel("a", "*"),
            ],
            "test"
        );
        Assert.Equal(
            ["a", "a@[1.0.0,2.0.0)", "a@[2.0.0,)", "b@[1.0.0]"],
            canonical.Select(V3.LockRelations.Encode)
        );

        Assert.False(
            V3.LockRelations.TryDecode("pkg@part@[1.0.0]", out _, out var atNameError)
        );
        Assert.Contains("invalid package name", atNameError);

        Assert.False(V3.LockRelations.TryDecode("demo@", out _, out _));
        Assert.False(V3.LockRelations.TryDecode("@1.0.0", out _, out _));
        Assert.False(V3.LockRelations.TryDecode("bad/name@[1.0.0]", out _, out _));
    }

    [Fact]
    public void Relations_RestrictedAsciiNamesRoundTripAndRejectAtSigns()
    {
        Assert.Equal("pkg.part", V3.LockRelations.Encode(Rel("pkg.part")));
        Assert.Equal(
            "pkg-part_1@[1.0.0]",
            V3.LockRelations.Encode(Rel("pkg-part_1", "[1.0.0]"))
        );
        Assert.Equal("_digit9.a-b", V3.LockRelations.Encode(Rel("_digit9.a-b")));

        Assert.True(V3.LockRelations.TryDecode("pkg.part", out var plain, out _));
        Assert.Equal("pkg.part", plain.Name);
        Assert.Null(plain.Version);
        Assert.True(
            V3.LockRelations.TryDecode("pkg-part_1@[1.0.0]", out var ranged, out _)
        );
        Assert.Equal("pkg-part_1", ranged.Name);
        Assert.Equal("[1.0.0]", ranged.Version);
        Assert.True(
            V3.LockRelations.TryDecode(
                V3.LockRelations.Encode(Rel("_digit9.a-b", "[1.0.0,2.0.0)")),
                out var roundTrip,
                out _
            )
        );
        Assert.Equal("_digit9.a-b", roundTrip.Name);
        Assert.Equal("[1.0.0,2.0.0)", roundTrip.Version);

        var encodeError = Assert.Throws<SeikoException>(() =>
            V3.LockRelations.Encode(Rel("pkg@part"))
        );
        Assert.Equal("lock", encodeError.Code);
        Assert.Contains("invalid relation name 'pkg@part'", encodeError.Message);

        var canonical = V3.LockRelations.Canonicalize(
            [Rel("pkg.part", "[1.0.0]"), Rel("pkg.part", "[1.0]")],
            "test"
        );
        Assert.Equal("pkg.part@[1.0.0]", V3.LockRelations.Encode(Assert.Single(canonical)));
        var keyError = Assert.Throws<SeikoException>(() =>
            V3.LockRelations.Key([Rel("pkg..part")], "test")
        );
        Assert.Contains("invalid package name 'pkg..part'", keyError.Message);

        Assert.False(V3.LockRelations.TryDecode("pkg@part", out _, out var plainError));
        Assert.Contains("invalid version range", plainError);
    }

    [Fact]
    public void Parse_RejectsAtSignNamesInDirectPackagesAndRelations()
    {
        var directError = Assert.Throws<SeikoException>(() =>
            V3.LockFile.Parse(Mutate(root => root["direct"] = new JsonArray("pkg@part")))
        );
        Assert.Equal("lock", directError.Code);
        Assert.Contains("direct contains invalid package name 'pkg@part'", directError.Message);

        var packageError = Assert.Throws<SeikoException>(() =>
            V3.LockFile.Parse(Mutate(root => PackageNode(root)["name"] = "pkg@part"))
        );
        Assert.Equal("lock", packageError.Code);
        Assert.Contains("invalid package name 'pkg@part'", packageError.Message);

        var relationError = Assert.Throws<SeikoException>(() =>
            V3.LockFile.Parse(
                Mutate(root =>
                    ArtifactNode(root)["dependencies"] = new JsonArray("pkg@part@[1.0.0]")
                )
            )
        );
        Assert.Equal("lock", relationError.Code);
        Assert.Contains("invalid package name", relationError.Message);
        Assert.Contains("pkg@part@[1.0.0]", relationError.Message);

        var plainRelationError = Assert.Throws<SeikoException>(() =>
            V3.LockFile.Parse(
                Mutate(root =>
                    ArtifactNode(root)["dependencies"] = new JsonArray("pkg@part")
                )
            )
        );
        Assert.Equal("lock", plainRelationError.Code);
        Assert.Contains("invalid version range", plainRelationError.Message);
    }

    [Fact]
    public void Slice_Universal_ReturnsSameGraphForConcreteAndOther()
    {
        var value = V3.LockFile.Parse(V3.LockFile.Serialize(UniversalSingle()));
        var concrete = value.Slice("linux-x64");
        var other = value.Slice(V3.ResolutionTarget.Other);

        Assert.True(concrete.Supported);
        Assert.True(other.Supported);
        Assert.Equal("demo", Assert.Single(concrete.Packages).Name);
        Assert.Equal("demo", Assert.Single(other.Packages).Name);
        Assert.Equal("linux-x64", concrete.Target.Rid);
        Assert.True(other.Target.IsOther);
    }

    [Fact]
    public void Slice_MultiPlatform_SelectsConditionedArtifactsAndUnsupportedPlatforms()
    {
        var value = V3.LockFile.Parse(V3.LockFile.Serialize(MultiPlatform()));

        var win = value.Slice("win-x64");
        Assert.True(win.Supported);
        Assert.Equal(2, win.Packages.Count);
        Assert.Equal(ShaC, win.Find("demo")!.Artifact.Sha256);
        Assert.Equal(0, win.Find("demo")!.Artifact.Group);
        Assert.Equal(ShaD, win.Find("native-helper")!.Artifact.Sha256);

        var linux = value.Slice("linux-x64");
        Assert.True(linux.Supported);
        var linuxDemo = Assert.Single(linux.Packages);
        Assert.Equal(ShaB, linuxDemo.Artifact.Sha256);
        Assert.Null(linuxDemo.Artifact.Group);

        var osx = value.Slice("osx-arm64");
        Assert.False(osx.Supported);
        Assert.Empty(osx.Packages);
        Assert.Equal("osx-arm64", osx.Target.Rid);

        var otherConcrete = value.Slice("win-arm64");
        Assert.True(otherConcrete.Supported);
        Assert.Equal(ShaA, Assert.Single(otherConcrete.Packages).Artifact.Sha256);
        Assert.Equal("win-arm64", otherConcrete.Target.Rid);

        var other = value.Slice(V3.ResolutionTarget.Other);
        Assert.True(other.Supported);
        Assert.Equal(ShaA, Assert.Single(other.Packages).Artifact.Sha256);
        Assert.True(other.Target.IsOther);
    }

    [Fact]
    public void Slice_CoverageOtherFalse_UnlistedPlatformsAreUnsupported()
    {
        var value = V3.LockFile.Parse(
            """
            {
              "schemaVersion": 3,
              "coverage": { "supported": ["win-x64"], "other": false },
              "direct": ["demo"],
              "sei": [
                {
                  "name": "demo",
                  "version": "1.0.0",
                  "source": "official",
                  "artifacts": [
                    { "rid": "win-x64", "sha256": "aaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaa" }
                  ]
                }
              ]
            }
            """
        );

        Assert.True(value.Slice("win-x64").Supported);
        Assert.False(value.Slice("linux-x64").Supported);
        Assert.False(value.Slice("win-arm64").Supported);
        Assert.False(value.Slice(V3.ResolutionTarget.Other).Supported);
    }

    [Fact]
    public void Slice_ExplicitTarget_RejectsPlatformOutsideTarget()
    {
        var value = V3.LockFile.Parse(V3.LockFile.Serialize(ExplicitSingle()));

        Assert.True(value.Slice("WIN-X64").Supported);
        var error = Assert.Throws<SeikoException>(() => value.Slice("linux-x64"));
        Assert.Equal("lock", error.Code);
        Assert.Contains("outside lock target", error.Message);
        Assert.False(value.Slice(V3.ResolutionTarget.Other).Supported);
    }

    [Fact]
    public void Slice_OmittedWhenMeansOriginalRidForEverySolvedPlatform()
    {
        // Explicit wildcard artifact without when: matches concrete and Other.
        var wildcard = UniversalSingle();
        Assert.True(wildcard.Slice("linux-x64").Supported);
        Assert.True(wildcard.Slice(V3.ResolutionTarget.Other).Supported);

        // Concrete rid without when matches exactly that platform and never Other.
        var explicitLock = ExplicitSingle();
        Assert.True(explicitLock.Slice("win-x64").Supported);
        Assert.False(explicitLock.Slice(V3.ResolutionTarget.Other).Supported);

        // In coverage mode an explicit concrete rid without when does not
        // spill into Other unless Other is a wildcard match.
        var multi = MultiPlatform();
        var win = multi.Slice("win-x64");
        Assert.Equal(ShaC, win.Find("demo")!.Artifact.Sha256);
        var other = multi.Slice(V3.ResolutionTarget.Other);
        Assert.Equal(ShaA, other.Find("demo")!.Artifact.Sha256);
    }

    [Fact]
    public void Validate_ChecksDirectDependenciesPrerequisitesOptionalPeersAndConflicts()
    {
        var missingDirect = Replace(
            UniversalSingle(),
            direct: ["demo", "ghost"]
        );
        var error = Assert.Throws<SeikoException>(() => V3.LockValidator.Validate(missingDirect));
        Assert.Equal("lock", error.Code);
        Assert.Contains("direct dependency 'ghost'", error.Message);

        var mismatch = new V3.SeikoLock
        {
            Direct = ["demo"],
            Sei =
            [
                Package("demo", dependencies: [Rel("helper", "[2.0.0]")]),
                Package("helper", "1.0.0"),
            ],
        };
        error = Assert.Throws<SeikoException>(() => V3.LockValidator.Validate(mismatch));
        Assert.Equal("lock", error.Code);
        Assert.Contains("requires dependency helper", error.Message);

        var unreachable = new V3.SeikoLock
        {
            Direct = ["demo"],
            Sei = [Package("demo"), Package("orphan")],
        };
        error = Assert.Throws<SeikoException>(() => V3.LockValidator.Validate(unreachable));
        Assert.Contains("not reachable", error.Message);

        var prerequisite = new V3.SeikoLock
        {
            Direct = ["demo"],
            Sei =
            [
                Package("demo", prerequisites: [Rel("host", "[2.0.0]")]),
                Package("host", "1.0.0"),
            ],
        };
        error = Assert.Throws<SeikoException>(() => V3.LockValidator.Validate(prerequisite));
        Assert.Contains("requires prerequisite host", error.Message);

        var optionalAbsent = new V3.SeikoLock
        {
            Direct = ["demo"],
            Sei = [Package("demo", optionalPeers: [Rel("peer", "[1.0.0]")])],
        };
        V3.LockValidator.Validate(optionalAbsent);

        var optionalPresent = new V3.SeikoLock
        {
            Direct = ["demo", "peer"],
            Sei =
            [
                Package("demo", optionalPeers: [Rel("peer", "[2.0.0]")]),
                Package("peer", "1.0.0"),
            ],
        };
        error = Assert.Throws<SeikoException>(() => V3.LockValidator.Validate(optionalPresent));
        Assert.Contains("requires optional peer peer", error.Message);

        var conflict = new V3.SeikoLock
        {
            Direct = ["demo"],
            Sei =
            [
                Package("demo", conflicts: [Rel("other", "[1.0.0]")]),
                Package("other", "1.0.0"),
            ],
        };
        error = Assert.Throws<SeikoException>(() => V3.LockValidator.Validate(conflict));
        Assert.Contains("conflicts with other", error.Message);

        var conflictAbsent = new V3.SeikoLock
        {
            Direct = ["demo"],
            Sei = [Package("demo", conflicts: [Rel("other", "[1.0.0]")])],
        };
        V3.LockValidator.Validate(conflictAbsent);
    }

    [Fact]
    public void Validate_ChecksArtifactLayerRelations()
    {
        var mismatch = new V3.SeikoLock
        {
            Direct = ["demo"],
            Sei =
            [
                Package(
                    "demo",
                    artifacts:
                    [
                        Artifact(
                            dependencies: [Rel("helper", "[2.0.0]")]
                        ),
                    ]
                ),
                Package("helper", "1.0.0"),
            ],
        };
        var error = Assert.Throws<SeikoException>(() => V3.LockValidator.Validate(mismatch));
        Assert.Contains("requires artifact dependency helper", error.Message);

        // Node and artifact layers are separate relation sets; an artifact
        // conflict applies only when that artifact is active.
        var layered = new V3.SeikoLock
        {
            Target = new V3.LockTarget { Rids = ["win-x64"] },
            Direct = ["demo"],
            Sei =
            [
                Package(
                    "demo",
                    artifacts:
                    [
                        Artifact(
                            "win-x64",
                            conflicts: [Rel("other", "[1.0.0]")]
                        ),
                    ]
                ),
                Package("other", "1.0.0", artifacts: [Artifact("win-x64")]),
            ],
        };
        error = Assert.Throws<SeikoException>(() => V3.LockValidator.Validate(layered));
        Assert.Contains("conflicts with other", error.Message);
    }

    [Fact]
    public void Validate_RejectsConditionOverlapAndOutOfCoverageConditions()
    {
        var overlap = new V3.SeikoLock
        {
            Target = new V3.LockTarget { Rids = ["win-x64"] },
            Direct = ["demo"],
            Sei =
            [
                Package(
                    "demo",
                    artifacts:
                    [
                        Artifact("win-x64"),
                        Artifact("win-x64", ShaB),
                    ]
                ),
            ],
        };
        var error = Assert.Throws<SeikoException>(() => V3.LockValidator.Validate(overlap));
        Assert.Contains("active artifact variants", error.Message);

        var outside = Replace(
            MultiPlatform(),
            sei:
            [
                Package(
                    "demo",
                    artifacts:
                    [
                        Artifact(when: new V3.LockWhen { Rids = ["osx-arm64"] }),
                    ]
                ),
            ]
        );
        error = Assert.Throws<SeikoException>(() => V3.LockValidator.Validate(outside));
        Assert.Contains("when.rid", error.Message);

        var noOther = new V3.SeikoLock
        {
            Coverage = new V3.LockCoverage
            {
                Supported = ["win-x64"],
                Other = false,
            },
            Direct = ["demo"],
            Sei =
            [
                Package(
                    "demo",
                    artifacts:
                    [
                        Artifact(
                            "win-x64",
                            when: new V3.LockWhen { Other = true }
                        ),
                    ]
                ),
            ],
        };
        error = Assert.Throws<SeikoException>(() => V3.LockValidator.Validate(noOther));
        Assert.Contains("Other", error.Message);

        var uncovered = new V3.SeikoLock
        {
            Coverage = new V3.LockCoverage
            {
                Supported = ["win-x64"],
                Other = false,
            },
            Direct = ["demo"],
            Sei =
            [
                Package("demo", artifacts: [Artifact("linux-x64")]),
            ],
        };
        error = Assert.Throws<SeikoException>(() => V3.LockValidator.Validate(uncovered));
        Assert.Contains("matches no covered platform", error.Message);
    }

    [Fact]
    public void Validate_ReconcilesCoverageWithSolvedAndUnsolvableSlices()
    {
        var valid = new V3.SeikoLock
        {
            Coverage = new V3.LockCoverage
            {
                Supported = ["win-x64"],
                Unsupported = ["linux-x64"],
                Other = false,
            },
            Direct = ["demo"],
            Sei = [Package("demo", artifacts: [Artifact("win-x64")])],
        };
        V3.LockValidator.Validate(valid);

        var wildcard = Replace(
            valid,
            sei: [Package("demo")]
        );
        V3.LockValidator.Validate(wildcard);
        Assert.True(wildcard.Slice("win-x64").Supported);
        Assert.False(wildcard.Slice("linux-x64").Supported);
        Assert.False(wildcard.Slice(V3.ResolutionTarget.Other).Supported);

        var otherPromised = new V3.SeikoLock
        {
            Coverage = new V3.LockCoverage
            {
                Supported = ["win-x64"],
                Other = true,
            },
            Direct = ["demo"],
            Sei =
            [
                Package(
                    "demo",
                    artifacts:
                    [
                        Artifact("win-x64"),
                        Artifact(when: new V3.LockWhen { Other = true }),
                    ]
                ),
            ],
        };
        // The Other artifact supplies a solution; this lock is valid.
        V3.LockValidator.Validate(otherPromised);

        var otherBroken = new V3.SeikoLock
        {
            Coverage = new V3.LockCoverage
            {
                Supported = ["win-x64"],
                Other = true,
            },
            Direct = ["demo"],
            Sei =
            [
                Package(
                    "demo",
                    artifacts:
                    [
                        Artifact("win-x64"),
                        Artifact(
                            when: new V3.LockWhen { Other = true },
                            dependencies: [Rel("missing-helper")]
                        ),
                    ]
                ),
            ],
        };
        var parseError = Assert.Throws<SeikoException>(() =>
            V3.LockValidator.Validate(otherBroken)
        );
        Assert.Contains("missing-helper", parseError.Message);
    }

    [Fact]
    public void Validate_OmittedWhenIsLimitedToSolvedPlatforms()
    {
        var unsupportedCovered = new V3.SeikoLock
        {
            Coverage = new V3.LockCoverage
            {
                Unsupported = ["linux-x64"],
                Other = true,
            },
            Direct = ["demo"],
            Sei = [Package("demo")],
        };
        var parsed = V3.LockFile.Parse(V3.LockFile.Serialize(unsupportedCovered));
        Assert.True(parsed.Slice("win-x64").Supported);
        Assert.False(parsed.Slice("linux-x64").Supported);
        Assert.True(parsed.Slice(V3.ResolutionTarget.Other).Supported);

        var otherUnsupported = new V3.SeikoLock
        {
            Coverage = new V3.LockCoverage
            {
                Supported = ["win-x64"],
                Other = false,
            },
            Direct = ["demo"],
            Sei = [Package("demo")],
        };
        V3.LockValidator.Validate(otherUnsupported);
        Assert.True(otherUnsupported.Slice("win-x64").Supported);
        Assert.False(otherUnsupported.Slice("linux-x64").Supported);
        Assert.False(otherUnsupported.Slice(V3.ResolutionTarget.Other).Supported);

        // Explicit conditions still may not name an unsupported platform.
        var explicitUnsupported = Replace(
            unsupportedCovered,
            sei:
            [
                Package(
                    "demo",
                    artifacts:
                    [
                        Artifact(when: new V3.LockWhen { Rids = ["linux-x64"] }),
                    ]
                ),
            ]
        );
        var error = Assert.Throws<SeikoException>(() =>
            V3.LockValidator.Validate(explicitUnsupported)
        );
        Assert.Contains("when.rid", error.Message);
    }

    [Fact]
    public void Validate_OmittedWhenMustMatchASolvedPlatform()
    {
        var json = $$"""
            {
              "schemaVersion": 3,
              "coverage": {
                "unsupported": ["linux-x64"],
                "other": true
              },
              "direct": ["demo"],
              "sei": [
                {
                  "name": "demo",
                  "version": "1.0.0",
                  "source": "official",
                  "artifacts": [
                    { "rid": "*", "sha256": "{{ShaA}}" },
                    { "rid": "linux-x64", "sha256": "{{ShaB}}" }
                  ]
                }
              ]
            }
            """;
        var error = Assert.Throws<SeikoException>(() => V3.LockFile.Parse(json));
        Assert.Equal("lock", error.Code);
        Assert.Contains("matches no covered platform", error.Message);

        var valid = V3.LockFile.Parse(
            $$"""
            {
              "schemaVersion": 3,
              "coverage": {
                "unsupported": ["linux-x64"],
                "other": true
              },
              "direct": ["demo"],
              "sei": [
                {
                  "name": "demo",
                  "version": "1.0.0",
                  "source": "official",
                  "artifacts": [
                    { "rid": "*", "sha256": "{{ShaA}}" }
                  ]
                }
              ]
            }
            """
        );
        Assert.True(valid.Slice("win-x64").Supported);
        Assert.False(valid.Slice("linux-x64").Supported);
        Assert.True(valid.Slice(V3.ResolutionTarget.Other).Supported);
    }

    [Fact]
    public void Validate_RejectsEmptyAndDuplicateKeysInModel()
    {
        var emptyTarget = new V3.SeikoLock
        {
            Target = new V3.LockTarget(),
            Direct = ["demo"],
            Sei = [Package("demo")],
        };
        Assert.Equal(
            "lock",
            Assert.Throws<SeikoException>(() => V3.LockValidator.Validate(emptyTarget)).Code
        );

        var duplicateDirect = new V3.SeikoLock
        {
            Direct = ["demo", "demo"],
            Sei = [Package("demo")],
        };
        Assert.Throws<SeikoException>(() => V3.LockValidator.Validate(duplicateDirect));

        var duplicateWhen = new V3.SeikoLock
        {
            Target = new V3.LockTarget { Rids = ["win-x64"] },
            Direct = ["demo"],
            Sei =
            [
                Package(
                    "demo",
                    artifacts:
                    [
                        Artifact(
                            "win-x64",
                            when: new V3.LockWhen { Rids = ["WIN-X64", "win-x64"] }
                        ),
                    ]
                ),
            ],
        };
        Assert.Throws<SeikoException>(() => V3.LockValidator.Validate(duplicateWhen));
    }

    [Fact]
    public void Parse_OriginArtifactsRequireStoredPathAndDigest()
    {
        var value = new V3.SeikoLock
        {
            Direct = ["demo"],
            Sei =
            [
                Package(
                    "demo",
                    source: "origin",
                    artifacts: [Artifact(originPath: "./demo.sei")]
                ),
            ],
        };
        var parsed = V3.LockFile.Parse(V3.LockFile.Serialize(value));
        var artifact = Assert.Single(Assert.Single(parsed.Sei).Artifacts);
        Assert.Equal("./demo.sei", artifact.OriginPath);
    }

    [Theory]
    [InlineData("/demo.sei")]
    [InlineData("\\demo.sei")]
    [InlineData("C:/demo.sei")]
    [InlineData("C:\\demo.sei")]
    [InlineData("C:demo.sei")]
    [InlineData("\\\\server\\share\\demo.sei")]
    [InlineData("//server/share/demo.sei")]
    [InlineData("file:///demo.sei")]
    [InlineData("FILE:demo.sei")]
    public void OriginArtifactsRejectHostDependentAbsolutePathsOnEveryPlatform(string originPath)
    {
        var value = new V3.SeikoLock
        {
            Direct = ["demo"],
            Sei =
            [
                Package(
                    "demo",
                    source: "origin",
                    artifacts: [Artifact(originPath: originPath)]
                ),
            ],
        };
        var error = Assert.Throws<SeikoException>(() => V3.LockValidator.Validate(value));
        Assert.Equal("lock", error.Code);
        Assert.Contains("originPath", error.Message);

        var json = $$"""
            {
              "schemaVersion": 3,
              "direct": ["demo"],
              "sei": [
                {
                  "name": "demo",
                  "version": "1.0.0",
                  "source": "origin",
                  "artifacts": [
                    { "originPath": {{JsonSerializer.Serialize(originPath)}}, "sha256": "{{ShaA}}" }
                  ]
                }
              ]
            }
            """;
        var parsed = Assert.Throws<SeikoException>(() => V3.LockFile.Parse(json));
        Assert.Equal("lock", parsed.Code);
        Assert.Contains("originPath", parsed.Message);
    }

    [Fact]
    public void Slice_SupportsSamePackageNameWithDifferentVersionsPerPlatform()
    {
        var value = V3.LockFile.Parse(
            """
            {
              "schemaVersion": 3,
              "coverage": {
                "supported": ["linux-x64", "win-x64"],
                "other": false
              },
              "direct": ["demo"],
              "sei": [
                {
                  "name": "demo",
                  "version": "2.0.0",
                  "source": "official",
                  "artifacts": [
                    {
                      "rid": "win-x64",
                      "sha256": "aaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaa"
                    }
                  ]
                },
                {
                  "name": "demo",
                  "version": "1.0.0",
                  "source": "official",
                  "artifacts": [
                    {
                      "rid": "linux-x64",
                      "sha256": "bbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbb"
                    }
                  ]
                }
              ]
            }
            """
        );

        var win = value.Slice("win-x64");
        var linux = value.Slice("linux-x64");
        Assert.Equal("2.0.0", Assert.Single(win.Packages).Version);
        Assert.Equal("1.0.0", Assert.Single(linux.Packages).Version);
        Assert.False(value.Slice(V3.ResolutionTarget.Other).Supported);
        Assert.False(value.Slice("win-arm64").Supported);
    }

    [Fact]
    public void Slice_ExplicitWhenIsIntersectedWithOriginalRidCondition()
    {
        var value = V3.LockFile.Parse(
            """
            {
              "schemaVersion": 3,
              "coverage": {
                "supported": ["linux-x64", "win-x64"],
                "other": false
              },
              "direct": ["demo"],
              "sei": [
                {
                  "name": "demo",
                  "version": "1.0.0",
                  "source": "official",
                  "artifacts": [
                    {
                      "rid": "win-x64",
                      "when": { "rids": ["win-x64"] },
                      "sha256": "aaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaa"
                    },
                    {
                      "when": { "rids": ["linux-x64"] },
                      "sha256": "bbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbb"
                    }
                  ]
                }
              ]
            }
            """
        );

        Assert.Equal(ShaA, value.Slice("win-x64").Find("demo")!.Artifact.Sha256);
        Assert.Equal(ShaB, value.Slice("linux-x64").Find("demo")!.Artifact.Sha256);
    }

    [Fact]
    public void Validate_RejectsOverlapAcrossDuplicatePackageNodes()
    {
        var value = new V3.SeikoLock
        {
            Direct = ["demo"],
            Sei =
            [
                Package("demo", "1.0.0"),
                Package("demo", "2.0.0", artifacts: [Artifact(when: new V3.LockWhen { Other = true })]),
            ],
        };
        var error = Assert.Throws<SeikoException>(() => V3.LockValidator.Validate(value));
        Assert.Contains("active artifact variants", error.Message);
    }

    [Fact]
    public void Validate_CoverageWithOnlyUnsupportedAndOtherTrue()
    {
        var value = new V3.SeikoLock
        {
            Coverage = new V3.LockCoverage
            {
                Supported = [],
                Unsupported = ["osx-arm64"],
                Other = true,
            },
            Direct = ["demo"],
            // An osx-arm64-only omitted `when` artifact would match no
            // solved platform; Other supplies the only valid solution.
            Sei =
            [
                Package(
                    "demo",
                    artifacts: [Artifact(when: new V3.LockWhen { Other = true })]
                ),
            ],
        };

        var parsed = V3.LockFile.Parse(V3.LockFile.Serialize(value));
        Assert.Equal([], parsed.Coverage!.Supported);
        Assert.Equal(["osx-arm64"], parsed.Coverage.Unsupported);
        Assert.True(parsed.Coverage.Other);
        Assert.True(parsed.Slice("win-arm64").Supported);
        Assert.False(parsed.Slice("osx-arm64").Supported);
    }

    [Fact]
    public void Slice_UniversalCoverageOmittedWhenAllPlatformsShareSolution()
    {
        var value = V3.LockFile.Parse(
            """
            {
              "schemaVersion": 3,
              "coverage": { "other": true },
              "direct": ["demo"],
              "sei": [
                {
                  "name": "demo",
                  "version": "1.0.0",
                  "source": "official",
                  "artifacts": [
                    { "sha256": "aaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaa" }
                  ]
                }
              ]
            }
            """
        );
        var text = V3.LockFile.Serialize(value);
        Assert.DoesNotContain("\"coverage\"", text);
        Assert.Equal(text, V3.LockFile.Serialize(V3.LockFile.Parse(text)));
        Assert.True(value.Slice("win-x64").Supported);
        Assert.True(value.Slice(V3.ResolutionTarget.Other).Supported);
    }

    [Fact]
    public void ResolutionTarget_AllowsAnyAndOtherAsConcreteStrings()
    {
        Assert.Equal("any", V3.ResolutionTarget.Concrete(" ANY ").Rid);
        Assert.False(V3.ResolutionTarget.Concrete("any").IsOther);

        var otherString = V3.ResolutionTarget.Concrete("other");
        Assert.False(otherString.IsOther);
        Assert.Equal("other", otherString.Rid);

        var error = Assert.Throws<SeikoException>(() => V3.ResolutionTarget.Concrete("*"));
        Assert.Equal("lock", error.Code);
    }

    [Fact]
    public void Write_ValidatesBeforeReplacingExistingFile()
    {
        var directory = Path.Combine(
            Path.GetTempPath(),
            "seiko-lockv3-" + Guid.NewGuid().ToString("N")
        );
        Directory.CreateDirectory(directory);
        try
        {
            var path = Path.Combine(directory, "seiko.lock");
            V3.LockFile.Write(path, MultiPlatform());
            var before = File.ReadAllBytes(path);

            var invalid = Replace(UniversalSingle(), direct: ["ghost"]);
            Assert.Throws<SeikoException>(() => V3.LockFile.Write(path, invalid));
            Assert.Equal(before, File.ReadAllBytes(path));
            Assert.Empty(Directory.GetFiles(directory, "*.tmp-*"));
        }
        finally
        {
            Directory.Delete(directory, recursive: true);
        }
    }

    private static string Mutate(Action<JsonObject> mutate)
    {
        var root = JsonNode.Parse(RawUniversal())!.AsObject();
        mutate(root);
        return root.ToJsonString();
    }

    private static JsonObject PackageNode(JsonObject root) =>
        root["sei"]!.AsArray()[0]!.AsObject();

    private static JsonObject ArtifactNode(JsonObject root) =>
        PackageNode(root)["artifacts"]!.AsArray()[0]!.AsObject();
}

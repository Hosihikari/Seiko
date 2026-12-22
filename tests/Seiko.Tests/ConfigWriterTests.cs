using Xunit;

namespace Seiko.Tests;

public sealed class ConfigWriterTests
{
    [Fact]
    public void WriteSpecs_ReplacesOnlyTheTargetSection()
    {
        using var fixture = new Fixture();
        fixture.WriteConfig("win-x64");
        var path = Path.Combine(fixture.Root, "seiko.conf");
        File.WriteAllText(
            path,
            $$"""
# keep me
schemaVersion = {{SeikoConfig.CurrentSchemaVersion}}
sources = [ { id = "local", index = "source/index.json" } ]
rid = "win-x64"
sei = [
  { name = "old", version = "1.0.0" },
]
"""
        );

        ConfigWriter.WriteSpecs(
            fixture.Root,
            "sei",
            [new SeiSpec { Name = "hello", Version = "[1.0.0]" }]
        );

        var text = File.ReadAllText(path);
        Assert.Contains("# keep me", text);
        Assert.Contains($"schemaVersion = {SeikoConfig.CurrentSchemaVersion}", text);
        Assert.Contains("rid = \"win-x64\"", text);
        Assert.Contains("name = \"hello\"", text);
        Assert.DoesNotContain("name = \"old\"", text);
        Assert.DoesNotContain("components", text);
    }

    [Fact]
    public void WriteSources_AcceptsInlineFieldsWithoutLosingOtherFields()
    {
        using var fixture = new Fixture();
        var path = Path.Combine(fixture.Root, "seiko.conf");
        File.WriteAllText(
            path,
            $$"""
schemaVersion = {{SeikoConfig.CurrentSchemaVersion}}
sources = [{ id = "local", index = "source/index.json" }], rid = "win-x64"
sei = []
"""
        );

        ConfigWriter.WriteSources(
            fixture.Root,
            [new SourceConfig { Id = "mirror", Index = "https://example.invalid/index.json" }]
        );

        var config = ConfigLoader.Load(fixture.Root);
        Assert.Equal("win-x64", config.Rid);
        var source = Assert.Single(config.Sources);
        Assert.Equal("mirror", source.Id);
        Assert.Equal("https://example.invalid/index.json", source.Index);
    }

    [Fact]
    public void WriteRid_AcceptsInlineFieldsWithoutLosingSources()
    {
        using var fixture = new Fixture();
        var path = Path.Combine(fixture.Root, "seiko.conf");
        File.WriteAllText(
            path,
            $$"""
schemaVersion = {{SeikoConfig.CurrentSchemaVersion}}
sources = [{ id = "local", index = "source/index.json" }]
rid = "win-x64", sei = []
"""
        );

        ConfigWriter.WriteRid(fixture.Root, "linux-x64");

        var config = ConfigLoader.Load(fixture.Root);
        Assert.Equal("linux-x64", config.Rid);
        Assert.Equal("local", Assert.Single(config.Sources).Id);
    }

    [Fact]
    public void WriteRid_AcceptsAnInlineRid()
    {
        using var fixture = new Fixture();
        var path = Path.Combine(fixture.Root, "seiko.conf");
        File.WriteAllText(
            path,
            $$"""
schemaVersion = {{SeikoConfig.CurrentSchemaVersion}}
sources = [{ id = "local", index = "source/index.json" }], rid = "win-x64"
sei = []
"""
        );

        ConfigWriter.WriteRid(fixture.Root, "linux-x64");

        var config = ConfigLoader.Load(fixture.Root);
        Assert.Equal("linux-x64", config.Rid);
        Assert.Equal("local", Assert.Single(config.Sources).Id);
    }

    [Fact]
    public void WriteSources_PreservesCrLfAndUneditedText()
    {
        using var fixture = new Fixture();
        var path = Path.Combine(fixture.Root, "seiko.conf");
        var original = string.Join(
                "\r\n",
                [
                    $"schemaVersion = {SeikoConfig.CurrentSchemaVersion}",
                    "meta = { url = ${base} }",
                    "base = hello",
                    "sources = [{ id = \"local\", index = \"source/index.json\" }]",
                    "rid = \"win-x64\"",
                    "sei = []",
                    "",
                ]
            );
        File.WriteAllText(path, original);

        ConfigWriter.WriteSources(
            fixture.Root,
            [new SourceConfig { Id = "mirror", Index = "https://example.invalid/index.json" }]
        );

        var text = File.ReadAllText(path);
        Assert.DoesNotContain("\r\r", text);
        Assert.Contains("meta = { url = ${base} }\r\n", text);
        Assert.Contains("base = hello\r\n", text);
        Assert.Contains("rid = \"win-x64\"\r\n", text);
        Assert.Equal("win-x64", ConfigLoader.Load(fixture.Root).Rid);
    }

    [Fact]
    public void WriteRid_PreservesCrLfLineEndingsWhenAppending()
    {
        using var fixture = new Fixture();
        var path = Path.Combine(fixture.Root, "seiko.conf");
        File.WriteAllText(
            path,
            string.Join(
                "\r\n",
                [
                    "schemaVersion = 2",
                    "sources = [{ id = \"local\", index = \"source/index.json\" }]",
                    "sei = []",
                    "",
                ]
            )
        );

        ConfigWriter.WriteRid(fixture.Root, "linux-x64");

        var text = File.ReadAllText(path);
        Assert.Contains("rid = \"linux-x64\"\r\n", text);
        Assert.DoesNotContain("\n", text.Replace("\r\n", "", StringComparison.Ordinal));
        Assert.Equal("linux-x64", ConfigLoader.Load(fixture.Root).Rid);
    }

    [Fact]
    public void WriteRid_PreservesMissingTrailingNewline()
    {
        using var fixture = new Fixture();
        var path = Path.Combine(fixture.Root, "seiko.conf");
        File.WriteAllText(
            path,
            "schemaVersion = 2\nsources = [{ id = \"local\", index = \"source/index.json\" }]\nsei = []"
        );

        ConfigWriter.WriteRid(fixture.Root, "linux-x64");

        var text = File.ReadAllText(path);
        Assert.False(text.EndsWith('\n'));
        Assert.Equal("linux-x64", ConfigLoader.Load(fixture.Root).Rid);
    }

    [Fact]
    public void WriteRid_PreservesUtf8Bom()
    {
        using var fixture = new Fixture();
        var path = Path.Combine(fixture.Root, "seiko.conf");
        var text =
            "schemaVersion = 2\nsources = [{ id = \"local\", index = \"source/index.json\" }]\nsei = []\n";
        var utf8 = System.Text.Encoding.UTF8.GetBytes(text);
        File.WriteAllBytes(path, [0xEF, 0xBB, 0xBF, .. utf8]);

        ConfigWriter.WriteRid(fixture.Root, "linux-x64");

        var bytes = File.ReadAllBytes(path);
        Assert.True(bytes.Length >= 3);
        Assert.Equal(0xEF, bytes[0]);
        Assert.Equal(0xBB, bytes[1]);
        Assert.Equal(0xBF, bytes[2]);
        Assert.Equal("linux-x64", ConfigLoader.Load(fixture.Root).Rid);
    }

    [Fact]
    public void WriteRid_PreservesSlashCommentAfterValue()
    {
        using var fixture = new Fixture();
        var path = Path.Combine(fixture.Root, "seiko.conf");
        File.WriteAllText(
            path,
            "schemaVersion = 2\nsources = [{ id = \"local\", index = \"source/index.json\" }]\nrid=win//comment\nsei = []\n"
        );

        ConfigWriter.WriteRid(fixture.Root, "linux-x64");

        var text = File.ReadAllText(path);
        Assert.Contains("//comment", text);
        Assert.Equal("linux-x64", ConfigLoader.Load(fixture.Root).Rid);
    }

    [Fact]
    public void WriteSources_PreservesCommentsAroundEntries()
    {
        using var fixture = new Fixture();
        var path = Path.Combine(fixture.Root, "seiko.conf");
        File.WriteAllText(
            path,
            """
            schemaVersion = 2
            sources = [
              # before x
              {
                # id comment
                id = "x" # after id
                index = "http://127.0.0.1/a"
              } # after x
              # before end
            ]
            sei = []
            """
        );

        ConfigWriter.WriteSources(
            fixture.Root,
            [
                new SourceConfig { Id = "x", Index = "http://127.0.0.1/a" },
                new SourceConfig { Id = "y", Index = "http://127.0.0.1/y" },
            ]
        );

        var text = File.ReadAllText(path);
        Assert.Contains("# before x", text);
        Assert.Contains("# id comment", text);
        Assert.Contains("# after id", text);
        Assert.Contains("# after x", text);
        Assert.Contains("# before end", text);
        Assert.Equal(["x", "y"], ConfigLoader.Load(fixture.Root).Sources.Select(s => s.Id));
    }

    [Fact]
    public void WriteSpecs_AppendsInsideRootBracedObjectWithChangedLength()
    {
        using var fixture = new Fixture();
        var path = Path.Combine(fixture.Root, "seiko.conf");
        File.WriteAllText(
            path,
            """{schemaVersion=2,sources=[{id=x,index=x}],sei=[]}"""
        );

        ConfigWriter.WriteSpecs(
            fixture.Root,
            "sei",
            [new SeiSpec { Name = "hello", Version = "[1.0.0]" }]
        );

        var added = ConfigLoader.Load(fixture.Root);
        var spec = Assert.Single(added.Sei);
        Assert.Equal("hello", spec.Name);
        Assert.Equal("[1.0.0]", spec.Version);
        Assert.Empty(added.Origin);
    }

    [Fact]
    public void WriteSpecs_ReplacesInsideRootBracedObjectWithShortenedLength()
    {
        using var fixture = new Fixture();
        var path = Path.Combine(fixture.Root, "seiko.conf");
        File.WriteAllText(
            path,
            """
            {
              schemaVersion=2,
              sources=[{id=x,index=x}],
              sei=[{
                name="old",
                version="1.2.3",
                note="abcdefghijklmnopqrstuvwxyz"
              }]
            }
            """
        );

        ConfigWriter.WriteSpecs(
            fixture.Root,
            "sei",
            [new SeiSpec { Name = "new", Version = "1.0.0" }]
        );

        var shortened = ConfigLoader.Load(fixture.Root);
        var replaced = Assert.Single(shortened.Sei);
        Assert.Equal("new", replaced.Name);
        Assert.Equal("1.0.0", replaced.Version);
        Assert.Empty(shortened.Origin);
    }

    [Fact]
    public void WriteDeclarations_AcceptsEmptySelectorRidWrittenAsWildcard()
    {
        using var fixture = new Fixture();
        var path = Path.Combine(fixture.Root, "seiko.conf");
        File.WriteAllText(
            path,
            """
            schemaVersion = 2
            sources = [{ id = "local", index = "source/index.json" }]
            sei = [{ name = "hello" }]
            origin = [{ name = "hello", paths = ["hello.sei"], selectors = [{}] }]
            """
        );

        ConfigWriter.WriteDeclarations(
            fixture.Root,
            "sei",
            [new SeiSpec { Name = "hello" }],
            [
                new OriginSpec
                {
                    Name = "hello",
                    Paths = ["hello.sei"],
                    Selectors = [new OriginSelector()],
                },
            ]
        );

        var origin = Assert.Single(ConfigLoader.Load(fixture.Root).Origin);
        Assert.Equal("*", Assert.Single(origin.Selectors).Rid);
    }

    [Fact]
    public void SourceAndConfigCommands_RoundTrip()
    {
        using var fixture = new Fixture();
        fixture.WriteConfig("win-x64");
        var client = new SeikoClient();

        client.SourceAdd(
            fixture.Root,
            "mirror",
            "https://example.invalid/index.json",
            tokenHosts: ["cdn.example.invalid"]
        );
        var mirror = Assert.Single(client.ListSources(fixture.Root), source =>
            source.Id == "mirror"
        );
        Assert.Equal(["cdn.example.invalid"], mirror.TokenHosts);
        Assert.Equal("win-x64", client.ConfigGet(fixture.Root, "rid"));

        client.ConfigSet(fixture.Root, "rid", "linux-x64");
        Assert.Equal("linux-x64", client.ConfigGet(fixture.Root, "rid"));

        var sources = client.SourceRemove(fixture.Root, "mirror");
        Assert.DoesNotContain(sources, source => source.Id == "mirror");
        Assert.Contains("linux-x64", File.ReadAllText(Path.Combine(fixture.Root, "seiko.conf")));
    }

    [Fact]
    public void AddRemoveAndUpdate_ManageDirectDeclarations()
    {
        using var fixture = new Fixture();
        fixture.AddSei(
            "hello",
            new VersionFixture
            {
                Version = "1.0.0",
                Artifacts = [new ArtifactFixture { Files = { ["hello.txt"] = "one" } }],
            }
        );
        fixture.WriteConfig("win-x64");
        var client = new SeikoClient();

        client.Add(fixture.Root, "hello@[1.0.0]", storeRoot: fixture.StoreDirectory);
        Assert.Equal("one", File.ReadAllText(Path.Combine(fixture.Root, "hello.txt")));
        Assert.Contains(
            "version = \"[1.0.0]\"",
            File.ReadAllText(Path.Combine(fixture.Root, "seiko.conf"))
        );

        fixture.AddSei(
            "hello",
            new VersionFixture
            {
                Version = "2.0.0",
                Artifacts = [new ArtifactFixture { Files = { ["hello.txt"] = "two" } }],
            }
        );
        client.Update(fixture.Root, "hello", latest: true, storeRoot: fixture.StoreDirectory);
        Assert.Equal("two", File.ReadAllText(Path.Combine(fixture.Root, "hello.txt")));
        Assert.Contains(
            "version = \"[2.0.0]\"",
            File.ReadAllText(Path.Combine(fixture.Root, "seiko.conf"))
        );

        client.Remove(fixture.Root, "hello", storeRoot: fixture.StoreDirectory);
        Assert.False(File.Exists(Path.Combine(fixture.Root, "hello.txt")));
        Assert.Empty(client.ReadLock(fixture.Root)!.Sei);
    }
}

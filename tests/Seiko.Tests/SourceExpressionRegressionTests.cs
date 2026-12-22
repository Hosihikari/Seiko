using System.Text;
using System.Text.Json.Nodes;
using Xunit;
using static Seiko.Tests.TestMcp;

namespace Seiko.Tests;

public sealed class SourceExpressionRegressionTests
{
    private static string WriteConfig(Fixture fixture, string text, bool bomAndCrlf = false)
    {
        var path = Path.Combine(fixture.Root, "seiko.conf");
        if (bomAndCrlf)
        {
            var crlf = text.Replace("\r\n", "\n").Replace("\n", "\r\n");
            File.WriteAllText(path, crlf, new UTF8Encoding(encoderShouldEmitUTF8Identifier: true));
        }
        else
        {
            File.WriteAllText(path, text);
        }

        return path;
    }

    private static void AssertRejectedAtomically(
        Fixture fixture,
        string path,
        byte[] before,
        Action action
    )
    {
        var error = Assert.Throws<SeikoException>(action);
        Assert.Equal("config", error.Code);
        Assert.Contains("cannot safely edit sources", error.Message);
        Assert.Equal(before, File.ReadAllBytes(path));
    }

    [Fact]
    public void SourceAdd_PreservesOptionalMirrorsInsideArrayExpression()
    {
        using var fixture = new Fixture();
        var path = WriteConfig(
            fixture,
            """
            schemaVersion = 2
            base = [
              { id = y, index = y }
            ]
            sources = ${base} [
              {
                id = x
                index = "http://127.0.0.1/a"
                mirrors = ${?futureMirrors}
              }
            ]
            sei = []
            """
        );

        new SeikoClient().SourceAdd(fixture.Root, "added", "http://127.0.0.1/y");

        var text = File.ReadAllText(path);
        Assert.Contains("${base}", text);
        Assert.Contains("${?futureMirrors}", text);
        Assert.Equal(
            ["y", "x", "added"],
            new SeikoClient().ListSources(fixture.Root).Select(source => source.Id).ToArray()
        );

        File.AppendAllText(
            path,
            "\nfutureMirrors = [\"https://127.0.0.1/m\"]\n"
        );
        var source = new SeikoClient().ListSources(fixture.Root).Single(item => item.Id == "x");
        Assert.Equal(["https://127.0.0.1/m"], source.Mirrors);
    }

    [Fact]
    public void SourceAdd_PreservesOptionalExtensionInsideTrailingOptionalCollection()
    {
        using var fixture = new Fixture();
        var path = WriteConfig(
            fixture,
            """
            schemaVersion = 2
            sources = [
              { id = x, index = x, extra = ${?extraValue} }
            ] ${?future}
            sei = []
            """
        );

        new SeikoClient().SourceAdd(fixture.Root, "added", "http://127.0.0.1/y");

        var text = File.ReadAllText(path);
        Assert.Contains("${?extraValue}", text);
        Assert.Contains("${?future}", text);
        Assert.Equal(
            ["x", "added"],
            new SeikoClient().ListSources(fixture.Root).Select(source => source.Id).ToArray()
        );
    }

    [Fact]
    public void SourceAdd_PreservesOptionalFieldFromMixedObjectContribution()
    {
        using var fixture = new Fixture();
        var path = WriteConfig(
            fixture,
            """
            schemaVersion = 2
            base = {
              one = { id = x, index = x }
            }
            sources = ${base}
            Sources = {
              one = { extension = ${?extensionValue} }
            }
            sei = []
            """
        );

        new SeikoClient().SourceAdd(fixture.Root, "added", "http://127.0.0.1/y");

        var text = File.ReadAllText(path);
        Assert.Contains("${base}", text);
        Assert.Contains("${?extensionValue}", text);
        Assert.Equal(
            ["x", "added"],
            new SeikoClient().ListSources(fixture.Root).Select(source => source.Id).ToArray()
        );
    }

    [Theory]
    [InlineData("version")]
    [InlineData("id-ref")]
    [InlineData("nested-ref")]
    public void SourceAdd_ValidatesReferencesWithFullDocumentContext(string layout)
    {
        using var fixture = new Fixture();
        var path = WriteConfig(
            fixture,
            layout switch
            {
                "version" => """
                  schemaVersion = 2
                  base = {
                    one = {
                      id = x
                      index = x
                      version = "1.2"
                    }
                  }
                  sources = ${base}
                  sei = [{ name = p, version = ${?sources.one.version} }]
                  """,
                "id-ref" => """
                  schemaVersion = 2
                  base = { one = { id = x, index = x } }
                  sources = ${base}
                  foo = ${sources.one.id}
                  sei = []
                  """,
                _ => """
                  schemaVersion = 2
                  base = { one = { id = x, index = x } }
                  sources = { one = ${base.one} }
                  foo = ${sources.one.id}
                  sei = []
                  """,
            }
        );

        new SeikoClient().SourceAdd(fixture.Root, "added", "http://127.0.0.1/y");

        var text = File.ReadAllText(path);
        Assert.Contains("${base", text);
        var config = ConfigLoader.Load(fixture.Root);
        Assert.Equal(["x", "added"], config.Sources.Select(source => source.Id).ToArray());
        if (layout == "version")
        {
            Assert.Equal("1.2", Assert.Single(config.Sei).Version);
        }
    }

    [Theory]
    [InlineData("expression-array", new[] { "x", "added" }, new[] { "x", "added", "f" })]
    [InlineData("expression-array-swapped", new[] { "x", "added" }, new[] { "x", "added", "f" })]
    [InlineData("expression-array-effective", new[] { "x", "y", "added" }, new[] { "x", "y", "added", "f" })]
    [InlineData("literal-array", new[] { "x", "added" }, new[] { "x", "f", "added" })]
    [InlineData("literal-array-swapped", new[] { "x", "added" }, new[] { "x", "f", "added" })]
    public void SourceAdd_PreservesMixedUnmaterializedObjectMember(
        string layout,
        string[] beforeOrder,
        string[] futureOrder
    )
    {
        using var fixture = new Fixture();
        var path = WriteConfig(
            fixture,
            layout switch
            {
                "expression-array" => """
                  schemaVersion = 2
                  base = [{ id = x, index = x }]
                  sources = ${base}
                  Sources = { two = ${?future} }
                  sei = []
                  """,
                "expression-array-swapped" => """
                  schemaVersion = 2
                  base = [{ id = x, index = x }]
                  Sources = { two = ${?future} }
                  sources = ${base}
                  sei = []
                  """,
                "expression-array-effective" => """
                  schemaVersion = 2
                  base = [{ id = x, index = x }]
                  sources = ${base}
                  Sources = {
                    two = ${?future}
                    three = { id = y, index = y }
                  }
                  sei = []
                  """,
                "literal-array-swapped" => """
                  schemaVersion = 2
                  Sources = { two = ${?future} }
                  sources = [{ id = x, index = x }]
                  sei = []
                  """,
                _ => """
                  schemaVersion = 2
                  sources = [{ id = x, index = x }]
                  Sources = { two = ${?future} }
                  sei = []
                  """,
            }
        );

        new SeikoClient().SourceAdd(fixture.Root, "added", "http://127.0.0.1/y");

        var text = File.ReadAllText(path);
        Assert.Contains("${?future}", text);
        if (layout.StartsWith("expression", StringComparison.Ordinal))
        {
            Assert.Contains("${base}", text);
        }

        Assert.Equal(
            beforeOrder,
            new SeikoClient().ListSources(fixture.Root).Select(source => source.Id).ToArray()
        );
        File.AppendAllText(path, "\nfuture = { id = f, index = f }\n");
        Assert.Equal(
            futureOrder,
            new SeikoClient().ListSources(fixture.Root).Select(source => source.Id).ToArray()
        );
    }

    [Fact]
    public void SourceAdd_PreservesMixedObjectUnmaterializedMember()
    {
        using var fixture = new Fixture();
        var path = WriteConfig(
            fixture,
            """
            schemaVersion = 2
            base = {
              one = { id = x, index = x }
            }
            sources = ${base}
            Sources = { two = ${?future} }
            sei = []
            """
        );

        new SeikoClient().SourceAdd(fixture.Root, "added", "http://127.0.0.1/y");

        Assert.Contains("${base}", File.ReadAllText(path));
        Assert.Contains("${?future}", File.ReadAllText(path));
        Assert.Equal(
            ["x", "added"],
            new SeikoClient().ListSources(fixture.Root).Select(source => source.Id).ToArray()
        );
        File.AppendAllText(path, "\nfuture = { id = f, index = f }\n");
        Assert.Equal(
            ["x", "f", "added"],
            new SeikoClient().ListSources(fixture.Root).Select(source => source.Id).ToArray()
        );
    }

    [Fact]
    public void SourceAdd_SecretRejectionHidesExpressionTextAcrossCliAndMcp()
    {
        using var fixture = new Fixture();
        const string original = """
            schemaVersion = 2
            sources = [
              {
                id = x
                index = "http://127.0.0.1/a?sig=SECRET"
                extra = "TOPSECRET"
              }
            ] ${?future}
            Sources = { two = { id = y, index = y } }
            sei = []
            """;

        void AssertSafe(string output)
        {
            Assert.DoesNotContain("SECRET", output);
            Assert.DoesNotContain("TOPSECRET", output);
            Assert.DoesNotContain("sig=SECRET", output);
            Assert.DoesNotContain("extra=", output);
        }

        var path = WriteConfig(fixture, original, bomAndCrlf: true);
        var before = File.ReadAllBytes(path);
        AssertRejectedAtomically(
            fixture,
            path,
            before,
            () => new SeikoClient().SourceAdd(fixture.Root, "added", "http://127.0.0.1/y")
        );

        var env = new Dictionary<string, string> { ["SEIKO_STORE"] = fixture.StoreDirectory };
        var cli = Cli.Run(
            [
                "source",
                "add",
                "added",
                "http://127.0.0.1/y",
                "--root",
                fixture.Root,
                "--json",
            ],
            env
        );
        Assert.NotEqual(0, cli.ExitCode);
        AssertSafe(cli.Stdout + "\n" + cli.Stderr);
        Assert.Equal(before, File.ReadAllBytes(path));

        var server = new Seiko.McpServer.SeikoMcpServer(
            fixture.Root,
            allowMutations: true,
            defaultStore: fixture.StoreDirectory
        );
        var result = CallTool(
            server,
            "source_add",
            new JsonObject
            {
                ["root"] = fixture.Root,
                ["id"] = "added",
                ["index"] = "http://127.0.0.1/y",
            }
        );
        Assert.True(result["isError"]!.GetValue<bool>());
        AssertSafe(ToolText(result));
        Assert.Equal(before, File.ReadAllBytes(path));
    }

    [Fact]
    public void SourceAdd_RejectionMessageOmitsExpressionFromTrailingCollection()
    {
        using var fixture = new Fixture();
        var path = WriteConfig(
            fixture,
            """
            schemaVersion = 2
            future = [{ id = f, index = f }]
            sources = [
              {
                id = x
                index = "http://127.0.0.1/a?sig=SECRET"
                extra = "TOPSECRET"
              }
            ] ${?future}
            sei = []
            """,
            bomAndCrlf: true
        );
        var before = File.ReadAllBytes(path);

        var error = Assert.Throws<SeikoException>(() =>
            new SeikoClient().SourceAdd(fixture.Root, "added", "http://127.0.0.1/y")
        );

        Assert.Equal("config", error.Code);
        Assert.Contains("trailing optional", error.Message);
        Assert.DoesNotContain("SECRET", error.Message);
        Assert.DoesNotContain("TOPSECRET", error.Message);
        Assert.DoesNotContain("extra=", error.Message);
        Assert.Equal(before, File.ReadAllBytes(path));
    }
}

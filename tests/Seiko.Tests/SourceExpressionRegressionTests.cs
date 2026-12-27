using System.Text;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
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

        File.AppendAllText(path, "\nfutureMirrors = [\"https://127.0.0.1/m\"]\n");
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
    [InlineData("expression-array", new[] { "x", "added" }, new[] { "x", "f", "added" })]
    [InlineData("expression-array-swapped", new[] { "x", "added" }, new[] { "x", "f", "added" })]
    [InlineData(
        "expression-array-effective",
        new[] { "x", "y", "added" },
        new[] { "x", "y", "f", "added" }
    )]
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

    [Theory]
    [InlineData("expression-array")]
    [InlineData("literal-array")]
    [InlineData("expression-object-array")]
    public void SourceAdd_PreservesFuturePriorityForMixedLayouts(string layout)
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
                Sources = {
                  a = ${?future}
                  z = { id = y, index = y }
                }
                sei = []
                """,
                "literal-array" => """
                schemaVersion = 2
                sources = [{ id = x, index = x }]
                Sources = {
                  a = ${?future}
                  z = { id = y, index = y }
                }
                sei = []
                """,
                _ => """
                schemaVersion = 2
                base = { one = { id = x, index = x } }
                sources = ${base}
                Sources = [${?future}]
                sei = []
                """,
            }
        );
        var client = new SeikoClient();
        var before = client.ListSources(fixture.Root).Select(source => source.Id).ToArray();
        Assert.Equal(layout == "expression-object-array" ? ["x"] : ["x", "y"], before);

        client.SourceAdd(fixture.Root, "added", "http://127.0.0.1/y");

        Assert.Contains("${?future}", File.ReadAllText(path));
        Assert.Equal(
            layout == "expression-object-array" ? ["x", "added"] : ["x", "y", "added"],
            client.ListSources(fixture.Root).Select(source => source.Id).ToArray()
        );

        File.AppendAllText(path, "\nfuture = { id = f, index = f }\n");
        Assert.Equal(
            layout == "expression-object-array" ? ["f", "x", "added"] : ["x", "f", "y", "added"],
            client.ListSources(fixture.Root).Select(source => source.Id).ToArray()
        );
    }

    [Theory]
    [InlineData("expression-array")]
    [InlineData("literal-array")]
    public void SourceRemove_PreservesFuturePriorityForMixedLayouts(string layout)
    {
        using var fixture = new Fixture();
        var path = WriteConfig(
            fixture,
            layout == "expression-array"
                ? """
                schemaVersion = 2
                base = [{ id = x, index = x }]
                sources = ${base}
                Sources = {
                  a = ${?future}
                  z = { id = y, index = y }
                  zzz = { id = r, index = r }
                }
                sei = []
                """
                : """
                schemaVersion = 2
                sources = [{ id = x, index = x }]
                Sources = {
                  a = ${?future}
                  z = { id = y, index = y }
                  zzz = { id = r, index = r }
                }
                sei = []
                """
        );
        var client = new SeikoClient();
        Assert.Equal(
            ["x", "y", "r"],
            client.ListSources(fixture.Root).Select(source => source.Id).ToArray()
        );

        client.SourceRemove(fixture.Root, "y");

        Assert.Contains("${?future}", File.ReadAllText(path));
        Assert.Equal(
            ["x", "r"],
            client.ListSources(fixture.Root).Select(source => source.Id).ToArray()
        );

        File.AppendAllText(path, "\nfuture = { id = f, index = f }\n");
        Assert.Equal(
            ["x", "f", "r"],
            client.ListSources(fixture.Root).Select(source => source.Id).ToArray()
        );
    }

    [Fact]
    public void SourceAdd_PreservesFuturePriorityForLiteralArrayWithActiveObjectOptional()
    {
        using var fixture = new Fixture();
        var path = WriteConfig(
            fixture,
            """
            schemaVersion = 2
            sources = [{ id = x, index = x }]
            Sources = {
              a = ${?future}
              z = { id = y, index = y }
            }
            sei = []
            """
        );
        var client = new SeikoClient();
        client.SourceAdd(fixture.Root, "added", "http://127.0.0.1/y");

        Assert.Equal(
            ["x", "y", "added"],
            client.ListSources(fixture.Root).Select(source => source.Id).ToArray()
        );
        File.AppendAllText(path, "\nfuture = { id = f, index = f }\n");
        Assert.Equal(
            ["x", "f", "y", "added"],
            client.ListSources(fixture.Root).Select(source => source.Id).ToArray()
        );
    }

    [Fact]
    public void SourceRemove_PreservesFuturePriorityForLiteralArrayWithActiveObjectOptional()
    {
        using var fixture = new Fixture();
        var path = WriteConfig(
            fixture,
            """
            schemaVersion = 2
            sources = [{ id = x, index = x }]
            Sources = {
              a = ${?future}
              z = { id = y, index = y }
            }
            sei = []
            """
        );
        var client = new SeikoClient();
        client.SourceRemove(fixture.Root, "y");

        Assert.Equal(["x"], client.ListSources(fixture.Root).Select(source => source.Id).ToArray());
        File.AppendAllText(path, "\nfuture = { id = f, index = f }\n");
        Assert.Equal(
            ["x", "f"],
            client.ListSources(fixture.Root).Select(source => source.Id).ToArray()
        );
    }

    [Theory]
    [InlineData(16)]
    [InlineData(18)]
    [InlineData(40)]
    public void SourceAdd_PreservesDeepWholeAliasChain(int depth)
    {
        using var fixture = new Fixture();
        var path = Path.Combine(fixture.Root, "seiko.conf");
        var aliases = new StringBuilder("schemaVersion = 2\nbase0 = [{ id = x, index = x }]\n");
        for (var i = 1; i <= depth; i++)
        {
            aliases.Append($"base{i} = ${{base{i - 1}}}\n");
        }

        aliases.Append($"sources = ${{base{depth}}}\nsei = []\n");
        File.WriteAllText(path, aliases.ToString());

        var watch = System.Diagnostics.Stopwatch.StartNew();
        new SeikoClient().SourceAdd(fixture.Root, "added", "http://127.0.0.1/y");
        watch.Stop();

        Assert.True(
            watch.Elapsed < TimeSpan.FromSeconds(10),
            $"deep alias depth {depth} took {watch.Elapsed}"
        );
        var text = File.ReadAllText(path);
        Assert.Contains($"${{base{depth}}}", text);
        Assert.Equal(
            ["x", "added"],
            new SeikoClient().ListSources(fixture.Root).Select(source => source.Id).ToArray()
        );
    }

    [Fact]
    public void SourceRemove_PreservesExpressionObjectWithOptionalArrayMember()
    {
        using var fixture = new Fixture();
        var path = WriteConfig(
            fixture,
            """
            schemaVersion = 2
            base = {
              one = { id = x, index = x }
              two = { id = y, index = y }
            }
            sources = ${base}
            Sources = [${?future}]
            sei = []
            """
        );
        var client = new SeikoClient();
        Assert.Equal(
            ["x", "y"],
            client.ListSources(fixture.Root).Select(source => source.Id).ToArray()
        );

        client.SourceRemove(fixture.Root, "y");

        Assert.Contains("${base}", File.ReadAllText(path));
        Assert.Contains("${?future}", File.ReadAllText(path));
        Assert.Equal(["x"], client.ListSources(fixture.Root).Select(source => source.Id).ToArray());
        File.AppendAllText(path, "\nfuture = { id = f, index = f }\n");
        Assert.Equal(
            ["f", "x"],
            client.ListSources(fixture.Root).Select(source => source.Id).ToArray()
        );
    }

    [Fact]
    public void SourceAdd_PreservesExpressionObjectWithActiveOptionalArrayMember()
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
            Sources = [${?future}, { id = y, index = y }]
            sei = []
            """
        );
        var client = new SeikoClient();
        Assert.Equal(
            ["y", "x"],
            client.ListSources(fixture.Root).Select(source => source.Id).ToArray()
        );

        client.SourceAdd(fixture.Root, "added", "http://127.0.0.1/y");

        Assert.Contains("${?future}", File.ReadAllText(path));
        Assert.Equal(
            ["y", "x", "added"],
            client.ListSources(fixture.Root).Select(source => source.Id).ToArray()
        );
        File.AppendAllText(path, "\nfuture = { id = f, index = f }\n");
        Assert.Equal(
            ["f", "y", "x", "added"],
            client.ListSources(fixture.Root).Select(source => source.Id).ToArray()
        );
    }

    [Fact]
    public void SourceRemove_PreservesExpressionObjectWithActiveOptionalArrayMember()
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
            Sources = [${?future}, { id = y, index = y }]
            sei = []
            """
        );
        var client = new SeikoClient();
        client.SourceRemove(fixture.Root, "y");

        Assert.Contains("${?future}", File.ReadAllText(path));
        Assert.Equal(["x"], client.ListSources(fixture.Root).Select(source => source.Id).ToArray());
        File.AppendAllText(path, "\nfuture = { id = f, index = f }\n");
        Assert.Equal(
            ["f", "x"],
            client.ListSources(fixture.Root).Select(source => source.Id).ToArray()
        );
    }

    [Fact]
    public void SourceRemove_PreservesMaterializedFutureAndOtherSources()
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
            Sources = [${?future}, { id = y, index = y }]
            sei = []
            """
        );
        File.AppendAllText(path, "\nfuture = { id = f, index = f }\n");
        var client = new SeikoClient();
        Assert.Equal(
            ["f", "y", "x"],
            client.ListSources(fixture.Root).Select(source => source.Id).ToArray()
        );

        client.SourceRemove(fixture.Root, "y");

        Assert.Contains("${?future}", File.ReadAllText(path));
        Assert.Equal(
            ["f", "x"],
            client.ListSources(fixture.Root).Select(source => source.Id).ToArray()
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

    private static string OptionalExpressionConfig(string layout) =>
        layout switch
        {
            "concat" => """
                schemaVersion = 2
                sources = [{ id = x, index = x }]
                Sources = {
                  a = ${?future} ${?later}
                  b = { id = y, index = y }
                }
                sei = []
                """,
            "base-array" => """
                schemaVersion = 2
                base = [{ id = x, index = x }]
                sources = ${base}
                Sources = {
                  a = ${?future} ${?later}
                  b = { id = y, index = y }
                }
                sei = []
                """,
            _ => """
                schemaVersion = 2
                opt = ${?future}
                sources = [{ id = x, index = x }]
                Sources = {
                  a = ${?opt}
                  b = { id = y, index = y }
                }
                sei = []
                """,
        };

    [Theory]
    [InlineData("concat", "add")]
    [InlineData("concat", "remove")]
    [InlineData("base-array", "add")]
    [InlineData("base-array", "remove")]
    [InlineData("indirect", "add")]
    [InlineData("indirect", "remove")]
    public void SourceEdits_PreserveCombinedAndIndirectOptionalExpressions(
        string layout,
        string operation
    )
    {
        using var fixture = new Fixture();
        var path = WriteConfig(fixture, OptionalExpressionConfig(layout));
        var client = new SeikoClient();
        Assert.Equal(
            ["x", "y"],
            client.ListSources(fixture.Root).Select(source => source.Id).ToArray()
        );

        if (operation == "add")
        {
            client.SourceAdd(fixture.Root, "added", "http://127.0.0.1/y");
            Assert.Equal(
                ["x", "y", "added"],
                client.ListSources(fixture.Root).Select(source => source.Id).ToArray()
            );
        }
        else
        {
            client.SourceRemove(fixture.Root, "y");
            Assert.Equal(
                ["x"],
                client.ListSources(fixture.Root).Select(source => source.Id).ToArray()
            );
        }

        File.AppendAllText(path, "\nfuture = { id = f, index = \"http://127.0.0.1/f\" }\n");
        Assert.Equal(
            operation == "add" ? ["x", "f", "y", "added"] : ["x", "f"],
            client.ListSources(fixture.Root).Select(source => source.Id).ToArray()
        );

        var text = File.ReadAllText(path);
        Assert.Contains(layout == "indirect" ? "${?opt}" : "${?future}", text);
        if (layout is "concat" or "base-array")
        {
            Assert.Contains("${?later}", text);
        }

        if (layout == "indirect")
        {
            Assert.Contains("opt = ${?future}", text);
        }
    }

    [Theory]
    [InlineData("concat")]
    [InlineData("base-array")]
    public void SourceAdd_PreservesLaterOptionalConcatTermIndependently(string layout)
    {
        using var fixture = new Fixture();
        var path = WriteConfig(fixture, OptionalExpressionConfig(layout));
        var client = new SeikoClient();

        client.SourceAdd(fixture.Root, "added", "http://127.0.0.1/y");

        File.AppendAllText(
            path,
            "\nfuture = { id = f, index = f }\n"
                + "later = { id = l, index = \"http://127.0.0.1/l\" }\n"
        );
        Assert.Equal(
            ["x", "l", "y", "added"],
            client.ListSources(fixture.Root).Select(source => source.Id).ToArray()
        );
        Assert.Contains("${?later}", File.ReadAllText(path));
    }

    [Theory]
    [InlineData("__seiko_optional_probe__ = \"hello\"", "add")]
    [InlineData("__seiko_optional_probe__ = { id = p, index = p }", "remove")]
    [InlineData("__SEIKO_OPTIONAL_PROBE__ = 123", "add")]
    public void SourceEdits_PreserveOptionalSourceWithCollidingExtensionField(
        string extensionField,
        string operation
    )
    {
        using var fixture = new Fixture();
        var path = WriteConfig(
            fixture,
            $$"""
            schemaVersion = 2
            {{extensionField}}
            sources = [{ id = x, index = x }]
            Sources = {
              a = ${?future}
              b = { id = y, index = y }
            }
            sei = []
            """
        );
        var client = new SeikoClient();
        Assert.Equal(
            ["x", "y"],
            client.ListSources(fixture.Root).Select(source => source.Id).ToArray()
        );

        if (operation == "add")
        {
            client.SourceAdd(fixture.Root, "added", "http://127.0.0.1/y");
            Assert.Equal(
                ["x", "y", "added"],
                client.ListSources(fixture.Root).Select(source => source.Id).ToArray()
            );
            File.AppendAllText(path, "\nfuture = { id = f, index = f }\n");
            Assert.Equal(
                ["x", "f", "y", "added"],
                client.ListSources(fixture.Root).Select(source => source.Id).ToArray()
            );
        }
        else
        {
            client.SourceRemove(fixture.Root, "y");
            Assert.Equal(
                ["x"],
                client.ListSources(fixture.Root).Select(source => source.Id).ToArray()
            );
            File.AppendAllText(path, "\nfuture = { id = f, index = f }\n");
            Assert.Equal(
                ["x", "f"],
                client.ListSources(fixture.Root).Select(source => source.Id).ToArray()
            );
        }
    }

    private static string CrossContainerOptionalConfig(string layout) =>
        layout switch
        {
            "object" => """
                schemaVersion = 2
                sources = {
                  a = ${?future}
                  b = { id = y, index = y }
                  c = { id = x, index = x }
                }
                Sources = {
                  a = ${?later}
                }
                sei = []
                """,
            "triple" => """
                schemaVersion = 2
                sources = {
                  a = ${?future}
                  b = { id = y, index = y }
                  c = { id = x, index = x }
                }
                Sources = {
                  a = ${?later}
                }
                SOURCES = {
                  a = ${?third}
                }
                sei = []
                """,
            _ => """
                schemaVersion = 2
                sources.a = ${?future}
                sources.b = { id = y, index = y }
                sources.c = { id = x, index = x }
                Sources.a = ${?later}
                sei = []
                """,
        };

    [Theory]
    [InlineData("object", "add", "future", new[] { "f", "y", "x", "added" })]
    [InlineData("object", "add", "later", new[] { "l", "y", "x", "added" })]
    [InlineData("object", "remove", "future", new[] { "f", "x" })]
    [InlineData("object", "remove", "later", new[] { "l", "x" })]
    [InlineData("dotted", "add", "future", new[] { "f", "y", "x", "added" })]
    [InlineData("dotted", "add", "later", new[] { "l", "y", "x", "added" })]
    [InlineData("dotted", "remove", "future", new[] { "f", "x" })]
    [InlineData("dotted", "remove", "later", new[] { "l", "x" })]
    [InlineData("triple", "add", "later", new[] { "l", "y", "x", "added" })]
    [InlineData("triple", "add", "third", new[] { "t", "y", "x", "added" })]
    [InlineData("triple", "remove", "later", new[] { "l", "x" })]
    [InlineData("triple", "remove", "third", new[] { "t", "x" })]
    public void SourceEdits_PreserveOptionalContributionsAcrossCaseContainers(
        string layout,
        string operation,
        string definition,
        string[] expectedAfterDefinition
    )
    {
        using var fixture = new Fixture();
        var path = WriteConfig(fixture, CrossContainerOptionalConfig(layout));
        var client = new SeikoClient();
        Assert.Equal(
            ["y", "x"],
            client.ListSources(fixture.Root).Select(source => source.Id).ToArray()
        );

        if (operation == "add")
        {
            client.SourceAdd(fixture.Root, "added", "http://127.0.0.1/y");
            Assert.Equal(
                ["y", "x", "added"],
                client.ListSources(fixture.Root).Select(source => source.Id).ToArray()
            );
        }
        else
        {
            client.SourceRemove(fixture.Root, "y");
            Assert.Equal(
                ["x"],
                client.ListSources(fixture.Root).Select(source => source.Id).ToArray()
            );
        }

        File.AppendAllText(
            path,
            definition == "third"
                ? "\nthird = { id = t, index = t }\n"
                : definition == "later"
                    ? "\nlater = { id = l, index = l }\n"
                    : "\nfuture = { id = f, index = f }\n"
        );
        Assert.Equal(
            expectedAfterDefinition,
            client.ListSources(fixture.Root).Select(source => source.Id).ToArray()
        );

        var text = File.ReadAllText(path);
        Assert.Contains("${?future}", text);
        Assert.Contains("${?later}", text);
        if (layout == "triple")
        {
            Assert.Contains("${?third}", text);
        }
    }

    [Theory]
    [InlineData("object", "add", "future-null-later-object", new[] { "l", "y", "x", "added" })]
    [InlineData("object", "add", "future-object-later-null", new[] { "f", "y", "x", "added" })]
    [InlineData("object", "add", "both-null", new[] { "y", "x", "added" })]
    [InlineData("object", "remove", "future-null-later-object", new[] { "l", "x" })]
    [InlineData("object", "remove", "future-object-later-null", new[] { "f", "x" })]
    [InlineData("object", "remove", "both-null", new[] { "x" })]
    [InlineData("dotted", "add", "future-null-later-object", new[] { "l", "y", "x", "added" })]
    [InlineData("dotted", "add", "future-object-later-null", new[] { "f", "y", "x", "added" })]
    [InlineData("dotted", "add", "both-null", new[] { "y", "x", "added" })]
    [InlineData("dotted", "remove", "future-null-later-object", new[] { "l", "x" })]
    [InlineData("dotted", "remove", "future-object-later-null", new[] { "f", "x" })]
    [InlineData("dotted", "remove", "both-null", new[] { "x" })]
    [InlineData("triple", "add", "future-null-later-object", new[] { "l", "y", "x", "added" })]
    [InlineData("triple", "remove", "future-object-later-null", new[] { "f", "x" })]
    public void SourceEdits_PreserveCrossContainerNullSemantics(
        string layout,
        string operation,
        string definitions,
        string[] expected
    )
    {
        using var fixture = new Fixture();
        var path = WriteConfig(fixture, CrossContainerOptionalConfig(layout));
        var client = new SeikoClient();

        if (operation == "add")
        {
            client.SourceAdd(fixture.Root, "added", "http://127.0.0.1/y");
        }
        else
        {
            client.SourceRemove(fixture.Root, "y");
        }

        File.AppendAllText(
            path,
            definitions switch
            {
                "future-null-later-object" =>
                    "\nfuture = null\nlater = { id = l, index = l }\n",
                "future-object-later-null" =>
                    "\nfuture = { id = f, index = f }\nlater = null\n",
                _ => "\nfuture = null\nlater = null\n",
            }
        );
        Assert.Equal(
            expected,
            client.ListSources(fixture.Root).Select(source => source.Id).ToArray()
        );
    }

    [Theory]
    [InlineData("object")]
    [InlineData("dotted")]
    [InlineData("triple")]
    public void SourceEdits_PreserveCrossContainerDuplicateFieldConflict(string layout)
    {
        var definitions = "\nfuture = { id = f, index = f }\nlater = { id = l, index = l }\n";
        using (var original = new Fixture())
        {
            WriteConfig(original, CrossContainerOptionalConfig(layout) + definitions);
            var error = Assert.Throws<SeikoException>(() =>
                new SeikoClient().ListSources(original.Root)
            );
            Assert.Equal("config", error.Code);
            Assert.Contains("duplicate field", error.Message);
        }

        using var edited = new Fixture();
        var path = WriteConfig(edited, CrossContainerOptionalConfig(layout));
        var client = new SeikoClient();
        client.SourceAdd(edited.Root, "added", "http://127.0.0.1/y");
        File.AppendAllText(path, definitions);
        var editedError = Assert.Throws<SeikoException>(() => client.ListSources(edited.Root));
        Assert.Equal("config", editedError.Code);
        Assert.Contains("duplicate field", editedError.Message);
    }

    [Theory]
    [InlineData("add", "future", new[] { "y", "x", "added" })]
    [InlineData("add", "later", new[] { "l", "y", "x", "added" })]
    [InlineData("remove", "future", new[] { "x" })]
    [InlineData("remove", "later", new[] { "l", "x" })]
    public void SourceEdits_PreserveSameContainerDuplicateOverride(
        string operation,
        string definition,
        string[] expected
    )
    {
        using var fixture = new Fixture();
        var path = WriteConfig(
            fixture,
            """
            schemaVersion = 2
            sources = {
              a = ${?future}
              a = ${?later}
              b = { id = y, index = y }
              c = { id = x, index = x }
            }
            sei = []
            """
        );
        var client = new SeikoClient();
        Assert.Equal(
            ["y", "x"],
            client.ListSources(fixture.Root).Select(source => source.Id).ToArray()
        );

        if (operation == "add")
        {
            client.SourceAdd(fixture.Root, "added", "http://127.0.0.1/y");
        }
        else
        {
            client.SourceRemove(fixture.Root, "y");
        }

        File.AppendAllText(
            path,
            definition == "later"
                ? "\nlater = { id = l, index = l }\n"
                : "\nfuture = { id = f, index = f }\n"
        );
        Assert.Equal(
            expected,
            client.ListSources(fixture.Root).Select(source => source.Id).ToArray()
        );
    }

    [Theory]
    [InlineData("sources = [{}]")]
    [InlineData("sources = [{}, { id = x, index = x }]")]
    [InlineData("sources = { a = {}, b = { id = x, index = x } }")]
    [InlineData("sources = [{ id = x, index = x }]\nSources = { future = {} }")]
    [InlineData("sources = [{ id = x, index = x }]\nSources = { future = \"\" }")]
    [InlineData("sources = [{ id = x, index = x }]\nSources = { future = [] }")]
    public void ConfigLoader_RejectsExplicitEmptySourceEntries(string sources)
    {
        using var fixture = new Fixture();
        WriteConfig(
            fixture,
            "schemaVersion = 2\n" + sources + "\nsei = []\n"
        );

        var error = Assert.Throws<SeikoException>(() => ConfigLoader.Load(fixture.Root));
        Assert.Equal("config", error.Code);
        Assert.Contains("each source needs id and index", error.Message);
    }

    [Fact]
    public void SourceEdits_PreserveFutureSourceDeclarationForMixedArrayAndObject()
    {
        using var fixture = new Fixture();
        var path = WriteConfig(
            fixture,
            """
            schemaVersion = 2
            sources = [{ id = x, index = x }]
            Sources = {
              a = ${?future}
              b = { id = y, index = y }
            }
            future = null
            sei = []
            """
        );
        var client = new SeikoClient();
        Assert.Equal(
            ["x", "y"],
            client.ListSources(fixture.Root).Select(source => source.Id).ToArray()
        );

        client.SourceAdd(fixture.Root, "added", "http://127.0.0.1/y");
        Assert.Equal(
            ["x", "y", "added"],
            client.ListSources(fixture.Root).Select(source => source.Id).ToArray()
        );

        var edited = File.ReadAllText(path);
        File.WriteAllText(
            path,
            Regex.Replace(
                edited,
                @"^future = null$",
                "future = { id = f, index = f }",
                RegexOptions.Multiline
            )
        );
        Assert.Equal(
            ["x", "f", "y", "added"],
            client.ListSources(fixture.Root).Select(source => source.Id).ToArray()
        );
        Assert.Contains("${?future}", File.ReadAllText(path));
    }

    [Theory]
    [InlineData("add", "future = {}")]
    [InlineData("add", "future = \"\"")]
    [InlineData("add", "future = []")]
    [InlineData("add", "future = { id = ${?fid}, index = ${?furl} }")]
    [InlineData("remove", "future = {}")]
    [InlineData("remove", "future = \"\"")]
    [InlineData("remove", "future = []")]
    [InlineData("remove", "future = { id = ${?fid}, index = ${?furl} }")]
    [InlineData("add-remove", "future = {}")]
    [InlineData("add-remove", "future = \"\"")]
    [InlineData("add-remove", "future = []")]
    [InlineData("add-remove", "future = { id = ${?fid}, index = ${?furl} }")]
    public void SourceEdits_PreservePendingOptionalSourceDeclaration(
        string operation,
        string currentDefinition
    )
    {
        using var fixture = new Fixture();
        var path = WriteConfig(
            fixture,
            "schemaVersion = 2\n"
                + "sources = [{ id = x, index = x }]\n"
                + "Sources = {\n  a = ${?future}\n  b = { id = y, index = y }\n}\n"
                + currentDefinition
                + "\nsei = []\n"
        );
        var client = new SeikoClient();
        Assert.Equal(
            ["x", "y"],
            client.ListSources(fixture.Root).Select(source => source.Id).ToArray()
        );

        if (operation is "add" or "add-remove")
        {
            client.SourceAdd(fixture.Root, "added", "http://127.0.0.1/y");
        }

        if (operation == "remove")
        {
            client.SourceRemove(fixture.Root, "y");
            Assert.Equal(
                ["x"],
                client.ListSources(fixture.Root).Select(source => source.Id).ToArray()
            );
        }
        else if (operation == "add-remove")
        {
            client.SourceRemove(fixture.Root, "y");
            Assert.Equal(
                ["x", "added"],
                client.ListSources(fixture.Root).Select(source => source.Id).ToArray()
            );
        }
        else
        {
            Assert.Equal(
                ["x", "y", "added"],
                client.ListSources(fixture.Root).Select(source => source.Id).ToArray()
            );
        }

        var edited = File.ReadAllText(path);
        if (currentDefinition.Contains("${?fid}", StringComparison.Ordinal))
        {
            File.AppendAllText(path, "\nfid = f\nfurl = f\n");
        }
        else
        {
            File.WriteAllText(
                path,
                Regex.Replace(
                    edited,
                    @"^future = .*$",
                    "future = { id = f, index = f }",
                    RegexOptions.Multiline
                )
            );
        }

        Assert.Equal(
            operation switch
            {
                "add" => ["x", "f", "y", "added"],
                "remove" => ["x", "f"],
                _ => ["x", "f", "added"],
            },
            client.ListSources(fixture.Root).Select(source => source.Id).ToArray()
        );
        Assert.Contains("${?future}", File.ReadAllText(path));
    }

    [Fact]
    public void SourceAdd_PreservesMixedArrayAndObjectCollectionTrailingComments()
    {
        using var fixture = new Fixture();
        var path = WriteConfig(
            fixture,
            """
            schemaVersion = 2
            # preserved-outer
            sources = [
              { id = x, index = x },
              # tail-array
            ]
            Sources = {
              a = ${?future},
              b = { id = y, index = y },
              # tail-object
            }
            future = null
            extra = { other = abc }
            sei = []
            """
        );

        new SeikoClient().SourceAdd(fixture.Root, "added", "http://127.0.0.1/y");

        var text = File.ReadAllText(path);
        Assert.Contains("# preserved-outer", text);
        Assert.Contains("# tail-array", text);
        Assert.Contains("# tail-object", text);
        Assert.Contains("extra = { other = abc }", text);
        Assert.Contains("${?future}", text);
        Assert.Equal(
            ["x", "y", "added"],
            new SeikoClient().ListSources(fixture.Root).Select(source => source.Id).ToArray()
        );
    }

    [Theory]
    [InlineData("add")]
    [InlineData("remove")]
    public void SourceEdits_PreserveOptionalSourceWhenRootFieldIsNull(string operation)
    {
        using var fixture = new Fixture();
        var path = WriteConfig(
            fixture,
            """
            schemaVersion = 2
            sources = [{ id = x, index = x }]
            Sources = {
              a = ${?future}
              b = { id = y, index = y }
            }
            future = null
            sei = []
            """
        );
        var client = new SeikoClient();
        Assert.Equal(
            ["x", "y"],
            client.ListSources(fixture.Root).Select(source => source.Id).ToArray()
        );

        if (operation == "add")
        {
            client.SourceAdd(fixture.Root, "added", "http://127.0.0.1/y");
            Assert.Equal(
                ["x", "y", "added"],
                client.ListSources(fixture.Root).Select(source => source.Id).ToArray()
            );
        }
        else
        {
            client.SourceRemove(fixture.Root, "y");
            Assert.Equal(
                ["x"],
                client.ListSources(fixture.Root).Select(source => source.Id).ToArray()
            );
        }

        var edited = File.ReadAllText(path);
        File.WriteAllText(
            path,
            Regex.Replace(
                edited,
                @"^future = null$",
                "future = { id = f, index = f }",
                RegexOptions.Multiline
            )
        );
        Assert.Equal(
            operation == "add" ? ["x", "f", "y", "added"] : ["x", "f"],
            client.ListSources(fixture.Root).Select(source => source.Id).ToArray()
        );
        Assert.Contains("${?future}", File.ReadAllText(path));
    }

    private static void AssertSecretFree(string output)
    {
        Assert.DoesNotContain("SECRET", output);
        Assert.DoesNotContain("TOPSECRET", output);
        Assert.DoesNotContain("sig=SECRET", output);
        Assert.DoesNotContain("extra=", output);
    }

    [Theory]
    [InlineData("direct")]
    [InlineData("cli")]
    [InlineData("mcp")]
    public void SourceAdd_SecretRejectionHidesExpressionTextPerExit(string exit)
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
        var path = WriteConfig(fixture, original, bomAndCrlf: true);
        var before = File.ReadAllBytes(path);

        if (exit == "direct")
        {
            var error = Assert.Throws<SeikoException>(() =>
                new SeikoClient().SourceAdd(fixture.Root, "added", "http://127.0.0.1/y")
            );
            Assert.Equal("config", error.Code);
            Assert.Contains("cannot safely edit sources", error.Message);
            AssertSecretFree(error.Message);
        }
        else if (exit == "cli")
        {
            var env = new Dictionary<string, string> { ["SEIKO_STORE"] = fixture.StoreDirectory };
            var cli = Cli.Run(
                ["source", "add", "added", "http://127.0.0.1/y", "--root", fixture.Root, "--json"],
                env
            );
            Assert.NotEqual(0, cli.ExitCode);
            AssertSecretFree(cli.Stdout + "\n" + cli.Stderr);
        }
        else
        {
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
            AssertSecretFree(ToolText(result));
        }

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

    [Fact]
    public void SourceEdits_PreserveWholeReferenceContainerIndependence()
    {
        using var fixture = new Fixture();
        var path = WriteConfig(
            fixture,
            """
            schemaVersion = 2
            base = {
              a = ${?future}
              b = { id=y, index=y }
              c = { id=x, index=x }
            }
            sources = ${base}
            Sources = {
              a = ${?later}
            }
            sei = []
            """
        );
        var client = new SeikoClient();
        Assert.Equal(["y", "x"], client.ListSources(fixture.Root).Select(source => source.Id));

        client.SourceAdd(fixture.Root, "added", "http://127.0.0.1/y");
        var addedText = File.ReadAllText(path);
        Assert.Contains("sources = ${base}", addedText);
        Assert.Contains("Sources = {", addedText);
        Assert.Equal(
            ["y", "x", "added"],
            client.ListSources(fixture.Root).Select(source => source.Id)
        );

        File.AppendAllText(path, "\nfuture = { id=f, index=f }\nlater = null\n");
        Assert.Equal(
            ["f", "y", "x", "added"],
            client.ListSources(fixture.Root).Select(source => source.Id)
        );

        client.SourceRemove(fixture.Root, "y");
        Assert.Equal(
            ["f", "x", "added"],
            client.ListSources(fixture.Root).Select(source => source.Id)
        );
        Assert.Contains("sources = ${base}", File.ReadAllText(path));
    }

    [Fact]
    public void SourceAdd_PreservesFutureFieldConflictForWholeReferenceContainer()
    {
        using var fixture = new Fixture();
        var path = WriteConfig(
            fixture,
            """
            schemaVersion = 2
            base = {
              a = ${?future}
              b = { id=y, index=y }
              c = { id=x, index=x }
            }
            sources = ${base}
            Sources = {
              a = ${?later}
            }
            sei = []
            """
        );
        var client = new SeikoClient();
        client.SourceAdd(fixture.Root, "added", "http://127.0.0.1/y");
        File.AppendAllText(
            path,
            "\nfuture = { id=f, index=f }\nlater = { id=l, index=l }\n"
        );

        var error = Assert.Throws<SeikoException>(() => client.ListSources(fixture.Root));

        Assert.Contains("duplicate field 'id'", error.Message);
        Assert.Contains("Sources = {", File.ReadAllText(path));
    }

    [Fact]
    public void SourceEdits_AllowPendingOptionalWhenOtherContainerIsWholeReference()
    {
        using var fixture = new Fixture();
        var path = WriteConfig(
            fixture,
            """
            schemaVersion = 2
            base = [{id=x,index=x}]
            sources = ${base}
            Sources = {
              a = ${?future}
              b = {id=y,index=y}
            }
            future = {}
            sei = []
            """
        );
        var client = new SeikoClient();
        Assert.Equal(["x", "y"], client.ListSources(fixture.Root).Select(source => source.Id));

        client.SourceAdd(fixture.Root, "added", "http://127.0.0.1/z");
        Assert.Equal(
            ["x", "y", "added"],
            client.ListSources(fixture.Root).Select(source => source.Id)
        );

        client.SourceRemove(fixture.Root, "y");
        Assert.Equal(["x", "added"], client.ListSources(fixture.Root).Select(source => source.Id));
        Assert.Contains("${?future}", File.ReadAllText(path));
    }

    [Fact]
    public void SourceEdits_PreserveLeadingCommentBeforeDottedDeclarations()
    {
        using var fixture = new Fixture();
        var path = WriteConfig(
            fixture,
            """
            schemaVersion = 2
            # note
            sources.a = ${?future}
            sources.b = { id=y, index=y }
            sources.c = { id=x, index=x }
            Sources.a = ${?later}
            sei = []
            """
        );
        var client = new SeikoClient();

        client.SourceAdd(fixture.Root, "added", "http://127.0.0.1/z");
        Assert.Equal(
            ["y", "x", "added"],
            client.ListSources(fixture.Root).Select(source => source.Id)
        );
        var addedText = File.ReadAllText(path);
        Assert.Equal(1, addedText.Split("# note").Length - 1);

        client.SourceRemove(fixture.Root, "y");
        Assert.Equal(["x", "added"], client.ListSources(fixture.Root).Select(source => source.Id));
        var removedText = File.ReadAllText(path);
        Assert.Equal(1, removedText.Split("# note").Length - 1);
        Assert.Contains("Sources.a = ${?later}", removedText);
    }

    [Fact]
    public void SourceEdits_PreserveNoTrailingNewlineCrlfAndBomAcrossTwoEdits()
    {
        using var fixture = new Fixture();
        var path = Path.Combine(fixture.Root, "seiko.conf");
        File.WriteAllText(
            path,
            "schemaVersion = 2\r\nsources = { one = { id = x, index = x } }\r\nSources = { two = { id = y, index = y } }",
            new UTF8Encoding(encoderShouldEmitUTF8Identifier: true)
        );
        var client = new SeikoClient();

        client.SourceAdd(fixture.Root, "added", "http://127.0.0.1/z");
        var afterAdd = File.ReadAllText(path);
        Assert.False(afterAdd.EndsWith('\n'));
        Assert.False(afterAdd.EndsWith('\r'));
        Assert.Contains("\r\n", afterAdd);
        Assert.Equal(0xEF, File.ReadAllBytes(path)[0]);

        client.SourceRemove(fixture.Root, "y");
        var afterRemove = File.ReadAllText(path);
        Assert.False(afterRemove.EndsWith('\n'));
        Assert.False(afterRemove.EndsWith('\r'));
        Assert.Contains("\r\n", afterRemove);
        var bytes = File.ReadAllBytes(path);
        Assert.Equal(0xEF, bytes[0]);
        Assert.Equal(0xBB, bytes[1]);
        Assert.Equal(0xBF, bytes[2]);
        Assert.Equal(["x", "added"], client.ListSources(fixture.Root).Select(source => source.Id));
    }

    [Fact]
    public void SourceAdd_RejectsAddingToUnresolvedWholeOptionalExpressionDeclaration()
    {
        using var fixture = new Fixture();
        var path = WriteConfig(
            fixture,
            """
            schemaVersion = 2
            base = {
              a = { id=x, index=x }
              future = ${?future}
            }
            sources = ${base}
            Sources = ${?later}
            """
        );
        var before = File.ReadAllBytes(path);
        var client = new SeikoClient();

        var error = Assert.Throws<SeikoException>(() =>
            client.SourceAdd(fixture.Root, "prod", "http://127.0.0.1/y")
        );

        Assert.Equal("config", error.Code);
        Assert.Contains("cannot safely edit sources", error.Message);
        Assert.Equal(before, File.ReadAllBytes(path));
        Assert.Equal(["x"], client.ListSources(fixture.Root).Select(source => source.Id));
    }

    [Fact]
    public void SourceAdd_RejectsSingleUnresolvedWholeOptionalExpression()
    {
        using var fixture = new Fixture();
        var path = WriteConfig(
            fixture,
            """
            schemaVersion = 2
            base = {
              a = { id=x, index=x }
            }
            sources = ${?later}
            """
        );
        var before = File.ReadAllBytes(path);
        var client = new SeikoClient();

        var error = Assert.Throws<SeikoException>(() =>
            client.SourceAdd(fixture.Root, "prod", "http://127.0.0.1/y")
        );

        Assert.Equal("config", error.Code);
        Assert.Contains("cannot safely edit sources", error.Message);
        Assert.Equal(before, File.ReadAllBytes(path));
    }

    [Theory]
    [InlineData(false, false)]
    [InlineData(true, false)]
    [InlineData(false, true)]
    [InlineData(true, true)]
    public void SourceEdits_PreserveInlineDottedDeclarationsWithoutTrailingNewline(
        bool crlf,
        bool threeContainers
    )
    {
        using var fixture = new Fixture();
        var path = Path.Combine(fixture.Root, "seiko.conf");
        var newline = crlf ? "\r\n" : "\n";
        var declarations = threeContainers
            ? "sources.a=${?future},sources.b={id=y,index=y},Sources.a=${?later},SOURCES.c={id=x,index=x}"
            : "sources.a=${?future},sources.b={id=y,index=y},sources.c={id=x,index=x},Sources.a=${?later}";
        var text =
            "schemaVersion=2"
            + newline
            + "# note"
            + newline
            + declarations;
        File.WriteAllText(path, text, new UTF8Encoding(encoderShouldEmitUTF8Identifier: true));
        var client = new SeikoClient();

        client.SourceAdd(fixture.Root, "added", "http://127.0.0.1/y");
        var addedText = File.ReadAllText(path);
        Assert.False(addedText.EndsWith('\n'));
        Assert.False(addedText.EndsWith('\r'));
        Assert.False(addedText.EndsWith(','));
        Assert.Equal(1, addedText.Split("# note").Length - 1);
        Assert.Equal(
            ["y", "x", "added"],
            client.ListSources(fixture.Root).Select(source => source.Id)
        );

        client.SourceRemove(fixture.Root, "y");
        var removedText = File.ReadAllText(path);
        Assert.False(removedText.EndsWith('\n'));
        Assert.False(removedText.EndsWith('\r'));
        Assert.False(removedText.EndsWith(','));
        Assert.Equal(1, removedText.Split("# note").Length - 1);
        Assert.Equal(
            ["x", "added"],
            client.ListSources(fixture.Root).Select(source => source.Id)
        );
        var bytes = File.ReadAllBytes(path);
        Assert.Equal(0xEF, bytes[0]);
        Assert.Equal(0xBB, bytes[1]);
        Assert.Equal(0xBF, bytes[2]);
    }

    [Fact]
    public void SourceAdd_RejectsAddingToIndirectWholeOptionalAliasExpression()
    {
        using var fixture = new Fixture();
        var path = WriteConfig(
            fixture,
            """
            schemaVersion = 2
            alias = ${?later} { a = { id = x, index = x } }
            sources = ${alias}
            """
        );
        var before = File.ReadAllBytes(path);
        var client = new SeikoClient();
        Assert.Equal(["x"], client.ListSources(fixture.Root).Select(source => source.Id));

        AssertRejectedAtomically(
            fixture,
            path,
            before,
            () => client.SourceAdd(fixture.Root, "prod", "http://127.0.0.1/y")
        );

        File.AppendAllText(
            path,
            """

            later = {
              prod = {
                id = z
                index = "http://127.0.0.1/z"
                mirrors = ["https://127.0.0.1/m"]
              }
            }
            """
        );
        var reloaded = client.ListSources(fixture.Root);
        Assert.Equal(["x", "z"], reloaded.Select(source => source.Id));
        Assert.Equal(
            ["https://127.0.0.1/m"],
            reloaded.Single(source => source.Id == "z").Mirrors
        );
    }

    [Theory]
    [InlineData("sources", "Sources")]
    [InlineData("Sources", "sources")]
    [InlineData("sources", "SOURCES")]
    public void SourceAdd_RejectsLiteralObjectTargetWhenOtherContainerHasWholeOptional(
        string literalContainer,
        string expressionContainer
    )
    {
        using var fixture = new Fixture();
        var path = WriteConfig(
            fixture,
            $$"""
            schemaVersion = 2
            {{literalContainer}} = { a = { id = x, index = x } }
            {{expressionContainer}} = ${?later}
            """
        );
        var before = File.ReadAllBytes(path);
        var client = new SeikoClient();
        Assert.Equal(["x"], client.ListSources(fixture.Root).Select(source => source.Id));

        AssertRejectedAtomically(
            fixture,
            path,
            before,
            () => client.SourceAdd(fixture.Root, "prod", "http://127.0.0.1/y")
        );

        File.AppendAllText(
            path,
            "\nlater = { prod = { id = z, index = \"http://127.0.0.1/z\" } }\n"
        );
        Assert.Equal(["x", "z"], client.ListSources(fixture.Root).Select(source => source.Id));
    }

    [Fact]
    public void SourceAdd_RejectsAddingToIndirectWholeOptionalArrayAliasExpression()
    {
        using var fixture = new Fixture();
        var path = WriteConfig(
            fixture,
            """
            schemaVersion = 2
            alias = [{ id = x, index = x }] ${?later}
            sources = ${alias}
            """
        );
        var before = File.ReadAllBytes(path);
        var client = new SeikoClient();
        Assert.Equal(["x"], client.ListSources(fixture.Root).Select(source => source.Id));

        AssertRejectedAtomically(
            fixture,
            path,
            before,
            () => client.SourceAdd(fixture.Root, "prod", "http://127.0.0.1/y")
        );
    }

    [Theory]
    [InlineData(false, false)]
    [InlineData(true, false)]
    [InlineData(false, true)]
    [InlineData(true, true)]
    public void SourceEdits_PreserveLeadingCommentWhenDottedSourcesRenderAsObject(
        bool crlf,
        bool bom
    )
    {
        using var fixture = new Fixture();
        var path = Path.Combine(fixture.Root, "seiko.conf");
        var newline = crlf ? "\r\n" : "\n";
        var text =
            "schemaVersion=2"
            + newline
            + "# note"
            + newline
            + "sources.a={id=x,index=x},sources.b={id=y,index=y},Sources.c={id=z,index=z}";
        File.WriteAllText(
            path,
            text,
            new UTF8Encoding(encoderShouldEmitUTF8Identifier: bom)
        );
        var client = new SeikoClient();

        client.SourceAdd(fixture.Root, "added", "http://127.0.0.1/y");
        var addedText = File.ReadAllText(path);
        Assert.Equal(1, addedText.Split("# note").Length - 1);
        Assert.Equal(
            ["x", "y", "z", "added"],
            client.ListSources(fixture.Root).Select(source => source.Id)
        );

        client.SourceRemove(fixture.Root, "y");
        var removedText = File.ReadAllText(path);
        Assert.Equal(1, removedText.Split("# note").Length - 1);
        Assert.Equal(
            ["x", "z", "added"],
            client.ListSources(fixture.Root).Select(source => source.Id)
        );
    }

    [Theory]
    [InlineData(false, false)]
    [InlineData(true, false)]
    [InlineData(false, true)]
    [InlineData(true, true)]
    public void SourceEdits_PreserveInlineCommentsOnceWhenDottedSourcesRenderAsObject(
        bool crlf,
        bool bom
    )
    {
        using var fixture = new Fixture();
        var path = Path.Combine(fixture.Root, "seiko.conf");
        var newline = crlf ? "\r\n" : "\n";
        var text = string.Join(
            newline,
            "schemaVersion=2",
            "# note",
            "sources.a={id=x,index=x} # one",
            "sources.b={id=y,index=y} # two",
            "extra=42"
        );
        File.WriteAllText(path, text, new UTF8Encoding(encoderShouldEmitUTF8Identifier: bom));
        var client = new SeikoClient();

        client.SourceAdd(fixture.Root, "prod", "http://127.0.0.1/y");
        var addedText = File.ReadAllText(path);
        Assert.Equal(1, addedText.Split("# note").Length - 1);
        Assert.Equal(1, addedText.Split("# one").Length - 1);
        Assert.Equal(1, addedText.Split("# two").Length - 1);
        var addedLines = addedText.Split('\n');
        Assert.Single(addedLines, line => line.Contains("# note", StringComparison.Ordinal));
        Assert.Single(addedLines, line => line.Contains("# one", StringComparison.Ordinal));
        Assert.Single(addedLines, line => line.Contains("# two", StringComparison.Ordinal));
        Assert.Contains(
            addedLines,
            line => line.Contains("# one", StringComparison.Ordinal) && line.Contains("a =", StringComparison.Ordinal)
        );
        Assert.Contains(
            addedLines,
            line => line.Contains("# two", StringComparison.Ordinal) && line.Contains("b =", StringComparison.Ordinal)
        );
        Assert.Equal(
            ["x", "y", "prod"],
            client.ListSources(fixture.Root).Select(source => source.Id)
        );

        client.SourceRemove(fixture.Root, "y");
        var removedText = File.ReadAllText(path);
        Assert.Equal(1, removedText.Split("# note").Length - 1);
        Assert.Equal(1, removedText.Split("# one").Length - 1);
        Assert.Equal(0, removedText.Split("# two").Length - 1);
        var removedLines = removedText.Split('\n');
        Assert.Contains(
            removedLines,
            line => line.Contains("# one", StringComparison.Ordinal) && line.Contains("a =", StringComparison.Ordinal)
        );
        Assert.Equal(
            ["x", "prod"],
            client.ListSources(fixture.Root).Select(source => source.Id)
        );
    }

    public static IEnumerable<object[]> ParentOptionalContributionConfigs()
    {
        yield return
        [
            "parent reference",
            """
            schemaVersion = 2

            defaults = {
              map = ${?later} {
                a = { id=x, index=x }
              }
            }

            defs = ${defaults}
            defs.map = {
              b = { id=y, index=y }
            }

            sources = ${defs.map}
            """,
            new[] { "x", "y" },
        ];
        yield return
        [
            "parent object concat",
            """
            schemaVersion = 2

            defs = {
              map = ${?later} {a={id=x,index=x}}
            } {
              map = {b={id=y,index=y}}
            }

            defs.map = {c={id=i,index=i}}
            sources = ${defs.map}
            """,
            new[] { "x", "y", "i" },
        ];
        yield return
        [
            "referenced parent concat",
            """
            schemaVersion = 2

            defaults = {
              map = ${?later} {a={id=x,index=x}}
            }

            defs = ${defaults} {
              map = {b={id=y,index=y}}
            }

            defs.map = {c={id=i,index=i}}
            sources = ${defs.map}
            """,
            new[] { "x", "y", "i" },
        ];
    }

    [Theory]
    [MemberData(nameof(ParentOptionalContributionConfigs))]
    public void SourceAdd_RejectsParentReferenceAndDottedOptionalContribution(
        string layout,
        string config,
        string[] expectedIds
    )
    {
        _ = layout;
        using var fixture = new Fixture();
        var path = WriteConfig(fixture, config);
        var before = File.ReadAllBytes(path);
        var client = new SeikoClient();
        Assert.Equal(expectedIds, client.ListSources(fixture.Root).Select(source => source.Id));

        AssertRejectedAtomically(
            fixture,
            path,
            before,
            () => client.SourceAdd(fixture.Root, "prod", "http://127.0.0.1/y")
        );

        File.AppendAllText(
            path,
            """

            later = {
              prod = {
                id = z
                index = "http://127.0.0.1/z"
                mirrors = ["https://127.0.0.1/m"]
              }
            }
            """
        );
        var reloaded = client.ListSources(fixture.Root);
        Assert.Equal([.. expectedIds, "z"], reloaded.Select(source => source.Id));
        Assert.Equal(
            ["https://127.0.0.1/m"],
            reloaded.Single(source => source.Id == "z").Mirrors
        );
    }

    [Fact]
    public void SourceAdd_RejectsEscapedSingleSegmentKeySharingDependencyCache()
    {
        using var fixture = new Fixture();
        var path = WriteConfig(
            fixture,
            """
            schemaVersion = 2

            a.b = ${?future} {
              a = { id=x, index=x }
            }

            "a\u001eb" = {
              a = { id=x, index=x }
            }

            sources = ${"a\u001eb"} ${a.b}
            """
        );
        var before = File.ReadAllBytes(path);
        var client = new SeikoClient();
        Assert.Equal(["x"], client.ListSources(fixture.Root).Select(source => source.Id));

        AssertRejectedAtomically(
            fixture,
            path,
            before,
            () => client.SourceAdd(fixture.Root, "prod", "http://127.0.0.1/y")
        );

        File.AppendAllText(
            path,
            """

            future = {
              prod = {
                id = z
                index = "http://127.0.0.1/z"
                mirrors = ["https://127.0.0.1/m"]
              }
            }
            """
        );
        var reloaded = client.ListSources(fixture.Root);
        Assert.Equal(["x", "z"], reloaded.Select(source => source.Id));
        Assert.Equal(
            ["https://127.0.0.1/m"],
            reloaded.Single(source => source.Id == "z").Mirrors
        );
    }
}

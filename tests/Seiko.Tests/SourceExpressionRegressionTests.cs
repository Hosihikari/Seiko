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
    [InlineData("object", "add", "both", new[] { "l", "y", "x", "added" })]
    [InlineData("object", "remove", "future", new[] { "f", "x" })]
    [InlineData("object", "remove", "later", new[] { "l", "x" })]
    [InlineData("object", "remove", "both", new[] { "l", "x" })]
    [InlineData("dotted", "add", "future", new[] { "f", "y", "x", "added" })]
    [InlineData("dotted", "add", "later", new[] { "l", "y", "x", "added" })]
    [InlineData("dotted", "add", "both", new[] { "l", "y", "x", "added" })]
    [InlineData("dotted", "remove", "future", new[] { "f", "x" })]
    [InlineData("dotted", "remove", "later", new[] { "l", "x" })]
    [InlineData("dotted", "remove", "both", new[] { "l", "x" })]
    [InlineData("triple", "add", "later", new[] { "l", "y", "x", "added" })]
    [InlineData("triple", "remove", "later", new[] { "l", "x" })]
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
            definition == "both"
                ? "\nfuture = { id = f, index = f }\nlater = { id = l, index = l }\n"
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
        Assert.Contains("${?future}", edited);
        File.WriteAllText(
            path,
            edited.Replace("future = null", "future = { id = f, index = f }")
        );
        Assert.Equal(
            operation == "add" ? ["x", "f", "y", "added"] : ["x", "f"],
            client.ListSources(fixture.Root).Select(source => source.Id).ToArray()
        );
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
}

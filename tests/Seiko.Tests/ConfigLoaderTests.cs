using Xunit;

namespace Seiko.Tests;

public sealed class ConfigLoaderTests
{
    [Fact]
    public void Load_MergesCaseAliasedSeiAndOriginContainers()
    {
        using var fixture = new Fixture();
        File.WriteAllText(
            Path.Combine(fixture.Root, "seiko.conf"),
            $$"""
            schemaVersion = {{SeikoConfig.CurrentSchemaVersion}}
            sources = [{ id = "x", index = "x" }]
            sei = [{ name = "foo" }]
            Sei = []
            origin = [{
              name = "foo"
              paths = ["foo.sei"]
              selectors = [{ rid = "win-x64" }]
            }]
            Origin = []
            """
        );

        var config = ConfigLoader.Load(fixture.Root);

        Assert.Equal("foo", Assert.Single(config.Sei).Name);
        var origin = Assert.Single(config.Origin);
        Assert.Equal("foo", origin.Name);
        Assert.Equal(["foo.sei"], origin.Paths);
        Assert.Equal("win-x64", Assert.Single(origin.Selectors).Rid);
    }

    [Theory]
    [InlineData("name = \"foo\"\nversion = \"[1.0]\"\nVersion = \"[2.0]\"")]
    [InlineData("name = \"foo\"\nversion = \"[1.0]\"\nVersion = 1.2")]
    [InlineData("name = \"foo\"\nName = \"bar\"")]
    public void Load_RejectsCaseConflictingSeiEntryFields(string fields)
    {
        using var fixture = new Fixture();
        File.WriteAllText(
            Path.Combine(fixture.Root, "seiko.conf"),
            $$"""
            schemaVersion = {{SeikoConfig.CurrentSchemaVersion}}
            sources = [{ id = "x", index = "x" }]
            sei = [{ {{fields}} }]
            """
        );

        var error = Assert.Throws<SeikoException>(() => ConfigLoader.Load(fixture.Root));

        Assert.Equal("config", error.Code);
        Assert.Contains("duplicate field", error.Message);
        Assert.Contains("conflicts", error.Message);
    }

    [Fact]
    public void Load_PairsOriginObjectPathsAndSelectorsByConfigurationKeyOrder()
    {
        using var fixture = new Fixture();
        File.WriteAllText(
            Path.Combine(fixture.Root, "seiko.conf"),
            $$"""
            schemaVersion = {{SeikoConfig.CurrentSchemaVersion}}
            sources = [{ id = "x", index = "x" }]
            sei = [{ name = "foo" }]
            origin = [{
              name = "foo"
              paths = {
                1 = b
                0 = a
              }
              selectors = {
                0 = { rid = win }
                1 = { rid = linux }
              }
            }]
            """
        );

        var origin = Assert.Single(ConfigLoader.Load(fixture.Root).Origin);

        Assert.Equal(["a", "b"], origin.Paths);
        Assert.Equal(
            ["win", "linux"],
            origin.Selectors.Select(item => item.Rid ?? "").ToArray()
        );
    }

    [Fact]
    public void Load_RejectsCaseConflictingOriginEntryFields()
    {
        using var fixture = new Fixture();
        File.WriteAllText(
            Path.Combine(fixture.Root, "seiko.conf"),
            $$"""
            schemaVersion = {{SeikoConfig.CurrentSchemaVersion}}
            sources = [{ id = "x", index = "x" }]
            sei = [{ name = "foo" }]
            origin = [{
              name = "foo"
              paths = ["foo.sei"]
              selectors = [{ rid = "win-x64", RID = "linux-x64" }]
            }]
            """
        );

        var error = Assert.Throws<SeikoException>(() => ConfigLoader.Load(fixture.Root));

        Assert.Equal("config", error.Code);
        Assert.Contains("duplicate field", error.Message);
    }

    [Fact]
    public void Load_RejectsCaseConflictingTopLevelScalars()
    {
        using var fixture = new Fixture();
        File.WriteAllText(
            Path.Combine(fixture.Root, "seiko.conf"),
            $$"""
            schemaVersion = {{SeikoConfig.CurrentSchemaVersion}}
            rid = "win-x64"
            RID = "linux-x64"
            sources = [{ id = "x", index = "x" }]
            sei = []
            """
        );

        var error = Assert.Throws<SeikoException>(() => ConfigLoader.Load(fixture.Root));

        Assert.Equal("config", error.Code);
        Assert.Contains("duplicate field", error.Message);
    }

    [Fact]
    public void Load_RejectsDuplicateFieldsInObjectPaths()
    {
        using var fixture = new Fixture();
        File.WriteAllText(
            Path.Combine(fixture.Root, "seiko.conf"),
            $$"""
            schemaVersion = {{SeikoConfig.CurrentSchemaVersion}}
            sources = [{ id = "x", index = "x" }]
            sei = [{ name = "foo" }]
            origin = [{
              name = "foo"
              paths = { key = "a.sei", Key = "b.sei" }
              selectors = { a = { rid = "win-x64" }, b = { rid = "linux-x64" } }
            }]
            """
        );

        var error = Assert.Throws<SeikoException>(() => ConfigLoader.Load(fixture.Root));

        Assert.Equal("config", error.Code);
        Assert.Contains("duplicate field", error.Message);
    }

    [Theory]
    [InlineData("1.2", "1.2")]
    [InlineData("1.0", "1.0")]
    [InlineData("1.2.3", "1.2.3")]
    [InlineData("\"[1.0]\"", "[1.0]")]
    public void Load_PreservesNumericScalarVersionSpelling(string declared, string expected)
    {
        using var fixture = new Fixture();
        File.WriteAllText(
            Path.Combine(fixture.Root, "seiko.conf"),
            $$"""
            schemaVersion = {{SeikoConfig.CurrentSchemaVersion}}
            sources = [{ id = "x", index = "x" }]
            sei = [{ name = "foo", version = {{declared}} }]
            """
        );

        var spec = Assert.Single(ConfigLoader.Load(fixture.Root).Sei);

        Assert.Equal(expected, spec.Version);
    }

    [Fact]
    public void Load_PreservesNumericPrerequisiteVersionSpelling()
    {
        using var fixture = new Fixture();
        File.WriteAllText(
            Path.Combine(fixture.Root, "seiko.conf"),
            $$"""
            schemaVersion = {{SeikoConfig.CurrentSchemaVersion}}
            sources = [{ id = "x", index = "x" }]
            sei = [{ name = "foo" }]
            origin = [{
              name = "foo"
              paths = ["foo.sei"]
              selectors = [{ rid = "win-x64", prerequisites = [{ name = "bar", version = 1.2 }] }]
            }]
            """
        );

        var origin = Assert.Single(ConfigLoader.Load(fixture.Root).Origin);

        var prerequisite = Assert.Single(
            Assert.Single(origin.Selectors).Prerequisites
        );
        Assert.Equal("1.2", prerequisite.Version);
    }

    [Fact]
    public void Load_RejectsOriginPathsAndSelectorsWithDifferentKeys()
    {
        using var fixture = new Fixture();
        File.WriteAllText(
            Path.Combine(fixture.Root, "seiko.conf"),
            $$"""
            schemaVersion = {{SeikoConfig.CurrentSchemaVersion}}
            sources = [{ id = "x", index = "x" }]
            sei = [{ name = "foo" }]
            origin = [{
              name = "foo"
              paths = {
                0 = a
                1 = b
              }
              selectors = {
                1 = { rid = win }
                2 = { rid = linux }
              }
            }]
            """
        );

        var error = Assert.Throws<SeikoException>(() => ConfigLoader.Load(fixture.Root));

        Assert.Equal("config", error.Code);
        Assert.Contains("matching keys", error.Message);
    }

    [Fact]
    public void Load_RejectsOriginNullPath()
    {
        using var fixture = new Fixture();
        File.WriteAllText(
            Path.Combine(fixture.Root, "seiko.conf"),
            $$"""
            schemaVersion = {{SeikoConfig.CurrentSchemaVersion}}
            sources = [{ id = "x", index = "x" }]
            sei = [{ name = "foo" }]
            origin = [{
              name = "foo"
              paths = {
                0 = null
                1 = b
              }
              selectors = {
                0 = { rid = win }
              }
            }]
            """
        );

        var error = Assert.Throws<SeikoException>(() => ConfigLoader.Load(fixture.Root));

        Assert.Equal("config", error.Code);
        Assert.Contains("must not be empty", error.Message);
    }

    [Theory]
    [InlineData("paths = [foo]\n  selectors = [null]")]
    [InlineData("paths = [foo]\n  selectors = { 0 = null }")]
    [InlineData("paths = [foo]\n  selectors = { 0 = bar }")]
    public void Load_RejectsOriginNonNullSelectorEntries(string entries)
    {
        using var fixture = new Fixture();
        File.WriteAllText(
            Path.Combine(fixture.Root, "seiko.conf"),
            $$"""
            schemaVersion = {{SeikoConfig.CurrentSchemaVersion}}
            sources = [{ id = "x", index = "x" }]
            sei = [{ name = "foo" }]
            origin = [{
              name = "foo"
              {{entries}}
            }]
            """
        );

        var error = Assert.Throws<SeikoException>(() => ConfigLoader.Load(fixture.Root));

        Assert.Equal("config", error.Code);
        Assert.Contains("must be an object", error.Message);
    }

    [Theory]
    [InlineData(
        "\"01\" = a\n  1 = b",
        "1 = { rid = win }\n  \"01\" = { rid = linux }"
    )]
    [InlineData(
        "1 = b\n  \"01\" = a",
        "\"01\" = { rid = linux }\n  1 = { rid = win }"
    )]
    [InlineData(
        "\"x::2\" = b\n  \"x:2\" = a",
        "\"x:2\" = { rid = linux }\n  \"x::2\" = { rid = win }"
    )]
    [InlineData(
        "\"x:\" = b\n  x = a",
        "x = { rid = linux }\n  \"x:\" = { rid = win }"
    )]
    [InlineData(
        "\"0\" = b\n  \"-1\" = a",
        "\"-1\" = { rid = linux }\n  \"0\" = { rid = win }"
    )]
    [InlineData(
        "\"1a\" = b\n  \"10\" = a",
        "\"10\" = { rid = linux }\n  \"1a\" = { rid = win }"
    )]
    public void Load_PairsOriginEquivalentSortKeysByKeyIdentity(
        string paths,
        string selectors
    )
    {
        using var fixture = new Fixture();
        File.WriteAllText(
            Path.Combine(fixture.Root, "seiko.conf"),
            $$"""
            schemaVersion = {{SeikoConfig.CurrentSchemaVersion}}
            sources = [{ id = "x", index = "x" }]
            sei = [{ name = "foo" }]
            origin = [{
              name = "foo"
              paths = {
                {{paths}}
              }
              selectors = {
                {{selectors}}
              }
            }]
            """
        );

        var origin = Assert.Single(ConfigLoader.Load(fixture.Root).Origin);

        Assert.Equal(["a", "b"], origin.Paths);
        Assert.Equal(
            ["linux", "win"],
            origin.Selectors.Select(item => item.Rid ?? "").ToArray()
        );
    }

    [Theory]
    [InlineData("rid = [win]")]
    [InlineData("rid = { value = win }")]
    [InlineData("rid = null")]
    public void Load_RejectsNonScalarOriginSelectorRid(string rid)
    {
        using var fixture = new Fixture();
        File.WriteAllText(
            Path.Combine(fixture.Root, "seiko.conf"),
            $$"""
            schemaVersion = {{SeikoConfig.CurrentSchemaVersion}}
            sources = [{ id = "x", index = "x" }]
            sei = [{ name = "foo" }]
            origin = [{
              name = "foo"
              paths = [a]
              selectors = [{ {{rid}} }]
            }]
            """
        );

        var error = Assert.Throws<SeikoException>(() => ConfigLoader.Load(fixture.Root));

        Assert.Equal("config", error.Code);
        Assert.Contains("rid must be a scalar", error.Message);
    }

    [Theory]
    [InlineData("bad", "prerequisites must be an array or object")]
    [InlineData("null", "prerequisites must be an array or object")]
    [InlineData("[bad]", "prerequisite '0' must be an object")]
    [InlineData("{ 0 = bad }", "prerequisite '0' must be an object")]
    public void Load_RejectsInvalidOriginPrerequisites(string prerequisites, string expected)
    {
        using var fixture = new Fixture();
        File.WriteAllText(
            Path.Combine(fixture.Root, "seiko.conf"),
            $$"""
            schemaVersion = {{SeikoConfig.CurrentSchemaVersion}}
            sources = [{ id = "x", index = "x" }]
            sei = [{ name = "foo" }]
            origin = [{
              name = "foo"
              paths = [a]
              selectors = [{ rid = win, prerequisites = {{prerequisites}} }]
            }]
            """
        );

        var error = Assert.Throws<SeikoException>(() => ConfigLoader.Load(fixture.Root));

        Assert.Equal("config", error.Code);
        Assert.Contains(expected, error.Message);
    }

    [Fact]
    public void Load_RejectsOriginPrerequisiteWithoutName()
    {
        using var fixture = new Fixture();
        File.WriteAllText(
            Path.Combine(fixture.Root, "seiko.conf"),
            $$"""
            schemaVersion = {{SeikoConfig.CurrentSchemaVersion}}
            sources = [{ id = "x", index = "x" }]
            sei = [{ name = "foo" }]
            origin = [{
              name = "foo"
              paths = ["foo.sei"]
              selectors = [{ rid = win, prerequisites = [{}] }]
            }]
            """
        );

        var error = Assert.Throws<SeikoException>(() => ConfigLoader.Load(fixture.Root));

        Assert.Equal("config", error.Code);
        Assert.Contains("needs a name", error.Message);
    }

    [Fact]
    public void Load_PairsOriginObjectPathsAndArraySelectorsByKey()
    {
        using var fixture = new Fixture();
        File.WriteAllText(
            Path.Combine(fixture.Root, "seiko.conf"),
            $$"""
            schemaVersion = {{SeikoConfig.CurrentSchemaVersion}}
            sources = [{ id = "x", index = "x" }]
            sei = [{ name = "foo" }]
            origin = [{
              name = "foo"
              paths = {
                1 = b
                0 = a
              }
              selectors = [
                { rid = win }
                { rid = linux }
              ]
            }]
            """
        );

        var origin = Assert.Single(ConfigLoader.Load(fixture.Root).Origin);

        Assert.Equal(["a", "b"], origin.Paths);
        Assert.Equal(
            ["win", "linux"],
            origin.Selectors.Select(item => item.Rid ?? "").ToArray()
        );
    }

    [Theory]
    [InlineData("[1.2]")]
    [InlineData("{a = 2}")]
    [InlineData("null")]
    [InlineData("1.2, version = null")]
    public void Load_RejectsNonScalarVersion(string declared)
    {
        using var fixture = new Fixture();
        File.WriteAllText(
            Path.Combine(fixture.Root, "seiko.conf"),
            $$"""
            schemaVersion = {{SeikoConfig.CurrentSchemaVersion}}
            sources = [{ id = "x", index = "x" }]
            sei = [{ name = "foo", version = {{declared}} }]
            """
        );

        var error = Assert.Throws<SeikoException>(() => ConfigLoader.Load(fixture.Root));

        Assert.Equal("config", error.Code);
        Assert.Contains("version must be a scalar", error.Message);
    }

    [Theory]
    [InlineData("[1.2]")]
    [InlineData("{a = 2}")]
    [InlineData("null")]
    public void Load_RejectsNonScalarPrerequisiteVersion(string declared)
    {
        using var fixture = new Fixture();
        File.WriteAllText(
            Path.Combine(fixture.Root, "seiko.conf"),
            $$"""
            schemaVersion = {{SeikoConfig.CurrentSchemaVersion}}
            sources = [{ id = "x", index = "x" }]
            sei = [{ name = "foo" }]
            origin = [{
              name = "foo"
              paths = ["foo.sei"]
              selectors = [{ rid = win, prerequisites = [{ name = bar, version = {{declared}} }] }]
            }]
            """
        );

        var error = Assert.Throws<SeikoException>(() => ConfigLoader.Load(fixture.Root));

        Assert.Equal("config", error.Code);
        Assert.Contains("version must be a scalar", error.Message);
    }

    [Fact]
    public void CompareKeys_MatchesConfigurationViewOrderingEdges()
    {
        Assert.True(HoconConfig.CompareKeys("x", "x:1") < 0);
        Assert.True(HoconConfig.CompareKeys("x", "x:a") < 0);
        Assert.Equal(0, HoconConfig.CompareKeys("1", "01"));
        Assert.Equal(0, HoconConfig.CompareKeys("x::2", "x:2"));
        Assert.Equal(0, HoconConfig.CompareKeys("x:", "x"));
        Assert.True(HoconConfig.CompareKeys("0", "-1") > 0);
    }

    [Fact]
    public void Load_OrdersHierarchicalSourceKeysLikeConfigurationView()
    {
        using var fixture = new Fixture();
        File.WriteAllText(
            Path.Combine(fixture.Root, "seiko.conf"),
            $$"""
            schemaVersion = {{SeikoConfig.CurrentSchemaVersion}}
            sources = {
              "x:a" = { id = "kxa", index = "x" }
              "x:1" = { id = "kx1", index = "x" }
              "x" = { id = "kx", index = "x" }
            }
            sei = []
            """
        );

        var sources = ConfigLoader.Load(fixture.Root).Sources;

        Assert.Equal(["kx", "kx1", "kxa"], sources.Select(source => source.Id).ToArray());
    }

    [Fact]
    public void Load_RejectsDuplicateSourceIds()
    {
        using var fixture = new Fixture();
        File.WriteAllText(
            Path.Combine(fixture.Root, "seiko.conf"),
            $$"""
            schemaVersion = {{SeikoConfig.CurrentSchemaVersion}}
            sources = [
              { id = "same", index = "https://example.invalid/a/index.json" },
              { id = "same", index = "https://example.invalid/b/index.json" }
            ]
            rid = "win-x64"
            sei = []
            """
        );

        var error = Assert.Throws<SeikoException>(() => ConfigLoader.Load(fixture.Root));

        Assert.Equal("config", error.Code);
        Assert.Contains("duplicate source id", error.Message);
        Assert.Contains("same", error.Message);
    }

    [Fact]
    public void Load_RejectsMissingSchemaVersion()
    {
        using var fixture = new Fixture();
        File.WriteAllText(
            Path.Combine(fixture.Root, "seiko.conf"),
            """
            sources = [
              { id = "local", index = "https://example.invalid/index.json" }
            ]
            sei = []
            """
        );

        var error = Assert.Throws<SeikoException>(() => ConfigLoader.Load(fixture.Root));

        Assert.Equal("config", error.Code);
        Assert.Contains("schemaVersion", error.Message);
    }

    [Fact]
    public void Load_RejectsEmptyComponentsSection()
    {
        using var fixture = new Fixture();
        File.WriteAllText(
            Path.Combine(fixture.Root, "seiko.conf"),
            $$"""
            schemaVersion = {{SeikoConfig.CurrentSchemaVersion}}
            sources = [
              { id = "local", index = "https://example.invalid/index.json" }
            ]
            sei = []
            components = []
            """
        );

        var error = Assert.Throws<SeikoException>(() => ConfigLoader.Load(fixture.Root));

        Assert.Equal("config", error.Code);
        Assert.Contains("components", error.Message);
    }

    [Fact]
    public void Load_RejectsComponentsSection()
    {
        using var fixture = new Fixture();
        File.WriteAllText(
            Path.Combine(fixture.Root, "seiko.conf"),
            $$"""
            schemaVersion = {{SeikoConfig.CurrentSchemaVersion}}
            sources = [
              { id = "local", index = "https://example.invalid/index.json" }
            ]
            sei = []
            components = [
              { name = "hello", version = "*" }
            ]
            """
        );

        var error = Assert.Throws<SeikoException>(() => ConfigLoader.Load(fixture.Root));

        Assert.Equal("config", error.Code);
        Assert.Contains("components", error.Message);
    }
}

using Xunit;

namespace Seiko.Tests;

public sealed class ConfigLoaderTests
{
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

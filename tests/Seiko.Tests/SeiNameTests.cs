using Xunit;

namespace Seiko.Tests;

public sealed class SeiNameTests
{
    [Theory]
    [InlineData("a")]
    [InlineData("A1")]
    [InlineData("1")]
    [InlineData("_")]
    [InlineData("_private")]
    [InlineData("demo.part-2")]
    [InlineData("a.b-c_d")]
    [InlineData("123-abc_def.ghi")]
    public void IsValid_AcceptsRestrictedNuGetStyleNames(string name)
    {
        Assert.True(SeiName.IsValid(name));
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData(" ")]
    [InlineData("pkg name")]
    [InlineData(" pkg")]
    [InlineData("pkg ")]
    [InlineData("@")]
    [InlineData("pkg@part")]
    [InlineData("pkg@1.0.0")]
    [InlineData(".pkg")]
    [InlineData("-pkg")]
    [InlineData("pkg.")]
    [InlineData("pkg..name")]
    [InlineData("pkg--name")]
    [InlineData("包")]
    [InlineData("pkg/name")]
    [InlineData("pkg\\name")]
    [InlineData("pkg:name")]
    [InlineData("pkg+name")]
    public void IsValid_RejectsInvalidNames(string? name)
    {
        Assert.False(SeiName.IsValid(name));
    }

    [Fact]
    public void IsValid_EnforcesMaximumLength()
    {
        Assert.True(SeiName.IsValid(new string('a', 100)));
        Assert.False(SeiName.IsValid(new string('a', 101)));
    }
}

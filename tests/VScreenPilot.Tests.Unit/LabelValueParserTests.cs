using VScreenPilot.Session;
using Xunit;

namespace VScreenPilot.Tests;

public sealed class LabelValueParserTests
{
    [Theory]
    [InlineData("宽度\t688", "宽度", "688")]
    [InlineData("宽度 = 688", "宽度", "688")]
    [InlineData("宽度: 688", "宽度", "688")]
    [InlineData("宽度    688", "宽度", "688")]
    public void ParsesCommonSeparators(string raw, string name, string value)
    {
        LabelValueParseResult result = LabelValueParser.Parse(raw);

        Assert.Equal(name, result.Name);
        Assert.Equal(value, result.Value);
        Assert.Null(result.Error);
    }

    [Fact]
    public void KeepsRawOnParseFailure()
    {
        LabelValueParseResult result = LabelValueParser.Parse("只有标签");

        Assert.Equal("只有标签", result.Name);
        Assert.Null(result.Value);
        Assert.Equal("no_separator", result.Error);
    }

    [Fact]
    public void EmptyInputIsReported()
    {
        LabelValueParseResult result = LabelValueParser.Parse("  ");

        Assert.Null(result.Name);
        Assert.Null(result.Value);
        Assert.Equal("empty", result.Error);
    }
}

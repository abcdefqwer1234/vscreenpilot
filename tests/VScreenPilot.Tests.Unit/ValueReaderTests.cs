using VScreenPilot.Session;
using Xunit;

namespace VScreenPilot.Tests;

public sealed class ValueReaderTests
{
    [Fact]
    public void LabelOnlyIsNotReadable()
    {
        var value = new ValueReadResult(
            null, null, "label", "name", null, ["uia-legacy"],
            Kind: ValueKind.Label, Label: "宽度");

        Assert.False(value.Readable);
        Assert.Equal("宽度", value.Label);
    }

    [Fact]
    public void ValueAndTextAreReadable()
    {
        var value = new ValueReadResult(
            "688", null, "uia-legacy", "LegacyIAccessible", null, ["uia-legacy"],
            Kind: ValueKind.Value);

        Assert.True(value.Readable);
        Assert.Equal("688", value.Value);
    }
}

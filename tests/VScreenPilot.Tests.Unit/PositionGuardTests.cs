using VScreenPilot.Errors;
using VScreenPilot.Session;
using Xunit;

namespace VScreenPilot.Tests;

public sealed class PositionGuardTests
{
    [Theory]
    [InlineData(true, 0, 1000, true)]
    [InlineData(false, 0, 1000, false)]
    [InlineData(true, 1001, 1000, true)]
    [InlineData(true, 1000, 1000, false)]
    [InlineData(true, 999, 1000, false)]
    public void ShouldGuardHonoursFlagAndTtl(bool guard, long until, long now, bool expected)
    {
        Assert.Equal(expected, WindowPositionGuard.ShouldGuard(guard, until, now));
    }

    [Theory]
    [InlineData(null, true, "move")]
    [InlineData(null, false, "none")]
    [InlineData("move", false, "move")]
    [InlineData("restore", true, "restore")]
    [InlineData("none", true, "none")]
    [InlineData("RESTORE", true, "restore")]
    public void NormalizeDisplayModeSupportsLegacyMoveFlag(
        string? mode, bool move, string expected)
    {
        Assert.Equal(expected, ElementOperations.NormalizeDisplayMode(mode, move));
    }

    [Fact]
    public void NormalizeDisplayModeRejectsUnknownValue()
    {
        ToolException exception = Assert.Throws<ToolException>(
            () => ElementOperations.NormalizeDisplayMode("clamp", true));

        Assert.Equal("E_INVALID_ARG", exception.Code);
    }
}

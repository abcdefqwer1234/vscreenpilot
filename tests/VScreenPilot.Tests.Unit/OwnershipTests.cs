using VScreenPilot.Errors;
using VScreenPilot.Session;
using Xunit;

namespace VScreenPilot.Tests;

public sealed class OwnershipTests
{
    [Theory]
    [InlineData(null, false, "session", "managed")]
    [InlineData(null, true, "session", "attached")]
    [InlineData(null, false, "detached", "detached")]
    [InlineData("ephemeral", false, "session", "ephemeral")]
    [InlineData("attached", false, "detached", "attached")]
    [InlineData("managed", true, "session", "managed")]
    public void ResolveOwnershipUsesExplicitValueThenDefaults(
        string? ownership, bool attachOnly, string lifecycle, string expected)
    {
        Assert.Equal(
            expected,
            AppLaunchOps.ResolveOwnership(ownership, attachOnly, lifecycle));
    }

    [Fact]
    public void ResolveOwnershipRejectsUnknownValue()
    {
        ToolException exception = Assert.Throws<ToolException>(
            () => AppLaunchOps.ResolveOwnership("shared", false, "session"));

        Assert.Equal("E_INVALID_ARG", exception.Code);
    }

    [Theory]
    [InlineData(true, "managed", true)]
    [InlineData(false, "ephemeral", true)]
    [InlineData(false, "managed", false)]
    [InlineData(false, "attached", false)]
    public void EffectiveOwnedUsesStartedOrEphemeral(
        bool started, string ownership, bool expected)
    {
        Assert.Equal(expected, AppLaunchFlowOps.EffectiveOwned(started, ownership));
    }

    [Theory]
    [InlineData(null, "managed", "never")]
    [InlineData(null, "attached", "never")]
    [InlineData(null, "detached", "never")]
    [InlineData(null, "ephemeral", "on_disconnect")]
    [InlineData("on_release", "ephemeral", "on_release")]
    [InlineData("on_daemon_exit", "managed", "on_daemon_exit")]
    public void ResolveClosePolicyDefaultFollowsOwnership(
        string? closePolicy, string ownership, string expected)
    {
        Assert.Equal(expected, AppLaunchOps.ResolveClosePolicy(closePolicy, ownership));
    }

    [Fact]
    public void ResolveClosePolicyRejectsUnknownValue()
    {
        ToolException exception = Assert.Throws<ToolException>(
            () => AppLaunchOps.ResolveClosePolicy("always", "managed"));

        Assert.Equal("E_INVALID_ARG", exception.Code);
    }
}

using VScreenPilot.Errors;
using VScreenPilot.Session;
using Xunit;

namespace VScreenPilot.Tests;

public sealed class OwnershipTests
{
    [Theory]
    [InlineData(null, false, "session", false, "ephemeral")]
    [InlineData(null, true, "session", false, "attached")]
    [InlineData(null, false, "detached", false, "detached")]
    [InlineData(null, false, "session", true, "attached")]
    [InlineData("ephemeral", false, "session", false, "ephemeral")]
    [InlineData("attached", false, "detached", false, "attached")]
    [InlineData("managed", true, "session", false, "managed")]
    public void ResolveOwnershipUsesExplicitValueThenDefaults(
        string? ownership, bool attachOnly, string lifecycle, bool attachByTarget, string expected)
    {
        Assert.Equal(
            expected,
            AppLaunchOps.ResolveOwnership(ownership, attachOnly, lifecycle, attachByTarget));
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
    [InlineData(null, null, "managed", "never")]
    [InlineData(null, null, "attached", "never")]
    [InlineData(null, null, "detached", "never")]
    [InlineData(null, null, "ephemeral", "on_vsp_exit")]
    [InlineData(null, true, "ephemeral", "on_release")]
    [InlineData(null, false, "ephemeral", "never")]
    [InlineData("on_release", null, "ephemeral", "on_release")]
    [InlineData("on_daemon_exit", null, "managed", "on_daemon_exit")]
    public void ResolveClosePolicyDefaultFollowsOwnership(
        string? closePolicy, bool? closeOnRelease, string ownership, string expected)
    {
        Assert.Equal(
            expected,
            AppLaunchOps.ResolveClosePolicy(closePolicy, closeOnRelease, ownership));
    }

    [Fact]
    public void ResolveClosePolicyRejectsUnknownValue()
    {
        ToolException exception = Assert.Throws<ToolException>(
            () => AppLaunchOps.ResolveClosePolicy("always", null, "managed"));

        Assert.Equal("E_INVALID_ARG", exception.Code);
    }

    [Fact]
    public void CleanupDefaultsGiveNewInstanceEphemeralAndOnVspExit()
    {
        var state = new LaunchState();
        AppLaunchOps.ApplyCleanupDefaults(state, vspOwned: true);

        Assert.Equal("ephemeral", state.Ownership);
        Assert.Equal("on_vsp_exit", state.ClosePolicy);
        Assert.True(state.CloseOnRelease);
    }

    [Fact]
    public void CleanupDefaultsKeepReusedWindowAttachedAndNever()
    {
        var state = new LaunchState();
        AppLaunchOps.ApplyCleanupDefaults(state, vspOwned: false);

        Assert.Equal("attached", state.Ownership);
        Assert.Equal("never", state.ClosePolicy);
        Assert.False(state.CloseOnRelease);
    }

    [Fact]
    public void CleanupDefaultsKeepDetachedAndAttachOnlyNever()
    {
        var detached = new LaunchState { Detached = true };
        AppLaunchOps.ApplyCleanupDefaults(detached, vspOwned: true);

        Assert.Equal("detached", detached.Ownership);
        Assert.Equal("never", detached.ClosePolicy);
        Assert.False(detached.CloseOnRelease);

        var attachOnly = new LaunchState { AttachOnly = true };
        AppLaunchOps.ApplyCleanupDefaults(attachOnly, vspOwned: true);

        Assert.Equal("attached", attachOnly.Ownership);
        Assert.Equal("never", attachOnly.ClosePolicy);
    }

    [Fact]
    public void CleanupDefaultsRespectExplicitPolicyAndCloseOnRelease()
    {
        var state = new LaunchState
        {
            ClosePolicyExplicit = true,
            RequestedCloseOnRelease = true,
        };
        state.ClosePolicy = "on_release";

        AppLaunchOps.ApplyCleanupDefaults(state, vspOwned: true);

        Assert.Equal("on_release", state.ClosePolicy);
        Assert.True(state.CloseOnRelease);

        var legacy = new LaunchState { RequestedCloseOnRelease = false };
        AppLaunchOps.ApplyCleanupDefaults(legacy, vspOwned: true);
        Assert.Equal("never", legacy.ClosePolicy);
        Assert.False(legacy.CloseOnRelease);
    }
}

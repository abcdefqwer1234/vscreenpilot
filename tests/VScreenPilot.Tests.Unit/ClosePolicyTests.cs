using VScreenPilot.Session;
using Xunit;

namespace VScreenPilot.Tests;

public sealed class ClosePolicyTests
{
    [Theory]
    [InlineData("never", "release", false)]
    [InlineData("never", "disconnect", false)]
    [InlineData("never", "daemon_exit", false)]
    [InlineData("on_release", "release", true)]
    [InlineData("on_release", "disconnect", false)]
    [InlineData("on_release", "daemon_exit", false)]
    [InlineData("on_disconnect", "release", false)]
    [InlineData("on_disconnect", "disconnect", true)]
    [InlineData("on_disconnect", "daemon_exit", true)]
    [InlineData("on_daemon_exit", "release", false)]
    [InlineData("on_daemon_exit", "disconnect", false)]
    [InlineData("on_daemon_exit", "daemon_exit", true)]
    [InlineData("on_vsp_exit", "release", true)]
    [InlineData("on_vsp_exit", "disconnect", true)]
    [InlineData("on_vsp_exit", "daemon_exit", true)]
    [InlineData("unknown", "release", false)]
    public void ShouldCloseByPolicyMatchesTrigger(
        string policy, string triggerName, bool expected)
    {
        ReleaseTrigger trigger = triggerName switch
        {
            "release" => ReleaseTrigger.Release,
            "disconnect" => ReleaseTrigger.Disconnect,
            "daemon_exit" => ReleaseTrigger.DaemonExit,
            _ => throw new ArgumentOutOfRangeException(nameof(triggerName)),
        };

        Assert.Equal(expected, EnvironmentReleaser.ShouldCloseByPolicy(policy, trigger));
    }
}

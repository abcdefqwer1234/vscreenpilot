using VScreenPilot.Ipc;
using VScreenPilot.Server.Infrastructure;
using Xunit;

namespace VScreenPilot.Tests;

public sealed class DaemonSupervisorTests
{
    [Theory]
    [InlineData(0, 200)]
    [InlineData(1, 400)]
    [InlineData(2, 800)]
    [InlineData(3, 1600)]
    [InlineData(4, 2000)]
    [InlineData(10, 2000)]
    public void BackoffGrowsAndCapsAtTwoSeconds(int attempt, int expected)
    {
        Assert.Equal(expected, DaemonSupervisor.BackoffDelayMs(attempt));
    }

    [Fact]
    public void DeadPreviousProcessIncrementsCrashCount()
    {
        var previous = new InstanceRegistry.Entry { Pid = 123, CrashCount = 2 };

        Assert.Equal(3, InstanceRegistry.NextCrashCount(previous, previousAlive: false));
    }

    [Fact]
    public void LivePreviousProcessOrMissingEntryDoesNotIncrement()
    {
        var previous = new InstanceRegistry.Entry { Pid = 123, CrashCount = 2 };

        Assert.Equal(0, InstanceRegistry.NextCrashCount(previous, previousAlive: true));
        Assert.Equal(0, InstanceRegistry.NextCrashCount(null, previousAlive: false));
        Assert.Equal(0, InstanceRegistry.NextCrashCount(
            new InstanceRegistry.Entry { Pid = 0, CrashCount = 5 }, previousAlive: false));
    }
}

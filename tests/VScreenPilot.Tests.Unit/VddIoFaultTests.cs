using System.Diagnostics;
using VScreenPilot.Platform.Displays;
using Xunit;

namespace VScreenPilot.Tests;

/// <summary>VddIo 测试缝：注入卡死/超时，验证调用有界且故障位正确。</summary>
public sealed class VddIoFaultTests
{
    private sealed class HangingIo : IVddIo
    {
        private VddDevice? _host;

        public int Calls { get; private set; }

        public int PendingReapers => 0;

        public void Attach(VddDevice host) => _host = host;

        public bool IoControl(
            uint code, ReadOnlySpan<byte> input, bool hasOutput, int timeoutMs, out int output)
        {
            Calls++;
            output = -1;

            // 模拟驱动不返回：只消耗有界预算，然后按超时报错。
            Thread.Sleep(Math.Min(timeoutMs, 50));
            _host?.NoteIoFailure(timeoutMs, 258, timedOut: true, reason: "ioctl_timeout");
            return false;
        }
    }

    [Fact]
    public void InjectedIoTimeoutFailsBoundedAndMarksFaulted()
    {
        var io = new HangingIo();
        using var device = new VddDevice(io);
        var stopwatch = Stopwatch.StartNew();

        int index = device.AddDisplay(100);
        stopwatch.Stop();

        Assert.Equal(-1, index);
        Assert.True(device.IsFaulted);
        Assert.Equal(258, device.LastIoError);
        Assert.True(stopwatch.ElapsedMilliseconds < 1000);
        Assert.True(io.Calls >= 1);
    }

    [Fact]
    public void UpdateAfterFaultDoesNotIssueMoreIo()
    {
        var io = new HangingIo();
        using var device = new VddDevice(io);

        _ = device.AddDisplay(50);
        int calls = io.Calls;

        device.Update();

        Assert.Equal(calls, io.Calls);
    }
}

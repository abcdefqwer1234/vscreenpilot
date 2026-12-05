using System.ComponentModel;
using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Text;
using VScreenPilot.Platform.Interop;

namespace VScreenPilot.Platform.Displays;

/// <summary>VDD IOCTL 的可替换边界；测试可注入卡死/超时实现。</summary>
internal interface IVddIo
{
    int PendingReapers { get; }

    void Attach(VddDevice host);

    bool IoControl(uint code, ReadOnlySpan<byte> input, bool hasOutput, int timeoutMs, out int output);
}

/// <summary>
/// VDD 的 IOCTL 细节。所有等待都必须有界：超时后调用方立即返回，
/// OVERLAPPED 与缓冲区交给后台收尾线程，等驱动真正完成（或句柄关闭）后才释放。
/// </summary>
internal sealed class VddIo : IVddIo
{
    private const int ErrorIoPending = 997;
    private const int ErrorOperationAborted = 995;
    private const int ErrorInvalidHandle = 6;
    private const int ErrorWaitTimeout = 258;
    private const int ErrorIoIncomplete = 996;
    private const int ErrorTimeout = 1460;

    private readonly VddDevice _host;
    private int _pendingReapers;

    public VddIo(VddDevice host) => _host = host;

    /// <summary>尚未完成的后台收尾数量；仅用于诊断/测试。</summary>
    public int PendingReapers => Volatile.Read(ref _pendingReapers);

    public void Attach(VddDevice host)
    {
        // 构造时已经绑定；显式实现只用于满足测试注入口。
    }

    public bool IoControl(uint code, ReadOnlySpan<byte> input, bool hasOutput, int timeoutMs, out int output)
    {
        output = -1;
        int gateTimeout = Math.Clamp(timeoutMs, 50, 30_000) + 100;

        if (!Monitor.TryEnter(_host._ioGate, gateTimeout))
        {
            // 前一个 IOCTL 正在有界等待；这里不能无限排队。
            _host.NoteIoFailure(gateTimeout, ErrorWaitTimeout, timedOut: true, reason: "io_gate_timeout");
            return false;
        }

        try
        {
            return IoControlCore(code, input, hasOutput, Math.Clamp(timeoutMs, 1, 30_000), out output);
        }
        finally
        {
            Monitor.Exit(_host._ioGate);
        }
    }

    private bool IoControlCore(uint code, ReadOnlySpan<byte> input, bool hasOutput, int timeoutMs, out int output)
    {
        output = -1;
        IntPtr handle = _host.CurrentHandle;

        if (handle == IntPtr.Zero || handle == Win32.InvalidHandleValue)
        {
            return false;
        }

        IntPtr inputBuffer = Marshal.AllocHGlobal(32);
        IntPtr outputBuffer = hasOutput ? Marshal.AllocHGlobal(4) : IntPtr.Zero;
        IntPtr overlappedPtr = Marshal.AllocHGlobal(Marshal.SizeOf<Win32.OVERLAPPED>());
        IntPtr hEvent = IntPtr.Zero;
        bool handedOff = false;

        try
        {
            for (int i = 0; i < 32; i++)
            {
                Marshal.WriteByte(inputBuffer, i, 0);
            }

            for (int i = 0; i < input.Length && i < 32; i++)
            {
                Marshal.WriteByte(inputBuffer, i, input[i]);
            }

            if (hasOutput)
            {
                Marshal.WriteInt32(outputBuffer, 0);
            }

            hEvent = Win32.CreateEventW(IntPtr.Zero, false, false, null);

            if (hEvent == IntPtr.Zero)
            {
                return false;
            }

            var overlapped = new Win32.OVERLAPPED { hEvent = hEvent };
            Marshal.StructureToPtr(overlapped, overlappedPtr, false);

            bool issued = Win32.DeviceIoControlPtr(
                handle, code,
                inputBuffer, 32,
                outputBuffer, hasOutput ? 4 : 0,
                IntPtr.Zero, overlappedPtr);

            if (!issued)
            {
                int issueError = Marshal.GetLastWin32Error();

                if (issueError != ErrorIoPending)
                {
                    // 同步失败：IO 已经结束，可以安全释放。
                    _host.NoteIoFailure(0, issueError, timedOut: false, reason: "ioctl_sync_failure");
                    return false;
                }
            }

            var stopwatch = Stopwatch.StartNew();
            bool success = Win32.GetOverlappedResultExPtr(
                handle, overlappedPtr, out _, (uint)timeoutMs, false);
            stopwatch.Stop();

            int lastError = Marshal.GetLastWin32Error();

            if (success)
            {
                if (hasOutput)
                {
                    output = Marshal.ReadInt32(outputBuffer);
                }

                _host.NoteIoSuccess(stopwatch.ElapsedMilliseconds);
                return true;
            }

            bool timedOut = lastError is ErrorWaitTimeout or ErrorIoIncomplete or ErrorTimeout;

            if (!timedOut)
            {
                // 非超时错误表示 IO 已真正完成（只是失败），缓冲区可以释放。
                _host.NoteIoFailure(stopwatch.ElapsedMilliseconds, lastError, timedOut: false, reason: "ioctl_error");
                return false;
            }

            // 超时：先取消，再把 OVERLAPPED/缓冲区交给后台收尾。
            // 绝不能在这里等待 GetOverlappedResult(..., true)，也不能立即释放内存：
            // 驱动可能仍在写这块缓冲区。
            Win32.CancelIoExPtr(handle, overlappedPtr);
            _host.NoteIoFailure(
                stopwatch.ElapsedMilliseconds, lastError, timedOut: true, reason: "ioctl_timeout");
            handedOff = true;
            QueueReaper(handle, overlappedPtr, inputBuffer, outputBuffer, hEvent, hasOutput);
            return false;
        }
        catch (Exception ex) when (
            ex is Win32Exception or DllNotFoundException or EntryPointNotFoundException)
        {
            return false;
        }
        finally
        {
            if (!handedOff)
            {
                if (hEvent != IntPtr.Zero)
                {
                    Win32.CloseHandle(hEvent);
                }

                Marshal.FreeHGlobal(inputBuffer);

                if (outputBuffer != IntPtr.Zero)
                {
                    Marshal.FreeHGlobal(outputBuffer);
                }

                Marshal.FreeHGlobal(overlappedPtr);
            }
        }
    }

    private void QueueReaper(
        IntPtr handle, IntPtr overlappedPtr, IntPtr inputBuffer,
        IntPtr outputBuffer, IntPtr hEvent, bool hasOutput)
    {
        Interlocked.Increment(ref _pendingReapers);

        ThreadPool.QueueUserWorkItem(state =>
        {
            try
            {
                // 后台收尾允许等待：调用方已经返回，这里只负责在驱动完成
                // 或句柄关闭后释放非托管内存。按 5 秒切片，句柄关闭后立即退出。
                while (true)
                {
                    if (Win32.GetOverlappedResultExPtr(handle, overlappedPtr, out _, 5_000, false))
                    {
                        break;
                    }

                    int error = Marshal.GetLastWin32Error();

                    if (error is ErrorOperationAborted or ErrorInvalidHandle or 1168 /* ERROR_NOT_FOUND */)
                    {
                        break;
                    }

                    if (_host.IsDisposed)
                    {
                        break;
                    }
                }
            }
            catch (Exception)
            {
                // 收尾失败不能影响进程；最多泄漏一块非托管缓冲区，进程退出时由 OS 回收。
            }
            finally
            {
                if (hEvent != IntPtr.Zero)
                {
                    Win32.CloseHandle(hEvent);
                }

                Marshal.FreeHGlobal(inputBuffer);

                if (outputBuffer != IntPtr.Zero)
                {
                    Marshal.FreeHGlobal(outputBuffer);
                }

                Marshal.FreeHGlobal(overlappedPtr);
                Interlocked.Decrement(ref _pendingReapers);
            }
        });
    }

    internal static bool MatchesHardwareId(IntPtr deviceInfoSet, ref Win32.SP_DEVINFO_DATA devInfo)
    {
        var buffer = new byte[1024];
        if (!Win32.SetupDiGetDeviceRegistryPropertyW(
                deviceInfoSet, ref devInfo, Win32.SpdrpHardwareId, out _,
                buffer, (uint)buffer.Length, out uint required) || required == 0)
        {
            return false;
        }

        int length = (int)Math.Min(required, (uint)buffer.Length);
        string value = Encoding.Unicode.GetString(buffer, 0, length);
        foreach (string part in value.Split('\0'))
        {
            if (part.Trim().Equals(VddDevice.HardwareId, StringComparison.OrdinalIgnoreCase))
            {
                return true;
            }
        }

        return false;
    }
}

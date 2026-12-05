using System.ComponentModel;
using System.Runtime.InteropServices;
using System.Text;
using VScreenPilot.Platform.Interop;

namespace VScreenPilot.Platform.Displays;

public enum VddDeviceStatus
{
    Ok = 0,
    Inaccessible = 1,
    Unknown = 2,
    UnknownProblem = 3,
    Disabled = 4,
    DriverError = 5,
    RestartRequired = 6,
    DisabledService = 7,
    NotInstalled = 8,
    FailedStart = 9,
}

/// <summary>VDD 的 PnP 事实；doctor/错误 details 共用。</summary>
public sealed record VddStatusDetail(
    VddDeviceStatus Status,
    uint ProblemCode,
    bool DevicePresent,
    bool InterfacePresent)
{
    public bool IsOk => Status == VddDeviceStatus.Ok;
}

/// <summary>
/// Parsec VDD 的设备句柄与 IOCTL。一个进程内应只创建一个实例，
/// 并在整个会话期间维持 100ms 心跳，否则驱动会在约 1 秒后自动拔掉所有虚拟屏。
/// </summary>
public sealed class VddDevice : IDisposable
{
    public static readonly Guid AdapterInterfaceGuid = new("00b41627-04c4-429e-a26e-0265cf50c8fa");
    public static readonly Guid DisplayClassGuid = new("4d36e968-e325-11ce-bfc1-08002be10318");
    public const string HardwareId = @"Root\Parsec\VDA";
    public const string DisplayId = "PSCCDD0";
    public const string DisplayFriendlyName = "ParsecVDA";

    private const uint IoctlAdd = 0x0022E004;
    private const uint IoctlRemove = 0x0022A008;
    private const uint IoctlUpdate = 0x0022A00C;
    private const uint IoctlVersion = 0x0022E010;

    internal readonly object _gate = new();
    internal readonly object _ioGate = new();
    internal IntPtr _handle = IntPtr.Zero;
    private Thread? _keepAliveThread;
    private volatile bool _keepAliveRunning;
    private long _pingCount;
    private int _consecutiveUpdateFailures;
    private int _faulted;
    private int _disposed;
    private long _lastSuccessTicks;
    private long _lastFailureTicks;
    private string _faultReason = string.Empty;
    private int _lastIoMs;
    private int _lastIoError;
    private int _cachedVersion = -1;
    internal readonly IVddIo Io;

    public VddDevice() => Io = new VddIo(this);

    internal VddDevice(IVddIo io)
    {
        Io = io;
        io.Attach(this);
    }

    internal IntPtr CurrentHandle
    {
        get
        {
            lock (_gate)
            {
                return _handle;
            }
        }
    }

    public bool IsDisposed => Volatile.Read(ref _disposed) != 0;

    /// <summary>IOCTL 超时或驱动异常后置位；成功重开/恢复后清除。</summary>
    public bool IsFaulted => Volatile.Read(ref _faulted) != 0;

    public string FaultReason => Volatile.Read(ref _faultReason);

    public int LastIoMs => Volatile.Read(ref _lastIoMs);

    public int LastIoError => Volatile.Read(ref _lastIoError);

    /// <summary>最后一次 IOCTL 成功的 Environment.TickCount64；watchdog 用它判断心跳是否饥饿。</summary>
    public long LastSuccessTicks => Interlocked.Read(ref _lastSuccessTicks);

    public int CachedVersion => Volatile.Read(ref _cachedVersion);

    public bool IsOpen
    {
        get
        {
            lock (_gate)
            {
                return _handle != IntPtr.Zero && _handle != Win32.InvalidHandleValue;
            }
        }
    }

    public long PingCount => Interlocked.Read(ref _pingCount);

    /// <summary>最近一次 IOCTL 失败的 Win32 错误码，仅用于诊断。</summary>
    public int LastError { get; internal set; }

    /// <summary>打开设备接口。返回 false 时 err 为 Win32 错误码（5 = 拒绝访问）。</summary>
    public bool TryOpen(out int error)
    {
        error = 0;
        lock (_gate)
        {
            if (IsOpen)
            {
                return true;
            }

            Guid adapterGuid = AdapterInterfaceGuid;
            IntPtr deviceInfoSet = Win32.SetupDiGetClassDevsW(
                ref adapterGuid, null, IntPtr.Zero,
                Win32.DigcfPresent | Win32.DigcfDeviceInterface);

            if (deviceInfoSet == Win32.InvalidHandleValue)
            {
                error = Marshal.GetLastWin32Error();
                return false;
            }

            try
            {
                if (TryOpenFromSet(deviceInfoSet, ref adapterGuid, ref error))
                {
                    return true;
                }
            }
            finally
            {
                Win32.SetupDiDestroyDeviceInfoList(deviceInfoSet);
            }

            if (error == 0)
            {
                // 枚举不到接口时不能返回 0：调用方无法区分“接口不存在”“权限拒绝”“设备 43”。
                error = 1168; // ERROR_NOT_FOUND
            }

            return false;
        }
    }

    private bool TryOpenFromSet(IntPtr deviceInfoSet, ref Guid adapterGuid, ref int error)
    {
        var interfaceData = new Win32.SP_DEVICE_INTERFACE_DATA
        {
            cbSize = Marshal.SizeOf<Win32.SP_DEVICE_INTERFACE_DATA>(),
        };

        for (uint index = 0;
             Win32.SetupDiEnumDeviceInterfaces(deviceInfoSet, IntPtr.Zero,
                 ref adapterGuid, index, ref interfaceData);
             index++)
        {
            if (TryOpenInterface(deviceInfoSet, ref interfaceData, ref error))
            {
                return true;
            }
        }

        return false;
    }

    private bool TryOpenInterface(
        IntPtr deviceInfoSet, ref Win32.SP_DEVICE_INTERFACE_DATA interfaceData, ref int error)
    {
        if (!Win32.SetupDiGetDeviceInterfaceDetailW(
                deviceInfoSet, ref interfaceData, IntPtr.Zero, 0,
                out uint requiredSize, IntPtr.Zero))
        {
            // 首次调用按约定返回 false + ERROR_INSUFFICIENT_BUFFER，
            // requiredSize 有效时继续。
            error = Marshal.GetLastWin32Error();
            if (requiredSize == 0)
            {
                return false;
            }
        }

        IntPtr detail = Marshal.AllocHGlobal((int)requiredSize);
        try
        {
            // x64 固定为 8；DevicePath 仍从偏移 4 开始。
            Marshal.WriteInt32(detail, IntPtr.Size == 8 ? 8 : 6);

            if (!Win32.SetupDiGetDeviceInterfaceDetailW(
                    deviceInfoSet, ref interfaceData, detail, requiredSize,
                    out _, IntPtr.Zero))
            {
                error = Marshal.GetLastWin32Error();
                return false;
            }

            string? path = Marshal.PtrToStringUni(IntPtr.Add(detail, 4));
            return !string.IsNullOrWhiteSpace(path) && TryOpenPath(path, ref error);
        }
        finally
        {
            Marshal.FreeHGlobal(detail);
        }
    }

    private bool TryOpenPath(string path, ref int error)
    {
        IntPtr handle = Win32.CreateFileW(
            path,
            Win32.GenericRead | Win32.GenericWrite,
            Win32.FileShareRead | Win32.FileShareWrite,
            IntPtr.Zero,
            Win32.OpenExisting,
            Win32.FileAttributeNormal | Win32.FileFlagOverlapped |
            Win32.FileFlagNoBuffering | Win32.FileFlagWriteThrough,
            IntPtr.Zero);

        if (handle == IntPtr.Zero || handle == Win32.InvalidHandleValue)
        {
            error = Marshal.GetLastWin32Error();
            return false;
        }

        _handle = handle;
        Interlocked.Exchange(ref _consecutiveUpdateFailures, 0);
        Interlocked.Exchange(ref _faulted, 0);
        Interlocked.Exchange(ref _disposed, 0);
        _faultReason = string.Empty;
        Volatile.Write(ref _cachedVersion, -1);
        error = 0;
        return true;
    }

    public static VddDeviceStatus QueryStatus() => QueryStatusDetail().Status;

    /// <summary>
    /// 读取 VDD 的 PnP 事实：设备是否存在、问题码、控制接口是否存在。
    /// 不打开控制句柄，也不会触发 IOCTL。
    /// </summary>
    public static VddStatusDetail QueryStatusDetail()
    {
        Guid classGuid = DisplayClassGuid;
        IntPtr deviceInfoSet = Win32.SetupDiGetClassDevsW(
            ref classGuid, null, IntPtr.Zero, Win32.DigcfPresent);

        bool devicePresent = false;
        uint problemCode = 0;
        VddDeviceStatus status = VddDeviceStatus.NotInstalled;

        if (deviceInfoSet != Win32.InvalidHandleValue)
        {
            try
            {
                var devInfo = new Win32.SP_DEVINFO_DATA
                {
                    cbSize = Marshal.SizeOf<Win32.SP_DEVINFO_DATA>(),
                };

                for (uint index = 0; Win32.SetupDiEnumDeviceInfo(deviceInfoSet, index, ref devInfo); index++)
                {
                    if (!VddIo.MatchesHardwareId(deviceInfoSet, ref devInfo))
                    {
                        continue;
                    }

                    devicePresent = true;

                    if (Win32.CM_Get_DevNode_Status(out uint devStatus, out uint problem, devInfo.DevInst, 0) != 0)
                    {
                        status = VddDeviceStatus.NotInstalled;
                        break;
                    }

                    if ((devStatus & (Win32.DnDriverLoaded | Win32.DnStarted)) ==
                        (Win32.DnDriverLoaded | Win32.DnStarted))
                    {
                        status = VddDeviceStatus.Ok;
                        break;
                    }

                    if ((devStatus & Win32.DnHasProblem) == 0)
                    {
                        status = VddDeviceStatus.Unknown;
                        break;
                    }

                    problemCode = problem;
                    status = problem switch
                    {
                        Win32.CmProbNeedRestart => VddDeviceStatus.RestartRequired,
                        Win32.CmProbDisabled or Win32.CmProbHardwareDisabled => VddDeviceStatus.Disabled,
                        Win32.CmProbDisabledService => VddDeviceStatus.DisabledService,
                        Win32.CmProbFailedStart => VddDeviceStatus.FailedStart,
                        Win32.CmProbFailedPostStart => VddDeviceStatus.DriverError,
                        _ => VddDeviceStatus.UnknownProblem,
                    };
                    break;
                }
            }
            finally
            {
                Win32.SetupDiDestroyDeviceInfoList(deviceInfoSet);
            }
        }

        return new VddStatusDetail(status, problemCode, devicePresent, ProbeInterfacePresent());
    }

    /// <summary>枚举控制接口是否存在；区分“设备在但接口没起来”和“设备 43”。</summary>
    public static bool ProbeInterfacePresent()
    {
        Guid adapterGuid = AdapterInterfaceGuid;
        IntPtr deviceInfoSet = Win32.SetupDiGetClassDevsW(
            ref adapterGuid, null, IntPtr.Zero,
            Win32.DigcfPresent | Win32.DigcfDeviceInterface);

        if (deviceInfoSet == Win32.InvalidHandleValue)
        {
            return false;
        }

        try
        {
            var interfaceData = new Win32.SP_DEVICE_INTERFACE_DATA
            {
                cbSize = Marshal.SizeOf<Win32.SP_DEVICE_INTERFACE_DATA>(),
            };

            return Win32.SetupDiEnumDeviceInterfaces(
                deviceInfoSet, IntPtr.Zero, ref adapterGuid, 0, ref interfaceData);
        }
        finally
        {
            Win32.SetupDiDestroyDeviceInfoList(deviceInfoSet);
        }
    }

    internal void NoteIoSuccess(long elapsedMs)
    {
        Volatile.Write(ref _lastIoMs, (int)Math.Min(int.MaxValue, Math.Max(0, elapsedMs)));
        Volatile.Write(ref _lastIoError, 0);
        Interlocked.Exchange(ref _lastSuccessTicks, Environment.TickCount64);
        Interlocked.Exchange(ref _consecutiveUpdateFailures, 0);

        if (Interlocked.Exchange(ref _faulted, 0) != 0)
        {
            _faultReason = string.Empty;
        }
    }

    internal void NoteIoFailure(long elapsedMs, int error, bool timedOut, string reason)
    {
        Volatile.Write(ref _lastIoMs, (int)Math.Min(int.MaxValue, Math.Max(0, elapsedMs)));
        Volatile.Write(ref _lastIoError, error);
        Interlocked.Exchange(ref _lastFailureTicks, Environment.TickCount64);
        LastError = error;

        if (timedOut)
        {
            _faultReason = reason;
            Interlocked.Exchange(ref _faulted, 1);
        }
    }

    public int GetVersion()
    {
        bool ok = Io.IoControl(IoctlVersion, ReadOnlySpan<byte>.Empty, hasOutput: true, 1000, out int value);

        if (ok)
        {
            Volatile.Write(ref _cachedVersion, value);
            return value;
        }

        return -1;
    }

    public int AddDisplay(int timeoutMs = 5000)
    {
        if (!Io.IoControl(IoctlAdd, ReadOnlySpan<byte>.Empty, hasOutput: true, timeoutMs, out int index))
        {
            return -1;
        }

        Update();
        return index;
    }

    public bool RemoveDisplay(int index, int timeoutMs = 5000)
    {
        // 驱动 ABI：REMOVE 的输入是 16 位大端 index（见上游 parsec-vdd 的 VddRemoveDisplay）。
        // 若按小端 UINT32 写到 offset 0，index=1 会被驱动读成 0x0100(256)，返回 ERROR_INVALID_PARAMETER；
        // 只有 index=0 恰好正确，多屏/共享驱动场景会摘错屏或摘不掉。
        Span<byte> input = stackalloc byte[2];
        EncodeRemoveIndex(index, input);

        if (!Io.IoControl(IoctlRemove, input, hasOutput: false, timeoutMs, out _))
        {
            return false;
        }

        Update();
        return true;
    }

    /// <summary>把 index 编码成驱动要求的 16 位大端序；抽出来便于单测。</summary>
    internal static void EncodeRemoveIndex(int index, Span<byte> destination)
    {
        destination.Clear();
        destination[0] = (byte)((index >> 8) & 0xFF);
        destination[1] = (byte)(index & 0xFF);
    }

    /// <summary>心跳。必须约每 100ms 调用一次。</summary>
    public void Update()
    {
        if (IsFaulted)
        {
            // 驱动已经判定故障：不要继续发起 IOCTL，否则每次超时都会新增一个后台收尾线程。
            return;
        }

        bool ok = Io.IoControl(IoctlUpdate, ReadOnlySpan<byte>.Empty, hasOutput: false, 200, out _);

        if (ok)
        {
            Interlocked.Exchange(ref _consecutiveUpdateFailures, 0);
        }
        else
        {
            Interlocked.Increment(ref _consecutiveUpdateFailures);
        }
    }

    /// <summary>心跳连续失败次数；用于让会话层决定是否重新打开设备。</summary>
    public int ConsecutiveUpdateFailures => Volatile.Read(ref _consecutiveUpdateFailures);

    /// <summary>距离最后一次成功 IOCTL 的毫秒数；watchdog 用它判断心跳是否饥饿。</summary>
    public long HeartbeatAgeMs
    {
        get
        {
            if (!IsOpen)
            {
                return 0;
            }

            long last = LastSuccessTicks;
            return last <= 0 ? long.MaxValue : Math.Max(0, Environment.TickCount64 - last);
        }
    }

    /// <summary>
    /// 驱动异常或心跳超过 2 秒没有成功时建议重开句柄。
    /// 不再依赖“连续 20 次失败”：IOCTL 卡住时失败计数根本不会增加。
    /// </summary>
    public bool NeedsReopen =>
        IsFaulted || ConsecutiveUpdateFailures >= 20 || (IsOpen && HeartbeatAgeMs >= 2_000);

    public void StartKeepAlive()
    {
        if (_keepAliveRunning)
        {
            return;
        }

        _keepAliveRunning = true;
        _keepAliveThread = new Thread(() =>
        {
            while (_keepAliveRunning)
            {
                if (IsOpen && !IsFaulted)
                {
                    Update();
                    Interlocked.Increment(ref _pingCount);
                }

                Thread.Sleep(IsFaulted ? 500 : 100);
            }
        })
        {
            IsBackground = true,
            Name = "VddKeepAlive",
        };
        _keepAliveThread.Start();
    }

    public void StopKeepAlive()
    {
        _keepAliveRunning = false;
        _keepAliveThread?.Join(1000);
        _keepAliveThread = null;
    }

    public void Dispose()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0)
        {
            return;
        }

        StopKeepAlive();

        // 关闭句柄会让未完成的 IO 以 ERROR_OPERATION_ABORTED 结束；后台收尾线程
        // 会在那之后释放 OVERLAPPED/缓冲区。这里绝不能等 _ioGate：
        // 驱动异常时等待锁会让 stop/退出再次无界阻塞。
        IntPtr handle;

        lock (_gate)
        {
            handle = _handle;
            _handle = IntPtr.Zero;
        }

        if (handle != IntPtr.Zero && handle != Win32.InvalidHandleValue)
        {
            Win32.CloseHandle(handle);
        }

        Interlocked.Exchange(ref _consecutiveUpdateFailures, 0);
    }
}

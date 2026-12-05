using System.Runtime.InteropServices;
using VScreenPilot.Interop;
using VScreenPilot.Platform.Interop;
using VScreenPilot.Platform.Logging;

namespace VScreenPilot.Platform.Displays;

public sealed record DisplayInfo(
    string DeviceName,
    string DeviceString,
    string DeviceId,
    bool Attached,
    bool Primary,
    int X,
    int Y,
    int Width,
    int Height,
    int Frequency,
    uint Dpi)
{
    public bool IsParsec =>
        DeviceString.Contains("Parsec", StringComparison.OrdinalIgnoreCase) ||
        DeviceId.Contains(VddDevice.DisplayId, StringComparison.OrdinalIgnoreCase);

    public override string ToString() =>
        $"{DeviceName} \"{DeviceString}\" {(Attached ? "attached" : "detached")}" +
        $"{(Primary ? " primary" : string.Empty)} {Width}x{Height}@{Frequency} at ({X},{Y}) dpi={Dpi}";
}

public static class DisplayTopology
{
    public static IReadOnlyList<DisplayInfo> List()
    {
        var result = new List<DisplayInfo>();

        for (uint index = 0; ; index++)
        {
            var adapter = NewDisplayDevice();

            if (!Win32.EnumDisplayDevicesW(null, index, ref adapter, 0))
            {
                break;
            }

            if (IsMirroring(adapter))
            {
                continue;
            }

            DisplayInfo? info = DescribeAdapter(adapter);

            if (info is not null)
            {
                result.Add(info);
            }
        }

        return result;
    }

    private static bool IsMirroring(Win32.DISPLAY_DEVICE adapter) =>
        (adapter.StateFlags & Win32.DisplayDeviceMirroringDriver) != 0;

    private static DisplayInfo? DescribeAdapter(Win32.DISPLAY_DEVICE adapter)
    {
        var mode = NewDevMode();
        bool hasMode = Win32.EnumDisplaySettingsW(
            adapter.DeviceName, Win32.EnumCurrentSettings, ref mode);
        bool attached = (adapter.StateFlags & Win32.DisplayDeviceAttachedToDesktop) != 0;
        bool isParsec = IsParsec(adapter);

        // 未激活的 Intel 幻影适配器没有意义；Parsec 适配器即使未激活也要保留，
        // 因为需要拿它的 DeviceName 去 ChangeDisplaySettingsEx 激活。
        if (!hasMode && !attached && !isParsec)
        {
            return null;
        }

        return new DisplayInfo(
            adapter.DeviceName,
            adapter.DeviceString,
            adapter.DeviceID,
            attached,
            (adapter.StateFlags & Win32.DisplayDevicePrimaryDevice) != 0,
            hasMode ? mode.dmPositionX : 0,
            hasMode ? mode.dmPositionY : 0,
            hasMode ? mode.dmPelsWidth : 0,
            hasMode ? mode.dmPelsHeight : 0,
            hasMode ? mode.dmDisplayFrequency : 0,
            hasMode
                ? GetDpi(
                    mode.dmPositionX + mode.dmPelsWidth / 2,
                    mode.dmPositionY + mode.dmPelsHeight / 2)
                : 0);
    }

    private static bool IsParsec(Win32.DISPLAY_DEVICE adapter) =>
        adapter.DeviceString.Contains("Parsec", StringComparison.OrdinalIgnoreCase) ||
        adapter.DeviceID.Contains(VddDevice.DisplayId, StringComparison.OrdinalIgnoreCase);

    public static DisplayInfo? FindParsecDisplay()
    {
        return List().FirstOrDefault(d => d.IsParsec && d.Attached);
    }

    public static DisplayInfo? FindParsecDisplayByDevice(string? deviceName)
    {
        if (string.IsNullOrWhiteSpace(deviceName))
        {
            return null;
        }

        return List().FirstOrDefault(d =>
            d.IsParsec && d.Attached &&
            string.Equals(d.DeviceName, deviceName, StringComparison.OrdinalIgnoreCase));
    }

    public static bool WaitForDisplayGone(string? deviceName, TimeSpan timeout)
    {
        if (string.IsNullOrWhiteSpace(deviceName))
        {
            return true;
        }

        return WaitUntil(() => FindParsecDisplayByDevice(deviceName) is null, timeout);
    }

    public static DisplayInfo? FindParsecAdapter()
    {
        return List().FirstOrDefault(d => d.IsParsec);
    }

    public static bool WaitForParsecAdapter(TimeSpan timeout, out DisplayInfo? display)
    {
        DisplayInfo? found = null;

        // 仅枚举到未激活适配器还不够：新加的显示设备需要先具备模式（或已挂载）才能设模式。
        bool ok = WaitUntil(
            () =>
            {
                found = FindParsecAdapter();
                return found is not null && (found.Attached || found.Width > 0);
            },
            timeout);

        display = found;
        return ok;
    }

    /// <summary>
    /// 是否是可用的屏：已挂载，或至少具备模式。Parsec 驱动会预先枚举一批
    /// detached 适配器（本机 DISPLAY5~20），它们既未挂载也没有模式。
    /// </summary>
    public static bool IsLive(DisplayInfo display) => display.Attached || display.Width > 0;

    /// <summary>当前可用的 Parsec 屏名。ADD 前用它做基线，避免把已有 detached 适配器当成新屏。</summary>
    public static HashSet<string> LiveParsecDevices()
    {
        return List()
            .Where(item => item.IsParsec && IsLive(item))
            .Select(item => item.DeviceName)
            .ToHashSet(StringComparer.OrdinalIgnoreCase);
    }

    /// <summary>
    /// 从拓扑里挑出“本次由不可用变为可用”的 Parsec 屏；不能直接取第一个，否则多个 profile 会配错屏。
    /// 注意不能用“设备名是否出现过”判断：驱动会复用已有 detached 适配器的名字。
    /// </summary>
    public static DisplayInfo? PickNewLiveParsec(
        IEnumerable<DisplayInfo> displays,
        IReadOnlySet<string> existingLiveDevices,
        Func<string, bool>? isOwnedByOther = null)
    {
        return displays.FirstOrDefault(item =>
            item.IsParsec &&
            IsLive(item) &&
            !existingLiveDevices.Contains(item.DeviceName) &&
            !(isOwnedByOther?.Invoke(item.DeviceName) ?? false));
    }

    /// <summary>等待本次新变可用的 Parsec 屏；被其他 live profile 认领的屏会被跳过。</summary>
    public static bool WaitForNewLiveParsecDisplay(
        IReadOnlySet<string> existingLiveDevices,
        TimeSpan timeout,
        out DisplayInfo? display,
        Func<string, bool>? isOwnedByOther = null)
    {
        DisplayInfo? found = null;

        bool ok = WaitUntil(
            () =>
            {
                found = PickNewLiveParsec(List(), existingLiveDevices, isOwnedByOther);
                return found is not null;
            },
            timeout);

        display = found;
        return ok;
    }

    /// <summary>调用 SetDisplayConfig 扩展桌面，激活新挂载的虚拟显示器。</summary>
    public static int ExtendDesktop()
    {
        return Win32.SetDisplayConfig(
            0, IntPtr.Zero, 0, IntPtr.Zero,
            Win32.SdcTopologyExtend | Win32.SdcApply);
    }

    /// <summary>扩展桌面但不让系统优化现有拓扑（尝试避免主屏重排/黑屏）。</summary>
    public static int ExtendDesktopNoOptimization()
    {
        return Win32.SetDisplayConfig(
            0, IntPtr.Zero, 0, IntPtr.Zero,
            Win32.SdcTopologyExtend | Win32.SdcApply |
            Win32.SdcNoOptimization | Win32.SdcAllowChanges);
    }

    public static DisplayInfo? FindPrimary()
    {
        return List().FirstOrDefault(d => d.Primary && d.Attached)
               ?? List().FirstOrDefault(d => d.Attached);
    }

    public static bool WaitForParsecDisplay(TimeSpan timeout, out DisplayInfo? display)
    {
        DisplayInfo? found = null;
        bool ok = WaitUntil(() => (found = FindParsecDisplay()) is not null, timeout);
        display = found;
        return ok;
    }

    public static bool WaitForNoParsecDisplay(TimeSpan timeout)
    {
        return WaitUntil(() => FindParsecDisplay() is null, timeout);
    }

    public static bool WaitUntil(Func<bool> predicate, TimeSpan timeout, int pollMs = 50)
    {
        var deadline = DateTime.UtcNow + timeout;
        while (DateTime.UtcNow < deadline)
        {
            if (predicate())
            {
                return true;
            }

            Thread.Sleep(pollMs);
        }

        return predicate();
    }

    /// <summary>
    /// 设置指定显示器的分辨率、刷新率与虚拟桌面坐标。
    /// 返回 DISP_CHANGE 错误码，0 表示成功。
    /// </summary>
    public static int SetModeAndPosition(
        string deviceName, (int Width, int Height, int Frequency) target, (int X, int Y) position,
        out int applyResult)
    {
        int width = target.Width;
        int height = target.Height;
        int frequency = target.Frequency;
        int x = position.X;
        int y = position.Y;
        var mode = NewDevMode();
        mode.dmFields = Win32.DmPelsWidth | Win32.DmPelsHeight | Win32.DmPosition |
                        Win32.DmDisplayFrequency | Win32.DmBitsPerPel;
        mode.dmPelsWidth = width;
        mode.dmPelsHeight = height;
        mode.dmDisplayFrequency = frequency;
        mode.dmBitsPerPel = 32;
        mode.dmPositionX = x;
        mode.dmPositionY = y;

        int result = Win32.ChangeDisplaySettingsExW(
            deviceName, ref mode, IntPtr.Zero,
            Win32.CdsUpdateregistry | Win32.CdsNoReset, IntPtr.Zero);

        if (result != Win32.DispChangeSuccessful && result != Win32.DispChangeRestart)
        {
            applyResult = result;
            return result;
        }

        applyResult = Win32.ChangeDisplaySettingsExW(
            null, IntPtr.Zero, IntPtr.Zero, 0, IntPtr.Zero);

        // 注意：部分 VDD/Windows 组合会忽略新激活显示器的 dmPosition，
        // 固定放在主屏右侧。这里不再做第二次模式切换（会扰动驱动）；
        // 位置未生效由 SessionManager 记录 position_enforced=false 并接受实际坐标。
        return applyResult;
    }

    /// <summary>
    /// 只对目标显示器调用 ChangeDisplaySettingsEx，不做全局 apply。
    /// 用于验证是否避免主屏黑屏。
    /// </summary>
    public static int SetModeAndPositionDeviceOnly(
        string deviceName, int width, int height, int frequency, int x, int y)
    {
        var mode = NewDevMode();
        mode.dmFields = Win32.DmPelsWidth | Win32.DmPelsHeight | Win32.DmPosition |
                        Win32.DmDisplayFrequency | Win32.DmBitsPerPel;
        mode.dmPelsWidth = width;
        mode.dmPelsHeight = height;
        mode.dmDisplayFrequency = frequency;
        mode.dmBitsPerPel = 32;
        mode.dmPositionX = x;
        mode.dmPositionY = y;

        return Win32.ChangeDisplaySettingsExW(
            deviceName, ref mode, IntPtr.Zero, Win32.CdsUpdateregistry, IntPtr.Zero);
    }

    public static (int X, int Y, int Width, int Height) VirtualScreenBounds()
    {
        return (
            Win32.GetSystemMetrics(Win32.SmXVirtualScreen),
            Win32.GetSystemMetrics(Win32.SmYVirtualScreen),
            Win32.GetSystemMetrics(Win32.SmCxVirtualScreen),
            Win32.GetSystemMetrics(Win32.SmCyVirtualScreen));
    }

    /// <summary>
    /// 主屏工作区（不含任务栏），用于 physical 模式。取不到时回退到主屏几何。
    /// 这是“可操作区域”，不是整个桌面并集。
    /// </summary>
    public static WorkAreaInfo PrimaryWorkArea()
    {
        DisplayInfo? primary = FindPrimary();

        if (NativeMethods.SystemParametersInfoW(
                NativeMethods.SpiGetWorkArea, 0, out NativeMethods.RECT workArea, 0) &&
            workArea.Right > workArea.Left && workArea.Bottom > workArea.Top)
        {
            return new WorkAreaInfo(
                workArea.Left,
                workArea.Top,
                workArea.Right - workArea.Left,
                workArea.Bottom - workArea.Top,
                primary?.Dpi ?? 96,
                primary?.DeviceName ?? string.Empty);
        }

        return primary is null
            ? new WorkAreaInfo(0, 0, Math.Max(1, Win32.GetSystemMetrics(Win32.SmCxScreen)),
                Math.Max(1, Win32.GetSystemMetrics(Win32.SmCyScreen)), 96, string.Empty)
            : new WorkAreaInfo(primary.X, primary.Y, primary.Width, primary.Height, primary.Dpi, primary.DeviceName);
    }

    /// <summary>物理工作区快照。</summary>
    public sealed record WorkAreaInfo(int X, int Y, int Width, int Height, uint Dpi, string Device);

    /// <summary>
    /// 枚举指定显示器的可用模式。只用于诊断/降级候选；参数校验范围
    /// （800–3840）不代表驱动实际支持这些模式。
    /// </summary>
    public static IReadOnlyList<string> EnumerateModes(string? deviceName)
    {
        return EnumerateModeInfos(deviceName)
            .Select(mode => $"{mode.Width}x{mode.Height}@{mode.Frequency}")
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .OrderBy(item => item, StringComparer.OrdinalIgnoreCase)
            .Take(64)
            .ToList();
    }

    /// <summary>枚举可用模式（数值），用于请求模式失败后的回退选择。</summary>
    public static IReadOnlyList<(int Width, int Height, int Frequency)> EnumerateModeInfos(string? deviceName)
    {
        if (string.IsNullOrWhiteSpace(deviceName))
        {
            return [];
        }

        var modes = new List<(int Width, int Height, int Frequency)>();

        for (uint index = 0; index < 256; index++)
        {
            var mode = NewDevMode();

            if (!Win32.EnumDisplaySettingsW(deviceName, (int)index, ref mode))
            {
                break;
            }

            if (mode.dmPelsWidth <= 0 || mode.dmPelsHeight <= 0)
            {
                continue;
            }

            var entry = (mode.dmPelsWidth, mode.dmPelsHeight, mode.dmDisplayFrequency);

            if (!modes.Contains(entry))
            {
                modes.Add(entry);
            }
        }

        return modes;
    }

    /// <summary>
    /// 请求模式不可用时的回退：优先当前 attached 模式，其次选面积/比例最接近的可用模式。
    /// 返回 null 表示没有任何可用模式。
    /// </summary>
    public static (int Width, int Height, int Frequency)? PickFallbackMode(
        string? deviceName, int requestedWidth, int requestedHeight, int requestedRefresh)
    {
        DisplayInfo? current = FindParsecDisplayByDevice(deviceName);

        if (current is { Width: > 0, Height: > 0 })
        {
            return (current.Width, current.Height,
                current.Frequency > 0 ? current.Frequency : requestedRefresh);
        }

        IReadOnlyList<(int Width, int Height, int Frequency)> modes = EnumerateModeInfos(deviceName);

        if (modes.Count == 0)
        {
            return null;
        }

        double requestedRatio = requestedHeight <= 0 ? 1.0 : (double)requestedWidth / requestedHeight;

        return modes
            .OrderBy(mode => Math.Abs((double)mode.Width / mode.Height - requestedRatio))
            .ThenBy(mode => Math.Abs(mode.Width - requestedWidth) + Math.Abs(mode.Height - requestedHeight))
            .ThenByDescending(mode => (long)mode.Width * mode.Height)
            .First();
    }

    private static uint GetDpi(int x, int y)
    {
        try
        {
            IntPtr monitor = Win32.MonitorFromPoint(
                new Win32.POINT { X = x, Y = y }, Win32.MonitorDefaultToNearest);

            if (monitor != IntPtr.Zero &&
                Win32.GetDpiForMonitor(monitor, Win32.MdtEffectiveDpi, out uint dpiX, out _) == 0)
            {
                return dpiX;
            }
        }
        catch (DllNotFoundException exception)
        {
            // 已显式忽略：预期异常，不影响主流程。
            LogSink.Debug($"忽略异常: {exception.Message}");
        }
        catch (EntryPointNotFoundException exception)
        {
            // 已显式忽略：预期异常，不影响主流程。
            LogSink.Debug($"忽略异常: {exception.Message}");
        }

        return 0;
    }

    private static Win32.DISPLAY_DEVICE NewDisplayDevice()
    {
        return new Win32.DISPLAY_DEVICE
        {
            cb = Marshal.SizeOf<Win32.DISPLAY_DEVICE>(),
            DeviceName = string.Empty,
            DeviceString = string.Empty,
            DeviceID = string.Empty,
            DeviceKey = string.Empty,
        };
    }

    private static Win32.DEVMODE NewDevMode()
    {
        return new Win32.DEVMODE
        {
            dmSize = (short)Marshal.SizeOf<Win32.DEVMODE>(),
            dmDeviceName = string.Empty,
            dmFormName = string.Empty,
        };
    }
}

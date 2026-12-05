using System.Runtime.InteropServices;
using VScreenPilot.Apps;
using VScreenPilot.Infrastructure;
using VScreenPilot.Server.Infrastructure;
using VScreenPilot.Interop;
using VScreenPilot.Platform.Displays;
using VScreenPilot.Platform.Windows;
using VScreenPilot.Platform.Logging;

namespace VScreenPilot.Session;

/// <summary>会话状态持久化所需的最小上下文；持有实时共享对象，不复制状态。</summary>
internal sealed record SessionStateContext(
    object Gate,
    ISessionStateStore Store,
    DisplayStateStore DisplayState,
    TrackedAppRegistry Apps,
    LogRing Log);

/// <summary>崩溃恢复与窗口位置状态的持久化。</summary>
internal sealed class SessionStateKeeper
{
    private readonly SessionStateContext _host;

    public SessionStateKeeper(SessionStateContext host) => _host = host;

    public void Save()
    {
        lock (_host.Gate)
        {
            var state = new SessionState
            {
                Pid = Environment.ProcessId,
                StartedAt = EnvironmentProbe.ProcessStartTime(),
                DisplayIndex = _host.DisplayState.Index,
                DisplayDevice = _host.DisplayState.VirtualDisplay?.DeviceName ?? _host.DisplayState.DeviceName,
                X = _host.DisplayState.VirtualDisplay?.X ?? 0,
                Y = _host.DisplayState.VirtualDisplay?.Y ?? 0,
                Width = _host.DisplayState.VirtualDisplay?.Width ?? 0,
                Height = _host.DisplayState.VirtualDisplay?.Height ?? 0,
            };

            foreach (TrackedApp app in _host.Apps.Snapshot())
            {
                var appState = new AppState
                {
                    Pid = app.Pid,
                    ExePath = app.ExePath,
                    Title = app.Title,
                    Hwnd = app.Hwnd.ToInt64(),
                    LaunchedByUs = app.StartedProcess,
                    OwnerClientId = app.OwnerClientId,
                    OwnershipState = string.IsNullOrEmpty(app.OwnershipState)
                        ? app.Detached ? "detached" : app.Owned ? "managed" : "attached"
                        : app.OwnershipState,
                    ClosePolicy = string.IsNullOrEmpty(app.ClosePolicy)
                        ? app.CloseWindowOnRelease ? "on_release" : "never"
                        : app.ClosePolicy,
                    OwnerLastSeen = app.OwnerLastSeen,
                    Dedicated = app.DedicatedProcess,
                    Detached = app.Detached,
                    TempProfile = app.TempProfile ?? string.Empty,
                    ClientKey = app.ClientKey,
                    ShowCmd = app.Placement.showCmd,
                    MinX = app.Placement.minPosition.X,
                    MinY = app.Placement.minPosition.Y,
                    MaxX = app.Placement.maxPosition.X,
                    MaxY = app.Placement.maxPosition.Y,
                    Left = app.Placement.normalPosition.Left,
                    Top = app.Placement.normalPosition.Top,
                    Right = app.Placement.normalPosition.Right,
                    Bottom = app.Placement.normalPosition.Bottom,
                };

                foreach (TrackedWindow window in app.Windows)
                {
                    NativeMethods.WINDOWPLACEMENT placement = window.OriginalSaved
                        ? window.OriginalPlacement
                        : window.CurrentPlacement;
                    appState.Windows.Add(new WindowState
                    {
                        Hwnd = window.Hwnd.ToInt64(),
                        Title = window.Title,
                        ClassName = window.ClassName,
                        IsDialog = window.IsDialog,
                        ShowCmd = placement.showCmd,
                        MinX = placement.minPosition.X,
                        MinY = placement.minPosition.Y,
                        MaxX = placement.maxPosition.X,
                        MaxY = placement.maxPosition.Y,
                        Left = placement.normalPosition.Left,
                        Top = placement.normalPosition.Top,
                        Right = placement.normalPosition.Right,
                        Bottom = placement.normalPosition.Bottom,
                        OriginalDisplayDevice = window.OriginalDisplayDevice,
                        PositionGuard = window.PositionGuard,
                        ClosePolicy = string.IsNullOrEmpty(window.ClosePolicy) ||
                                      string.Equals(window.ClosePolicy, "inherit", StringComparison.Ordinal)
                            ? string.IsNullOrEmpty(app.ClosePolicy)
                                ? app.CloseWindowOnRelease ? "on_release" : "never"
                                : app.ClosePolicy
                            : window.ClosePolicy,
                        Alive = window.Alive,
                        OriginalPlacement = ToPlacementState(window.OriginalSaved
                            ? window.OriginalPlacement
                            : placement),
                        CurrentPlacement = ToPlacementState(window.CurrentSaved
                            ? window.CurrentPlacement
                            : placement),
                    });
                }

                state.Apps.Add(appState);
            }

            _host.Store.Save(state);
        }
    }

    private static WindowPlacementState ToPlacementState(NativeMethods.WINDOWPLACEMENT placement) =>
        new()
        {
            ShowCmd = placement.showCmd,
            MinX = placement.minPosition.X,
            MinY = placement.minPosition.Y,
            MaxX = placement.maxPosition.X,
            MaxY = placement.maxPosition.Y,
            Left = placement.normalPosition.Left,
            Top = placement.normalPosition.Top,
            Right = placement.normalPosition.Right,
            Bottom = placement.normalPosition.Bottom,
        };

    public void Recover()
    {
        SessionState? state = _host.Store.Load();
        if (state is null)
        {
            return;
        }

        // 不能只比较 PID：Windows 会复用 PID。当前进程仍在运行时由下面的
        // IsVScreenPilotProcess(pid, startedAt) 按启动时间精确判断。

        _host.DisplayState.RecoveredPid = state.Pid;
        _host.DisplayState.RecoveredIndex = state.DisplayIndex;
        _host.DisplayState.RecoveredDevice = state.DisplayDevice;
        _host.DisplayState.RecoveredStartedAt = state.StartedAt;
        _host.DisplayState.RecoveredSavedAt = state.SavedAt;

        if (state.DisplayIndex >= 0)
        {
            _host.Log.Info(
                $"发现上次会话状态: pid={state.Pid}, displayIndex={state.DisplayIndex}, " +
                $"device={state.DisplayDevice}, apps={state.Apps.Count}, savedAt={state.SavedAt}");
        }

        // 互斥体保证不会有两个 VScreenPilot；若旧 pid 仍对应启动时间匹配的 VScreenPilot 进程，
        // 说明它还没退干净，此时不冒险接管它的屏，也不恢复/清空 state。
        if (state.Pid > 0 && IsVScreenPilotProcess(state.Pid, state.StartedAt))
        {
            _host.Log.Warn($"上次会话进程仍在运行 (pid={state.Pid})，跳过全部恢复");
            _host.DisplayState.RecoveredIndex = -1;
            _host.DisplayState.RecoveredDevice = string.Empty;
            _host.DisplayState.RecoveredPid = 0;
            _host.DisplayState.RecoveredStartedAt = string.Empty;
            _host.DisplayState.RecoveredSavedAt = string.Empty;
            return;
        }

        foreach (AppState app in state.Apps)
        {
            var hwnd = new IntPtr(app.Hwnd);
            bool mainAlive = hwnd != IntPtr.Zero && NativeMethods.IsWindow(hwnd);

            if (mainAlive)
            {
                // 句柄可能已被系统复用：必须确认仍属于记录中的进程。
                _ = NativeMethods.GetWindowThreadProcessId(hwnd, out uint ownerPid);
                mainAlive = ownerPid == (uint)app.Pid;

                if (!mainAlive)
                {
                    _host.Log.Warn($"崩溃恢复跳过已复用的窗口句柄 0x{app.Hwnd:X} (pid={app.Pid})");
                }
            }

            List<(IntPtr Hwnd, NativeMethods.WINDOWPLACEMENT Placement, WindowState? State)> windows = new();

            if (app.Windows.Count > 0)
            {
                foreach (WindowState window in app.Windows)
                {
                    var windowHwnd = new IntPtr(window.Hwnd);

                    if (windowHwnd == IntPtr.Zero || !NativeMethods.IsWindow(windowHwnd))
                    {
                        continue;
                    }

                    _ = NativeMethods.GetWindowThreadProcessId(windowHwnd, out uint windowPid);

                    if (windowPid != (uint)app.Pid)
                    {
                        continue;
                    }

                    windows.Add((windowHwnd, ToPlacement(window), window));
                }
            }

            // 主窗口已关闭但对话框仍存活时，app 仍然可恢复；不能只看 app.Hwnd。
            if (windows.Count == 0 && mainAlive)
            {
                windows.Add((hwnd, ToPlacement(app), null));
            }

            if (windows.Count == 0)
            {
                continue;
            }

            var tracked = new TrackedApp
            {
                Pid = app.Pid,
                OwnerClientId = app.OwnerClientId,
                OwnershipState = string.IsNullOrEmpty(app.OwnershipState) ? "recovered" : app.OwnershipState,
                OwnerLastSeen = app.OwnerLastSeen,
                ExePath = app.ExePath,
                Hwnd = hwnd,
                Title = WindowManager.GetTitle(hwnd),
                StartedProcess = app.LaunchedByUs,
                Owned = false,
                CloseWindowOnRelease = string.Equals(
                    app.ClosePolicy, "on_release", StringComparison.Ordinal),
                ClosePolicy = string.IsNullOrEmpty(app.ClosePolicy) ? "never" : app.ClosePolicy,
                DedicatedProcess = app.Dedicated,
                Detached = app.Detached,
                TempProfile = string.IsNullOrWhiteSpace(app.TempProfile) ? null : app.TempProfile,
                ClientKey = app.ClientKey,
                Recovered = true,
                Placement = ToPlacement(app),
                PlacementSaved = true,
            };

            IReadOnlyList<DisplayInfo> displays = DisplayTopology.List();

            foreach ((IntPtr windowHwnd, NativeMethods.WINDOWPLACEMENT placement, WindowState? windowState) in windows)
            {
                NativeMethods.WINDOWPLACEMENT restored = WindowPlacementClamp.ToPrimaryIfOffscreen(
                    placement, displays, windowState?.OriginalDisplayDevice ?? state.DisplayDevice);

                if (WindowManager.SetPlacement(windowHwnd, restored))
                {
                    _host.Log.Info($"崩溃恢复: 已还原窗口 0x{windowHwnd.ToInt64():X} (pid={app.Pid})");
                }

                var window = new TrackedWindow
                {
                    Hwnd = windowHwnd,
                    Title = windowState?.Title ?? WindowManager.GetTitle(windowHwnd),
                    ClassName = windowState?.ClassName ?? string.Empty,
                    IsDialog = windowState?.IsDialog ?? false,
                    ClosePolicy = windowState?.ClosePolicy ?? tracked.ClosePolicy,
                    PositionGuard = windowState?.PositionGuard ?? false,
                };
                window.CaptureOriginal(restored, state.DisplayDevice);
                tracked.Windows.Add(window);
            }

            // 重新登记为“待认领”窗口：客户端可用 launch_or_place_app(hwnd=...) 接管。
            if (!_host.Apps.Any(existing => existing.Hwnd == hwnd && existing.Pid == app.Pid))
            {
                _host.Apps.Add(tracked);
            }
        }

        int recovered = _host.Apps.Snapshot().Count(app => app.Recovered);

        if (recovered > 0)
        {
            _host.Log.Info($"崩溃恢复: 已登记 {recovered} 个待认领窗口");
        }

        if (recovered > 0)
        {
            // 保留恢复清单：若 daemon 在客户端认领前再次崩溃，下一次仍能恢复。
            // 这里重写 savedAt，但不改 pid/startedAt，下一次启动仍会走恢复流程。
            _host.Store.Save(state);
        }
        else
        {
            _host.Store.Clear();
        }
    }

    /// <summary>AppState 的 legacy placement。</summary>
    private static NativeMethods.WINDOWPLACEMENT ToPlacement(AppState state) =>
        new()
        {
            length = Marshal.SizeOf<NativeMethods.WINDOWPLACEMENT>(),
            flags = 0,
            showCmd = state.ShowCmd,
            minPosition = new NativeMethods.POINT { X = state.MinX, Y = state.MinY },
            maxPosition = new NativeMethods.POINT { X = state.MaxX, Y = state.MaxY },
            normalPosition = new NativeMethods.RECT
            {
                Left = state.Left,
                Top = state.Top,
                Right = state.Right,
                Bottom = state.Bottom,
            },
        };

    private static NativeMethods.WINDOWPLACEMENT ToPlacement(WindowState state) =>
        new()
        {
            length = Marshal.SizeOf<NativeMethods.WINDOWPLACEMENT>(),
            flags = 0,
            showCmd = state.ShowCmd,
            minPosition = new NativeMethods.POINT { X = state.MinX, Y = state.MinY },
            maxPosition = new NativeMethods.POINT { X = state.MaxX, Y = state.MaxY },
            normalPosition = new NativeMethods.RECT
            {
                Left = state.Left,
                Top = state.Top,
                Right = state.Right,
                Bottom = state.Bottom,
            },
        };

    /// <summary>上次会话 state.json 的保存时间距现在的毫秒数；无法解析时返回 null。</summary>
    public static long? StateAgeMs(string savedAt)
    {
        if (string.IsNullOrWhiteSpace(savedAt) ||
            !DateTimeOffset.TryParse(savedAt, out DateTimeOffset saved))
        {
            return null;
        }

        return Math.Max(0, (long)(DateTimeOffset.UtcNow - saved).TotalMilliseconds);
    }

    public static bool IsVScreenPilotProcess(int pid, string startedAt)
    {
        try
        {
            using var process = System.Diagnostics.Process.GetProcessById(pid);

            if (string.IsNullOrWhiteSpace(startedAt) ||
                !DateTimeOffset.TryParse(startedAt, out DateTimeOffset expected))
            {
                // 老 state（0.1/0.2）没有 startedAt。此时仅凭同名进程无法排除 PID 复用，
                // 继续“跳过恢复”会把可恢复窗口永久留在遗留状态里，因此按“旧进程已退出”处理。
                LogSink.Debug("state 缺少有效的 startedAt，按旧进程已退出处理");
                return false;
            }

            // 以启动时间为准：dotnet 运行、改名 exe 也能识别；避免 PID 复用误判。
            return Math.Abs(
                (process.StartTime.ToUniversalTime() - expected.UtcDateTime).TotalSeconds) <= 5;
        }
        catch (Exception exception)
        {
            LogSink.Debug($"忽略异常: {exception.Message}");
            return false;
        }
    }

    /// <summary>路径是否位于根目录下（大小写不敏感，供应用白名单使用）。</summary>
}

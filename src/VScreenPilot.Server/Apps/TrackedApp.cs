using VScreenPilot.Interop;
using VScreenPilot.Platform.Windows;

namespace VScreenPilot.Apps;

/// <summary>
/// 会话跟踪的一个应用窗口。UWP 会同时记录 frame host（Pid/Hwnd）与内容进程（ContentPid）；
/// 关闭/强杀必须用内容进程，不能杀 frame host。
/// </summary>
internal sealed class TrackedApp
{
    public int Pid { get; set; }

    /// <summary>哪个 MCP 客户端拥有该窗口；单客户端旧行为默认为 c0。</summary>
    public string OwnerClientId { get; set; } = "c0";
    public string OwnershipState { get; set; } = "attached";
    public long OwnerLastSeen { get; set; }
    public int OwnerProxyPid { get; set; }

    /// <summary>崩溃恢复认领用的短哈希（cwd + roots）；不匹配时不自动认领。</summary>
    public string ClientKey { get; init; } = string.Empty;

    public string ExePath { get; init; } = string.Empty;

    /// <summary>UWP 内容进程；普通应用为 0。</summary>
    public int ContentPid { get; set; }

    public string ContentExePath { get; set; } = string.Empty;
    public IntPtr Hwnd { get; set; }
    public bool IsDialogRoot { get; set; }
    public string Title { get; set; } = string.Empty;
    public bool StartedProcess { get; init; }
    public DateTime StartedAt { get; init; } = DateTime.UtcNow;

    /// <summary>本会话真正拥有该窗口/进程时才允许在释放时关闭；接管用户窗口必须为 false。</summary>
    public bool Owned { get; set; }

    public bool CloseWindowOnRelease { get; set; }
    public string ClosePolicy { get; set; } = "never";
    public bool DedicatedProcess { get; set; }
    public string? TempProfile { get; init; }
    public NativeMethods.WINDOWPLACEMENT Placement { get; set; }
    public bool PlacementSaved { get; set; }

    /// <summary>持续守护：窗口被应用搬出虚拟屏时自动移回。</summary>
    public bool PositionGuard { get; set; }
    public long PositionGuardUntil { get; set; }

    /// <summary>按窗口保存 placement；对话框单独记录，不覆盖主窗口。</summary>
    public List<TrackedWindow> Windows { get; } = new();

    public TrackedWindow GetOrAddWindow(
        IntPtr hwnd, string title, string className, bool isDialog, string device)
    {
        TrackedWindow? existing = Windows.FirstOrDefault(window => window.Hwnd == hwnd);

        if (existing is not null)
        {
            existing.Title = title;
            existing.ClassName = className;
            existing.IsDialog |= isDialog;
            existing.Alive = true;
            return existing;
        }

        var window = new TrackedWindow
        {
            Hwnd = hwnd,
            Title = title,
            ClassName = className,
            IsDialog = isDialog,
            Alive = true,
        };
        window.CaptureOriginal(WindowManager.GetPlacement(hwnd), device);
        Windows.Add(window);
        return window;
    }

    public TrackedWindow? FindWindow(IntPtr hwnd) =>
        Windows.FirstOrDefault(window => window.Hwnd == hwnd);

    public void RemoveDeadWindows()
    {
        Windows.RemoveAll(window => !NativeMethods.IsWindow(window.Hwnd));
    }

    /// <summary>detached：进程生命周期不挂在本会话的 Job Object 上，release/daemon 退出不杀。</summary>
    public bool Detached { get; set; }

    /// <summary>崩溃恢复时重新登记、尚未被任何客户端认领的窗口。</summary>
    public bool Recovered { get; set; }

    /// <summary>首次观察到窗口失效的时间；超过 3s 才从 apps[] 移除，避免瞬时刷新被误删。</summary>
    public DateTime? DeadSince { get; set; }
}

using VScreenPilot.Interop;

namespace VScreenPilot.Apps;

/// <summary>
/// 一个被会话跟踪的顶层窗口。placement 按窗口保存，避免对话框接管时覆盖主窗口。
/// </summary>
internal sealed class TrackedWindow
{
    public required IntPtr Hwnd { get; set; }
    public string Title { get; set; } = string.Empty;
    public string ClassName { get; set; } = string.Empty;
    public bool IsDialog { get; set; }

    /// <summary>第一次接管前的用户位置；只写一次，clamp 不覆盖。</summary>
    public NativeMethods.WINDOWPLACEMENT OriginalPlacement { get; set; }
    public bool OriginalSaved { get; set; }

    /// <summary>最近一次由 VSP 摆放后的位置；release 优先恢复 Original。</summary>
    public NativeMethods.WINDOWPLACEMENT CurrentPlacement { get; set; }
    public bool CurrentSaved { get; set; }

    public string OriginalDisplayDevice { get; set; } = string.Empty;
    public bool Alive { get; set; } = true;
    public bool PositionGuard { get; set; }
    public long PositionGuardUntil { get; set; }
    public string ClosePolicy { get; set; } = "inherit";

    public void CaptureOriginal(NativeMethods.WINDOWPLACEMENT placement, string device)
    {
        if (OriginalSaved)
        {
            return;
        }

        OriginalPlacement = placement;
        CurrentPlacement = placement;
        OriginalSaved = true;
        CurrentSaved = true;
        OriginalDisplayDevice = device;
    }
}

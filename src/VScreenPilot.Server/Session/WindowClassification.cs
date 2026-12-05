using System.Text;
using VScreenPilot.Interop;
using VScreenPilot.Platform.Windows;

namespace VScreenPilot.Session;

/// <summary>
/// 窗口分类的唯一实现：owned 小工具窗、浮动面板不能被当成模态对话框。
/// </summary>
internal static class WindowClassification
{
    public static bool IsDialogWindow(IntPtr hwnd, IntPtr main)
    {
        if (hwnd == IntPtr.Zero)
        {
            return false;
        }

        var className = new StringBuilder(256);
        _ = NativeMethods.GetClassNameW(hwnd, className, className.Capacity);

        if (string.Equals(className.ToString(), "#32770", StringComparison.Ordinal))
        {
            return true;
        }

        if (NativeMethods.GetWindow(hwnd, NativeMethods.GwOwner) == IntPtr.Zero)
        {
            return false;
        }

        if (!NativeMethods.IsWindowVisible(hwnd))
        {
            return false;
        }

        WindowInfo? window = WindowManager.FromHandle(hwnd);

        if (window is null)
        {
            return false;
        }

        if (main != IntPtr.Zero)
        {
            WindowInfo? owner = WindowManager.FromHandle(main);

            if (owner is not null && owner.Area > 0 && window.Area * 4 >= owner.Area)
            {
                return true;
            }

            if (!NativeMethods.IsWindowEnabled(main))
            {
                return true;
            }
        }

        return false;
    }
}

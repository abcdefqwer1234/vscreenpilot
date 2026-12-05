using System.Runtime.InteropServices;
using System.Text;
using VScreenPilot.Apps;
using VScreenPilot.Errors;
using VScreenPilot.Interop;
using VScreenPilot.Platform.Windows;

namespace VScreenPilot.Session;

/// <summary>
/// 统一树根策略：find_element / snapshot / get_ui_tree 必须使用同一根，
/// 避免一个工具看主窗口、另一个看无关小弹窗。
/// </summary>
internal static class RootSelector
{
    public static (IntPtr Hwnd, string Reason) Select(TrackedApp app, string? strategy)
    {
        string mode = (strategy ?? "auto").Trim().ToLowerInvariant();
        IntPtr main = app.Hwnd;

        if (main == IntPtr.Zero)
        {
            return (IntPtr.Zero, "no_target");
        }

        return mode switch
        {
            "main" => (main, "main"),
            "active_popup" => (ActivePopup(main), "active_popup"),
            "largest" => (Largest(app.Pid, main), "largest"),
            "auto" => Auto(app, main),
            _ => throw new ToolException(
                "E_INVALID_ARG",
                $"未知 root_strategy: {strategy}（可选 auto/main/active_popup/largest）",
                new System.Text.Json.Nodes.JsonObject { ["field"] = "root_strategy" }),
        };
    }

    private static (IntPtr Hwnd, string Reason) Auto(TrackedApp app, IntPtr main)
    {
        IntPtr popup = ActivePopup(main);

        if (popup == IntPtr.Zero || popup == main)
        {
            return (main, "auto_main");
        }

        // 只有真正的模态/owned 对话框才抢根；普通工具窗口不应遮蔽主窗口。
        if (WindowClassification.IsDialogWindow(popup, main))
        {
            return (popup, "auto_modal");
        }

        return (main, "auto_main");
    }

    private static IntPtr ActivePopup(IntPtr main)
    {
        IntPtr popup = NativeMethods.GetLastActivePopup(main);
        return popup == IntPtr.Zero ? main : popup;
    }

    private static IntPtr Largest(int pid, IntPtr fallback)
    {
        IntPtr best = fallback;
        int area = 0;

        foreach (WindowInfo window in WindowManager.ListForProcess(pid))
        {
            if (!NativeMethods.IsWindowVisible(window.Hwnd))
            {
                continue;
            }

            int current = window.Width * window.Height;

            if (current > area)
            {
                area = current;
                best = window.Hwnd;
            }
        }

        return best;
    }

    internal static bool IsDialog(IntPtr hwnd) =>
        WindowClassification.IsDialogWindow(hwnd, IntPtr.Zero);
}

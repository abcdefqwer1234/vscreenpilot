using VScreenPilot.Apps;
using VScreenPilot.Errors;
using VScreenPilot.Interop;
using VScreenPilot.Platform.Displays;
using VScreenPilot.Platform.Windows;
using VScreenPilot.Ui;
using VScreenPilot.Views;

namespace VScreenPilot.Session;

internal sealed partial class ElementOperations
{
    /// <summary>
    /// 把目标窗口移回虚拟屏（保持尺寸，必要时 clamp）。语义读取本身不需要 on-display，
    /// 但截图、OCR、坐标点击、键盘输入和剪贴板复制需要。
    /// </summary>
    public EnsureOnDisplayView EnsureOnDisplay(
        string? reference, long? hwnd, int? pid, bool move, bool guard,
        string? mode = null, int guardTtlMs = 0)
    {
        string displayMode = NormalizeDisplayMode(mode, move);

        if (guardTtlMs is < 0 or > 3_600_000)
        {
            throw new ToolException("E_INVALID_ARG", "guard_ttl_ms 必须在 0..3600000 之间");
        }

        IntPtr target = ResolveWindowTarget(reference, hwnd, pid, out ElementRefEntry? entry);
        IntPtr root = NativeMethods.GetAncestor(target, NativeMethods.GaRoot);

        if (root != IntPtr.Zero)
        {
            target = root;
        }

        DisplayInfo display = _apps.EnsureDisplay();
        WindowInfo? info = WindowManager.FromHandle(target)
            ?? throw new ToolException(
                "E_ELEMENT_STALE",
                "目标窗口已关闭",
                new System.Text.Json.Nodes.JsonObject { ["hwnd"] = target.ToInt64() });

        int targetPid = entry?.Pid ?? WindowManager.GetProcessId(target);
        TrackedApp tracked = _apps.FindApp(targetPid)
            ?? throw new ToolException(
                "E_APP_OWNED",
                "ensure_on_display 只接受已接管窗口",
                new System.Text.Json.Nodes.JsonObject { ["hwnd"] = target.ToInt64() },
                retryable: false,
                hint: "先用 launch_or_place_app 接管该窗口",
                stage: "app");
        TrackedWindow? trackedWindow = tracked.FindWindow(target);

        if (target != tracked.Hwnd && trackedWindow is null)
        {
            throw new ToolException(
                "E_APP_OWNED",
                "目标窗口未登记为该应用的 tracked window",
                new System.Text.Json.Nodes.JsonObject
                {
                    ["hwnd"] = target.ToInt64(),
                    ["main_hwnd"] = tracked.Hwnd.ToInt64(),
                },
                retryable: false,
                hint: "先用 launch_or_place_app(hwnd=...) 接管该窗口",
                stage: "app");
        }

        long guardUntil = guard && guardTtlMs > 0
            ? Environment.TickCount64 + guardTtlMs
            : 0;

        if (guard)
        {
            if (target == tracked.Hwnd)
            {
                tracked.PositionGuard = true;
                tracked.PositionGuardUntil = guardUntil;
            }

            if (trackedWindow is not null)
            {
                trackedWindow.PositionGuard = true;
                trackedWindow.PositionGuardUntil = guardUntil;
            }
        }

        bool guardEnabled = trackedWindow?.PositionGuard == true || tracked.PositionGuard;
        bool onDisplay = IsOnDisplay(info, display);
        bool moved = false;
        string action = onDisplay ? "none" : "not_moved";

        if (displayMode == "restore")
        {
            NativeMethods.WINDOWPLACEMENT? placement = trackedWindow is { OriginalSaved: true }
                ? trackedWindow.OriginalPlacement
                : tracked.PlacementSaved
                    ? tracked.Placement
                    : null;

            if (placement is not null)
            {
                NativeMethods.WINDOWPLACEMENT restored = WindowPlacementClamp.ToPrimaryIfOffscreen(
                    placement.Value, DisplayTopology.List());
                moved = WindowManager.SetPlacement(target, restored);
                info = WindowManager.FromHandle(target) ?? info;
                onDisplay = IsOnDisplay(info, display);
                action = moved ? "restore" : "not_moved";
            }
        }
        else if (displayMode == "move" && !onDisplay)
        {
            (int Left, int Top, int Width, int Height) visible =
                WindowManager.GetVisibleBounds(target);

            if (visible.Width > display.Width || visible.Height > display.Height)
            {
                int width = Math.Min(visible.Width, display.Width);
                int height = Math.Min(visible.Height, display.Height);
                WindowManager.MoveResize(target, display.X, display.Y, width, height);
                moved = true;
                action = "resize";
            }
            else
            {
                int x = Math.Clamp(
                    info.Rect.Left, display.X,
                    Math.Max(display.X, display.X + display.Width - info.Width));
                int y = Math.Clamp(
                    info.Rect.Top, display.Y,
                    Math.Max(display.Y, display.Y + display.Height - info.Height));
                moved = WindowManager.MoveTo(target, x, y);
                action = moved ? "move" : "not_moved";
            }

            if (moved)
            {
                info = WindowManager.FromHandle(target) ?? info;
                onDisplay = IsOnDisplay(info, display);
            }
        }

        return new EnsureOnDisplayView(
            entry?.Pid ?? info.Pid,
            target.ToInt64(),
            entry?.Ref,
            onDisplay,
            moved,
            action,
            DisplayTopology.List().ToList().IndexOf(display),
            new BoundsView(info.Rect.Left, info.Rect.Top, info.Width, info.Height),
            guardEnabled,
            Mode: displayMode,
            GuardTtlMs: guardTtlMs > 0 ? guardTtlMs : null);
    }

    internal static string NormalizeDisplayMode(string? mode, bool move)
    {
        string normalized = string.IsNullOrWhiteSpace(mode)
            ? move ? "move" : "none"
            : mode.Trim().ToLowerInvariant();

        return normalized switch
        {
            "move" or "restore" or "none" => normalized,
            _ => throw new ToolException(
                "E_INVALID_ARG", $"未知 mode: {mode}（可选 move/restore/none）"),
        };
    }

    private static bool IsOnDisplay(WindowInfo info, DisplayInfo display)
    {
        long centerX = info.Rect.Left + info.Width / 2L;
        long centerY = info.Rect.Top + info.Height / 2L;

        return centerX >= display.X &&
               centerX < (long)display.X + display.Width &&
               centerY >= display.Y &&
               centerY < (long)display.Y + display.Height;
    }

    private IntPtr ResolveWindowTarget(
        string? reference, long? hwnd, int? pid, out ElementRefEntry? entry)
    {
        entry = null;

        if (!string.IsNullOrWhiteSpace(reference))
        {
            entry = _state.Resolver.Require(reference);
            return entry.Hwnd;
        }

        if (hwnd is > 0)
        {
            var target = new IntPtr(hwnd.Value);

            if (!VScreenPilot.Interop.NativeMethods.IsWindow(target))
            {
                throw new ToolException(
                    "E_INVALID_ARG",
                    "hwnd 不是有效窗口",
                    new System.Text.Json.Nodes.JsonObject { ["hwnd"] = hwnd });
            }

            return target;
        }

        TrackedApp app = _apps.FindApp(pid)
            ?? throw new ToolException(
                "E_NO_TARGET",
                pid is null
                    ? "没有已接管的应用窗口，请先 launch_or_place_app"
                    : $"pid={pid} 不是本会话中存活的应用",
                new System.Text.Json.Nodes.JsonObject { ["pid"] = pid });
        return app.Hwnd;
    }
}

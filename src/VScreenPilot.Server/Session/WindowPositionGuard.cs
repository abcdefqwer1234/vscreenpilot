using VScreenPilot.Apps;
using VScreenPilot.Interop;
using VScreenPilot.Platform.Displays;
using VScreenPilot.Platform.Windows;
using VScreenPilot.Server.Infrastructure;
using VScreenPilot.Uia;

namespace VScreenPilot.Session;

/// <summary>
/// 持续位置守护：每 500ms 检查 `position_guard=true` 的受管窗口，
/// 被应用自己搬出虚拟屏时移回。daemon 没有消息泵，因此轮询是主路径。
/// </summary>
internal sealed class WindowPositionGuard : IDisposable
{
    private readonly PositionGuardContext _host;
    private readonly Timer _timer;
    private int _busy;
    private int _disposed;

    public WindowPositionGuard(PositionGuardContext host)
    {
        _host = host;
        _timer = new Timer(_ => Tick(), null, TimeSpan.FromSeconds(1), TimeSpan.FromMilliseconds(500));
    }

    private void Tick()
    {
        if (Volatile.Read(ref _disposed) != 0 ||
            Interlocked.Exchange(ref _busy, 1) != 0)
        {
            return;
        }

        try
        {
            DisplayInfo? display = _host.Display();

            if (display is null)
            {
                return;
            }

            foreach (TrackedApp app in _host.Apps.Snapshot())
            {
                if (!_host.IsOwned(app) || !_host.IsLive(app))
                {
                    continue;
                }

                GuardWindow(app.Hwnd, display, app.PositionGuard, app.PositionGuardUntil);

                foreach (TrackedWindow window in app.Windows)
                {
                    bool guard = window.PositionGuard || app.PositionGuard;
                    long until = window.PositionGuardUntil != 0
                        ? window.PositionGuardUntil
                        : app.PositionGuardUntil;
                    GuardWindow(window.Hwnd, display, guard, until);
                }
            }
        }
        catch (Exception exception)
        {
            _host.Log.Warn($"position_guard 轮询失败: {exception.Message}");
        }
        finally
        {
            Volatile.Write(ref _busy, 0);
        }
    }

    internal static bool ShouldGuard(bool guard, long until, long now) =>
        guard && (until <= 0 || now < until);

    private void GuardWindow(IntPtr hwnd, DisplayInfo display, bool guard, long until)
    {
        if (!ShouldGuard(guard, until, Environment.TickCount64))
        {
            return;
        }

        if (hwnd == IntPtr.Zero || !NativeMethods.IsWindow(hwnd))
        {
            return;
        }

        WindowInfo? info = WindowManager.FromHandle(hwnd);

        if (info is null || !info.Visible)
        {
            return;
        }

        long centerX = info.Rect.Left + info.Width / 2L;
        long centerY = info.Rect.Top + info.Height / 2L;
        bool inside =
            centerX >= display.X &&
            centerX < (long)display.X + display.Width &&
            centerY >= display.Y &&
            centerY < (long)display.Y + display.Height;

        if (inside)
        {
            return;
        }

        if (info.Width > display.Width || info.Height > display.Height)
        {
            int width = Math.Min(info.Width, display.Width);
            int height = Math.Min(info.Height, display.Height);
            WindowManager.MoveResize(hwnd, display.X, display.Y, width, height);
        }
        else
        {
            int x = Math.Clamp(
                info.Rect.Left, display.X,
                Math.Max(display.X, display.X + display.Width - info.Width));
            int y = Math.Clamp(
                info.Rect.Top, display.Y,
                Math.Max(display.Y, display.Y + display.Height - info.Height));
            WindowManager.MoveTo(hwnd, x, y);
        }

        _host.Log.Info($"position_guard: 已把窗口 0x{hwnd.ToInt64():X} 移回虚拟屏");
    }

    public void Dispose()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0)
        {
            return;
        }

        _timer.Dispose();
    }
}

internal sealed record PositionGuardContext(
    Func<DisplayInfo?> Display,
    TrackedAppRegistry Apps,
    Func<TrackedApp, bool> IsOwned,
    Func<TrackedApp, bool> IsLive,
    LogRing Log);

using System.Diagnostics;
using System.Text;
using System.Text.Json.Nodes;
using VScreenPilot.Apps;
using VScreenPilot.Infrastructure;
using VScreenPilot.Server.Infrastructure;
using VScreenPilot.Input;
using VScreenPilot.Interop;
using VScreenPilot.Platform.Displays;
using VScreenPilot.Ui;
using VScreenPilot.Uia;
using VScreenPilot.Views;
using VScreenPilot.Platform.Processes;
using VScreenPilot.Platform.Windows;
using VScreenPilot.Platform.Ipc;
using VScreenPilot.Errors;
using VScreenPilot.Platform.Logging;

namespace VScreenPilot.Session;

/// <summary>WindowOps：AppLauncher 的拆分子集。</summary>
internal sealed class AppWindowOps
{
    private readonly AppLauncher _core;

    public AppWindowOps(AppLauncher core) => _core = core;
    /// <summary>该窗口是否已由当前客户端接管；用于区分“用户原有窗口”和“本会话早前启动的窗口”。</summary>
    internal bool IsOwnedWindowOnCurrentClient(IntPtr hwnd)
    {
        lock (_core._gate)
        {
            return _core._apps.Apps.Any(app => _core._apps.IsOwned(app) && app.Hwnd == hwnd && _core._apps.IsLive(app));
        }
    }

    internal void AssignWindowProcessToJob(int pid)
    {
        // 启动壳进程会转交给真实进程；重试几次再判定失败，避免把正常的交接记成兜底不可用。
        for (int attempt = 0; attempt < 3; attempt++)
        {
            try
            {
                using var process = Process.GetProcessById(pid);

                if (process.HasExited)
                {
                    Thread.Sleep(150);
                    continue;
                }

                if (_core._session.Job.Assign(process))
                {
                    _core._log.Info($"已将进程 {pid} 加入作业对象");
                    return;
                }

                Thread.Sleep(150);
            }
            catch (Exception exception)
            {
                LogSink.Debug($"忽略异常: {exception.Message}");
                // 进程可能在分配前已经退出/转交。
                Thread.Sleep(150);
            }
        }

        if (!_core._jobUnavailableLogged)
        {
            _core._jobUnavailableLogged = true;
            _core._log.Warn(
                $"进程 {pid} 未能加入作业对象（{_core._session.Job.Status}）；崩溃兜底不可用，" +
                "将依赖进程树清理与启动时孤儿清扫");
        }
    }

    internal WindowInfo? WaitForNewWindow(
        Process process, string exeName, HashSet<IntPtr> before, int waitMs,
        out int contentPid, out string contentPath, int exitGraceMs = 5000,
        bool consoleImage = false)
    {
        contentPid = 0;
        contentPath = string.Empty;
        var startedAt = DateTime.UtcNow;
        var deadline = DateTime.UtcNow.AddMilliseconds(Math.Max(2000, waitMs));
        DateTime? exitedAt = null;
        HashSet<int> descendants = ProcessTree.Descendants(process.Id);
        DateTime nextTreeRefresh = DateTime.UtcNow.AddMilliseconds(500);

        while (DateTime.UtcNow < deadline)
        {
            // 控制台程序的主窗口属于 conhost，不可能是这个 pid；
            // 给它 1.2 秒确认没有自己的窗口，就按"无窗口"返回，不要等满 wait_ms。
            if (consoleImage && DateTime.UtcNow - startedAt > TimeSpan.FromMilliseconds(1200))
            {
                break;
            }

            if (DateTime.UtcNow >= nextTreeRefresh)
            {
                descendants = ProcessTree.Descendants(process.Id);
                nextTreeRefresh = DateTime.UtcNow.AddMilliseconds(500);
            }

            List<WindowInfo> candidates = WindowManager.ListTopLevel()
                .Where(item => item.Visible &&
                               !WindowManager.IsMinimized(item.Hwnd) &&
                               !before.Contains(item.Hwnd) &&
                               item.Area >= 100 * 80 &&
                               !string.IsNullOrWhiteSpace(item.Title))
                .ToList();

            WindowInfo? byPid = candidates
                .Where(item => item.Pid == process.Id)
                .OrderByDescending(item => item.Area)
                .FirstOrDefault();

            if (byPid is not null)
            {
                Thread.Sleep(300);
                return WindowManager.FromHandle(byPid.Hwnd) ?? byPid;
            }

            // 安装器/引导器：真正 UI 在子进程（Setup.exe → CommonInstall.exe）。
            WindowInfo? byChild = candidates
                .Where(item => item.Pid != process.Id && descendants.Contains(item.Pid))
                .OrderByDescending(item => item.Area)
                .FirstOrDefault();

            if (byChild is not null)
            {
                contentPid = byChild.Pid;
                contentPath = WindowManager.GetProcessPath(byChild.Pid);
                Thread.Sleep(300);
                return WindowManager.FromHandle(byChild.Hwnd) ?? byChild;
            }

            WindowInfo? byName = candidates
                .Where(item => string.Equals(
                    _core.UwpOps.GetProcessName(item.Pid), exeName, StringComparison.OrdinalIgnoreCase))
                .OrderByDescending(item => item.Area)
                .FirstOrDefault();

            if (byName is not null)
            {
                Thread.Sleep(300);
                return WindowManager.FromHandle(byName.Hwnd) ?? byName;
            }

            // UWP：calc.exe 只是启动器，真正窗口属于 ApplicationFrameWindow。
            // 先认内容进程与 exe 匹配的宿主（可复用已存在的 frame），
            // 再退化为“新出现的 ApplicationFrameWindow 窗口”。
            WindowInfo? byUwp = candidates
                .Where(item => item.ClassName.Contains(
                    "ApplicationFrame", StringComparison.OrdinalIgnoreCase))
                .OrderByDescending(item => item.Area)
                .FirstOrDefault();

            if (byUwp is not null)
            {
                (contentPid, contentPath) = _core.ResolveUwpContentProcess(byUwp.Hwnd);
                Thread.Sleep(300);
                return WindowManager.FromHandle(byUwp.Hwnd) ?? byUwp;
            }

            // 启动器已经退出：再给窗口交接 2 秒，然后如实返回"没有窗口"，
            // 不要为了等一个永远不会来的窗口把 wait_ms 耗满（cmd/安装器场景）。
            if (process.HasExited)
            {
                exitedAt ??= DateTime.UtcNow;

                if (DateTime.UtcNow - exitedAt.Value >
                    TimeSpan.FromMilliseconds(Math.Clamp(exitGraceMs, 500, 10_000)))
                {
                    break;
                }
            }

            Thread.Sleep(100);
        }

        // 超时前再做一次 UIA 探测：UWP 内容进程没有独立 HWND，
        // 只能从 frame 的语义树里找 ProcessId。
        UwpWindow? uwp = _core.UwpOps.FindUwpWindowByUia(exeName);

        if (uwp is not null)
        {
            contentPid = uwp.ContentPid;
            contentPath = uwp.ContentPath;
            return uwp.Window;
        }

        return null;
    }

    /// <summary>
    /// 启动进程树内所有可见、非最小化窗口，按“同 pid 优先、面积降序”排序。
    /// 即使没有选定主窗口，也把候选返回给调用方，避免只能靠猜。
    /// </summary>
    internal List<WindowInfo> CollectCandidateWindows(int rootPid)
    {
        if (rootPid <= 0)
        {
            return [];
        }

        HashSet<int> pids = ProcessTree.Descendants(rootPid);

        return WindowManager.ListTopLevel()
            .Where(item => item.Visible &&
                           !WindowManager.IsMinimized(item.Hwnd) &&
                           item.Area >= 100 * 80 &&
                           pids.Contains(item.Pid))
            .OrderBy(item => item.Pid == rootPid ? 0 : 1)
            .ThenByDescending(item => item.Area)
            .Take(16)
            .ToList();
    }

    /// <summary>窗口中心是否落在工作区/虚拟屏内。</summary>
    internal static bool IsOnDisplay(DisplayInfo display, IntPtr hwnd)
    {
        WindowInfo? info = WindowManager.FromHandle(hwnd);

        if (info is null)
        {
            return false;
        }

        long centerX = info.Rect.Left + info.Width / 2L;
        long centerY = info.Rect.Top + info.Height / 2L;
        return centerX >= display.X &&
               centerX < (long)display.X + display.Width &&
               centerY >= display.Y &&
               centerY < (long)display.Y + display.Height;
    }

    /// <summary>目标进程完整性是否高于当前服务端。</summary>
    internal static bool IsTargetHigherIntegrity(int pid) =>
        IntegrityCheck.TryCompareIntegrity((uint)pid, out int target, out int self) && target > self;

    internal sealed record UwpWindow(WindowInfo Window, int ContentPid, string ContentPath);

    internal WindowInfo? WaitForMainWindow(Process process, int waitMs)
    {
        var deadline = DateTime.UtcNow.AddMilliseconds(Math.Max(1000, waitMs));
        WindowInfo? found = null;

        while (DateTime.UtcNow < deadline)
        {
            if (process.HasExited)
            {
                throw new ToolException("E_APP_EXITED", $"应用在窗口就绪前退出 (exit={process.ExitCode})");
            }

            found = WindowManager.FindMainWindow(process.Id);
            if (found is not null)
            {
                break;
            }

            Thread.Sleep(100);
        }

        if (found is null)
        {
            throw new ToolException(
                "E_WINDOW_TIMEOUT",
                $"等待主窗口超时 ({waitMs}ms, pid={process.Id})");
        }

        Thread.Sleep(400);
        return WindowManager.FindMainWindow(process.Id) ?? found;
    }

    internal WindowInfo? WaitForStableWindow(WindowInfo window, int waitMs, int displayArea)
    {
        // 启动 splash/引导页通常远小于主窗口。小于虚拟屏 50% 的窗口先不当作主窗口，
        // 继续轮询同进程的最大窗口，直到出现更大的窗口或超时。
        bool smallWindow = IsSmallWindow(window, displayArea);
        DateTime? smallSince = smallWindow ? DateTime.UtcNow : null;
        DateTime deadline = DateTime.UtcNow.AddMilliseconds(ResolveTimeout(waitMs, smallWindow));

        _core._log.Info(
            $"等待窗口稳定: hwnd=0x{window.Hwnd.ToInt64():X} area={window.Area} " +
            $"displayArea={displayArea} small={smallWindow} waitMs={waitMs}");

        int stable = 0;
        long lastArea = window.Area;

        while (DateTime.UtcNow < deadline)
        {
            Thread.Sleep(150);

            WindowInfo? next = FindLargestWindow(window.Pid);

            if (next is null)
            {
                if (!AppTermination.IsProcessAlive(window.Pid))
                {
                    break;
                }

                _core._log.Info($"等待窗口稳定: 暂无可选窗口，继续等待 pid={window.Pid}");
                continue;
            }

            if (WindowChanged(window, next, lastArea))
            {
                window = next;
                lastArea = next.Area;
                stable = 0;
                smallWindow = IsSmallWindow(window, displayArea);
                smallSince = smallWindow ? DateTime.UtcNow : null;
                // 不记录标题：可能含文档名/客户名。
                _core._log.Info(
                    $"窗口更新: hwnd=0x{window.Hwnd.ToInt64():X} area={window.Area} small={smallWindow}");
                continue;
            }

            stable++;

            // 小窗口可能是 splash，也可能是解压器/对话框。先给它 3 秒等更大的窗口；
            // 3 秒内没有变化才接受，避免把 splash 当成主窗口，也避免等满 8–20 秒。
            if (smallWindow &&
                smallSince is { } since &&
                DateTime.UtcNow - since >= TimeSpan.FromSeconds(3))
            {
                _core._log.Info($"小窗口等待 3s 无更大窗口，按当前窗口继续: hwnd=0x{window.Hwnd.ToInt64():X}");
                return window;
            }

            if (!smallWindow && stable >= 2)
            {
                _core._log.Info($"窗口已稳定: hwnd=0x{window.Hwnd.ToInt64():X} area={window.Area}");
                return window;
            }
        }

        WindowInfo final = FindLargestWindow(window.Pid, requireTitle: false) ?? window;
        _core._log.Info($"等待窗口稳定结束: hwnd=0x{final.Hwnd.ToInt64():X} area={final.Area}");
        return final;
    }

    private static bool IsSmallWindow(WindowInfo window, int displayArea) =>
        displayArea > 0 && window.Area < displayArea * 0.50;

    private static int ResolveTimeout(int waitMs, bool smallWindow) =>
        smallWindow
            ? Math.Max(3000, Math.Min(waitMs, 20000))
            : Math.Max(500, Math.Min(waitMs, 3000));

    // 不能用 FindMainWindow 的 owner 过滤：部分应用的 splash 是主窗口的 owner，
    // 会导致主窗口被排除、一直选中 splash。这里直接按 pid + 面积选。
    private static WindowInfo? FindLargestWindow(int pid, bool requireTitle = true) =>
        WindowManager.ListTopLevel()
            .Where(item => item.Pid == pid &&
                           item.Visible &&
                           !WindowManager.IsMinimized(item.Hwnd) &&
                           item.Area >= 100 * 80 &&
                           (!requireTitle || !string.IsNullOrWhiteSpace(item.Title)))
            .OrderByDescending(item => item.Area)
            .FirstOrDefault();

    private static bool WindowChanged(WindowInfo current, WindowInfo next, long lastArea) =>
        next.Hwnd != current.Hwnd ||
        next.Area > lastArea * 1.1 ||
        next.Area < lastArea * 0.9;
}

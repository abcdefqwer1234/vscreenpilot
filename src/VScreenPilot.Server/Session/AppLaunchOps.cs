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
using VScreenPilot.Errors;

namespace VScreenPilot.Session;

/// <summary>launch_or_place_app 的目标。</summary>
internal sealed record LaunchRequest(
    string? Path, string? WindowTitle, string? Arguments, int? Pid, LaunchOptions Options)
{
    /// <summary>按 hwnd 精确接管（对话框/独立弹窗）；优先于 path/window/pid。</summary>
    public long? Hwnd { get; init; }
}

/// <summary>launch_or_place_app 的行为选项。</summary>
internal sealed record LaunchOptions(
    int WaitMs, bool NewInstance, bool EnsureDocument, bool Place = true, bool Maximize = true,
    string OnNoWindow = "leave", string Lifecycle = "session", string Fit = "clamp",
    bool PositionGuard = false, bool? CloseOnRelease = null, bool Takeover = false,
    bool AttachOnly = false, string? Ownership = null, string? ClosePolicy = null,
    int PositionGuardTtlMs = 0);

/// <summary>LaunchOps：AppLauncher 的拆分子集。</summary>
internal sealed class AppLaunchOps
{
    private readonly AppLauncher _core;

    internal readonly AppLaunchStartOps StartOps;

    public AppLaunchOps(AppLauncher core)
    {
        _core = core;
        StartOps = new AppLaunchStartOps(core);
    }

    public LaunchOrPlaceView Launch(LaunchRequest request)
    {
        string? path = request.Path;
        string? windowTitle = request.WindowTitle;
        string? arguments = request.Arguments;
        int waitMs = request.Options.WaitMs;
        bool newInstance = request.Options.NewInstance;
        bool ensureDocument = request.Options.EnsureDocument;
        bool place = request.Options.Place;
        bool maximize = request.Options.Maximize;
        string onNoWindow = (request.Options.OnNoWindow ?? "leave").Trim().ToLowerInvariant();
        string lifecycle = (request.Options.Lifecycle ?? "session").Trim().ToLowerInvariant();
        string fit = (request.Options.Fit ?? "clamp").Trim().ToLowerInvariant();
        int? pid = request.Pid;

        if (onNoWindow is not ("leave" or "kill" or "fail"))
        {
            throw new ToolException(
                "E_INVALID_ARG",
                $"on_no_window 只能是 leave/kill/fail（收到 {request.Options.OnNoWindow}）");
        }

        if (fit is not ("clamp" or "keep"))
        {
            throw new ToolException(
                "E_INVALID_ARG",
                $"fit 只能是 clamp/keep（收到 {request.Options.Fit}）",
                retryable: false,
                hint: "clamp 会把超出虚拟屏的窗口缩到屏幕内；keep 保持原尺寸",
                stage: "validate");
        }

        if (lifecycle is not ("session" or "detached"))
        {
            throw new ToolException(
                "E_INVALID_ARG",
                $"lifecycle 只能是 session/detached（收到 {request.Options.Lifecycle}）",
                retryable: false,
                hint: "长任务需要 daemon 崩溃后应用继续运行，使用 lifecycle=detached",
                stage: "validate");
        }

        // 接管类目标（window/pid/hwnd）默认 attached；只有真正由 VSP 启动的新实例才 ephemeral。
        bool attachByTarget =
            !string.IsNullOrWhiteSpace(windowTitle) || pid is not null || request.Hwnd is not null;
        string ownership = ResolveOwnership(
            request.Options.Ownership, request.Options.AttachOnly, lifecycle, attachByTarget);
        string closePolicy = ResolveClosePolicy(
            request.Options.ClosePolicy, request.Options.CloseOnRelease, ownership);
        bool detached = lifecycle == "detached" || ownership == "detached";

        long? hwnd = request.Hwnd;
        var s = new LaunchState
        {
            Path = path,
            WindowTitle = windowTitle,
            Arguments = arguments,
            WaitMs = waitMs,
            NewInstance = newInstance,
            EnsureDocument = ensureDocument,
            Place = place,
            Maximize = maximize,
            OnNoWindow = onNoWindow,
            Detached = detached,
            Fit = fit,
            Pid = pid,
            TargetHwnd = hwnd,
            PositionGuard = request.Options.PositionGuard,
            Takeover = request.Options.Takeover,
            AttachOnly = request.Options.AttachOnly,
            Ownership = ownership,
            ClosePolicy = closePolicy,
            OwnershipExplicit = !string.IsNullOrWhiteSpace(request.Options.Ownership),
            ClosePolicyExplicit = !string.IsNullOrWhiteSpace(request.Options.ClosePolicy),
            PositionGuardTtlMs = request.Options.PositionGuardTtlMs,
            RequestedCloseOnRelease = request.Options.CloseOnRelease,
            UserForeground = WindowManager.GetForegroundWindow(),
        };

        ResolveTarget(s);

        if (s.Window is not null)
        {
            TargetAccessPolicy.RequireAccessible(
                s.Window.Pid, s.Window.Hwnd, "launch_or_place_app", "window");
        }

        if (s.LaunchedPid > 0)
        {
            s.CandidateWindows.AddRange(_core.WindowOps.CollectCandidateWindows(s.LaunchedPid));

            if (s.Window is not null && s.Window.Pid != s.LaunchedPid)
            {
                s.ChildWindow = true;
                s.ParentPid = ProcessTree.ParentOf(s.Window.Pid);
            }
        }

        // 无窗口是合法结果：控制台/启动器/静默安装器本来就没有主窗口。
        // 不杀进程树、不把无窗口当失败：长任务（安装、构建）不能因为没等到窗口被杀。
        if (s.Window is null)
        {
            return BuildNoWindowView(s);
        }

        // 只有确实拿到窗口才挂载/校屏，避免为了跑一条控制台命令把虚拟屏挂起来。
        s.Display = _core._apps.EnsureDisplay();
        _core.LaunchFlowOps.TrackWindow(s);

        if (!s.AttachOnly)
        {
            PresentWindow(s);
            _core.LaunchFlowOps.EnsureDocumentReady(s);
        }

        return BuildView(s);
    }

    internal void ResolveTarget(LaunchState s)
    {
        if (s.TargetHwnd is { } target && target > 0)
        {
            ResolveByHwnd(s);
            return;
        }

        if (!string.IsNullOrWhiteSpace(s.WindowTitle))
        {
            ResolveByTitle(s);
            return;
        }

        if (s.Pid is not null)
        {
            ResolveByPid(s);
            return;
        }

        if (!string.IsNullOrWhiteSpace(s.Path))
        {
            ResolveByPath(s);
            return;
        }

        throw new ToolException(
            "E_INVALID_ARG", "path、window、pid 或 hwnd 至少提供一个");
    }

    internal void ResolveByHwnd(LaunchState s)
    {
        IntPtr hwnd = new(s.TargetHwnd!.Value);

        if (!NativeMethods.IsWindow(hwnd))
        {
            throw new ToolException(
                "E_WINDOW_NOT_FOUND",
                $"hwnd=0x{s.TargetHwnd.Value:X} 不是有效窗口",
                new JsonObject { ["hwnd"] = s.TargetHwnd.Value });
        }

        if (NativeMethods.GetAncestor(hwnd, NativeMethods.GaRoot) != hwnd)
        {
            throw new ToolException(
                "E_INVALID_ARG",
                $"hwnd=0x{s.TargetHwnd.Value:X} 是子控件，不是顶层窗口",
                new JsonObject { ["hwnd"] = s.TargetHwnd.Value },
                retryable: false,
                hint: "用 list_windows 取顶层窗口；子控件请用 click_ref/find_element",
                stage: "window");
        }

        int ownerPid = WindowManager.GetProcessId(hwnd);
        s.Window = WindowManager.FromHandle(hwnd)
            ?? throw new ToolException("E_WINDOW_NOT_FOUND", "窗口已失效");
        s.Pid = ownerPid;
        s.NewInstance = false;
        s.ExeName = Path.GetFileNameWithoutExtension(
            WindowManager.GetProcessPath(ownerPid) ?? string.Empty);
    }

    internal void ResolveByTitle(LaunchState s)
    {
        IReadOnlyList<WindowInfo> candidates = WindowManager.FindByTitleCandidates(s.WindowTitle!);

        if (candidates.Count == 0)
        {
            throw new ToolException("E_WINDOW_NOT_FOUND", $"找不到标题匹配的窗口: {s.WindowTitle}");
        }

        if (candidates.Count > 1)
        {
            // 只有唯一完全相等时才继续；否则把候选返回给模型，避免误接管用户窗口。
            List<WindowInfo> exact = candidates
                .Where(item => item.Title.Equals(s.WindowTitle, StringComparison.OrdinalIgnoreCase))
                .ToList();

            if (exact.Count != 1)
            {
                var list = new JsonArray();

                foreach (WindowInfo candidate in candidates.Take(10))
                {
                    list.Add((JsonNode)new JsonObject
                    {
                        ["hwnd"] = candidate.Hwnd.ToInt64(),
                        ["pid"] = candidate.Pid,
                        ["title"] = candidate.Title,
                    });
                }

                throw new ToolException(
                    "E_WINDOW_AMBIGUOUS",
                    $"标题匹配到 {candidates.Count} 个窗口，拒绝猜一个接管；请用 pid 精确指定",
                    new JsonObject
                    {
                        ["title"] = s.WindowTitle,
                        ["windows"] = list.DeepClone(),
                        ["candidates"] = list,
                    },
                    retryable: true,
                    hint: "传更完整的标题，或改用 pid 精确指定（details.windows 给出候选）",
                    stage: "window");
            }

            candidates = exact;
        }

        s.Window = candidates[0];

        // 显式指定窗口时按接管处理，不创建新实例。
        s.NewInstance = false;
    }

    internal void ResolveByPid(LaunchState s)
    {
        // 按 pid 接管是最精确的方式：UWP/单实例/多标签都绕开了标题歧义。
        // 普通应用有主窗口；UWP 的内容进程没有顶层窗口，只能反查 frame host。
        s.Window = WindowManager.FindMainWindow(s.Pid!.Value)
            ?? _core.UwpOps.FindUwpFrameForProcess(s.Pid!.Value)
            ?? throw new ToolException(
                "E_WINDOW_NOT_FOUND",
                $"pid={s.Pid} 没有可见主窗口",
                new JsonObject { ["pid"] = s.Pid });

        s.NewInstance = false;
        s.ExeName = _core.UwpOps.GetProcessName(s.Pid!.Value);

        if (s.Window!.Pid != s.Pid!.Value)
        {
            s.ContentPid = s.Pid!.Value;
            s.ContentPath = WindowManager.GetProcessPath(s.Pid!.Value);
        }
    }

    internal void ResolveByPath(LaunchState s)
    {
        bool hasDirectory = Path.IsPathRooted(s.Path!) ||
                            s.Path!.Contains('\\') ||
                            s.Path!.Contains('/');
        s.LaunchPath = hasDirectory ? _core._apps.ResolvePath(s.Path) : s.Path;
        _core._apps.EnsureAppAllowed(s.LaunchPath);

        if (File.Exists(s.LaunchPath) == false && hasDirectory)
        {
            throw new ToolException("E_APP_START", $"应用不存在: {s.LaunchPath}");
        }

        s.ExeName = Path.GetFileNameWithoutExtension(s.LaunchPath);
        if (s.NewInstance)
        {
            StartNewInstance(s);
        }
        else
        {
            LaunchOrReuse(s);
        }
    }

    internal void StartNewInstance(LaunchState s) => StartOps.StartNewInstance(s);

    internal void LaunchOrReuse(LaunchState s)
    {
        Process? running = _core.ProcessOps.FindRunningProcess(s.LaunchPath);
        s.HadRunningInstance = running is not null;

        if (running is not null)
        {
            s.LaunchedPid = running.Id;

            using (running)
            {
                try
                {
                    s.Window = _core.WindowOps.WaitForMainWindow(running, s.WaitMs);
                }
                catch (ToolException exception) when (
                    exception.Code is "E_WINDOW_TIMEOUT" or "E_APP_EXITED")
                {
                    // 已运行但没有主窗口（控制台/启动器）：如实返回，不杀进程。
                    s.Alive = !running.HasExited;
                    s.ExitCode = s.Alive ? null : TryExitCode(running);
                    s.CloseOnRelease = false;
                    s.Dedicated = false;
                    ApplyCleanupDefaults(s, vspOwned: false);
                    s.Warnings.Add(s.OnNoWindow == "kill"
                        ? "进程已在运行且没有可见主窗口；为免误杀既有进程，未执行 on_no_window=kill。"
                        : "进程已在运行但没有可见主窗口；已保留进程。");
                    return;
                }
            }

            s.Dedicated = false;
            ApplyCleanupDefaults(s, vspOwned: false);
        }
        else
        {
            var before = new HashSet<IntPtr>(
                WindowManager.ListTopLevel().Select(item => item.Hwnd));

            string? workingDirectory = Path.GetDirectoryName(s.LaunchPath);
            var startInfo = new ProcessStartInfo
            {
                FileName = s.LaunchPath,
                UseShellExecute = false,
                WorkingDirectory = string.IsNullOrEmpty(workingDirectory)
                    ? _core._session.Clients.CurrentCwd
                    : workingDirectory,
            };

            if (!string.IsNullOrWhiteSpace(s.Arguments))
            {
                startInfo.Arguments = s.Arguments;
            }

            Process process = AppProcessOps.Start(startInfo);

            int processId = process.Id;
            s.Started = true;
            s.LaunchedPid = processId;

            using (process)
            {
                int launchedContentPid;
                string launchedContentPath;
                bool console = AppProcessOps.IsConsoleImage(s.LaunchPath);
                s.Window = _core.WindowOps.WaitForNewWindow(
                    process, s.ExeName, before, s.WaitMs, out launchedContentPid, out launchedContentPath,
                    console ? 1200 : 5000, console);
                s.ContentPid = launchedContentPid;
                s.ContentPath = launchedContentPath;

                if (s.Window is null && process.HasExited)
                {
                    s.ExitCode = process.ExitCode;
                }
            }

            if (s.Window is null)
            {
                s.Alive = AppTermination.IsProcessAlive(processId);
                s.CloseOnRelease = false;
                s.Dedicated = false;
                ApplyCleanupDefaults(s, vspOwned: false);

                if (s.Alive && s.OnNoWindow == "kill")
                {
                    AppTermination.KillProcessTree(processId);
                    s.Alive = false;
                    s.Warnings.Add("进程已启动但没有可见窗口；按 on_no_window=kill 已终止。");
                }
                else
                {
                    s.Warnings.Add(
                        s.Alive
                            ? "进程已启动但没有可见窗口；已保留进程（未加入作业对象），不会随 daemon 退出被杀。"
                            : $"进程在窗口出现前已退出 (exit={s.ExitCode?.ToString() ?? "unknown"})。");
                }

                return;
            }

            s.CloseOnRelease = true;
            s.Dedicated = true;
            ApplyCleanupDefaults(s, vspOwned: true);
        }
    }


    internal static string ResolveOwnership(
        string? ownership, bool attachOnly, string lifecycle, bool attachByTarget = false) =>
        NormalizeOwnership(ownership) ??
        (attachOnly ? "attached"
            : lifecycle == "detached" ? "detached"
            : attachByTarget ? "attached"
            : "ephemeral");

    /// <summary>
    /// 根据“是否 VSP 新建的专用实例”落地默认 ownership/close_policy。
    /// 接管/复用/无窗口保持 attached+never；显式参数仍优先。
    /// </summary>
    internal static void ApplyCleanupDefaults(LaunchState s, bool vspOwned)
    {
        if (!vspOwned || s.Detached || s.AttachOnly)
        {
            s.Ownership = s.Detached ? "detached" : "attached";
            s.ClosePolicy = "never";
            s.CloseOnRelease = false;
            return;
        }

        if (!s.OwnershipExplicit)
        {
            s.Ownership = "ephemeral";
        }

        if (!s.ClosePolicyExplicit)
        {
            s.ClosePolicy = s.RequestedCloseOnRelease switch
            {
                true => "on_release",
                false => "never",
                null => s.Ownership == "ephemeral" ? "on_vsp_exit" : "never",
            };
        }

        s.CloseOnRelease = s.ClosePolicy is "on_release" or "on_vsp_exit";
    }

    internal static string? NormalizeOwnership(string? ownership)
    {
        if (string.IsNullOrWhiteSpace(ownership))
        {
            return null;
        }

        string normalized = ownership.Trim().ToLowerInvariant();

        return normalized switch
        {
            "attached" or "managed" or "ephemeral" or "detached" => normalized,
            _ => throw new ToolException(
                "E_INVALID_ARG",
                $"ownership 只能是 attached/managed/ephemeral/detached（收到 {ownership}）",
                retryable: false,
                stage: "validate"),
        };
    }

    internal static string ResolveClosePolicy(string? closePolicy, bool? closeOnRelease, string ownership)
    {
        if (!string.IsNullOrWhiteSpace(closePolicy))
        {
            string normalized = closePolicy.Trim().ToLowerInvariant();

            return normalized switch
            {
                "never" or "on_release" or "on_disconnect" or "on_daemon_exit" or "on_vsp_exit" =>
                    normalized,
                _ => throw new ToolException(
                    "E_INVALID_ARG",
                    $"close_policy 只能是 never/on_release/on_disconnect/on_daemon_exit/on_vsp_exit（收到 {closePolicy}）",
                    retryable: false,
                    stage: "validate"),
            };
        }

        if (closeOnRelease == true)
        {
            return "on_release";
        }

        if (closeOnRelease == false)
        {
            return "never";
        }

        return ownership == "ephemeral" ? "on_vsp_exit" : "never";
    }

    internal void PresentWindow(LaunchState s)
    {
        s.PreviousForeground = s.UserForeground;

        bool dialog = WindowClassification.IsDialogWindow(
            s.Window!.Hwnd, s.Tracked?.Hwnd ?? IntPtr.Zero);

        bool placementSucceeded = true;

        if (s.Place)
        {
            placementSucceeded = s.Maximize && !dialog
                ? WindowManager.MoveAndMaximize(
                    s.Window.Hwnd, s.Display.X, s.Display.Y, s.Display.Width, s.Display.Height)
                : WindowManager.MoveResize(
                    s.Window.Hwnd, s.Display.X, s.Display.Y, s.Display.Width, s.Display.Height);
        }

        if (dialog && s.Maximize)
        {
            s.Warnings.Add("dialog_not_maximized");
        }

        // 应用启动/会话恢复可能在稍后多次激活自己；同步归还一次，再持续观察一小段时间。
        Thread.Sleep(500);
        _core._focus.RestoreForeground(s.PreviousForeground);
        _core._focus.StartFocusGuard(s.PreviousForeground);
        s.Maximized = s.Place && s.Maximize &&
                      WindowManager.WaitForZoomed(s.Window!.Hwnd, TimeSpan.FromSeconds(2));
        Thread.Sleep(300);
        s.After = WindowManager.FromHandle(s.Window!.Hwnd);
        (int Left, int Top, int Width, int Height) visibleBefore =
            WindowManager.GetVisibleBounds(s.Window.Hwnd);
        s.RequestedBounds = ToOptionalBounds(visibleBefore);
        s.AppliedBounds = s.RequestedBounds;

        if (s.Place && s.Fit == "clamp" &&
            (visibleBefore.Width > s.Display.Width || visibleBefore.Height > s.Display.Height))
        {
            int width = Math.Min(visibleBefore.Width, s.Display.Width);
            int height = Math.Min(visibleBefore.Height, s.Display.Height);

            WindowManager.MoveResize(s.Window.Hwnd, s.Display.X, s.Display.Y, width, height);
            s.Maximized = false;
            s.After = WindowManager.FromHandle(s.Window.Hwnd);
            (int Left, int Top, int Width, int Height) visibleAfter =
                WindowManager.GetVisibleBounds(s.Window.Hwnd);
            s.AppliedBounds = ToOptionalBounds(visibleAfter);
            s.FitAdjusted = visibleAfter.Width != visibleBefore.Width ||
                            visibleAfter.Height != visibleBefore.Height;

            if (s.Tracked is not null)
            {
                // clamp 只更新当前窗口的 CurrentPlacement；OriginalPlacement 必须保持接管前的位置。
                TrackedWindow window = s.Tracked.GetOrAddWindow(
                    s.Window.Hwnd,
                    s.Window.Title,
                    s.Window.ClassName,
                    dialog,
                    s.Display.DeviceName);
                window.CurrentPlacement = WindowManager.GetPlacement(s.Window.Hwnd);
                window.CurrentSaved = true;
            }

            if (visibleAfter.Width > s.Display.Width || visibleAfter.Height > s.Display.Height)
            {
                s.Warnings.Add(
                    $"窗口 {visibleAfter.Width}×{visibleAfter.Height} 仍超过虚拟屏（可能受最小尺寸限制）；读取时使用 on_out_of_bounds=clip");
            }
            else
            {
                s.Warnings.Add($"窗口已缩到虚拟屏 {width}×{height} 内");
            }
        }

        if (s.Place)
        {
            bool iconic = WindowManager.IsMinimized(s.Window.Hwnd);
            bool onDisplay = AppWindowOps.IsOnDisplay(s.Display, s.Window.Hwnd);
            bool maximizedOk = !s.Maximize || dialog || WindowManager.WaitForZoomed(
                s.Window.Hwnd, TimeSpan.FromMilliseconds(200));

            // 非最大化：只要窗口仍可见且在工作区内就算放置成功。
            // 不能要求左上角精确等于工作区原点——很多应用会拒绝移动或自动约束位置。
            s.Placed = !iconic && onDisplay && (s.Maximize && !dialog ? maximizedOk : true);

            if (s.Place && !placementSucceeded && s.Placed == true)
            {
                s.Warnings.Add("SetWindowPos 返回失败，但窗口仍在工作区内；继续按当前位置操作");
            }

            if (s.Placed == false)
            {
                bool higher = AppWindowOps.IsTargetHigherIntegrity(s.Window.Pid);

                // 打包版应用/启动期会拒绝第一次放置；稍后重试一次“归位”通常能成功。
                // 只有同完整性目标才尝试，避免把 UIPI 失败伪装成成功。
                if (!higher && TryMoveWindowOnDisplay(s.Display, s.Window))
                {
                    s.Placed = true;
                    s.PlacementError = null;
                    s.Warnings.Add("placement_fallback=ensure_on_display");
                    s.After = WindowManager.FromHandle(s.Window.Hwnd) ?? s.After;
                    (int Left, int Top, int Width, int Height) fallbackVisible =
                        WindowManager.GetVisibleBounds(s.Window.Hwnd);
                    s.RequestedBounds = ToOptionalBounds(fallbackVisible);
                    s.AppliedBounds = s.RequestedBounds;
                }
                else
                {
                    s.PlacementError = higher ? "E_UIPI" : "E_TARGET_OFFSCREEN";
                    s.Warnings.Add(higher
                        ? "放置未生效：目标完整性高于服务端（UIPI）；使用相同权限代理或 elevated broker"
                        : "放置未生效：窗口仍不在工作区（可能被应用/UIPI 拒绝）");
                }
            }
        }

        _core._session.SaveState();

        if (!s.Place)
        {
            s.Warnings.Add("place=false：窗口未移到虚拟屏；若它不在虚拟屏内，输入工具会拒绝操作");
        }


        if (s.LaunchWarning is not null)
        {
            s.Warnings.Add(s.LaunchWarning);
        }
        else if (AppProcessOps.LooksLikeRestoredNotepadTitle(
                     s.ExeName, s.Started, s.Arguments, s.After?.Title ?? s.Window!.Title))
        {
            s.Warnings.Add(
                "记事本可能恢复了上次会话的标签；请先用 snapshot 确认标题，或传 args 指定文件");
        }

        if (s.Place && s.Placed == false)
        {
            var candidates = new JsonArray();

            foreach (WindowInfo candidate in s.CandidateWindows.Take(16))
            {
                candidates.Add((JsonNode)new JsonObject
                {
                    ["hwnd"] = candidate.Hwnd.ToInt64(),
                    ["pid"] = candidate.Pid,
                    ["class"] = candidate.ClassName,
                    ["title"] = candidate.Title,
                    ["child"] = candidate.Pid != s.LaunchedPid,
                });
            }

            throw new ToolException(
                s.PlacementError!,
                s.PlacementError == "E_UIPI"
                    ? "放置未生效：目标完整性高于服务端（UIPI）"
                    : "放置未生效：窗口仍不在工作区",
                new JsonObject
                {
                    ["hwnd"] = s.Window.Hwnd.ToInt64(),
                    ["pid"] = s.Window.Pid,
                    ["requested"] = new JsonObject
                    {
                        ["x"] = s.Display.X,
                        ["y"] = s.Display.Y,
                        ["width"] = s.Display.Width,
                        ["height"] = s.Display.Height,
                    },
                    ["applied"] = s.AppliedBounds is { } applied
                        ? new JsonObject
                        {
                            ["x"] = applied.X,
                            ["y"] = applied.Y,
                            ["width"] = applied.Width,
                            ["height"] = applied.Height,
                        }
                        : null,
                    ["target_elevated"] = AppWindowOps.IsTargetHigherIntegrity(s.Window.Pid),
                    ["candidate_windows"] = candidates,
                },
                retryable: false,
                hint: s.PlacementError == "E_UIPI"
                    ? "以相同权限运行代理，或使用 physical 模式 + 窄口 elevated broker/UIAccess"
                    : "确认窗口不在最小化状态，或改用 attach_only/place=false 后再定位",
                stage: "window");
        }
    }


    private static int? TryExitCode(Process process)
    {
        try
        {
            return process.HasExited ? process.ExitCode : null;
        }
        catch (Exception)
        {
            return null;
        }
    }

    /// <summary>
    /// 放置失败后的兜底：等应用完成启动后最多重试 3 次，把窗口移/缩回工作区。
    /// 与 ensure_on_display(move) 的行为一致，但不要求调用方再发一次工具调用。
    /// </summary>
    private static bool TryMoveWindowOnDisplay(DisplayInfo display, WindowInfo window)
    {
        if (window.Hwnd == IntPtr.Zero || !NativeMethods.IsWindow(window.Hwnd))
        {
            return false;
        }

        for (int attempt = 0; attempt < 3; attempt++)
        {
            if (NativeMethods.IsZoomed(window.Hwnd))
            {
                // 最大化窗口先还原，否则 SetWindowPos 的尺寸/位置可能被窗口状态覆盖。
                NativeMethods.ShowWindow(window.Hwnd, NativeMethods.SwRestore);
                Thread.Sleep(60);
            }

            (int Left, int Top, int Width, int Height) visible =
                WindowManager.GetVisibleBounds(window.Hwnd);

            if (visible.Width <= 0 || visible.Height <= 0)
            {
                Thread.Sleep(200);
                continue;
            }

            if (visible.Width > display.Width || visible.Height > display.Height)
            {
                WindowManager.MoveResize(
                    window.Hwnd, display.X, display.Y,
                    Math.Min(visible.Width, display.Width),
                    Math.Min(visible.Height, display.Height));
            }
            else
            {
                int x = Math.Clamp(
                    visible.Left, display.X,
                    Math.Max(display.X, display.X + display.Width - visible.Width));
                int y = Math.Clamp(
                    visible.Top, display.Y,
                    Math.Max(display.Y, display.Y + display.Height - visible.Height));
                WindowManager.MoveTo(window.Hwnd, x, y);
            }

            Thread.Sleep(200);

            if (AppWindowOps.IsOnDisplay(display, window.Hwnd) &&
                !WindowManager.IsMinimized(window.Hwnd))
            {
                return true;
            }
        }

        return false;
    }

    private static OptionalBoundsView ToOptionalBounds(
        (int Left, int Top, int Width, int Height) bounds) =>
        bounds.Width <= 0 || bounds.Height <= 0
            ? new OptionalBoundsView(null, null, null, null)
            : new OptionalBoundsView(bounds.Left, bounds.Top, bounds.Width, bounds.Height);

    internal LaunchOrPlaceView BuildNoWindowView(LaunchState s)
    {
        int pid = s.Pid ?? s.LaunchedPid;

        if (string.Equals(s.OnNoWindow, "fail", StringComparison.OrdinalIgnoreCase))
        {
            var candidates = new JsonArray();

            foreach (WindowInfo candidate in s.CandidateWindows.Take(16))
            {
                candidates.Add((JsonNode)new JsonObject
                {
                    ["hwnd"] = candidate.Hwnd.ToInt64(),
                    ["pid"] = candidate.Pid,
                    ["class"] = candidate.ClassName,
                    ["title"] = candidate.Title,
                    ["child"] = candidate.Pid != s.LaunchedPid,
                });
            }

            throw new ToolException(
                "E_NO_WINDOW",
                "目标进程没有可见窗口",
                new JsonObject
                {
                    ["pid"] = pid,
                    ["alive"] = s.Alive,
                    ["exit_code"] = s.ExitCode,
                    ["candidate_windows"] = candidates,
                    ["next_action"] = s.Alive
                        ? "wait_for(process) / get_processes，或稍后用 hwnd/pid 重新 attach"
                        : "进程已退出；检查启动参数或日志",
                },
                retryable: false,
                hint: "查看 candidate_windows；安装器引导器通常会拉起子进程 UI",
                stage: "launch");
        }

        var candidateViews = s.CandidateWindows
            .Take(16)
            .Select(window => new LaunchCandidateView(
                window.Hwnd.ToInt64(),
                window.Pid,
                window.ClassName,
                window.Title,
                window.Pid != s.LaunchedPid,
                window.Pid == s.LaunchedPid ? null : ProcessTree.ParentOf(window.Pid)))
            .ToList();

        return new LaunchOrPlaceView(
            s.Started,
            s.NewInstance,
            !s.Started,
            Maximized: false,
            CloseOnRelease: false,
            Hwnd: 0,
            Pid: pid,
            Title: string.Empty,
            DocumentReady: null,
            DocumentReadyReason: "no_window",
            EnsureDocument: s.EnsureDocument,
            Bounds: new OptionalBoundsView(null, null, null, null),
            Warnings: s.Warnings.Count > 0 ? s.Warnings : null,
            Profile: s.TempProfile,
            Hint: "目标进程没有可见窗口；已保留进程。用 get_processes 查看，或 wait_for(process) 等它退出。",
            Dialogs: [])
        {
            Window = false,
            Alive = s.Alive,
            ExitCode = s.ExitCode,
            Detached = s.Detached,
            CandidateWindows = candidateViews.Count > 0 ? candidateViews : null,
        };
    }

    internal LaunchOrPlaceView BuildView(LaunchState s)
    {
        var dialogs = new List<LaunchDialogView>();

        foreach (WindowInfo dialog in WindowManager.ListOwnedWindows(s.Window!.Pid, s.Window!.Hwnd))
        {
            dialogs.Add(new LaunchDialogView(dialog.Hwnd.ToInt64(), dialog.Title, dialog.ClassName));
        }

        var candidateViews = s.CandidateWindows
            .Take(16)
            .Select(window => new LaunchCandidateView(
                window.Hwnd.ToInt64(),
                window.Pid,
                window.ClassName,
                window.Title,
                window.Pid != s.LaunchedPid,
                window.Pid == s.LaunchedPid ? null : ProcessTree.ParentOf(window.Pid)))
            .ToList();

        return new LaunchOrPlaceView(
            s.Started,
            s.NewInstance,
            !s.Started,
            s.Maximized,
            s.Tracked?.CloseWindowOnRelease ?? s.CloseOnRelease,
            s.Window!.Hwnd.ToInt64(),
            s.Window!.Pid,
            s.After?.Title ?? s.Window!.Title,
            s.DocumentReady,
            s.DocumentReason,
            s.EnsureDocument,
            s.After is null
                ? new OptionalBoundsView(null, null, null, null)
                : new OptionalBoundsView(s.After.Rect.Left, s.After.Rect.Top, s.After.Width, s.After.Height),
            s.Warnings.Count > 0 ? s.Warnings : null,
            s.TempProfile,
            !s.NewInstance && s.HadRunningInstance
                ? s.Tracked?.CloseWindowOnRelease == true
                    ? "已复用本会话已启动的窗口；release_environment 会关闭它"
                    : "已接管现有窗口；关闭调试后只归位、不关闭该应用"
                : null,
            dialogs)
        {
            Detached = s.Tracked?.Detached ?? s.Detached,
            FitAdjusted = s.FitAdjusted,
            RequestedBounds = s.RequestedBounds,
            AppliedBounds = s.AppliedBounds,
            Placed = s.Placed,
            PlacementError = s.PlacementError,
            CandidateWindows = candidateViews.Count > 0 ? candidateViews : null,
            Child = s.ChildWindow ? true : null,
            ParentPid = s.ParentPid,
        };
    }
}

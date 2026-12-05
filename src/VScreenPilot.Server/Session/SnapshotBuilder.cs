using System.Text.Json.Nodes;
using VScreenPilot.Apps;
using VScreenPilot.Platform.Displays;
using VScreenPilot.Infrastructure;
using VScreenPilot.Server.Infrastructure;
using VScreenPilot.Interop;
using VScreenPilot.Json;
using VScreenPilot.Ui;
using VScreenPilot.Perception;
using VScreenPilot.Uia;
using VScreenPilot.Views;
using VScreenPilot.Platform.Windows;
using VScreenPilot.Errors;

namespace VScreenPilot.Session;

/// <summary>快照的规模限制。</summary>
internal sealed record SnapshotLimits(
    int MaxDepth, int MaxNodes, bool InteractiveOnly, bool IncludeValues);

/// <summary>快照的输出选项。</summary>
internal sealed record SnapshotOptions(
    int? Pid, double Scale, bool IncludeScreenshot, bool Annotate,
    bool SemanticOnly = false, string RootStrategy = "auto", int? TimeBudgetMs = null);

/// <summary>snapshot 请求。</summary>
internal sealed record UiSnapshotRequest(SnapshotLimits Limits, SnapshotOptions Options);

internal sealed record SnapshotResult(
    SnapshotView Data, byte[]? Png, byte[]? PreviewPng, JsonObject? PreviewMeta);

/// <summary>快照构建所需的最小宿主接口；由 <see cref="SessionManager"/> 实现。</summary>
internal sealed record SnapshotStateContext(
    UiaHost Uia,
    ElementRefStore Refs,
    Func<string> SnapshotId,
    Func<int> RefCapacity,
    MetricsRegistry Metrics,
    Func<IntPtr, string> BeginSnapshot,
    Func<UiaElementInfo, IntPtr, string> RegisterElement);

internal sealed record SnapshotAppContext(
    Func<DisplayInfo> EnsureDisplay,
    Action PruneApps,
    Func<int?, TrackedApp?> FindApp,
    Action<DisplayInfo, IntPtr, string> RequireOnDisplay,
    Func<IReadOnlyList<TrackedApp>> OwnedApps,
    Func<TrackedApp, bool> IsLive);

internal sealed record SnapshotCaptureContext(
    Func<int, int, int, int, (byte[] Bgra, int Width, int Height)> CaptureRegion,
    Func<double, double, CaptureResult> CaptureForSnapshot,
    Func<Func<bool>> CancellationProbe);

/// <summary>快照：环境确认、语义树、弹窗、前台、可选截图与脱敏。</summary>
internal sealed class SnapshotBuilder : IDisposable
{
    internal readonly SnapshotStateContext _state;
    internal readonly SnapshotAppContext _apps;
    internal readonly SnapshotCaptureContext _capture;
    internal readonly SemaphoreSlim _snapshotGate = new(1, 1);

    internal readonly SnapshotSectionOps Sections;
    internal readonly SnapshotConvertOps ConvertOps;
    internal readonly SnapshotScreenshotOps ScreenshotOps;

    internal JsonObject ConvertTreeNode(UiaTreeNode node, IntPtr hwnd, ref string rootRef) =>
        ConvertOps.ConvertTreeNode(node, hwnd, ref rootRef);

    public SnapshotBuilder(SnapshotStateContext state, SnapshotAppContext apps, SnapshotCaptureContext capture)
    {
        Sections = new SnapshotSectionOps(this);
        ConvertOps = new SnapshotConvertOps(this);
        ScreenshotOps = new SnapshotScreenshotOps(this);
        _state = state;
        _apps = apps;
        _capture = capture;
    }

    public void Dispose() => _snapshotGate.Dispose();

    /// <summary>
    /// 一次调用完成“环境 + 语义树 + 弹窗 + 前台 + 可选截图”。
    /// 相比 get_environment + get_ui_tree + find_element 的三次往返，token 和延迟都更低。
    /// </summary>
    public SnapshotResult Snapshot(UiSnapshotRequest request)
    {
        // snapshot 之间串行：保证 generation 提交顺序与调用顺序一致。
        // 注意这里不持 _refGate——建树（最多 3s）和截图都不能阻塞 ref 解析。
        // 必须带超时：卡死的 UIA provider 可能让上一个 snapshot 永不返回。
        if (!_snapshotGate.Wait(TimeSpan.FromSeconds(5)))
        {
            throw new ToolException(
                "E_BUSY",
                "上一个 snapshot 仍在执行，等待 5s 未释放",
                new JsonObject { ["retry_after_ms"] = 500 },
                retryable: true,
                hint: "稍后重试；若持续发生，先用 get_log 检查 UIA provider 是否卡死",
                stage: "snapshot");
        }

        try
        {
            return SnapshotCore(request);
        }
        finally
        {
            _snapshotGate.Release();
        }
    }

    private SnapshotResult SnapshotCore(UiSnapshotRequest request)
    {
        int? pid = request.Options.Pid;
        int maxDepth = request.Limits.MaxDepth;
        bool interactiveOnly = request.Limits.InteractiveOnly;
        int maxNodes = request.Limits.MaxNodes;
        bool includeValues = request.Limits.IncludeValues;
        bool includeScreenshot = request.Options.IncludeScreenshot;
        double scale = request.Options.Scale;
        bool annotate = request.Options.Annotate;
        bool semanticOnly = request.Options.SemanticOnly && !includeScreenshot;
        DisplayInfo display;

        if (semanticOnly)
        {
            IReadOnlyList<DisplayInfo> displays = DisplayTopology.List();
            DisplayInfo? primary = null;

            foreach (DisplayInfo candidate in displays)
            {
                if (candidate.Primary)
                {
                    primary = candidate;
                    break;
                }
            }

            display = primary
                ?? (displays.Count > 0
                    ? displays[0]
                    : new DisplayInfo(string.Empty, string.Empty, string.Empty, false, true, 0, 0, 1920, 1080, 60, 96));
        }
        else
        {
            display = _apps.EnsureDisplay();
        }
        _apps.PruneApps();
        TrackedApp app = _apps.FindApp(pid)
            ?? throw new ToolException(
                "E_NO_TARGET",
                pid is null
                    ? "没有已接管的应用窗口，请先 launch_or_place_app"
                    : $"pid={pid} 不是本会话中存活的应用",
                new JsonObject { ["pid"] = pid });

        (IntPtr hwnd, string rootReason) = RootSelector.Select(app, request.Options.RootStrategy);

        if (!semanticOnly)
        {
            _apps.RequireOnDisplay(display, hwnd, "snapshot");
        }

        int depth = Math.Clamp(maxDepth, 1, 10);
        int nodes = Math.Clamp(maxNodes, 1, Math.Min(1024, _state.RefCapacity()));
        long started = Environment.TickCount64;
        bool blockedByUipi = TargetAccessPolicy.IsHigherIntegrity(app.Pid);

        UiaTreeResult result;
        bool emptyRetried;
        bool effectiveInteractiveOnly;

        if (blockedByUipi)
        {
            // UIPI 下子控件不可读；不要做“空树重试”浪费 200ms。截图仍继续。
            emptyRetried = false;
            effectiveInteractiveOnly = interactiveOnly;
            result = _state.Uia.BuildTree(
                new UiTreeRequest(
                    hwnd, string.Empty, depth, false, nodes,
                    TimeBudgetMs: Math.Clamp(request.Options.TimeBudgetMs ?? 3000, 100, 60_000)),
                _capture.CancellationProbe());
        }
        else
        {
            result = Sections.BuildTree(
                hwnd, depth, nodes, interactiveOnly,
                Math.Clamp(request.Options.TimeBudgetMs ?? 3000, 100, 60_000),
                out emptyRetried, out effectiveInteractiveOnly);
        }

        if (blockedByUipi && result.Root is null)
        {
            // UIPI 下 provider 可能连根都拒绝；仍然返回 root-only 树 + 截图。
            result = BuildBlockedRoot(hwnd, app);
        }

        Sections.RequireRoot(result);

        string rootRef = string.Empty;
        JsonObject tree;
        string snapshotId;

        lock (_state.Refs.SyncRoot)
        {
            snapshotId = _state.BeginSnapshot(hwnd);
            tree = ConvertTreeNode(result.Root!, hwnd, ref rootRef);
        }

        string text = SnapshotTextFormatter.Render(tree, includeValues);
        int redactions = 0;
        text = PrivacyRedactor.RedactEmails(text, ref redactions);

        var context = new SnapshotBuildContext(
            display, app, hwnd, depth, nodes, result, snapshotId, rootRef, tree, text,
            started, effectiveInteractiveOnly, emptyRetried, rootReason, semanticOnly, blockedByUipi);
        JsonObject data = CreateSnapshotData(context, ref redactions);

        Sections.BuildDialogs(app, hwnd, data, ref redactions);
        Sections.BuildWindowsAndForeground(data);

        (byte[]? png, byte[]? previewPng, JsonObject? previewMeta) =
            ScreenshotOps.BuildScreenshot(data, tree, display, includeScreenshot, annotate, scale);

        ApplyRedactions(data, ref redactions);

        return new SnapshotResult(ConvertOps.ToView(data), png, previewPng, previewMeta);
    }

    private static UiaTreeResult BuildBlockedRoot(IntPtr hwnd, TrackedApp app)
    {
        WindowInfo? info = WindowManager.FromHandle(hwnd);
        int left = info?.Rect.Left ?? 0;
        int top = info?.Rect.Top ?? 0;
        int right = info?.Rect.Right ?? 0;
        int bottom = info?.Rect.Bottom ?? 0;

        var root = new UiaTreeNode
        {
            Info = new UiaElementInfo(
                string.Empty,
                info?.Title ?? app.Title,
                string.Empty,
                500,
                "Window",
                left,
                top,
                right,
                bottom,
                Enabled: true,
                Offscreen: false,
                app.Pid,
                info?.ClassName ?? string.Empty),
        };

        return new UiaTreeResult(root, 1, 0, 0, false, "uipi_blocked", 0, 0);
    }

    private sealed record SnapshotBuildContext(
        DisplayInfo Display,
        TrackedApp App,
        IntPtr Hwnd,
        int Depth,
        int Nodes,
        UiaTreeResult Result,
        string SnapshotId,
        string RootRef,
        JsonObject Tree,
        string Text,
        long Started,
        bool EffectiveInteractiveOnly,
        bool EmptyRetried,
        string RootReason,
        bool SemanticOnly,
        bool BlockedByUipi);

    private JsonObject CreateSnapshotData(SnapshotBuildContext context, ref int redactions)
    {
        var data = new JsonObject
        {
            ["snapshot_id"] = context.SnapshotId,
            ["root_ref"] = context.RootRef,
            ["tree"] = context.Tree,
            ["text"] = context.Text,
            ["nodes"] = context.Result.Nodes,
            ["visited"] = context.Result.Visited,
            ["pruned"] = context.Result.Pruned,
            ["truncated"] = context.Result.Truncated,
            ["interactive_only"] = context.EffectiveInteractiveOnly,
            ["max_depth"] = context.Depth,
            ["max_nodes_effective"] = context.Nodes,
            ["ref_capacity"] = _state.RefCapacity(),
            ["root_reason"] = context.RootReason,
            ["semantic_only"] = context.SemanticOnly,
            ["on_display"] = !context.SemanticOnly,
            ["elapsed_ms"] = Math.Round((double)(Environment.TickCount64 - context.Started), 1),
            ["window"] = new JsonObject
            {
                ["hwnd"] = context.Hwnd.ToInt64(),
                ["pid"] = context.App.Pid,
                ["title"] = PrivacyRedactor.RedactEmails(
                    WindowManager.GetTitle(context.Hwnd), ref redactions),
                ["exe"] = context.App.ExePath,
            },
        };

        if (redactions > 0)
        {
            data["privacy_redactions"] = redactions;
        }

        if (context.EmptyRetried)
        {
            data["empty_retry"] = true;
        }

        if (context.BlockedByUipi)
        {
            data["blocked_reason"] = "uipi";
            data["nodes"] = 0;
        }

        if (context.Result.Nodes <= 1)
        {
            data["empty_reason"] = context.Result.Reason
                ?? (context.Result.Visited <= 1
                    ? "root_only"
                    : context.Result.Pruned > 0 ? "pruned_all" : "uia_busy");
        }

        _state.Metrics.RecordSnapshot(context.Result.Nodes);

        if (context.Nodes > Math.Min(1024, _state.RefCapacity()))
        {
            data["max_nodes_clamped"] = true;
        }

        if (context.Result.Reason is not null)
        {
            data["truncated_reason"] = context.Result.Reason;
        }

        return data;
    }

    private static void ApplyRedactions(JsonObject data, ref int redactions)
    {
        if (redactions > 0)
        {
            data["privacy_redactions"] = redactions;
        }

        PrivacyRedactor.RedactJsonStrings(data, ref redactions);

        if (redactions > 0)
        {
            data["privacy_redactions"] = redactions;
        }
    }
}

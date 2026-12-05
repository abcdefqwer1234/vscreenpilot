using System.Runtime.InteropServices;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using VScreenPilot.Platform.Displays;
using VScreenPilot.Apps;
using VScreenPilot.Interop;
using VScreenPilot.Ui;
using VScreenPilot.Uia;
using VScreenPilot.Views;
using VScreenPilot.Platform.Windows;
using VScreenPilot.Errors;

namespace VScreenPilot.Session;

/// <summary>find_element 所需的最小宿主接口。</summary>
internal sealed record ElementFinderContext(
    Func<int?, TrackedApp?> FindApp,
    Func<DisplayInfo> EnsureDisplay,
    Action<DisplayInfo, IntPtr, string> RequireOnDisplay,
    UiaHost Uia,
    Func<string> EnsureSnapshot,
    Func<UiaElementInfo, IntPtr, string> RegisterElement,
    Func<string, DisplayInfo, (UiaElementHandle Handle, IntPtr Hwnd)> ResolveContainer,
    Func<IntPtr, string> BeginSnapshotAt,
    Action<IntPtr> SetSnapshotRoot,
    Func<SnapshotMeta?> SnapshotMeta);

/// <summary>find_element 的查询参数。</summary>
internal sealed record FindQuery(
    string? Name,
    string? ControlType,
    string? AutomationId,
    string NameMatch,
    int Index,
    bool All,
    int MaxResults,
    bool IncludeOffscreen,
    int? Pid,
    string? Role = null,
    string Prefer = "auto",
    string? Within = null,
    bool NewSnapshot = false,
    string Scope = "app",
    string RootStrategy = "auto",
    string Backend = "auto",
    string Freshness = "live",
    bool Refresh = false,
    int QuietMs = 100,
    bool IncludeValues = false);

/// <summary>查找范围（ApplyRole 之后的过滤条件）。</summary>
internal sealed record FindScope(string? ControlType, string? AutomationId, int Limit);

/// <summary>一次查找的候选与结果。</summary>
internal sealed record FindResultSet(
    List<(UiaElementInfo Info, IntPtr Hwnd)> Candidates,
    List<UiaElementInfo> Matches,
    IntPtr Hwnd,
    bool Truncated,
    bool OutsideSnapshot = false,
    IReadOnlyList<FindSourceView>? Sources = null,
    IReadOnlyDictionary<UiaElementInfo, IntPtr>? HwndByInfo = null);

/// <summary>find_element：跨主窗口/弹窗查找、MSAA 回退、排序与 ref 登记。</summary>
internal sealed class ElementFinder
{
    private readonly ElementFinderContext _host;
    private readonly ElementValueReader _values;

    public ElementFinder(ElementFinderContext host)
    {
        _host = host;
        _values = new ElementValueReader(host.Uia);
    }

    public object Find(FindQuery query)
    {
        query = query with { NewSnapshot = query.NewSnapshot || query.Refresh };
        query = query with { Backend = NormalizeBackend(query.Backend) };

        if (query.Backend == "win32" && string.IsNullOrWhiteSpace(query.Within))
        {
            throw new ToolException(
                "E_INVALID_ARG",
                "backend=win32 仅在 within 指定父窗口时可用",
                new JsonObject { ["backend"] = "win32" },
                retryable: false,
                hint: "改用 backend=auto/uia/msaa，或传 within");
        }

        DisplayInfo display = _host.EnsureDisplay();

        (string? controlType, string? automationId) =
            ApplyRole(query.Role, query.ControlType, query.AutomationId);
        (UiaNameMatch mode, string preferMode) = ParseQuery(query.NameMatch, query.Prefer, query.Name);

        int limit = ResolveLimit(query, preferMode);
        var scope = new FindScope(controlType, automationId, limit);
        string scopeMode = NormalizeScope(query.Scope);
        IntPtr rootHwnd = ResolveRootHwnd(query.Pid, query.RootStrategy);

        if (query.NewSnapshot && rootHwnd == IntPtr.Zero)
        {
            throw NoTarget(query.Pid);
        }

        if (query.NewSnapshot)
        {
            _host.BeginSnapshotAt(rootHwnd);
        }

        FindResultSet found;

        if (!string.IsNullOrWhiteSpace(query.Within))
        {
            (UiaElementHandle container, IntPtr containerHwnd) =
                _host.ResolveContainer(query.Within, display);

            using (container)
            {
                if (query.Pid is not null &&
                    WindowManager.GetProcessId(containerHwnd) != query.Pid.Value)
                {
                    throw new ToolException(
                        "E_INVALID_ARG",
                        "within 容器与 pid 不属于同一进程",
                        new JsonObject
                        {
                            ["within"] = query.Within,
                            ["pid"] = query.Pid,
                            ["container_pid"] = WindowManager.GetProcessId(containerHwnd),
                        });
                }

                if (query.Backend == "win32")
                {
                    found = FindWithWin32(containerHwnd, query, mode, scope);
                }
                else if (query.Backend == "msaa")
                {
                    throw new ToolException(
                        "E_INVALID_ARG",
                        "backend=msaa 暂不支持 within 子树；请省略 within 或改用 backend=uia",
                        new JsonObject { ["within"] = query.Within },
                        retryable: false,
                        hint: "MSAA 旧对话框通常不需要 within；直接按窗口查找即可");
                }
                else
                {
                    UiaFindResult result = container.FindDescendants(
                        query.Name, mode, controlType, automationId, scope.Limit,
                        useCache: !string.Equals(
                            query.Freshness, "cached", StringComparison.OrdinalIgnoreCase));
                    var candidates = result.Items
                        .Select(item => (Info: item, Hwnd: containerHwnd))
                        .ToList();
                    List<UiaElementInfo> matches = query.IncludeOffscreen
                        ? result.Items
                        : result.Items
                            .Where(item => !item.Offscreen && item.Width > 0 && item.Height > 0)
                            .ToList();

                    found = new FindResultSet(candidates, matches, containerHwnd, result.Truncated);
                }
            }
        }
        else
        {
            IntPtr hwnd = ResolveWindow(query.Pid);
            IntPtr restrict = scopeMode == "snapshot" && rootHwnd != IntPtr.Zero
                ? rootHwnd
                : IntPtr.Zero;
            found = FindMatches(hwnd, query, mode, scope, restrict);
        }

        if (found.Matches.Count == 0)
        {
            throw new ToolException(
                "E_ELEMENT_NOT_FOUND",
                "未找到匹配控件",
                new JsonObject
                {
                    ["name"] = query.Name,
                    ["name_match"] = query.NameMatch,
                    ["control_type"] = controlType,
                    ["automation_id"] = automationId,
                    ["role"] = query.Role,
                    ["within"] = query.Within,
                });
        }

        // find_element 属于“当前快照”：不推进代际，避免让刚拿到的 ref 立刻失效。
        string snapshotId = _host.EnsureSnapshot();
        SnapshotMeta? meta = _host.SnapshotMeta();

        if (meta is null || meta.RootHwnd == IntPtr.Zero)
        {
            _host.SetSnapshotRoot(rootHwnd);
            meta = _host.SnapshotMeta();
        }

        found = Enrich(found, meta);
        found = found with
        {
            Matches = SortMatches(found.Matches, preferMode, found.Candidates, meta, found.Hwnd),
        };

        var warnings = new List<string>();
        bool? stable = null;

        if (string.Equals(query.Freshness, "stable", StringComparison.OrdinalIgnoreCase))
        {
            stable = CheckStable(found, query, warnings);
        }

        IReadOnlyDictionary<string, ValueReadResult> values = query.IncludeValues
            ? ReadValues(found, query)
            : EmptyValues;

        return query.All
            ? BuildAllView(
                query, found, preferMode, snapshotId, meta, scopeMode, stable, warnings, values)
            : BuildSingleView(
                query, found, preferMode, snapshotId, meta, scopeMode, stable, warnings, values);
    }

    private static string NormalizeScope(string? scope)
    {
        string normalized = (scope ?? "app").Trim().ToLowerInvariant();

        return normalized switch
        {
            "app" => "app",
            "snapshot" => "snapshot",
            _ => throw new ToolException(
                "E_INVALID_ARG", $"未知 scope: {scope}（可选 app/snapshot）"),
        };
    }

    private static string NormalizeBackend(string? backend)
    {
        string normalized = (backend ?? "auto").Trim().ToLowerInvariant();

        return normalized switch
        {
            "auto" or "uia" or "msaa" or "win32" => normalized,
            _ => throw new ToolException(
                "E_INVALID_ARG", $"未知 backend: {backend}（可选 auto/uia/msaa/win32）"),
        };
    }

    /// <summary>backend=win32：仅在 within 指定的父窗口内枚举子窗口。</summary>
    private static FindResultSet FindWithWin32(
        IntPtr parent, FindQuery query, UiaNameMatch mode, FindScope scope)
    {
        var items = new List<(UiaElementInfo Info, IntPtr Hwnd)>();
        bool truncated = false;

        NativeMethods.EnumChildWindows(parent, (hwnd, _) =>
        {
            if (items.Count >= scope.Limit)
            {
                truncated = true;
                return false;
            }

            WindowInfo? info = WindowManager.FromHandle(hwnd);

            if (info is null || !Win32Matches(info, query, mode, scope))
            {
                return true;
            }

            string title = string.IsNullOrWhiteSpace(info.Title) ? info.ClassName : info.Title;
            string controlType = string.IsNullOrEmpty(scope.ControlType) ? "Window" : scope.ControlType;
            var element = new UiaElementInfo(
                $"win32:{hwnd.ToInt64():X}",
                title,
                info.ClassName,
                0,
                controlType,
                info.Rect.Left,
                info.Rect.Top,
                info.Rect.Right,
                info.Rect.Bottom,
                NativeMethods.IsWindowEnabled(hwnd),
                !info.Visible,
                info.Pid,
                info.ClassName);

            items.Add((element, hwnd));
            return true;
        }, IntPtr.Zero);

        if (!query.IncludeOffscreen)
        {
            items = items
                .Where(item => !item.Info.Offscreen && item.Info.Width > 0 && item.Info.Height > 0)
                .ToList();
        }

        return new FindResultSet(
            items, items.Select(item => item.Info).ToList(), parent, truncated);
    }

    private static bool Win32Matches(
        WindowInfo info, FindQuery query, UiaNameMatch mode, FindScope scope)
    {
        if (!string.IsNullOrEmpty(scope.ControlType) &&
            !string.Equals(scope.ControlType, "Window", StringComparison.OrdinalIgnoreCase))
        {
            return false;
        }

        if (!string.IsNullOrEmpty(scope.AutomationId) &&
            !string.Equals(scope.AutomationId, info.ClassName, StringComparison.Ordinal))
        {
            return false;
        }

        if (string.IsNullOrEmpty(query.Name))
        {
            return true;
        }

        string text = string.IsNullOrWhiteSpace(info.Title) ? info.ClassName : info.Title;

        try
        {
            return mode switch
            {
                UiaNameMatch.Exact => string.Equals(text, query.Name, StringComparison.Ordinal),
                UiaNameMatch.Contains =>
                    text.Contains(query.Name, StringComparison.OrdinalIgnoreCase),
                UiaNameMatch.Regex => Regex.IsMatch(
                    text, query.Name, RegexOptions.CultureInvariant,
                    TimeSpan.FromMilliseconds(100)),
                _ => false,
            };
        }
        catch (RegexMatchTimeoutException)
        {
            throw new ToolException("E_INVALID_ARG", "正则匹配超时，请简化 name");
        }
    }

    private IntPtr ResolveRootHwnd(int? pid, string rootStrategy)
    {
        TrackedApp? app = _host.FindApp(pid);

        if (app is null)
        {
            return IntPtr.Zero;
        }

        return RootSelector.Select(app, rootStrategy).Hwnd;
    }

    private static ToolException NoTarget(int? pid) => new(
        "E_NO_TARGET",
        pid is null
            ? "没有已接管的应用窗口，请先 launch_or_place_app"
            : $"pid={pid} 不是本会话中存活的应用",
        new JsonObject { ["pid"] = pid });

    private static FindResultSet Enrich(FindResultSet found, SnapshotMeta? meta)
    {
        long? root = meta is { RootHwnd: var rootPtr } && rootPtr != IntPtr.Zero
            ? rootPtr.ToInt64()
            : null;
        var map = new Dictionary<UiaElementInfo, IntPtr>(ReferenceEqualityComparer.Instance);

        foreach ((UiaElementInfo info, IntPtr hwnd) in found.Candidates)
        {
            map[info] = hwnd;
        }

        bool outside = root is not null && found.Matches.Any(item =>
            map.TryGetValue(item, out IntPtr hwnd) && hwnd.ToInt64() != root.Value);

        List<FindSourceView> sources = found.Candidates
            .GroupBy(item => item.Hwnd)
            .Select(group => new FindSourceView(
                group.Key.ToInt64(),
                WindowManager.GetProcessId(group.Key),
                group.Count(),
                root is not null && group.Key.ToInt64() != root.Value))
            .ToList();

        return found with { OutsideSnapshot = outside, Sources = sources, HwndByInfo = map };
    }

    private static int ResolveLimit(FindQuery query, string preferMode)
    {
        int requested = Math.Clamp(
            query.All ? query.MaxResults : Math.Max(query.Index + 1, 1), 1, 200);

        // largest/focused 需要尽量完整的候选集；auto/last 只多取少量，避免每次查找都扫全树。
        return preferMode switch
        {
            "first" => requested,
            "largest" or "focused" => 2000,
            _ => Math.Min(200, Math.Max(requested, 20)),
        };
    }

    private object BuildSingleView(
        FindQuery query, FindResultSet found, string preferMode, string snapshotId,
        SnapshotMeta? meta, string scopeMode, bool? stable, IReadOnlyList<string> warnings,
        IReadOnlyDictionary<string, ValueReadResult> values)
    {
        if (query.Index < 0 || query.Index >= found.Matches.Count)
        {
            throw new ToolException(
                "E_ELEMENT_NOT_FOUND",
                $"index={query.Index} 超出候选范围（共 {found.Matches.Count} 个）",
                new JsonObject { ["index"] = query.Index, ["count"] = found.Matches.Count });
        }

        UiaElementInfo info = found.Matches[query.Index];
        IntPtr sourceHwnd = HwndFor(found, info);

        if (query.NewSnapshot)
        {
            info = RefreshInfo(info, sourceHwnd);
        }

        ElementView element = ElementPresenter.ToView(info, compact: true);
        values.TryGetValue(info.RuntimeId, out ValueReadResult? read);
        string? value = read is null
            ? element.Value
            : read.Readable
                ? read.Value ?? read.Text
                : null;
        long? root = RootHwnd(meta);
        bool outside = root is not null && sourceHwnd.ToInt64() != root.Value;

        return new FindElementView(
            element.Name,
            element.AutomationId,
            element.ControlType,
            element.Bounds,
            element.Enabled,
            element.Offscreen,
            element.Focused,
            value,
            _host.RegisterElement(info, sourceHwnd),
            query.NameMatch,
            query.Role,
            preferMode,
            query.Index,
            found.Matches.Count,
            found.Truncated,
            snapshotId,
            sourceHwnd.ToInt64(),
            outside,
            meta?.AgeMs,
            root,
            scopeMode,
            found.Sources,
            Source: read?.Source,
            Readable: read is null ? null : read.Readable,
            Stable: stable,
            Warnings: warnings.Count > 0 ? warnings : null,
            SnapshotGeneration: meta?.Generation);
    }

    private static long? RootHwnd(SnapshotMeta? meta) =>
        meta is { RootHwnd: var hwnd } && hwnd != IntPtr.Zero ? hwnd.ToInt64() : null;

    private static IntPtr HwndFor(FindResultSet found, UiaElementInfo info)
    {
        if (found.HwndByInfo is not null &&
            found.HwndByInfo.TryGetValue(info, out IntPtr hwnd))
        {
            return hwnd;
        }

        return HwndFor(found.Candidates, info, found.Hwnd);
    }

    private static IntPtr HwndFor(
        List<(UiaElementInfo Info, IntPtr Hwnd)> candidates, UiaElementInfo info, IntPtr fallback)
    {
        IntPtr found = candidates.FirstOrDefault(item => ReferenceEquals(item.Info, info)).Hwnd;
        return found == IntPtr.Zero ? fallback : found;
    }

    /// <summary>new_snapshot=true 时用实时属性覆盖 FindAllBuildCache 的缓存值。</summary>
    private UiaElementInfo RefreshInfo(UiaElementInfo info, IntPtr hwnd)
    {
        if (string.IsNullOrEmpty(info.RuntimeId))
        {
            return info;
        }

        using UiaElementHandle? handle = _host.Uia.FindByRuntimeId(hwnd, info.RuntimeId);

        if (handle is null || !handle.RefreshInfo())
        {
            return info;
        }

        return handle.Info;
    }

    private static readonly IReadOnlyDictionary<string, ValueReadResult> EmptyValues =
        new Dictionary<string, ValueReadResult>();

    /// <summary><paramref name="quietMs"/> 内两次采样 name/value/bounds/state，全部一致才算稳定。</summary>
    private bool CheckStable(FindResultSet found, FindQuery query, List<string> warnings)
    {
        int quietMs = Math.Clamp(query.QuietMs, 0, 5000);
        int limit = Math.Min(found.Matches.Count, 50);

        if (limit == 0)
        {
            return true;
        }

        if (!CaptureFingerprints(found, limit, out Dictionary<string, string> before))
        {
            warnings.Add("ui_not_stable");
            return false;
        }

        if (quietMs > 0)
        {
            Thread.Sleep(quietMs);
        }

        if (!CaptureFingerprints(found, limit, out Dictionary<string, string> after))
        {
            warnings.Add("ui_not_stable");
            return false;
        }

        bool stable = before.Count == after.Count;

        if (stable)
        {
            foreach (KeyValuePair<string, string> pair in before)
            {
                if (!after.TryGetValue(pair.Key, out string? value) ||
                    !string.Equals(pair.Value, value, StringComparison.Ordinal))
                {
                    stable = false;
                    break;
                }
            }
        }

        if (!stable)
        {
            warnings.Add("ui_not_stable");
        }

        return stable;
    }

    private bool CaptureFingerprints(
        FindResultSet found, int limit, out Dictionary<string, string> fingerprints)
    {
        fingerprints = new Dictionary<string, string>(StringComparer.Ordinal);

        foreach (UiaElementInfo item in found.Matches.Take(limit))
        {
            if (string.IsNullOrEmpty(item.RuntimeId))
            {
                return false;
            }

            IntPtr hwnd = HwndFor(found, item);
            using UiaElementHandle? handle = _host.Uia.FindByRuntimeId(hwnd, item.RuntimeId);

            if (handle is null)
            {
                return false;
            }

            handle.RefreshInfo();
            UiaElementObservation observation = handle.Observe();
            fingerprints[item.RuntimeId] = Fingerprint(handle.Info, observation);
        }

        return true;
    }

    internal static string Fingerprint(UiaElementInfo info, UiaElementObservation observation) =>
        string.Join(
            '\u001f',
            info.Name,
            info.Value,
            $"{info.Left},{info.Top},{info.Width},{info.Height}",
            info.Enabled,
            observation.Toggle?.ToString() ?? "-",
            observation.Selected?.ToString() ?? "-",
            observation.Expanded?.ToString() ?? "-");

    /// <summary>include_values：只走 UIA value/text，不触发剪贴板、MSAA 或 OCR。</summary>
    private IReadOnlyDictionary<string, ValueReadResult> ReadValues(
        FindResultSet found, FindQuery query)
    {
        var values = new Dictionary<string, ValueReadResult>(StringComparer.Ordinal);
        int limit = query.All
            ? query.MaxResults
            : Math.Min(found.Matches.Count, Math.Max(query.Index + 1, 1));

        foreach (UiaElementInfo item in found.Matches.Take(limit))
        {
            if (string.IsNullOrEmpty(item.RuntimeId) || values.ContainsKey(item.RuntimeId))
            {
                continue;
            }

            if (MsaaService.TryParse(item.RuntimeId, out IntPtr msaaHwnd, out int ordinal))
            {
                values[item.RuntimeId] = _values.ReadMsaa(msaaHwnd, ordinal, 8192);
                continue;
            }

            IntPtr hwnd = HwndFor(found, item);
            using UiaElementHandle? handle = _host.Uia.FindByRuntimeId(hwnd, item.RuntimeId);

            if (handle is null)
            {
                values[item.RuntimeId] = new ValueReadResult(
                    null, null, "none", null, null, Array.Empty<string>(),
                    "element_missing", ValueKind.None);
                continue;
            }

            values[item.RuntimeId] = _values.Read(handle, hwnd, 8192, backend: "uia");
        }

        return values;
    }

    private IntPtr ResolveWindow(int? pid)
    {
        IntPtr hwnd = _host.FindApp(pid)?.Hwnd ?? IntPtr.Zero;

        if (hwnd == IntPtr.Zero)
        {
            throw new ToolException(
                "E_NO_TARGET",
                pid is null
                    ? "没有已接管的应用窗口，请先 launch_or_place_app"
                    : $"pid={pid} 不是本会话中存活的应用",
                new JsonObject { ["pid"] = pid });
        }

        return hwnd;
    }

    private static (UiaNameMatch Mode, string PreferMode) ParseQuery(
        string nameMatch, string? prefer, string? name)
    {
        UiaNameMatch mode = nameMatch.ToLowerInvariant() switch
        {
            "exact" => UiaNameMatch.Exact,
            "contains" => UiaNameMatch.Contains,
            "regex" => UiaNameMatch.Regex,
            _ => throw new ToolException(
                "E_INVALID_ARG", $"未知 name_match: {nameMatch}（可选 exact/contains/regex）"),
        };

        string preferMode = (prefer ?? "auto").Trim().ToLowerInvariant();

        if (preferMode is not ("auto" or "first" or "focused" or "largest" or "last"))
        {
            throw new ToolException(
                "E_INVALID_ARG", $"未知 prefer: {prefer}（可选 auto/first/focused/largest/last）");
        }

        if (mode == UiaNameMatch.Regex && !string.IsNullOrEmpty(name))
        {
            try
            {
                _ = new Regex(name, RegexOptions.CultureInvariant, TimeSpan.FromMilliseconds(100));
            }
            catch (ArgumentException exception)
            {
                throw new ToolException("E_INVALID_ARG", $"name 不是合法正则: {exception.Message}");
            }
        }

        return (mode, preferMode);
    }

    private FindResultSet FindMatches(
        IntPtr hwnd, FindQuery query, UiaNameMatch mode, FindScope scope, IntPtr restrictHwnd)
    {
        if (string.Equals(query.Backend, "msaa", StringComparison.OrdinalIgnoreCase))
        {
            return FindWithMsaa(hwnd, query, mode, scope, false, restrictHwnd);
        }

        List<(UiaElementInfo Info, IntPtr Hwnd)> candidates;
        bool findTruncated;

        try
        {
            (candidates, findTruncated) =
                FindAcrossAppWindows(hwnd, query, mode, scope, restrictHwnd);
        }
        catch (RegexMatchTimeoutException)
        {
            throw new ToolException("E_INVALID_ARG", "正则匹配超时，请简化 name");
        }
        catch (COMException exception)
        {
            throw new ToolException("E_UIA", $"UI Automation 调用失败: {exception.Message}");
        }

        List<UiaElementInfo> matches = candidates.Select(item => item.Info).ToList();

        if (!query.IncludeOffscreen)
        {
            matches = matches.Where(item => !item.Offscreen && item.Width > 0 && item.Height > 0).ToList();
        }

        // UIA 完全看不到时回退 MSAA（Office 旧对话框、bosa_sdm_msword 等）。
        if (matches.Count == 0 &&
            !string.Equals(query.Backend, "uia", StringComparison.OrdinalIgnoreCase))
        {
            return FindWithMsaa(hwnd, query, mode, scope, findTruncated, restrictHwnd);
        }

        return new FindResultSet(candidates, matches, hwnd, findTruncated);
    }

    private FindResultSet FindWithMsaa(
        IntPtr hwnd, FindQuery query, UiaNameMatch mode, FindScope scope, bool findTruncated,
        IntPtr restrictHwnd)
    {
        var fallback = new List<(UiaElementInfo Info, IntPtr Hwnd)>();
        int pidForMsaa = WindowManager.GetProcessId(hwnd);
        IEnumerable<IntPtr> windows = restrictHwnd != IntPtr.Zero
            ? new[] { restrictHwnd }
            : WindowManager.ListForProcess(pidForMsaa).Select(window => window.Hwnd);

        foreach (IntPtr window in windows)
        {
            MsaaFindResult msaa = _host.Uia.InvokeMsaa(() => MsaaService.FindElements(
                window, query.Name, mode, scope.ControlType, scope.Limit));
            fallback.AddRange(msaa.Items.Select(info => (info, window)));
            findTruncated |= msaa.Truncated;

            if (fallback.Count >= scope.Limit)
            {
                break;
            }
        }

        if (!query.IncludeOffscreen)
        {
            fallback = fallback
                .Where(item => !item.Info.Offscreen && item.Info.Width > 0 && item.Info.Height > 0)
                .ToList();
        }

        List<UiaElementInfo> matches = fallback.Select(item => item.Info).ToList();
        return new FindResultSet(fallback, matches, hwnd, findTruncated);
    }

    private object BuildAllView(
        FindQuery query, FindResultSet found, string preferMode, string snapshotId,
        SnapshotMeta? meta, string scopeMode, bool? stable, IReadOnlyList<string> warnings,
        IReadOnlyDictionary<string, ValueReadResult> values)
    {
        var elements = new List<FindElementItemView>();
        long? root = RootHwnd(meta);

        foreach (UiaElementInfo item in found.Matches.Take(query.MaxResults))
        {
            IntPtr sourceHwnd = HwndFor(found, item);
            UiaElementInfo current = query.NewSnapshot ? RefreshInfo(item, sourceHwnd) : item;
            bool outside = root is not null && sourceHwnd.ToInt64() != root.Value;
            values.TryGetValue(current.RuntimeId, out ValueReadResult? read);
            string? value = read is null
                ? ElementPresenter.ToView(current, compact: true).Value
                : read.Readable
                    ? read.Value ?? read.Text
                    : null;

            elements.Add(ElementPresenter.ToFindItem(
                current,
                _host.RegisterElement(current, sourceHwnd),
                sourceHwnd.ToInt64(),
                outside,
                value,
                read?.Source,
                read is null ? null : read.Readable));
        }

        return new FindElementsView(
            elements.Count,
            found.Matches.Count,
            found.Truncated || found.Matches.Count > query.MaxResults,
            query.NameMatch,
            query.Role,
            preferMode,
            snapshotId,
            elements,
            meta?.AgeMs,
            root,
            scopeMode,
            found.OutsideSnapshot,
            found.Sources,
            Stable: stable,
            Warnings: warnings.Count > 0 ? warnings : null,
            SnapshotGeneration: meta?.Generation);
    }

    /// <summary>
    /// 在同一进程的主窗口与所有顶层弹窗（含模态对话框）里查找控件。
    /// 只查主窗口会把 MessageBox / 保存框等真实场景漏掉。
    /// </summary>
    private (List<(UiaElementInfo Info, IntPtr Hwnd)> Items, bool Truncated) FindAcrossAppWindows(
        IntPtr mainHwnd, FindQuery query, UiaNameMatch mode, FindScope scope, IntPtr restrictHwnd)
    {
        var result = new List<(UiaElementInfo Info, IntPtr Hwnd)>();
        var seen = new HashSet<string>(StringComparer.Ordinal);
        var windows = new List<IntPtr> { restrictHwnd != IntPtr.Zero ? restrictHwnd : mainHwnd };
        bool truncated = false;

        if (restrictHwnd == IntPtr.Zero)
        {
            foreach (WindowInfo window in WindowManager.ListForProcess(WindowManager.GetProcessId(mainHwnd)))
            {
                if (window.Hwnd != mainHwnd)
                {
                    windows.Add(window.Hwnd);
                }
            }
        }

        foreach (IntPtr window in windows)
        {
            List<UiaElementInfo> found;

            try
            {
                bool useCache = string.Equals(
                    query.Freshness, "cached", StringComparison.OrdinalIgnoreCase);
                UiaFindResult uia = _host.Uia.FindElementsDetailed(
                    window, query.Name, mode, scope.ControlType, scope.AutomationId,
                    scope.Limit, useCache);
                found = uia.Items;
                truncated |= uia.Truncated;

                // 单个窗口 UIA 完全不可见时，就地回退 MSAA。
                // 不能等全局 0 结果再回退：主窗口有控件会掩盖掉 bosa_sdm_msword 对话框。
                if (found.Count == 0 &&
                    !string.Equals(query.Backend, "uia", StringComparison.OrdinalIgnoreCase))
                {
                    MsaaFindResult msaa = _host.Uia.InvokeMsaa(() => MsaaService.FindElements(
                        window, query.Name, mode, scope.ControlType, scope.Limit));
                    found = msaa.Items;
                    truncated |= msaa.Truncated;
                }
            }
            catch (COMException)
            {
                continue;
            }

            foreach (UiaElementInfo info in found)
            {
                string key = !string.IsNullOrEmpty(info.RuntimeId)
                    ? info.RuntimeId
                    : $"{info.ProcessId}|{info.Name}|{info.ControlType}|{info.Left},{info.Top},{info.Width},{info.Height}";

                if (seen.Add(key))
                {
                    result.Add((info, window));
                }
            }
        }

        return (result, truncated);
    }

    private static (string? ControlType, string? AutomationId) ApplyRole(
        string? role, string? controlType, string? automationId)
    {
        string normalized = (role ?? string.Empty).Trim().ToLowerInvariant();

        return normalized switch
        {
            "" => (controlType, automationId),
            "document" => (controlType ?? "Document", automationId),
            "document_body" or "body" =>
                (controlType ?? "Edit", string.IsNullOrWhiteSpace(automationId) ? "Body" : automationId),
            _ => throw new ToolException(
                "E_INVALID_ARG",
                $"未知 role: {role}（可选 document/document_body）"),
        };
    }

    private static List<UiaElementInfo> SortMatches(
        List<UiaElementInfo> matches, string prefer,
        List<(UiaElementInfo Info, IntPtr Hwnd)>? candidates = null,
        SnapshotMeta? meta = null, IntPtr fallbackHwnd = default)
    {
        List<UiaElementInfo> sorted = prefer switch
        {
            "first" => matches,
            "last" => matches.AsEnumerable().Reverse().ToList(),
            "focused" => matches
                .OrderByDescending(item => item.Focused)
                .ThenByDescending(item => item.Width * item.Height)
                .ToList(),
            "largest" => matches
                .OrderByDescending(item => item.Width * item.Height)
                .ThenByDescending(item => item.Focused)
                .ToList(),
            _ => matches
                .OrderByDescending(item => item.Focused)
                .ThenByDescending(item => item.Width * item.Height)
                .ToList(),
        };

        long? root = meta is { RootHwnd: var hwnd } && hwnd != IntPtr.Zero
            ? hwnd.ToInt64()
            : null;

        if (root is null || candidates is null)
        {
            return sorted;
        }

        // 先按 prefer 排序，再稳定地把“属于快照根”的元素放前面；
        // 这样 scope=app 时旧窗口/离屏元素不会抢占 index=0。
        return sorted
            .OrderByDescending(item =>
                HwndFor(candidates, item, fallbackHwnd).ToInt64() == root.Value)
            .ToList();
    }

}

using System.Runtime.InteropServices;
using System.Text.Json.Nodes;
using VScreenPilot.Apps;
using VScreenPilot.Errors;
using VScreenPilot.Interop;
using VScreenPilot.Platform.Interop;
using VScreenPilot.Platform.Windows;
using VScreenPilot.Server.Infrastructure;
using VScreenPilot.Services;
using VScreenPilot.Ui;
using VScreenPilot.Uia;
using VScreenPilot.Views;

namespace VScreenPilot.Session;

internal sealed partial class ElementOperations
{
    private sealed record GridCell(
        UiaElementInfo Info,
        string? Value,
        string Source,
        double? Confidence,
        bool Password);

    /// <summary>
    /// 读取属性网格/标签-值面板。覆盖三种形态：
    /// 1) 整行一个 Custom 元素，Name 里带 "name\tvalue"；
    /// 2) 行内标签/值单元格；
    /// 3) UIA 无值，只有 MSAA accValue 或剪贴板整行复制。
    /// </summary>
    public PropertyGridView ReadPropertyGrid(PropertyGridQuery query)
    {
        string mode = (query.Mode ?? "auto").Trim().ToLowerInvariant();

        if (mode == "win32")
        {
            throw new ToolException(
                "E_INVALID_ARG",
                "read_property_grid 不再支持 mode=win32；请改用 mode=uia/msaa/clipboard",
                new System.Text.Json.Nodes.JsonObject { ["mode"] = mode });
        }

        bool allowClipboard = query.AllowClipboard || mode == "clipboard";

        if (mode == "msaa")
        {
            return ReadPropertyGridMsaa(query);
        }

        (IntPtr hwnd, string rootRef, string rootName, bool disposeRoot, UiaElementHandle? root) =
            ResolveGridRoot(query);

        try
        {
            root ??= _state.Uia.GetRootHandle(hwnd);

            if (root is null)
            {
                throw new ToolException(
                    "E_ELEMENT_NOT_FOUND",
                    "无法读取属性网格根控件",
                    new JsonObject { ["root_ref"] = query.RootRef, ["pid"] = query.Pid },
                    retryable: true,
                    hint: "先用 find_element(control_type=Table/DataGrid/Custom) 确认网格是否存在",
                    stage: "uia");
            }

            UiaFindResult found = root.FindDescendants(
                null, UiaNameMatch.Exact, null, null, Math.Clamp(query.MaxRows * 40, 200, 2000));

            List<GridCell> cells = ReadCells(found.Items, hwnd, query);
            cells = RemoveContainerCells(cells);
            var warnings = new List<string>();

            // 先按语义值确定行和分页，只对“当前页”做逐行选中。
            // 旧实现会先把所有行都点一遍再 Skip(row_start)，row_start>120 时永远读不到值。
            List<RowSeed> seeds = BuildRowSeeds(cells, query, hwnd, out int totalRows);
            int start = Math.Max(0, query.RowStart);
            int take = Math.Clamp(query.MaxRows, 1, 500);
            List<RowSeed> pageSeeds = seeds.Skip(start).Take(take).ToList();
            int revealed = 0;
            int totalRowsSeen = totalRows;
            int offscreenCandidates = CountOffscreenRowCandidates(found.Items);
            bool reveal = string.Equals(query.Reveal, "auto", StringComparison.OrdinalIgnoreCase);
            bool paged = false;
            bool scrollOk = false;
            bool scrollable = false;

            if (!string.Equals(mode, "msaa", StringComparison.OrdinalIgnoreCase))
            {
                (scrollOk, scrollable, _) = root.ScrollState();
            }

            int visibleSeeds = scrollable
                ? seeds.Count(seed => IsInsideRootViewport(seed.Label.Info, root))
                : seeds.Count;
            bool pageBeyond = start >= seeds.Count ||
                              (start == 0 && seeds.Count < take) ||
                              (reveal && scrollable &&
                               (start > 0 || take > Math.Max(1, visibleSeeds)));

            if (!string.Equals(mode, "msaa", StringComparison.OrdinalIgnoreCase) &&
                pageBeyond && scrollOk && scrollable)
            {
                List<RowSeed>? scrolled = TryReadRowsByScrolling(
                    query, root, hwnd, start, take, warnings,
                    out int scrolledRevealed, out List<GridCell> scrolledCells);

                if (scrolled is not null)
                {
                    pageSeeds = scrolled;
                    revealed = scrolledRevealed;
                    cells = scrolledCells;
                    totalRowsSeen = Math.Max(totalRows, start + pageSeeds.Count);
                    paged = true;
                }
            }

            if (!paged && offscreenCandidates > 0 && start + take > seeds.Count)
            {
                // provider 只把可视行报告为有 bounds；更后面的行需要滚动才能读取。
                warnings.Add(
                    $"row_select_scroll_required; realized_rows={seeds.Count}, " +
                    $"offscreen_candidates={offscreenCandidates}");
            }

            if (paged && !reveal && pageSeeds.Any(seed => !seed.Row.Readable))
            {
                warnings.Add("reveal_disabled");
            }

            if (!paged && !string.Equals(mode, "msaa", StringComparison.OrdinalIgnoreCase))
            {
                if (reveal)
                {
                    List<GridCell> allTargets = pageSeeds
                        .Where(seed => string.IsNullOrEmpty(seed.Row.Value))
                        .Select(seed => seed.Label)
                        .ToList();
                    List<GridCell> targets = root is null
                        ? allTargets
                        : allTargets
                            .Where(seed => IsInsideRootViewport(seed.Info, root))
                            .ToList();

                    if (allTargets.Count > targets.Count)
                    {
                        warnings.Add(
                            $"row_select_reveal_limited; visible={targets.Count}, " +
                            $"requested={allTargets.Count}; scroll the grid or use smaller pages");
                    }

                    if (targets.Count > 0)
                    {
                        RevealOutcome outcome = RevealRowValues(cells, targets, root, hwnd, query);
                        revealed = outcome.Revealed;
                        warnings.AddRange(outcome.Warnings);

                        if (outcome.Cells.Count > 0)
                        {
                            cells.AddRange(outcome.Cells);
                            seeds = BuildRowSeeds(cells, query, hwnd, out int rebasedRows);
                            totalRowsSeen = Math.Max(totalRowsSeen, rebasedRows);
                            pageSeeds = seeds.Skip(start).Take(take).ToList();
                        }
                    }
                }
                else if (pageSeeds.Any(seed => !seed.Row.Readable))
                {
                    warnings.Add("reveal_disabled");
                }
            }

            List<PropertyGridRowView> rows = pageSeeds.Select(seed => seed.Row).ToList();
            bool stable = true;

            if (revealed > 0)
            {
                warnings.Add($"values_revealed_by_row_select={revealed}");
            }

            if (string.Equals(query.Freshness, "stable", StringComparison.OrdinalIgnoreCase))
            {
                if (paged)
                {
                    // 自动滚动会产生多次视口变化；不能再用最后一页的 cells 做稳定采样。
                    stable = false;
                    warnings.Add("stable_skipped_after_autoscroll");
                }
                else if (revealed > 0)
                {
                    // row-select 的值来自临时编辑框，重新读 cells 会把它们丢掉；
                    // 这里明确标记未稳定，而不是返回一组空值。
                    stable = false;
                    warnings.Add("stable_skipped_after_row_select");
                }
                else
                {
                    string fingerprint = RowsFingerprint(rows);
                    stable = WaitGridStable(query, cells, hwnd, fingerprint, out rows);
                }
            }

            if (mode == "auto" && totalRowsSeen <= 1 && rows.Count <= 1)
            {
                PropertyGridView? msaa = TryReadPropertyGridMsaa(query);

                if (msaa is not null && msaa.Rows.Count > rows.Count)
                {
                    return msaa;
                }
            }

            if (allowClipboard && !paged)
            {
                rows = FillUnreadableRowsWithClipboard(rows, query, warnings);

                if (warnings.Any(item => item.StartsWith("clipboard_row_copy_failed", StringComparison.Ordinal)))
                {
                    stable = false;
                }
            }
            else if (allowClipboard && paged && rows.Any(row => !row.Readable))
            {
                // 自动滚动后早期行的 ref 可能已失效，剪贴板回填会点到错误位置。
                warnings.Add("clipboard_fill_skipped_after_autoscroll");
            }

            rows = ApplyValueTypes(rows, query.IncludeTypes);
            string snapshotId = _snapshot.EnsureSnapshot();

            if (found.Truncated && !paged)
            {
                warnings.Add("uia_find_truncated");
            }

            if (rows.Any(row => !row.Readable))
            {
                warnings.Add("some_rows_unreadable");
            }

            return new PropertyGridView(
                rootRef,
                rootName,
                DetermineGridSource(rows),
                rows,
                rows.Count,
                start,
                (found.Truncated && !paged) || start + rows.Count < totalRowsSeen,
                stable,
                snapshotId,
                warnings.Count == 0 ? null : warnings);
        }
        finally
        {
            if (disposeRoot)
            {
                root?.Dispose();
            }
        }
    }

    private PropertyGridView ReadPropertyGridMsaa(PropertyGridQuery query)
    {
        (IntPtr hwnd, string rootRef, string rootName) = ResolveGridHwnd(query);
        MsaaFindResult found = _state.Uia.InvokeMsaa(() => MsaaService.FindElements(
            hwnd, null, UiaNameMatch.Exact, null,
            Math.Clamp(query.MaxRows * 40, 200, 2000), 8));
        var cells = new List<GridCell>();
        var seen = new HashSet<string>(StringComparer.Ordinal);

        foreach (UiaElementInfo info in found.Items.OrderBy(item => item.Top).ThenBy(item => item.Left))
        {
            if (info.Width <= 0 || info.Height <= 0 || !seen.Add(info.RuntimeId))
            {
                continue;
            }

            cells.Add(new GridCell(info, info.Value, "msaa", 0.9, false));
        }

        cells = RemoveContainerCells(cells);
        List<PropertyGridRowView> rows = BuildRows(cells, query, hwnd, out int totalRows);
        rows = ApplyValueTypes(rows, query.IncludeTypes);
        var warnings = new List<string>();

        if (found.Truncated)
        {
            warnings.Add("msaa_find_truncated");
        }

        if (rows.Any(row => !row.Readable))
        {
            warnings.Add("some_rows_unreadable");
        }

        return new PropertyGridView(
            rootRef,
            rootName,
            "msaa",
            rows,
            rows.Count,
            Math.Max(0, query.RowStart),
            found.Truncated || query.RowStart + rows.Count < totalRows,
            true,
            _snapshot.EnsureSnapshot(),
            warnings.Count == 0 ? null : warnings);
    }

    private PropertyGridView? TryReadPropertyGridMsaa(PropertyGridQuery query)
    {
        try
        {
            return ReadPropertyGridMsaa(query);
        }
        catch (ToolException)
        {
            return null;
        }
    }

    private (IntPtr Hwnd, string Ref, string Name) ResolveGridHwnd(PropertyGridQuery query)
    {
        if (!string.IsNullOrWhiteSpace(query.RootRef))
        {
            ElementRefEntry entry = _state.Resolver.Require(query.RootRef);

            if (MsaaService.TryParse(entry.RuntimeId, out IntPtr msaaHwnd, out _))
            {
                return (msaaHwnd, entry.Ref, entry.Name);
            }

            using UiaElementHandle handle = _state.Resolver.ResolveRead(
                entry.Ref, out ElementRefEntry resolved, out _);
            return (resolved.Hwnd, resolved.Ref, handle.Info.Name);
        }

        TrackedApp app = _apps.FindApp(query.Pid)
            ?? throw new ToolException(
                "E_NO_TARGET",
                query.Pid is null
                    ? "没有已接管的应用窗口，请先 launch_or_place_app"
                    : $"pid={query.Pid} 不是本会话中存活的应用",
                new System.Text.Json.Nodes.JsonObject { ["pid"] = query.Pid });

        return (app.Hwnd, string.Empty, app.Title);
    }

    private (IntPtr Hwnd, string Ref, string Name, bool DisposeRoot, UiaElementHandle? Root)
        ResolveGridRoot(PropertyGridQuery query)
    {
        if (!string.IsNullOrWhiteSpace(query.RootRef))
        {
            ElementRefEntry entry = _state.Resolver.Require(query.RootRef);

            if (MsaaService.TryParse(entry.RuntimeId, out IntPtr msaaHwnd, out _))
            {
                return (msaaHwnd, entry.Ref, entry.Name, true, _state.Uia.GetRootHandle(msaaHwnd));
            }

            UiaElementHandle handle = _state.Resolver.ResolveRead(
                entry.Ref, out ElementRefEntry resolved, out _);
            return (resolved.Hwnd, resolved.Ref, handle.Info.Name, true, handle);
        }

        TrackedApp app = _apps.FindApp(query.Pid)
            ?? throw new ToolException(
                "E_NO_TARGET",
                query.Pid is null
                    ? "没有已接管的应用窗口，请先 launch_or_place_app"
                    : $"pid={query.Pid} 不是本会话中存活的应用",
                new JsonObject { ["pid"] = query.Pid });

        foreach (WindowInfo window in WindowManager.ListForProcess(app.Pid))
        {
            foreach (string type in new[] { "Table", "DataGrid", "List" })
            {
                UiaFindResult found = _state.Uia.FindElementsDetailed(
                    window.Hwnd, null, UiaNameMatch.Exact, type, null, 20);

                if (found.Items.Count == 0)
                {
                    continue;
                }

                UiaElementInfo picked = found.Items
                    .OrderByDescending(item => item.Width * item.Height)
                    .First();
                UiaElementHandle? handle = _state.Uia.FindByRuntimeId(
                    window.Hwnd, picked.RuntimeId);

                if (handle is not null)
                {
                    return (window.Hwnd,
                        _state.RegisterElement(picked, window.Hwnd),
                        picked.Name, true, handle);
                }
            }
        }

        // 没有 Table/DataGrid/List 时以主窗口为根，按位置/名称重建行。
        throw new ToolException(
            "E_ELEMENT_NOT_FOUND",
            "未找到明确的属性网格宿主；请传 root_ref 指向 Table/DataGrid/List 或属性面板",
            new System.Text.Json.Nodes.JsonObject
            {
                ["pid"] = app.Pid,
                ["root_ref_required"] = true,
            },
            retryable: true,
            hint: "先用 find_element(control_type=Table/DataGrid/List) 或 snapshot 确认网格根",
            stage: "uia");
    }

    private List<GridCell> ReadCells(
        IReadOnlyList<UiaElementInfo> infos, IntPtr hwnd, PropertyGridQuery query,
        bool readValues = true)
    {
        var cells = new List<GridCell>();
        var seen = new HashSet<string>(StringComparer.Ordinal);
        int headerBottom = infos
            .Where(item => item.ControlTypeName is "Header" or "HeaderItem")
            .Select(item => item.Bottom)
            .DefaultIfEmpty(0)
            .Max();
        var scrollBars = infos
            .Where(item => item.ControlTypeName == "ScrollBar")
            .Select(item => (item.Left, item.Top, item.Right, item.Bottom))
            .ToList();

        foreach (UiaElementInfo info in infos.OrderBy(item => item.Top).ThenBy(item => item.Left))
        {
            string key = string.IsNullOrEmpty(info.RuntimeId) || !readValues
                ? $"{info.ControlType}|{info.Name}|{info.Left},{info.Top},{info.Width},{info.Height}"
                : info.RuntimeId;

            if (!seen.Add(key) || info.Width <= 0 || info.Height <= 0)
            {
                continue;
            }

            if (info.ControlTypeName is "ScrollBar" or "TitleBar" or "MenuBar" or "ToolBar"
                or "Header" or "HeaderItem")
            {
                continue;
            }

            // 列头区域内的 Text/Pane/Custom 是表头文本（如“第一列”），不是属性行。
            if (headerBottom > 0 &&
                info.Top < headerBottom &&
                info.ControlTypeName is "Text" or "Pane" or "Custom")
            {
                continue;
            }

            // 滚动条内部的 Button/Thumb（上一行/下一页等）不属于属性行。
            if (scrollBars.Any(bar =>
                    info.Left >= bar.Left - 1 &&
                    info.Right <= bar.Right + 1 &&
                    info.Top >= bar.Top - 1 &&
                    info.Bottom <= bar.Bottom + 1))
            {
                continue;
            }

            // Win32 ListView/PropertyGrid 的列头常以 Pane/Custom 暴露，按类名兜底排除。
            if (info.ClassName is "SysHeader32" or "SysHeader")
            {
                continue;
            }

            string? value = null;
            string source = "none";
            double? confidence = null;

            if (!readValues)
            {
                // 仅枚举行标签时跳过逐元素 COM 读取，500 行可快数倍。
                value = FirstNonEmpty(info.Value, info.Text);
                source = string.IsNullOrEmpty(value) ? "none" : "uia-property";
            }
            else
            {
                using UiaElementHandle? handle = string.IsNullOrEmpty(info.RuntimeId)
                    ? null
                    : _state.Uia.FindByRuntimeId(hwnd, info.RuntimeId);

                if (handle is not null)
                {
                    ValueReadResult read = _values.Read(
                        handle, hwnd, 8192, backend: NormalizeValueBackend(query.Mode));
                    value = read.Value ?? read.Text;
                    source = read.Source;
                    confidence = read.Confidence;
                }
            }

            cells.Add(new GridCell(info, value, source, confidence, info.Password));
        }

        return cells;
    }

    private sealed record RowSeed(PropertyGridRowView Row, GridCell Label);

    private sealed record RevealOutcome(int Revealed, List<GridCell> Cells, List<string> Warnings);

    /// <summary>
    /// 对只暴露“行标签”的属性网格，逐行选中以让 provider 创建值编辑框，再读取该编辑框。
    /// 只处理调用方指定的当前页行，避免 row_start 之前的所有行都被点击。
    /// </summary>
    private RevealOutcome RevealRowValues(
        List<GridCell> allCells, IReadOnlyList<GridCell> targets, UiaElementHandle? root,
        IntPtr hwnd, PropertyGridQuery query)
    {
        var added = new List<GridCell>();
        var warnings = new List<string>();

        if (targets.Count == 0)
        {
            return new RevealOutcome(0, added, warnings);
        }

        using IDisposable? inputLease = InputLease.TryAcquire(3000, "read_property_grid");
        WindowInfo? targetWindow = WindowManager.FromHandle(hwnd);

        if (targetWindow is null)
        {
            warnings.Add("row_select_window_missing");
            return new RevealOutcome(0, added, warnings);
        }

        if (TargetAccessPolicy.IsHigherIntegrity(targetWindow.Pid))
        {
            // 高完整性窗口无法从当前完整性进程可靠地接收输入；保持语义读取，不点击。
            warnings.Add("row_select_skipped_uipi");
            return new RevealOutcome(0, added, warnings);
        }

        if (!EnvironmentProbe.IsInputDesktopAvailable())
        {
            warnings.Add("row_select_no_interactive_desktop");
            return new RevealOutcome(0, added, warnings);
        }

        // 按点点击前必须让目标窗口在前台；否则会落到遮挡窗口。
        IntPtr originalForeground = WindowManager.GetForegroundWindow();
        bool restoredForeground = false;
        TrackedApp? tracked = _apps.FindApp(targetWindow.Pid);

        if (tracked is not null && !_focus.EnsureForeground(tracked))
        {
            warnings.Add("row_select_foreground_failed");
            return new RevealOutcome(0, added, warnings);
        }

        var attempted = new HashSet<string>(StringComparer.Ordinal);
        int budget = Math.Clamp(targets.Count, 1, 120);
        int attempts = 0;
        int revealed = 0;
        int outOfWindow = 0;
        int occluded = 0;
        int offscreen = 0;
        int stale = 0;
        string? editorRuntimeId = null;

        foreach (GridCell cell in targets
                     .OrderBy(item => item.Info.Top)
                     .ThenBy(item => item.Info.Left))
        {
            if (attempts >= budget)
            {
                warnings.Add($"row_select_budget_exhausted; budget={budget}");
                break;
            }

            UiaElementInfo info = cell.Info;

            // 选中/滚动会让行移动；点击前按 runtime_id 重新取并刷新几何。
            UiaElementHandle? labelHandle = string.IsNullOrEmpty(info.RuntimeId)
                ? null
                : _state.Uia.FindByRuntimeId(hwnd, info.RuntimeId);

            if (labelHandle is null && !string.IsNullOrEmpty(info.RuntimeId))
            {
                stale++;
                continue;
            }

            using (labelHandle)
            {
                if (labelHandle is not null)
                {
                    if (!IsRowPointVisible(labelHandle.Info, targetWindow, root))
                    {
                        labelHandle.ScrollIntoView();
                        Thread.Sleep(100);
                    }

                    if (!labelHandle.RefreshInfo())
                    {
                        stale++;
                        continue;
                    }

                    info = labelHandle.Info;

                    // 滚动/选中后行位置会变；同步更新原 cell 的几何，避免值单元格
                    // 与标签单元格因 top 不一致被拆成两行。
                    int cellIndex = allCells.FindIndex(item => ReferenceEquals(item, cell));

                    if (cellIndex >= 0)
                    {
                        allCells[cellIndex] = cell with { Info = info };
                    }
                }

                if (string.IsNullOrWhiteSpace(info.Name) ||
                    !string.IsNullOrEmpty(cell.Value) ||
                    cell.Password ||
                    info.Width <= 0 ||
                    info.Height <= 0 ||
                    info.Name.Contains('\t') ||
                    info.Name.Contains('\n') ||
                    info.ControlTypeName is not ("Custom" or "Text" or "ListItem" or "TreeItem"))
                {
                    continue;
                }

                if (info.Offscreen)
                {
                    offscreen++;
                    continue;
                }

                int rowTop = info.Top;
                int tolerance = Math.Max(6, info.Height / 2 + 2);

                // 已经有独立的右值单元格时，不需要再选中行。
                if (allCells.Any(other =>
                        !ReferenceEquals(other, cell) &&
                        Math.Abs(other.Info.Top - rowTop) <= tolerance &&
                        other.Info.Left > info.Left &&
                        !string.IsNullOrEmpty(other.Value)))
                {
                    continue;
                }

                if (!attempted.Add($"{info.Name}|{info.Left}|{rowTop}|{info.Height}"))
                {
                    continue;
                }

                attempts++;

                try
                {
                    int x = info.Left + Math.Clamp(info.Width / 4, 8, 80);
                    int y = rowTop + Math.Max(1, info.Height) / 2;

                    if (x < targetWindow.Rect.Left ||
                        y < targetWindow.Rect.Top ||
                        x >= targetWindow.Rect.Right ||
                        y >= targetWindow.Rect.Bottom)
                    {
                        outOfWindow++;
                        continue;
                    }

                    // 整个 reveal 期间保持目标在前台；中途丢失时重新取回，但不要逐行归还，
                    // 否则每一行都会把前台还给遮挡窗口，后面的行必然失败。
                    if (tracked is not null &&
                        WindowManager.GetProcessId(WindowManager.GetForegroundWindow()) != tracked.Pid)
                    {
                        if (!_focus.EnsureForeground(tracked))
                        {
                            warnings.Add("row_select_foreground_failed");
                            break;
                        }
                    }

                    // 前台仍可能被 topmost/其他窗口遮挡；遮挡时跳过该行而不是盲点。
                    if (!IsPointOverWindow(hwnd, x, y))
                    {
                        occluded++;
                        IntPtr hitWindow = NativeMethods.WindowFromPoint(
                            new NativeMethods.POINT { X = x, Y = y });
                        _state.Log.Add(
                            "DEBUG",
                            $"property-grid row occluded hwnd=0x{hwnd.ToInt64():X} " +
                            $"hit=0x{hitWindow.ToInt64():X} point=({x},{y}) " +
                            $"foreground=0x{WindowManager.GetForegroundWindow().ToInt64():X}");
                        continue;
                    }

                    try
                    {
                        // 与普通点击一致：注入期间暂停光标/焦点护栏，避免光标被弹回。
                        _focus.PauseCursor();
                        _focus.PauseFocusGuard();
                        VScreenPilot.Input.InputInjector.Click(x, y, "left", 1);
                    }
                    finally
                    {
                        _focus.ResumeCursor();
                        _focus.ResumeFocusGuard();
                    }

                    Thread.Sleep(60);

                    UiaElementInfo? valueInfo = null;
                    UiaElementHandle? valueHandle = null;

                    // 属性网格通常复用同一个就地编辑框。首次找到后按 runtime_id 复用，
                    // 避免每行都做一次全窗口 UIA 搜索（30 行时能省下几十秒）。
                    if (!string.IsNullOrEmpty(editorRuntimeId))
                    {
                        valueHandle = _state.Uia.FindByRuntimeId(hwnd, editorRuntimeId);

                        if (valueHandle is not null)
                        {
                            valueHandle.RefreshInfo();
                            UiaElementInfo cached = valueHandle.Info;

                            if (cached.Width > 0 &&
                                cached.Height > 0 &&
                                Math.Abs(cached.Top - rowTop) <= Math.Max(4, info.Height / 2) &&
                                cached.Left > info.Left &&
                                string.Equals(cached.Name, info.Name, StringComparison.Ordinal))
                            {
                                valueInfo = cached;
                            }
                            else
                            {
                                valueHandle.Dispose();
                                valueHandle = null;
                            }
                        }
                    }

                    if (valueInfo is null)
                    {
                        UiaFindResult? edits = null;

                        if (root is not null && !string.IsNullOrEmpty(root.Info.RuntimeId))
                        {
                            using UiaElementHandle? scoped =
                                _state.Uia.FindByRuntimeId(hwnd, root.Info.RuntimeId);

                            if (scoped is not null)
                            {
                                edits = scoped.FindDescendants(
                                    null, UiaNameMatch.Exact, "Edit", null, 12, useCache: false);
                            }
                        }

                        if (edits is null || edits.Items.Count == 0)
                        {
                            edits = _state.Uia.FindElementsDetailed(
                                hwnd,
                                null,
                                UiaNameMatch.Exact,
                                "Edit",
                                null,
                                Math.Clamp(Math.Max(query.MaxRows, 12), 12, 120));
                        }

                        valueInfo = edits.Items
                            .Where(edit =>
                                edit.Width > 0 &&
                                edit.Height > 0 &&
                                Math.Abs(edit.Top - rowTop) <= Math.Max(4, info.Height / 2) &&
                                edit.Left > info.Left &&
                                string.Equals(edit.Name, info.Name, StringComparison.Ordinal))
                            .OrderBy(edit => Math.Abs(edit.Top - rowTop))
                            .FirstOrDefault();

                        if (valueInfo is null)
                        {
                            continue;
                        }

                        editorRuntimeId = valueInfo.RuntimeId;
                        valueHandle = _state.Uia.FindByRuntimeId(hwnd, valueInfo.RuntimeId);
                    }

                    if (valueHandle is null)
                    {
                        continue;
                    }

                    using (valueHandle)
                    {
                        ValueReadResult read = _values.Read(
                            valueHandle, hwnd, 8192, backend: "uia");
                        string? value = read.Value ?? read.Text;

                        if (string.IsNullOrEmpty(value))
                        {
                            continue;
                        }

                        added.Add(new GridCell(
                            valueInfo,
                            value,
                            "row-select",
                            read.Confidence,
                            valueInfo.Password));
                        revealed++;
                    }
                }
                catch (ToolException exception)
                {
                    // 单行选中失败不影响其他行；保留原始 row（值为空）。
                    _state.Log.Add("DEBUG", $"property-grid reveal row={info.Name} failed: {exception.Code} {exception.Message}");
                }
                catch (COMException exception)
                {
                    // provider 在选中后重建元素时可能短暂失效；下一行继续。
                    _state.Log.Add("DEBUG", $"property-grid reveal row={info.Name} com failed: {exception.Message}");
                }
            }
        }

        IntPtr currentForeground = WindowManager.GetForegroundWindow();

        if (tracked is not null &&
            originalForeground != IntPtr.Zero &&
            currentForeground != originalForeground &&
            WindowManager.GetProcessId(currentForeground) == tracked.Pid)
        {
            // 只有当前前台仍是本会话应用时才归还；用户主动切走时不要抢回来。
            WindowManager.ForceForeground(originalForeground);
            restoredForeground = true;
        }

        if (restoredForeground)
        {
            _state.Log.Add("DEBUG", "property-grid reveal restored previous foreground");
        }

        if (outOfWindow > 0)
        {
            warnings.Add($"row_select_out_of_window={outOfWindow}");
        }

        if (occluded > 0)
        {
            warnings.Add($"row_select_occluded={occluded}");
        }

        if (offscreen > 0)
        {
            warnings.Add($"row_select_offscreen={offscreen}");
        }

        if (stale > 0)
        {
            warnings.Add($"row_select_stale={stale}");
        }

        return new RevealOutcome(revealed, added, warnings);
    }

    /// <summary>
    /// 大网格分页读取：先枚举行标签，再滚动到目标页，只对当前视口做行选中，
    /// 按行名合并值。避免跨视口复用编辑框/runtime id 导致错值。
    /// </summary>
    private List<RowSeed>? TryReadRowsByScrolling(
        PropertyGridQuery query, UiaElementHandle root, IntPtr hwnd,
        int start, int take, List<string> warnings,
        out int revealed, out List<GridCell> lastCells)
    {
        revealed = 0;
        lastCells = new List<GridCell>();
        bool revealValues = string.Equals(query.Reveal, "auto", StringComparison.OrdinalIgnoreCase);
        long deadline = Environment.TickCount64 + 90_000;

        // 1) 只枚举标签，不逐元素读值；500 行也能在数百毫秒内完成。
        UiaFindResult allFound = root.FindDescendants(
            null, UiaNameMatch.Exact, null, null,
            Math.Clamp(query.MaxRows * 8, 2000, 4000), useCache: false);
        List<GridCell> allCells = RemoveContainerCells(
            ReadCells(allFound.Items, hwnd, query, readValues: false));
        List<RowSeed> allRows = BuildRowSeeds(allCells, query, hwnd, out _);

        // provider 只实现可视行时，逐页滚动累计标签（仍不读值）。
        if (allRows.Count < start + take &&
            root.ScrollState() is (true, true, _) &&
            root.ScrollToTop())
        {
            var map = new Dictionary<string, RowSeed>(StringComparer.OrdinalIgnoreCase);
            var order = new List<string>();

            for (int page = 0; page < 40 && Environment.TickCount64 < deadline; page++)
            {
                UiaFindResult found = root.FindDescendants(
                    null, UiaNameMatch.Exact, null, null,
                    Math.Clamp(query.MaxRows * 8, 2000, 4000), useCache: false);
                List<GridCell> cells = RemoveContainerCells(
                    ReadCells(found.Items, hwnd, query, readValues: false));
                int added = 0;

                foreach (RowSeed seed in BuildRowSeeds(cells, query, hwnd, out _))
                {
                    string key = seed.Row.Name.Trim();

                    if (key.Length > 0 && map.TryAdd(key, seed))
                    {
                        order.Add(key);
                        added++;
                    }
                }

                if (order.Count >= start + take)
                {
                    break;
                }

                if (added == 0 && page > 0)
                {
                    break;
                }

                if (!root.ScrollDown())
                {
                    break;
                }

                Thread.Sleep(120);
            }

            if (order.Count > 0)
            {
                allRows = order.Select(key => map[key]).ToList();
            }
        }

        if (allRows.Count == 0)
        {
            return null;
        }

        List<RowSeed> requested = allRows.Skip(start).Take(take).ToList();

        if (!revealValues || requested.Count == 0)
        {
            return requested;
        }

        // 2) 估算可视容量并滚动到目标页附近。
        List<int> heights = allRows
            .Select(row => row.Label.Info.Height)
            .Where(height => height > 0)
            .OrderBy(height => height)
            .ToList();
        int rowHeight = heights.Count > 0 ? heights[heights.Count / 2] : 24;
        int viewHeight = root.Info.Height > 0 ? root.Info.Height : 600;
        int visible = Math.Max(1, viewHeight / Math.Max(1, rowHeight) - 1);
        int scrollableRows = Math.Max(1, allRows.Count - visible);
        double percent = Math.Clamp(start * 100.0 / scrollableRows, 0, 100);

        if (!root.ScrollToPercent(percent) && !root.ScrollToTop())
        {
            return null;
        }

        Thread.Sleep(150);

        // 3) 逐视口 reveal；按行名合值，不再依赖跨视口 runtime id。
        var requestedNames = requested
            .Select(row => row.Row.Name.Trim())
            .Where(name => name.Length > 0)
            .ToHashSet(StringComparer.OrdinalIgnoreCase);
        var values = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        var attempted = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        const int maxPages = 40;
        int pages = 0;
        bool incomplete = false;
        int lastSettled = -1;
        int stalled = 0;

        while (pages < maxPages && Environment.TickCount64 < deadline)
        {
            UiaFindResult found = root.FindDescendants(
                null, UiaNameMatch.Exact, null, null,
                Math.Clamp(query.MaxRows * 8, 2000, 4000), useCache: false);
            List<UiaElementInfo> viewportItems = found.Items
                .Where(item => IsInsideRootViewport(item, root))
                .ToList();
            List<GridCell> cells = RemoveContainerCells(
                ReadCells(viewportItems, hwnd, query));
            lastCells = cells;
            List<RowSeed> pageSeeds = BuildRowSeeds(cells, query, hwnd, out _);

            foreach (RowSeed seed in pageSeeds)
            {
                string name = seed.Row.Name.Trim();

                if (requestedNames.Contains(name) &&
                    seed.Row.Readable &&
                    !string.IsNullOrEmpty(seed.Row.Value))
                {
                    values[name] = seed.Row.Value!;
                }
            }

            List<GridCell> targets = pageSeeds
                .Where(seed =>
                {
                    string name = seed.Row.Name.Trim();
                    return requestedNames.Contains(name) &&
                           !values.ContainsKey(name) &&
                           IsInsideRootViewport(seed.Label.Info, root);
                })
                .Select(seed => seed.Label)
                .ToList();

            if (targets.Count > 0)
            {
                foreach (GridCell target in targets)
                {
                    attempted.Add(target.Info.Name.Trim());
                }

                RevealOutcome outcome = RevealRowValues(cells, targets, root, hwnd, query);
                revealed += outcome.Revealed;
                warnings.AddRange(outcome.Warnings);

                foreach (GridCell cell in outcome.Cells)
                {
                    string name = cell.Info.Name.Trim();

                    if (name.Length > 0 && !string.IsNullOrEmpty(cell.Value))
                    {
                        values[name] = cell.Value;
                    }
                }
            }

            int settled = requested.Count(row =>
                values.ContainsKey(row.Row.Name.Trim()) ||
                attempted.Contains(row.Row.Name.Trim()));

            if (settled >= requested.Count)
            {
                break;
            }

            if (settled <= lastSettled)
            {
                stalled++;
            }
            else
            {
                stalled = 0;
            }

            lastSettled = settled;

            if (stalled >= 2)
            {
                break;
            }

            if (!root.ScrollDown())
            {
                break;
            }

            Thread.Sleep(150);
            pages++;
        }

        if (pages >= maxPages || Environment.TickCount64 >= deadline)
        {
            incomplete = true;
        }

        if (pages > 0)
        {
            warnings.Add($"row_select_autoscroll_pages={pages + 1}");
        }

        if (incomplete)
        {
            warnings.Add("row_select_autoscroll_incomplete");
        }

        // 4) 合并值；未拿到的行保留标签并标记不可读。
        var result = new List<RowSeed>(requested.Count);
        int missing = 0;

        foreach (RowSeed seed in requested)
        {
            string name = seed.Row.Name.Trim();

            if (values.TryGetValue(name, out string? value))
            {
                result.Add(seed with
                {
                    Row = seed.Row with
                    {
                        Value = value,
                        Raw = $"{seed.Row.Name}\t{value}",
                        Source = "row-select",
                        Readable = true,
                        UnreadableReason = null,
                    },
                });
            }
            else
            {
                result.Add(seed);
                missing++;
            }
        }

        if (missing > 0)
        {
            warnings.Add($"row_select_reveal_partial; missing={missing}");
        }

        return result;
    }

    /// <summary>行点击点是否落在网格根可见区内；用于只 reveal 当前视口行。</summary>
    private static bool IsInsideRootViewport(UiaElementInfo info, UiaElementHandle root)
    {
        if (info.Offscreen || info.Width <= 0 || info.Height <= 0)
        {
            return false;
        }

        UiaElementInfo view = root.Info;

        if (view.Width <= 0 || view.Height <= 0)
        {
            return true;
        }

        int x = info.Left + Math.Clamp(info.Width / 4, 8, 80);
        int y = info.Top + Math.Max(1, info.Height) / 2;

        return x >= view.Left && y >= view.Top && x < view.Right && y < view.Bottom;
    }

    /// <summary>行点击点是否落在窗口和网格可见区内；不可见时先 ScrollIntoView。</summary>
    private static bool IsRowPointVisible(
        UiaElementInfo info, WindowInfo window, UiaElementHandle? root)
    {
        if (info.Offscreen || info.Width <= 0 || info.Height <= 0)
        {
            return false;
        }

        int x = info.Left + Math.Clamp(info.Width / 4, 8, 80);
        int y = info.Top + Math.Max(1, info.Height) / 2;

        if (x < window.Rect.Left || y < window.Rect.Top ||
            x >= window.Rect.Right || y >= window.Rect.Bottom)
        {
            return false;
        }

        if (root is not null)
        {
            UiaElementInfo viewport = root.Info;

            if (viewport.Width > 0 && viewport.Height > 0 &&
                (x < viewport.Left || y < viewport.Top ||
                 x >= viewport.Right || y >= viewport.Bottom))
            {
                return false;
            }
        }

        return true;
    }

    private static bool IsPointOverWindow(IntPtr hwnd, int x, int y)
    {
        IntPtr target = NativeMethods.WindowFromPoint(new NativeMethods.POINT { X = x, Y = y });

        if (target == IntPtr.Zero)
        {
            return false;
        }

        if (target == hwnd)
        {
            return true;
        }

        IntPtr targetRoot = NativeMethods.GetAncestor(target, NativeMethods.GaRoot);
        IntPtr windowRoot = NativeMethods.GetAncestor(hwnd, NativeMethods.GaRoot);

        if (targetRoot == IntPtr.Zero)
        {
            targetRoot = target;
        }

        if (windowRoot == IntPtr.Zero)
        {
            windowRoot = hwnd;
        }

        return targetRoot == windowRoot;
    }

    private static int CountOffscreenRowCandidates(IReadOnlyList<UiaElementInfo> infos) =>
        infos.Count(info =>
            (info.Width <= 0 || info.Height <= 0) &&
            !string.IsNullOrWhiteSpace(info.Name) &&
            !info.Name.Contains('\t') &&
            !info.Name.Contains('\n') &&
            info.ControlTypeName is "Custom" or "Text" or "ListItem" or "TreeItem");

    private static List<GridCell> RemoveContainerCells(List<GridCell> cells)
    {
        if (cells.Count < 3)
        {
            return cells;
        }

        List<int> heights = cells
            .Select(cell => cell.Info.Height)
            .OrderBy(height => height)
            .ToList();
        int median = heights[heights.Count / 2];
        int threshold = Math.Max(48, median * 3);
        List<GridCell> filtered = cells
            .Where(cell => cell.Info.Height <= threshold)
            .ToList();

        return filtered.Count > 0 ? filtered : cells;
    }

    private List<PropertyGridRowView> BuildRows(
        List<GridCell> cells, PropertyGridQuery query, IntPtr hwnd, out int totalRows)
    {
        List<RowSeed> seeds = BuildRowSeeds(cells, query, hwnd, out totalRows);
        int start = Math.Max(0, query.RowStart);
        return seeds
            .Skip(start)
            .Take(Math.Clamp(query.MaxRows, 1, 500))
            .Select(seed => seed.Row)
            .ToList();
    }

    private List<RowSeed> BuildRowSeeds(
        List<GridCell> cells, PropertyGridQuery query, IntPtr hwnd, out int totalRows)
    {
        List<List<GridCell>> groups = GroupRows(cells);
        var seeds = new List<RowSeed>();

        foreach (List<GridCell> row in groups.OrderBy(item => item.Min(cell => cell.Info.Top)))
        {
            List<GridCell> sorted = row.OrderBy(cell => cell.Info.Left).ToList();
            PropertyGridRowView? built = BuildRow(sorted, seeds.Count, query, hwnd);

            if (built is not null)
            {
                seeds.Add(new RowSeed(built, sorted[0]));
            }
        }

        totalRows = seeds.Count;
        return seeds;
    }

    private static List<List<GridCell>> GroupRows(List<GridCell> cells)
    {
        var rows = new List<List<GridCell>>();

        foreach (GridCell cell in cells)
        {
            int tolerance = Math.Max(8, cell.Info.Height / 2 + 2);
            List<GridCell>? row = rows.FirstOrDefault(existing =>
                Math.Abs(existing[0].Info.Top - cell.Info.Top) <= tolerance);

            if (row is null)
            {
                row = new List<GridCell>();
                rows.Add(row);
            }

            row.Add(cell);
        }

        return rows;
    }

    private PropertyGridRowView? BuildRow(
        List<GridCell> sorted, int index, PropertyGridQuery query, IntPtr hwnd)
    {
        if (sorted.Count == 0)
        {
            return null;
        }

        GridCell first = sorted[0];
        string label = first.Info.Name;
        string? value = null;
        string source = first.Source;
        double? confidence = first.Confidence;
        bool password = sorted.Any(cell => cell.Password);
        string? parseError = null;

        if (sorted.Count == 1)
        {
            string? raw = FirstNonEmpty(first.Value, first.Info.Value, first.Info.Text);

            // WinForms PropertyGrid 常见形态：一个元素同时带 Name(标签) 与 Value(值)。
            if (!string.IsNullOrEmpty(first.Info.Name) &&
                !string.IsNullOrEmpty(raw) &&
                !raw.Contains('\t') &&
                !raw.Contains('\n'))
            {
                label = first.Info.Name;
                value = raw;
                source = first.Source;
            }
            else
            {
                // 只有带分隔符的 Name 才能作为整行 name\tvalue 解析；
                // 普通 Name 只当标签，不能再冒充值。
                if (string.IsNullOrEmpty(raw) &&
                    !string.IsNullOrEmpty(first.Info.Name) &&
                    (first.Info.Name.Contains('\t') || first.Info.Name.Contains('\n')))
                {
                    raw = first.Info.Name;
                }

                if (!string.IsNullOrEmpty(raw))
                {
                    LabelValueParseResult parsed = LabelValueParser.Parse(raw);

                    if (!string.IsNullOrEmpty(parsed.Name))
                    {
                        label = parsed.Name;
                    }

                    value = parsed.Value;
                    parseError = parsed.Error;
                    source = first.Source;
                }
            }
        }
        else
        {
            // 行内单元格：最左列是标签，右侧拼接为值。
            var parts = new List<string>();

            foreach (GridCell cell in sorted.Skip(1))
            {
                string? part = FirstNonEmpty(cell.Value, cell.Info.Value, cell.Info.Text);

                if (!string.IsNullOrEmpty(part))
                {
                    parts.Add(part);

                    // 值来自哪个单元格就以哪个单元格的 source 为准；
                    // 否则整行会错误地标成 label，调用方无法知道是 row-select 还是 uia-value。
                    if (cell.Source != "none")
                    {
                        source = cell.Source;
                        confidence = cell.Confidence;
                    }
                }
            }

            if (string.IsNullOrEmpty(label))
            {
                label = sorted[1].Info.Name;
            }

            value = parts.Count == 0 ? null : string.Join("\t", parts);

            if (string.IsNullOrEmpty(value) && HasLabelValueSeparator(first.Info.Name))
            {
                // 有些网格把整行文本放在标签单元格的 Name 中。
                LabelValueParseResult parsed = LabelValueParser.Parse(first.Info.Name);

                if (!string.IsNullOrEmpty(parsed.Value))
                {
                    label = parsed.Name ?? label;
                    value = parsed.Value;
                    source = first.Source == "none" ? source : first.Source;
                }
            }
        }

        label = label.Trim();

        if (label.Length == 0 && string.IsNullOrEmpty(value))
        {
            return null;
        }

        string? rawText = string.IsNullOrEmpty(value) ? first.Info.Name : $"{label}\t{value}";
        bool readable = !string.IsNullOrEmpty(value);
        string? labelRef = string.IsNullOrEmpty(first.Info.RuntimeId)
            ? null
            : _state.RegisterElement(first.Info, hwnd);
        string? valueRef = sorted.Count > 1 && !string.IsNullOrEmpty(sorted[1].Info.RuntimeId)
            ? _state.RegisterElement(sorted[1].Info, hwnd)
            : null;

        if (source == "row-select")
        {
            // 属性网格复用同一个就地编辑框，runtime_id 不能代表某一行；
            // 值已在本次读取时取回，避免后续 read_element 指到别的行。
            valueRef = null;
        }

        return new PropertyGridRowView(
            index,
            label,
            password ? null : value,
            rawText,
            labelRef,
            labelRef,
            valueRef,
            source,
            confidence,
            readable,
            password,
            readable ? null : "value_empty",
            parseError);
    }

    private bool WaitGridStable(
        PropertyGridQuery query,
        List<GridCell> cells,
        IntPtr hwnd,
        string fingerprint,
        out List<PropertyGridRowView> rows)
    {
        int quietMs = Math.Clamp(query.QuietMs, 0, 2000);
        long started = Environment.TickCount64;
        rows = BuildRows(cells, query, hwnd, out _);

        while (Environment.TickCount64 - started < Math.Max(quietMs, 300))
        {
            Thread.Sleep(30);
            List<GridCell> next = ReadCells(cells.Select(cell => cell.Info).ToList(), hwnd, query);
            List<PropertyGridRowView> nextRows = BuildRows(next, query, hwnd, out _);
            string nextFingerprint = RowsFingerprint(nextRows);

            if (string.Equals(fingerprint, nextFingerprint, StringComparison.Ordinal))
            {
                rows = nextRows;
                return true;
            }

            fingerprint = nextFingerprint;
            rows = nextRows;
        }

        return false;
    }

    private List<PropertyGridRowView> FillUnreadableRowsWithClipboard(
        IReadOnlyList<PropertyGridRowView> rows, PropertyGridQuery query, List<string> warnings)
    {
        var output = new List<PropertyGridRowView>(rows.Count);
        int failed = 0;

        foreach (PropertyGridRowView row in rows)
        {
            if (row.Readable || row.Password || string.IsNullOrWhiteSpace(row.Ref))
            {
                output.Add(row);
                continue;
            }

            try
            {
                CopyTextView copied = CopyText(new CopyTextQuery
                {
                    Ref = row.Ref,
                    ValueRef = row.ValueRef,
                    CopyMode = query.CopyMode,
                    RestoreClipboard = true,
                    WaitMs = 1500,
                });
                string? value = copied.Parsed.Count > 0
                    ? copied.Parsed[0].Value
                    : copied.Text;

                output.Add(string.IsNullOrEmpty(value)
                    ? row
                    : row with
                    {
                        Value = value,
                        Raw = copied.Raw ?? $"{row.Name}\t{value}",
                        Source = "clipboard",
                        Readable = true,
                        UnreadableReason = null,
                    });
            }
            catch (ToolException)
            {
                failed++;
                output.Add(row);
            }
        }

        if (failed > 0)
        {
            warnings.Add($"clipboard_row_copy_failed; failed_count={failed}");
        }

        return output;
    }

    private static string RowsFingerprint(IReadOnlyList<PropertyGridRowView> rows) =>
        string.Join(
            "\u0001",
            rows.Select(row => $"{row.Name}\u0002{row.Value}\u0002{row.Readable}"));

    private static string DetermineGridSource(IReadOnlyList<PropertyGridRowView> rows)
    {
        foreach (string source in rows.Select(row => row.Source).Distinct(StringComparer.Ordinal))
        {
            if (source != "none")
            {
                return source;
            }
        }

        return "none";
    }

    private static List<PropertyGridRowView> ApplyValueTypes(
        List<PropertyGridRowView> rows, bool includeTypes)
    {
        if (!includeTypes)
        {
            return rows;
        }

        return rows.Select(row => row with { ValueType = InferValueType(row.Value) }).ToList();
    }

    private static string? InferValueType(string? value)
    {
        if (string.IsNullOrWhiteSpace(value))
        {
            return "unknown";
        }

        string text = value.Trim();

        if (bool.TryParse(text, out _))
        {
            return "bool";
        }

        if (long.TryParse(text, System.Globalization.NumberStyles.Integer,
                System.Globalization.CultureInfo.InvariantCulture, out _))
        {
            return "int";
        }

        if (text.StartsWith('#') && text.Length == 7 ||
            text.StartsWith("0x", StringComparison.OrdinalIgnoreCase) && text.Length <= 8)
        {
            return "color";
        }

        return "string";
    }

    private static string NormalizeValueBackend(string? mode) =>
        string.Equals(mode, "clipboard", StringComparison.OrdinalIgnoreCase) ? "auto" : mode ?? "auto";

    private static bool HasLabelValueSeparator(string? value) =>
        !string.IsNullOrEmpty(value) && (value.Contains('\t') || value.Contains('\n'));

    private static string? FirstNonEmpty(params string?[] values) =>
        values.FirstOrDefault(value => !string.IsNullOrEmpty(value));
}

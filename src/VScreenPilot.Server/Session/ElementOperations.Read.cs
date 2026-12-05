using System.Diagnostics;
using System.Text.Json.Nodes;
using VScreenPilot.Apps;
using VScreenPilot.Errors;
using VScreenPilot.Platform.Displays;
using VScreenPilot.Services;
using VScreenPilot.Ui;
using VScreenPilot.Uia;
using VScreenPilot.Views;

namespace VScreenPilot.Session;

internal sealed partial class ElementOperations
{
    private readonly ElementValueReader _values;

    /// <summary>读取单个元素的完整语义状态；不要求窗口在虚拟屏上。</summary>
    public ReadElementView ReadElement(ReadElementQuery query)
    {
        if (string.IsNullOrWhiteSpace(query.Ref))
        {
            throw new ToolException("E_INVALID_ARG", "read_element 需要 ref");
        }

        ElementRefEntry probe = _state.Resolver.Require(query.Ref.Trim());
        var watch = Stopwatch.StartNew();
        int maxChars = Math.Clamp(query.MaxChars, 1, 65536);

        if (MsaaService.TryParse(probe.RuntimeId, out IntPtr msaaHwnd, out int ordinal))
        {
            return ReadMsaaElement(probe, msaaHwnd, ordinal, maxChars, query, watch);
        }

        if (string.Equals(query.Backend, "msaa", StringComparison.OrdinalIgnoreCase))
        {
            return ReadMsaaForUia(probe, maxChars, query, watch);
        }

        using UiaElementHandle handle = _state.Resolver.ResolveRead(
            probe.Ref, out ElementRefEntry entry, out bool refreshed);

        ValueReadResult value = _values.Read(
            handle, entry.Hwnd, maxChars, backend: query.Backend);

        if (query.AllowClipboard && !value.Readable && !handle.Info.Password)
        {
            value = TryClipboardValue(entry.Ref, value);
        }

        UiaElementObservation observation = handle.Observe();
        int dpi = WindowDpi(entry.Hwnd);
        var bounds = new BoundsView(
            handle.Info.Left, handle.Info.Top, handle.Info.Width, handle.Info.Height);

        bool stable = true;

        if (string.Equals(query.Freshness, "stable", StringComparison.OrdinalIgnoreCase))
        {
            stable = WaitStable(handle, value, query.QuietMs, maxChars, query.Backend, out value, out observation);
        }

        bool password = handle.Info.Password;
        string source = password ? "password" : value.Source;
        bool readable = password || value.Readable;
        string? elementValue = password ? null : ValueForElement(value, handle.Info.ControlTypeName);
        string? elementText = password ? null : TextForElement(value);
        string? unreadableReason = readable
            ? null
            : value.Kind == ValueKind.Label
                ? "label_only"
                : value.Detail ?? "no_value_provider";
        watch.Stop();
        long age = watch.ElapsedMilliseconds;

        return new ReadElementView(
            entry.Ref,
            handle.Info.Name,
            elementValue,
            elementText,
            handle.ReadStringProperty(UiaService.HelpTextPropertyId),
            handle.ReadStringProperty(UiaService.ItemStatusPropertyId),
            observation.Toggle,
            observation.Selected,
            observation.Expanded,
            observation.ExpandedState,
            handle.Info.Enabled,
            !handle.Info.Offscreen && handle.Info.Width > 0 && handle.Info.Height > 0,
            handle.Info.Offscreen,
            handle.Info.Focusable,
            handle.Info.Focused,
            password,
            observation.Patterns,
            source,
            password ? null : value.Confidence,
            DateTimeOffset.UtcNow.ToString("O"),
            age,
            stable,
            readable,
            observation.ValueReadOnly == false && !password,
            observation.Patterns.Any(name =>
                name is "Invoke" or "SelectionItem" or "ExpandCollapse" or "Toggle"),
            unreadableReason,
            readable ? null : value.Tried,
            bounds,
            bounds,
            "uia",
            dpi / 96.0,
            RowRef: null,
            LabelRef: null,
            ValueRef: null,
            refreshed);
    }

    /// <summary>按 ref 重新解析并返回最新 runtime_id/bounds；用于确认元素没有漂移。</summary>
    public RefreshElementView RefreshElement(string reference, int msaaMaxDepth = 8)
    {
        ElementRefEntry probe = _state.Resolver.Require(reference);

        if (MsaaService.TryParse(probe.RuntimeId, out IntPtr msaaHwnd, out int ordinal))
        {
            MsaaNodeReadResult? node = _state.Uia.InvokeMsaa(
                () => MsaaService.ReadNode(msaaHwnd, ordinal));

            if (node is null)
            {
                throw new ToolException(
                    "E_ELEMENT_STALE",
                    "MSAA 节点已不可读，请重新 find_element",
                    new JsonObject { ["ref"] = probe.Ref });
            }

            return new RefreshElementView(
                probe.Ref,
                true,
                probe.RuntimeId,
                new BoundsView(node.Left, node.Top, node.Width, node.Height),
                "msaa");
        }

        using UiaElementHandle handle = _state.Resolver.ResolveRead(
            probe.Ref, out ElementRefEntry entry, out bool refreshed);
        BoundsView bounds = new(
            handle.Info.Left, handle.Info.Top, handle.Info.Width, handle.Info.Height);

        return new RefreshElementView(
            entry.Ref, refreshed, handle.Info.RuntimeId, bounds, "uia");
    }

    private ReadElementView ReadMsaaForUia(
        ElementRefEntry probe, int maxChars, ReadElementQuery query, Stopwatch watch)
    {
        MsaaFindResult found = _state.Uia.InvokeMsaa(() => MsaaService.FindElements(
            probe.Hwnd, probe.Name, UiaNameMatch.Exact, null, 2000, query.MsaaMaxDepth));

        if (found.Items.Count == 0)
        {
            throw new ToolException(
                "E_ELEMENT_STALE",
                "按名称重定位 MSAA 节点失败，请重新 find_element",
                new JsonObject { ["ref"] = probe.Ref, ["name"] = probe.Name });
        }

        long CenterX(UiaElementInfo item) => item.Left + Math.Max(1, item.Width) / 2L;
        long CenterY(UiaElementInfo item) => item.Top + Math.Max(1, item.Height) / 2L;
        long targetX = probe.Left + Math.Max(1, probe.Right - probe.Left) / 2L;
        long targetY = probe.Top + Math.Max(1, probe.Bottom - probe.Top) / 2L;

        UiaElementInfo best = found.Items
            .OrderBy(item => Math.Abs(CenterX(item) - targetX) + Math.Abs(CenterY(item) - targetY))
            .First();

        if (!MsaaService.TryParse(best.RuntimeId, out IntPtr hwnd, out int ordinal))
        {
            throw new ToolException(
                "E_ELEMENT_STALE",
                "MSAA 候选缺少可解析的 runtime_id",
                new JsonObject { ["ref"] = probe.Ref });
        }

        return ReadMsaaElement(probe, hwnd, ordinal, maxChars, query, watch);
    }

    private ReadElementView ReadMsaaElement(
        ElementRefEntry probe, IntPtr hwnd, int ordinal, int maxChars,
        ReadElementQuery query, Stopwatch watch)
    {
        MsaaNodeReadResult? node = _state.Uia.InvokeMsaa(
            () => MsaaService.ReadNode(hwnd, ordinal, query.MsaaMaxDepth));

        if (node is null)
        {
            throw new ToolException(
                "E_ELEMENT_STALE",
                "MSAA 节点已不可读，请重新 find_element",
                new JsonObject { ["ref"] = probe.Ref });
        }

        ValueReadResult value = _values.ReadMsaa(hwnd, ordinal, maxChars);
        var bounds = new BoundsView(node.Left, node.Top, node.Width, node.Height);
        bool enabled = (node.State & 0x1) == 0;
        bool offscreen = (node.State & 0x10000) != 0 || (node.State & 0x8000) != 0;
        var patterns = new List<string> { "LegacyIAccessible" };
        string? elementValue = ValueForElement(value, probe.ControlTypeName);
        string? elementText = TextForElement(value);
        string? unreadableReason = value.Readable
            ? null
            : value.Kind == ValueKind.Label
                ? "label_only"
                : value.Detail ?? "msaa_value_empty";
        watch.Stop();

        return new ReadElementView(
            probe.Ref,
            node.Name ?? probe.Name,
            elementValue,
            elementText,
            node.Help,
            null,
            null,
            null,
            null,
            null,
            enabled,
            !offscreen && node.Width > 0 && node.Height > 0,
            offscreen,
            false,
            false,
            false,
            patterns,
            value.Source,
            value.Confidence,
            DateTimeOffset.UtcNow.ToString("O"),
            watch.ElapsedMilliseconds,
            true,
            value.Readable,
            false,
            false,
            unreadableReason,
            value.Readable ? null : value.Tried,
            bounds,
            bounds,
            "msaa",
            WindowDpi(hwnd) / 96.0,
            RowRef: null,
            LabelRef: null,
            ValueRef: null,
            query.Freshness != "cached");
    }

    private ValueReadResult TryClipboardValue(string reference, ValueReadResult previous)
    {
        try
        {
            CopyTextView copied = CopyText(new CopyTextQuery
            {
                Ref = reference,
                CopyMode = "cell",
                SelectAll = true,
                WaitMs = 1200,
                RestoreClipboard = true,
            });

            if (string.IsNullOrWhiteSpace(copied.Text))
            {
                return previous;
            }

            return previous with
            {
                Value = copied.Text,
                Text = null,
                Source = "clipboard",
                Pattern = "Ctrl+C",
                Confidence = 0.8,
                Detail = null,
                Kind = ValueKind.Value,
            };
        }
        catch (ToolException)
        {
            return previous;
        }
    }

    private bool WaitStable(
        UiaElementHandle handle,
        ValueReadResult initial,
        int quietMs,
        int maxChars,
        string backend,
        out ValueReadResult final,
        out UiaElementObservation observation)
    {
        quietMs = Math.Clamp(quietMs, 0, 2000);
        var watch = Stopwatch.StartNew();
        ValueReadResult previous = initial;
        observation = handle.Observe();
        string fingerprint = Fingerprint(previous, observation);
        final = previous;

        while (watch.ElapsedMilliseconds < Math.Max(quietMs, 250))
        {
            Thread.Sleep(25);
            ValueReadResult next = _values.Read(handle, IntPtr.Zero, maxChars, backend: backend);
            UiaElementObservation nextObservation = handle.Observe();
            string nextFingerprint = Fingerprint(next, nextObservation);

            if (string.Equals(fingerprint, nextFingerprint, StringComparison.Ordinal))
            {
                final = next;
                observation = nextObservation;
                return true;
            }

            fingerprint = nextFingerprint;
            final = next;
            observation = nextObservation;
        }

        return false;
    }

    private static string Fingerprint(ValueReadResult value, UiaElementObservation observation) =>
        string.Join(
            "\u0001",
            value.Value ?? string.Empty,
            value.Text ?? string.Empty,
            observation.Toggle?.ToString() ?? "-",
            observation.Selected?.ToString() ?? "-",
            observation.Expanded?.ToString() ?? "-");

    private static string? ValueForElement(ValueReadResult value, string controlType) =>
        value.Kind switch
        {
            ValueKind.Value => value.Value,
            // 只有 Edit/Document 的 TextPattern 才允许当作 value；普通 Text 只进 text。
            ValueKind.Text when controlType is "Edit" or "Document" => value.Text,
            _ => null,
        };

    private static string? TextForElement(ValueReadResult value) =>
        value.Kind == ValueKind.Text ? value.Text : null;

    private static int WindowDpi(IntPtr hwnd)
    {
        if (hwnd == IntPtr.Zero)
        {
            return 96;
        }

        try
        {
            uint dpi = VScreenPilot.Interop.NativeMethods.GetDpiForWindow(hwnd);
            return dpi == 0 ? 96 : (int)dpi;
        }
        catch (EntryPointNotFoundException)
        {
            return 96;
        }
    }
}

using VScreenPilot.Errors;
using VScreenPilot.Input;
using VScreenPilot.Platform.Displays;
using VScreenPilot.Services;
using VScreenPilot.Ui;
using VScreenPilot.Uia;
using VScreenPilot.Views;

namespace VScreenPilot.Session;

internal sealed partial class ElementOperations
{
    /// <summary>
    /// 选中并复制目标元素/区域文本。属性网格默认复制整行（点标签格 + Ctrl+C），
    /// 再按 name\tvalue 解析；cell 模式复制值单元格。
    /// </summary>
    public CopyTextView CopyText(CopyTextQuery query)
    {
        string targetRef = FirstNonEmpty(query.LabelRef, query.Ref)
            ?? throw new ToolException("E_INVALID_ARG", "copy_text 需要 ref/label_ref/value_ref");

        if (query.CopyMode == "cell" && !string.IsNullOrWhiteSpace(query.ValueRef))
        {
            targetRef = query.ValueRef;
        }

        ElementRefEntry entry = _state.Resolver.Require(targetRef);

        if (MsaaService.TryParse(entry.RuntimeId, out IntPtr msaaHwnd, out int msaaOrdinal))
        {
            return CopyMsaaText(entry, msaaHwnd, msaaOrdinal, query);
        }

        using UiaElementHandle primary = _state.Resolver.ResolveRead(
            targetRef, out ElementRefEntry resolved, out _);

        if (primary.Info.Password || query.CopyMode == "cell" && IsPasswordRef(query.ValueRef))
        {
            throw new ToolException(
                "E_SECURITY_BLOCKED",
                "密码控件禁止通过剪贴板读取",
                new System.Text.Json.Nodes.JsonObject { ["ref"] = targetRef, ["password"] = true },
                retryable: false,
                hint: "密码字段只能确认存在，不能读出或复制",
                stage: "security");
        }

        var display = _apps.EnsureDisplay();
        _apps.RequireOnDisplay(display, resolved.Hwnd, "copy_text");

        ClipboardSnapshot snapshot = ClipboardText.Capture();

        if (snapshot.HasNonText && !query.AllowNonText)
        {
            throw new ToolException(
                "E_CLIPBOARD_UNSAFE",
                "剪贴板包含图片/文件等非文本内容，复制文本会清空且无法还原",
                new System.Text.Json.Nodes.JsonObject
                {
                    ["ref"] = targetRef,
                    ["has_non_text"] = true,
                    ["restore_clipboard"] = query.RestoreClipboard,
                },
                retryable: false,
                hint: "先让用户备份剪贴板，或显式传 allow_non_text=true 并接受非文本内容无法还原",
                stage: "clipboard");
        }

        long before = snapshot.Sequence;
        var warnings = new List<string>();
        bool changed = false;
        string? raw = null;

        if (snapshot.HasNonText)
        {
            warnings.Add("clipboard_non_text_left_overwritten");
        }

        // 属性网格行：先点标签格选中整行；没有变化再点值单元格重试。
        bool copied = TryCopyAt(primary.Info, query, resolved.Hwnd, before, out raw);

        if (!copied && query.CopyMode == "row" && !string.IsNullOrWhiteSpace(query.ValueRef))
        {
            ElementRefEntry valueEntry = _state.Resolver.Require(query.ValueRef);
            using UiaElementHandle valueHandle = _state.Resolver.ResolveRead(
                query.ValueRef, out _, out _);
            copied = TryCopyAt(valueHandle.Info, query, valueEntry.Hwnd, before, out raw);

            if (copied)
            {
                warnings.Add("row_copy_fallback_value_cell");
            }
        }

        changed = ClipboardText.GetSequence() != before;

        if (!changed)
        {
            warnings.Add("clipboard_unchanged");
        }

        long sequence = ClipboardText.GetSequence();
        string? text = raw?.Trim();

        if (query.RestoreClipboard)
        {
            ClipboardText.Restore(snapshot);

            if (snapshot.HasNonText)
            {
                warnings.Add("clipboard_non_text_not_restored");
            }
        }

        IReadOnlyList<JsonPropertyPairView> parsed = ParseCopiedText(text, query.CopyMode);

        return new CopyTextView(
            entry.Ref,
            text,
            raw,
            parsed,
            sequence,
            changed,
            "clipboard",
            new BoundsView(
                primary.Info.Left, primary.Info.Top,
                primary.Info.Width, primary.Info.Height),
            warnings.Count == 0 ? null : warnings);
    }

    private CopyTextView CopyMsaaText(
        ElementRefEntry entry, IntPtr hwnd, int ordinal, CopyTextQuery query)
    {
        var bounds = _state.Uia.InvokeMsaa(() => MsaaService.GetBounds(hwnd, ordinal));

        if (bounds is null)
        {
            throw new ToolException(
                "E_ELEMENT_STALE",
                "MSAA 节点已不可用，请重新 find_element",
                new System.Text.Json.Nodes.JsonObject { ["ref"] = entry.Ref });
        }

        var display = _apps.EnsureDisplay();
        _apps.RequireOnDisplay(display, hwnd, "copy_text");

        ClipboardSnapshot snapshot = ClipboardText.Capture();

        if (snapshot.HasNonText && !query.AllowNonText)
        {
            throw new ToolException(
                "E_CLIPBOARD_UNSAFE",
                "剪贴板包含图片/文件等非文本内容，复制文本会清空且无法还原",
                new System.Text.Json.Nodes.JsonObject
                {
                    ["ref"] = entry.Ref,
                    ["has_non_text"] = true,
                },
                retryable: false,
                hint: "先让用户备份剪贴板，或显式传 allow_non_text=true",
                stage: "clipboard");
        }

        var warnings = new List<string>();

        if (snapshot.HasNonText)
        {
            warnings.Add("clipboard_non_text_left_overwritten");
        }

        var info = new UiaElementInfo(
            entry.RuntimeId,
            entry.Name,
            entry.AutomationId,
            0,
            entry.ControlTypeName,
            bounds.Value.Left,
            bounds.Value.Top,
            bounds.Value.Left + bounds.Value.Width,
            bounds.Value.Top + bounds.Value.Height,
            true,
            false,
            entry.Pid,
            string.Empty,
            false,
            false,
            false);

        bool selectAll = query.SelectAll || query.CopyMode == "cell";
        bool copied = TryCopyAt(info, query with { SelectAll = selectAll }, hwnd, snapshot.Sequence, out string? raw);
        long sequence = ClipboardText.GetSequence();
        bool changed = sequence != snapshot.Sequence;

        if (!changed)
        {
            warnings.Add("clipboard_unchanged");
        }

        string? text = raw?.Trim();

        if (query.RestoreClipboard)
        {
            ClipboardText.Restore(snapshot);

            if (snapshot.HasNonText)
            {
                warnings.Add("clipboard_non_text_not_restored");
            }
        }

        IReadOnlyList<JsonPropertyPairView> parsed = ParseCopiedText(text, query.CopyMode);

        return new CopyTextView(
            entry.Ref,
            text,
            raw,
            parsed,
            sequence,
            changed,
            "msaa",
            new BoundsView(bounds.Value.Left, bounds.Value.Top, bounds.Value.Width, bounds.Value.Height),
            warnings.Count == 0 ? null : warnings);
    }

    private bool IsPasswordRef(string? reference)
    {
        if (string.IsNullOrWhiteSpace(reference))
        {
            return false;
        }

        ElementRefEntry entry = _state.Resolver.Require(reference);
        using UiaElementHandle handle = _state.Resolver.ResolveRead(reference, out _, out _);
        return handle.Info.Password;
    }

    private bool TryCopyAt(
        UiaElementInfo info, CopyTextQuery query, IntPtr hwnd, long before, out string? raw)
    {
        int x = info.Left + Math.Max(1, info.Width) / 2;
        int y = info.Top + Math.Max(1, info.Height) / 2;
        ClickCopyPoint(x, y, hwnd);

        if (query.SelectAll)
        {
            _input.PressKeys(
                "Ctrl+A", keepForeground: false, pid: null, allowSystemKeys: false,
                observe: false, hwnd: hwnd.ToInt64(), target: null);
        }

        _input.PressKeys(
            "Ctrl+C", keepForeground: false, pid: null, allowSystemKeys: false,
            observe: false, hwnd: hwnd.ToInt64(), target: null);

        bool changed = ClipboardText.WaitForChange(before, Math.Clamp(query.WaitMs, 100, 5000));
        raw = changed ? ClipboardText.GetText() : null;
        return changed;
    }

    private void ClickCopyPoint(int x, int y, IntPtr hwnd)
    {
        ClickView click = _input.Click(new SessionClickRequest(
            x, y, "left", 1, "auto", KeepForeground: false, Observe: false,
            FallbackInput: false, AbortOnWindowChange: false));

        if (!click.Verified && click.SuspectNoop == true)
        {
            // 消息点击被忽略时，复制路径才允许 SendInput，且只影响目标窗口。
            _input.Click(new SessionClickRequest(
                x, y, "left", 1, "input", KeepForeground: false, Observe: false,
                FallbackInput: true, AbortOnWindowChange: false));
        }

        _ = hwnd;
    }

    private static IReadOnlyList<JsonPropertyPairView> ParseCopiedText(string? text, string copyMode)
    {
        if (string.IsNullOrWhiteSpace(text) || copyMode != "row")
        {
            return Array.Empty<JsonPropertyPairView>();
        }

        var output = new List<JsonPropertyPairView>();

        foreach (string line in text.Replace("\r\n", "\n").Split('\n'))
        {
            if (string.IsNullOrWhiteSpace(line))
            {
                continue;
            }

            LabelValueParseResult parsed = LabelValueParser.Parse(line);

            if (!string.IsNullOrEmpty(parsed.Name))
            {
                output.Add(new JsonPropertyPairView(
                    parsed.Name, parsed.Value ?? string.Empty));
            }
        }

        return output;
    }
}

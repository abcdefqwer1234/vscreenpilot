using VScreenPilot.Interop;
using VScreenPilot.Uia;

namespace VScreenPilot.Session;

/// <summary>值的语义类别：值、正文、标签、辅助属性。</summary>
internal enum ValueKind
{
    None,
    Value,
    Text,
    Label,
    Property,
}

/// <summary>一次值读取的完整结果；source 表示真正命中的 provider。</summary>
internal sealed record ValueReadResult(
    string? Value,
    string? Text,
    string Source,
    string? Pattern,
    double? Confidence,
    IReadOnlyList<string> Tried,
    string? Detail = null,
    ValueKind Kind = ValueKind.None,
    string? Label = null,
    string? Property = null)
{
    public bool Readable => Kind is ValueKind.Value or ValueKind.Text;
}

/// <summary>
/// 统一值读取链：UIA Text/Value/Legacy/属性 → MSAA → Win32 → 调用方提供的兜底。
/// 每一步都记录是否尝试过，失败时由上层返回 E_VALUE_UNREADABLE + tried[]。
/// </summary>
internal sealed class ElementValueReader
{
    private readonly UiaHost _uia;

    public ElementValueReader(UiaHost uia) => _uia = uia;

    public ValueReadResult Read(
        UiaElementHandle handle,
        IntPtr hwnd,
        int maxChars = 65536,
        Func<string?>? clipboard = null,
        Func<string?>? ocr = null,
        string backend = "auto")
    {
        string mode = (backend ?? "auto").Trim().ToLowerInvariant();
        bool useUia = mode is "auto" or "uia";
        bool useMsaa = mode is "auto" or "msaa";
        bool useWin32 = mode is "auto" or "win32";
        bool useFallbacks = mode == "auto";
        var tried = new List<string>();
        string? label = null;
        string? property = null;

        // 1. UIA TextPattern / ValuePattern；Legacy 只接受 Value，Name 作为 label。
        if (useUia)
        {
            tried.Add("uia-text");
            tried.Add("uia-value");
            (string? Text, string? Source) uia = handle.GetTextWithSource(maxChars);

            if (!string.IsNullOrEmpty(uia.Text))
            {
                ValueKind kind = string.Equals(uia.Source, "uia-text", StringComparison.Ordinal)
                    ? ValueKind.Text
                    : ValueKind.Value;
                return new ValueReadResult(
                    kind == ValueKind.Value ? uia.Text : null,
                    kind == ValueKind.Text ? uia.Text : null,
                    uia.Source ?? "uia-text",
                    PatternName(uia.Source),
                    null,
                    tried,
                    Kind: kind);
            }

            tried.Add("uia-legacy");
            UiaLegacyReadResult legacy = handle.ReadLegacy();

            if (!string.IsNullOrEmpty(legacy.Value))
            {
                return new ValueReadResult(
                    legacy.Value, null, "uia-legacy", "LegacyIAccessible", null, tried,
                    Kind: ValueKind.Value);
            }

            label ??= EmptyToNull(legacy.Name);
            property ??= EmptyToNull(legacy.Description) ?? EmptyToNull(legacy.Help);

            // 2. UIA 字符串属性：只作为 property，不再冒充 value。
            tried.Add("uia-property");

            foreach ((string name, int propertyId) in UiaProperties)
            {
                string? value = handle.ReadStringProperty(propertyId);

                if (!string.IsNullOrEmpty(value))
                {
                    property ??= value;
                    break;
                }
            }

            if (!useFallbacks && !HasLaterProvider(useMsaa, useWin32))
            {
                return Incomplete("uia_value_empty", tried, label, property);
            }
        }

        int centerX = handle.Info.Left + Math.Max(1, handle.Info.Width) / 2;
        int centerY = handle.Info.Top + Math.Max(1, handle.Info.Height) / 2;

        // MSAA/Win32 都是“按点读取”，窗口被其他应用遮挡时会读到遮挡窗口的文字。
        // 物理屏模式尤其常见；点不在目标窗口上时直接跳过这两个 provider。
        bool pointOverWindow = IsPointOverWindow(hwnd, centerX, centerY);

        if ((useMsaa || useWin32) && !pointOverWindow)
        {
            tried.Add("point_occluded");
            return Incomplete("point_occluded", tried, label, property);
        }

        // 3. MSAA：AccessibleObjectFromPoint 取点上的最具体节点。
        if (useMsaa && !handle.Info.Password)
        {
            tried.Add("msaa");
            MsaaPointReadResult? msaa = _uia.InvokeMsaa(() => MsaaService.ReadAtPoint(centerX, centerY));

            if (!string.IsNullOrEmpty(msaa?.Value))
            {
                return new ValueReadResult(
                    msaa.Value, null, "msaa", "accValue", 0.9, tried,
                    Kind: ValueKind.Value);
            }

            label ??= EmptyToNull(msaa?.Name);
            property ??= EmptyToNull(msaa?.Description) ?? EmptyToNull(msaa?.Help);

            if (!useFallbacks && !useWin32)
            {
                return Incomplete("msaa_value_empty", tried, label, property);
            }
        }

        // 4. Win32 WM_GETTEXT / GetWindowText。
        if (useWin32)
        {
            tried.Add("win32");
            string? win32 = Win32TextProvider.ReadAtPoint(centerX, centerY);

            if (!string.IsNullOrEmpty(win32))
            {
                return new ValueReadResult(
                    win32, null, "win32", "WM_GETTEXT", null, tried,
                    Kind: ValueKind.Value);
            }

            if (!useFallbacks)
            {
                return Incomplete("win32_text_empty", tried, label, property);
            }
        }

        // 5. 剪贴板兜底（调用方显式允许；离屏时调用方应拒绝）。
        if (clipboard is not null)
        {
            tried.Add("clipboard");
            string? copied = clipboard();

            if (!string.IsNullOrEmpty(copied))
            {
                return new ValueReadResult(
                    copied, null, "clipboard", "Ctrl+C", 0.8, tried,
                    Kind: ValueKind.Value);
            }
        }

        // 6. OCR 兜底（逐字/定位由上层控制）。
        if (ocr is not null)
        {
            tried.Add("ocr");
            string? recognized = ocr();

            if (!string.IsNullOrEmpty(recognized))
            {
                return new ValueReadResult(
                    null, recognized, "ocr", "ocr", null, tried,
                    Kind: ValueKind.Text);
            }
        }

        return Incomplete("all_providers_empty", tried, label, property);
    }

    /// <summary>读取 MSAA ref 的完整节点信息；没有 UIA 句柄时直接走这里。</summary>
    public ValueReadResult ReadMsaa(IntPtr hwnd, int ordinal, int maxChars = 65536)
    {
        var tried = new List<string> { "msaa" };
        MsaaNodeReadResult? node = _uia.InvokeMsaa(() => MsaaService.ReadNode(hwnd, ordinal));

        if (node is null)
        {
            return new ValueReadResult(
                null, null, "none", null, null, tried, "msaa_node_missing", ValueKind.None);
        }

        string? value = EmptyToNull(node.Value);

        if (value is not null)
        {
            return new ValueReadResult(
                Truncate(value, maxChars), null, "msaa", "accValue", 0.9, tried,
                Kind: ValueKind.Value, Label: EmptyToNull(node.Name));
        }

        string? property = EmptyToNull(node.Description) ?? EmptyToNull(node.Help);
        string? label = EmptyToNull(node.Name);

        if (property is not null)
        {
            return new ValueReadResult(
                null, null, "msaa", "accDescription/accHelp", 0.85, tried,
                Kind: ValueKind.Property, Label: label, Property: Truncate(property, maxChars));
        }

        if (label is not null)
        {
            return new ValueReadResult(
                null, null, "msaa", "accName", 0.9, tried,
                Kind: ValueKind.Label, Label: Truncate(label, maxChars));
        }

        return new ValueReadResult(
            null, null, "msaa", null, 0.9, tried, "msaa_value_empty", ValueKind.None);
    }

    private static ValueReadResult Incomplete(
        string detail, IReadOnlyList<string> tried, string? label, string? property)
    {
        if (!string.IsNullOrEmpty(property))
        {
            return new ValueReadResult(
                null, null, "uia-property", "property", null, tried,
                detail, ValueKind.Property, label, property);
        }

        if (!string.IsNullOrEmpty(label))
        {
            return new ValueReadResult(
                null, null, "label", "name", null, tried,
                detail, ValueKind.Label, label);
        }

        return new ValueReadResult(
            null, null, "none", null, null, tried, detail, ValueKind.None);
    }

    private static bool HasLaterProvider(bool useMsaa, bool useWin32) => useMsaa || useWin32;

    private static bool IsPointOverWindow(IntPtr hwnd, int x, int y)
    {
        if (hwnd == IntPtr.Zero)
        {
            // 没有根窗口信息时不改变旧行为，由调用方保证目标在前台。
            return true;
        }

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

    private static string? EmptyToNull(string? value) =>
        string.IsNullOrEmpty(value) ? null : value;

    private static string Truncate(string value, int maxChars) =>
        value.Length > maxChars ? value[..maxChars] : value;

    private static string? PatternName(string? source) => source switch
    {
        "uia-text" => "TextPattern",
        "uia-value" => "ValuePattern",
        "uia-legacy" => "LegacyIAccessible",
        _ => null,
    };

    private static readonly (string Name, int PropertyId)[] UiaProperties =
    {
        ("HelpText", UiaService.HelpTextPropertyId),
        ("ItemStatus", UiaService.ItemStatusPropertyId),
        ("FullDescription", UiaService.FullDescriptionPropertyId),
    };
}

using System.Text.Json;
using System.Text.Json.Nodes;
using VScreenPilot.Errors;
using VScreenPilot.Input;
using VScreenPilot.Services;
using VScreenPilot.Tools;
using VScreenPilot.Views;
using static VScreenPilot.Json.JsonArgReader;

namespace VScreenPilot.Mcp;

/// <summary>剪贴板原语：read/write/copy/wait。供旧控件和属性网格兜底。</summary>
internal sealed class ClipboardTools
{
    private readonly IElementService _elements;

    public ClipboardTools(IElementService elements) => _elements = elements;

    public ToolResponse ReadClipboard(JsonElement arguments)
    {
        ClipboardSnapshot snapshot = ClipboardText.Capture();

        return ToolResponseWriter.FromView(new ClipboardReadView(
            snapshot.Text,
            snapshot.Sequence,
            snapshot.Text?.Length ?? 0,
            snapshot.HasNonText,
            Changed: false));
    }

    public ToolResponse WriteClipboard(JsonElement arguments)
    {
        string text = OptionalString(arguments, "text")
            ?? throw new ToolException("E_INVALID_ARG", "write_clipboard 需要 text");
        bool restorePrevious = OptionalBool(arguments, "restore_previous", false);
        bool allowNonText = OptionalBool(arguments, "allow_non_text", false);
        ClipboardSnapshot snapshot = ClipboardText.Capture();

        if (snapshot.HasNonText && !allowNonText)
        {
            throw new ToolException(
                "E_CLIPBOARD_UNSAFE",
                "剪贴板包含图片/文件等非文本内容，写入文本会清空且无法还原",
                new JsonObject { ["has_non_text"] = true },
                retryable: false,
                hint: "先让用户备份剪贴板，或显式传 allow_non_text=true",
                stage: "clipboard");
        }

        ClipboardText.SetText(text);
        bool restored = false;

        if (restorePrevious)
        {
            ClipboardText.Restore(snapshot);
            restored = snapshot.Text is not null;
        }

        return ToolResponseWriter.FromView(new ClipboardWriteView(
            Written: true,
            Sequence: ClipboardText.GetSequence(),
            Length: text.Length,
            Restored: restored));
    }

    public ToolResponse WaitForClipboardChange(JsonElement arguments)
    {
        long previous = OptionalNullableLong(arguments, "previous_sequence")
            ?? ClipboardText.GetSequence();
        int timeoutMs = OptionalInt(arguments, "timeout_ms", 3000);
        bool changed = ClipboardText.WaitForChange(previous, timeoutMs);
        ClipboardSnapshot snapshot = ClipboardText.Capture();

        return ToolResponseWriter.FromView(new ClipboardReadView(
            snapshot.Text, snapshot.Sequence, snapshot.Text?.Length ?? 0,
            snapshot.HasNonText, changed));
    }

    public ToolResponse CopyText(JsonElement arguments) =>
        ToolResponseWriter.FromView(_elements.CopyText(new CopyTextQuery
        {
            Ref = OptionalString(arguments, "ref"),
            LabelRef = OptionalString(arguments, "label_ref"),
            ValueRef = OptionalString(arguments, "value_ref"),
            CopyMode = OptionalString(arguments, "copy_mode") ?? "row",
            SelectAll = OptionalBool(arguments, "select_all", false),
            WaitMs = OptionalInt(arguments, "wait_ms", 1500),
            RestoreClipboard = OptionalBool(arguments, "restore_clipboard", true),
            AllowNonText = OptionalBool(arguments, "allow_non_text", false),
            Pid = OptionalNullableInt(arguments, "pid"),
        }));
}

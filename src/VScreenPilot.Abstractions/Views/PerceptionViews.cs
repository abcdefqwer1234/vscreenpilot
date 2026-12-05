using System.Text.Json.Nodes;
using System.Text.Json.Serialization;

namespace VScreenPilot.Views;

/// <summary>`read_element` 的一次完整状态读取。</summary>
public sealed record ReadElementView(
    [property: JsonPropertyName("ref")] string Ref,
    [property: JsonPropertyName("name")] string Name,
    [property: JsonPropertyName("value")]
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    string? Value,
    [property: JsonPropertyName("text")]
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    string? Text,
    [property: JsonPropertyName("help_text")]
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    string? HelpText,
    [property: JsonPropertyName("item_status")]
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    string? ItemStatus,
    [property: JsonPropertyName("toggle")]
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    bool? Toggle,
    [property: JsonPropertyName("selected")]
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    bool? Selected,
    [property: JsonPropertyName("expanded")]
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    bool? Expanded,
    [property: JsonPropertyName("expanded_state")]
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    string? ExpandedState,
    [property: JsonPropertyName("enabled")] bool Enabled,
    [property: JsonPropertyName("visible")] bool Visible,
    [property: JsonPropertyName("offscreen")] bool Offscreen,
    [property: JsonPropertyName("focusable")] bool Focusable,
    [property: JsonPropertyName("focused")] bool Focused,
    [property: JsonPropertyName("password")] bool Password,
    [property: JsonPropertyName("patterns")] IReadOnlyList<string> Patterns,
    [property: JsonPropertyName("source")] string Source,
    [property: JsonPropertyName("confidence")]
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    double? Confidence,
    [property: JsonPropertyName("observed_at")] string ObservedAt,
    [property: JsonPropertyName("age_ms")] long AgeMs,
    [property: JsonPropertyName("stable")] bool Stable,
    [property: JsonPropertyName("readable")] bool Readable,
    [property: JsonPropertyName("writable")] bool Writable,
    [property: JsonPropertyName("actionable")] bool Actionable,
    [property: JsonPropertyName("unreadable_reason")]
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    string? UnreadableReason,
    [property: JsonPropertyName("tried")]
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    IReadOnlyList<string>? Tried,
    [property: JsonPropertyName("bounds")] BoundsView Bounds,
    [property: JsonPropertyName("bounds_physical")] BoundsView BoundsPhysical,
    [property: JsonPropertyName("bounds_source")] string BoundsSource,
    [property: JsonPropertyName("dpi_scale")] double DpiScale,
    [property: JsonPropertyName("row_ref")]
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    string? RowRef,
    [property: JsonPropertyName("label_ref")]
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    string? LabelRef,
    [property: JsonPropertyName("value_ref")]
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    string? ValueRef,
    [property: JsonPropertyName("refreshed")] bool Refreshed);

/// <summary>属性网格的一行。</summary>
public sealed record PropertyGridRowView(
    [property: JsonPropertyName("index")] int Index,
    [property: JsonPropertyName("name")] string Name,
    [property: JsonPropertyName("value")]
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    string? Value,
    [property: JsonPropertyName("raw")]
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    string? Raw,
    [property: JsonPropertyName("ref")]
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    string? Ref,
    [property: JsonPropertyName("label_ref")]
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    string? LabelRef,
    [property: JsonPropertyName("value_ref")]
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    string? ValueRef,
    [property: JsonPropertyName("source")] string Source,
    [property: JsonPropertyName("confidence")]
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    double? Confidence,
    [property: JsonPropertyName("readable")] bool Readable,
    [property: JsonPropertyName("password")] bool Password,
    [property: JsonPropertyName("unreadable_reason")]
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    string? UnreadableReason,
    [property: JsonPropertyName("parse_error")]
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    string? ParseError,
    [property: JsonPropertyName("value_type")]
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    string? ValueType = null);

/// <summary>`read_property_grid` / `read_table(mode=label_value)` 的输出。</summary>
public sealed record PropertyGridView(
    [property: JsonPropertyName("ref")] string Ref,
    [property: JsonPropertyName("name")] string Name,
    [property: JsonPropertyName("source")] string Source,
    [property: JsonPropertyName("rows")] IReadOnlyList<PropertyGridRowView> Rows,
    [property: JsonPropertyName("row_count")] int RowCount,
    [property: JsonPropertyName("row_start")] int RowStart,
    [property: JsonPropertyName("truncated")] bool Truncated,
    [property: JsonPropertyName("stable")] bool Stable,
    [property: JsonPropertyName("snapshot_id")] string SnapshotId,
    [property: JsonPropertyName("warnings")]
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    IReadOnlyList<string>? Warnings);

/// <summary>剪贴板读取结果。</summary>
public sealed record ClipboardReadView(
    [property: JsonPropertyName("text")]
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    string? Text,
    [property: JsonPropertyName("sequence")] long Sequence,
    [property: JsonPropertyName("length")] int Length,
    [property: JsonPropertyName("has_non_text")] bool HasNonText,
    [property: JsonPropertyName("changed")] bool Changed);

/// <summary>剪贴板写入结果。</summary>
public sealed record ClipboardWriteView(
    [property: JsonPropertyName("written")] bool Written,
    [property: JsonPropertyName("sequence")] long Sequence,
    [property: JsonPropertyName("length")] int Length,
    [property: JsonPropertyName("restored")]
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    bool? Restored);

/// <summary>`copy_text` 的输出；raw + parsed 同时返回，避免调用方二次猜测。</summary>
public sealed record CopyTextView(
    [property: JsonPropertyName("ref")]
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    string? Ref,
    [property: JsonPropertyName("text")]
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    string? Text,
    [property: JsonPropertyName("raw")]
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    string? Raw,
    [property: JsonPropertyName("parsed")] IReadOnlyList<JsonPropertyPairView> Parsed,
    [property: JsonPropertyName("sequence")] long Sequence,
    [property: JsonPropertyName("changed")] bool Changed,
    [property: JsonPropertyName("source")] string Source,
    [property: JsonPropertyName("bounds")]
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    BoundsView? Bounds,
    [property: JsonPropertyName("warnings")]
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    IReadOnlyList<string>? Warnings);

public sealed record JsonPropertyPairView(
    [property: JsonPropertyName("name")] string Name,
    [property: JsonPropertyName("value")] string Value);

/// <summary>`ensure_on_display` 的输出。</summary>
public sealed record EnsureOnDisplayView(
    [property: JsonPropertyName("pid")] int? Pid,
    [property: JsonPropertyName("hwnd")] long? Hwnd,
    [property: JsonPropertyName("ref")]
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    string? Ref,
    [property: JsonPropertyName("on_display")] bool OnDisplay,
    [property: JsonPropertyName("moved")] bool Moved,
    [property: JsonPropertyName("action")] string Action,
    [property: JsonPropertyName("display_index")] int DisplayIndex,
    [property: JsonPropertyName("bounds")] BoundsView Bounds,
    [property: JsonPropertyName("guard")] bool Guard,
    [property: JsonPropertyName("mode")]
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    string? Mode = null,
    [property: JsonPropertyName("guard_ttl_ms")]
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    int? GuardTtlMs = null);

/// <summary>`select_element` / `expand_element` 的输出。</summary>
public sealed record SemanticActionView(
    [property: JsonPropertyName("ref")] string Ref,
    [property: JsonPropertyName("action")] string Action,
    [property: JsonPropertyName("selected")]
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    bool? Selected,
    [property: JsonPropertyName("focused")]
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    bool? Focused,
    [property: JsonPropertyName("expanded")]
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    bool? Expanded,
    [property: JsonPropertyName("pattern")]
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    string? Pattern,
    [property: JsonPropertyName("source")] string Source);

/// <summary>`refresh_element` 的输出。</summary>
public sealed record RefreshElementView(
    [property: JsonPropertyName("ref")] string Ref,
    [property: JsonPropertyName("refreshed")] bool Refreshed,
    [property: JsonPropertyName("runtime_id")]
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    string? RuntimeId,
    [property: JsonPropertyName("bounds")] BoundsView Bounds,
    [property: JsonPropertyName("source")] string Source);

/// <summary>属性网格原始行（供测试/诊断）。</summary>
public sealed record LabelValueRow(
    int Index,
    string Label,
    string? Value,
    string? Raw,
    string Source,
    double? Confidence,
    string? LabelRef,
    string? ValueRef,
    string? RowRef,
    bool Password,
    string? ParseError,
    JsonNode? Extra = null);

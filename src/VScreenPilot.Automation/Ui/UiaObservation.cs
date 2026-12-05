namespace VScreenPilot.Uia;

/// <summary>
/// 一次 UIA 元素状态读取。字段为 null 表示该 provider 没有暴露对应模式，
/// 与“读取到 false”区分开。
/// </summary>
internal sealed record UiaElementObservation(
    bool? Toggle,
    bool? Selected,
    bool? Expanded,
    string? ExpandedState,
    IReadOnlyList<string> Patterns,
    bool? ValueReadOnly = null);

/// <summary>从 LegacyIAccessiblePattern 读到的值/名称/描述。</summary>
internal sealed record UiaLegacyReadResult(
    string? Value,
    string? Name,
    string? Description,
    string? Help,
    uint? Role,
    uint? State);

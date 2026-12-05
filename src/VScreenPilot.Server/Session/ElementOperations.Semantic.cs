using VScreenPilot.Errors;
using VScreenPilot.Ui;
using VScreenPilot.Uia;
using VScreenPilot.Views;

namespace VScreenPilot.Session;

internal sealed partial class ElementOperations
{
    /// <summary>只读语义选择/聚焦/展开；不触发按钮默认动作。</summary>
    public SemanticActionView SelectElement(
        string reference, string pattern, bool allowDestructive)
    {
        string normalized = (pattern ?? "select").Trim().ToLowerInvariant();

        if (normalized is not ("select" or "focus" or "expand"))
        {
            throw new ToolException(
                "E_INVALID_ARG",
                $"未知 pattern: {pattern}（可选 select/focus/expand）",
                new System.Text.Json.Nodes.JsonObject { ["field"] = "pattern" });
        }

        ElementRefEntry probe = _state.Resolver.Require(reference);

        if (MsaaService.TryParse(probe.RuntimeId, out IntPtr msaaHwnd, out int msaaOrdinal))
        {
            if (normalized == "expand")
            {
                throw new ToolException(
                    "E_PATTERN_UNSUPPORTED",
                    "MSAA 节点没有 ExpandCollapse 语义",
                    new System.Text.Json.Nodes.JsonObject
                    {
                        ["ref"] = probe.Ref,
                        ["pattern"] = normalized,
                    },
                    retryable: false,
                    hint: "改用 click_ref/click，或对 UIA 节点使用 expand_element",
                    stage: "msaa");
            }

            bool msaaOk = _state.Uia.InvokeMsaa(
                () => MsaaService.Select(msaaHwnd, msaaOrdinal, MsaaComOps.SelfLagTakeFocus));

            if (!msaaOk)
            {
                throw new ToolException(
                    "E_PATTERN_UNSUPPORTED",
                    "MSAA 节点不支持 accSelect",
                    new System.Text.Json.Nodes.JsonObject
                    {
                        ["ref"] = probe.Ref,
                        ["pattern"] = normalized,
                    },
                    retryable: false,
                    hint: "改用 click_ref/click",
                    stage: "msaa");
            }

            return new SemanticActionView(
                probe.Ref,
                normalized,
                normalized == "select" ? true : null,
                normalized == "focus" ? true : null,
                null,
                "accSelect",
                "msaa");
        }

        using UiaElementHandle handle = _state.Resolver.ResolveRead(
            reference, out ElementRefEntry entry, out _);
        bool ok;
        string? strategy = null;

        if (normalized == "focus")
        {
            handle.Focus();
            ok = true;
            strategy = "focus";
        }
        else
        {
            UiaInvokePattern target = normalized == "expand"
                ? UiaInvokePattern.Expand
                : UiaInvokePattern.Select;
            (ok, strategy) = handle.Invoke(target);
        }

        if (!ok)
        {
            throw new ToolException(
                "E_PATTERN_UNSUPPORTED",
                $"控件不支持 {normalized} 语义动作",
                new System.Text.Json.Nodes.JsonObject
                {
                    ["ref"] = entry.Ref,
                    ["pattern"] = normalized,
                },
                retryable: false,
                hint: "改用 click_ref/click，或先 read_element 查看 patterns",
                stage: "uia");
        }

        UiaElementObservation observation = handle.Observe();
        _ = allowDestructive;

        return new SemanticActionView(
            entry.Ref,
            normalized,
            observation.Selected,
            handle.Info.Focused,
            observation.Expanded,
            strategy,
            "uia");
    }

    public SemanticActionView ExpandElement(string reference) =>
        SelectElement(reference, "expand", allowDestructive: false);
}

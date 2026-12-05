using System.Text.Json;
using System.Text.Json.Nodes;
using VScreenPilot.Tools;

namespace VScreenPilot.Mcp;

/// <summary>
/// 只读会话的单一判定点。前端（schema 缓存）和 daemon（真正执行）必须用同一规则，
/// 否则 tools/list 允许的 run_actions 批次到了 daemon 又被拒。
/// </summary>
internal static class ToolReadOnlyPolicy
{
    private static readonly HashSet<string> ReadOnlyCapable = new(StringComparer.Ordinal)
    {
        "copy_text", "select_element", "expand_element",
    };

    /// <summary>
    /// 只读会话里 read_property_grid 默认不注入点击：未显式传 reveal 时补成 never。
    /// 顶层调用由两个 pipeline 统一归一化；run_actions 里的嵌套步骤需要显式传 reveal=never。
    /// </summary>
    public static JsonElement NormalizeForReadOnly(ToolDescriptor tool, JsonElement arguments)
    {
        if (tool.Name != "read_property_grid" ||
            arguments.ValueKind != JsonValueKind.Object ||
            arguments.TryGetProperty("reveal", out _))
        {
            return arguments;
        }

        JsonObject? obj = JsonNode.Parse(arguments.GetRawText())?.AsObject();

        if (obj is null)
        {
            return arguments;
        }

        obj["reveal"] = "never";
        return JsonSerializer.SerializeToElement(obj);
    }

    public static bool Allows(ToolDescriptor tool, JsonElement arguments, ToolRegistry registry)
    {
        // read_property_grid 的逐行选中会注入点击；只读会话只允许纯语义读取。
        if (tool.Name == "read_property_grid")
        {
            string reveal = arguments.ValueKind == JsonValueKind.Object &&
                            arguments.TryGetProperty("reveal", out JsonElement revealElement) &&
                            revealElement.ValueKind == JsonValueKind.String
                ? revealElement.GetString() ?? "auto"
                : "auto";

            return string.Equals(reveal, "never", StringComparison.OrdinalIgnoreCase);
        }

        if (tool.Name == "copy_text" &&
            arguments.ValueKind == JsonValueKind.Object &&
            arguments.TryGetProperty("restore_clipboard", out JsonElement restore) &&
            restore.ValueKind == JsonValueKind.False)
        {
            return false;
        }

        if (tool.ReadOnly ||
            tool.Name is "snapshot" or "capture_screen" or "get_environment" ||
            ReadOnlyCapable.Contains(tool.Name))
        {
            return true;
        }

        if (arguments.ValueKind != JsonValueKind.Object)
        {
            return false;
        }

        if (tool.Name == "invoke_element" &&
            arguments.TryGetProperty("pattern", out JsonElement pattern) &&
            pattern.ValueKind == JsonValueKind.String)
        {
            string mode = (pattern.GetString() ?? string.Empty).Trim().ToLowerInvariant();
            return mode is "select" or "expand" or "focus";
        }

        if (tool.Name != "run_actions" ||
            !arguments.TryGetProperty("steps", out JsonElement steps) ||
            steps.ValueKind != JsonValueKind.Array)
        {
            return false;
        }

        foreach (JsonElement step in steps.EnumerateArray())
        {
            string action = step.TryGetProperty("action", out JsonElement actionElement) &&
                            actionElement.ValueKind == JsonValueKind.String
                ? actionElement.GetString() ?? string.Empty
                : string.Empty;

            if (!registry.TryGet(action, out ToolDescriptor? nested))
            {
                return false;
            }

            JsonElement nestedArgs = step.TryGetProperty("args", out JsonElement argsElement)
                ? argsElement
                : default;

            if (!Allows(nested, nestedArgs, registry))
            {
                return false;
            }
        }

        return true;
    }
}

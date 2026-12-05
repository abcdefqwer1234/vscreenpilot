using System.IO.Pipes;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using VScreenPilot.Server.Infrastructure;
using VScreenPilot.Platform.Logging;
using VScreenPilot.Tools;

namespace VScreenPilot.Ipc;

/// <summary>
/// Medium daemon → High broker 的窄口转发。只有显式设置 VSP_BROKER_PIPE 才启用；
/// broker 端使用独立会话/ref，主 daemon 只透传结果。
/// </summary>
internal static class BrokerRouter
{
    private static readonly HashSet<string> Whitelist = new(StringComparer.Ordinal)
    {
        "launch_or_place_app",
        "list_windows",
        "get_ui_tree",
        "snapshot",
        "capture_screen",
        "find_element",
        "read_element",
        "read_table",
        "read_property_grid",
        "get_element_text",
        "click",
        "click_ref",
        "click_text",
        "type_text",
        "press_keys",
        "invoke_element",
        "set_element_value",
        "select_element",
        "expand_element",
        "refresh_element",
        "ensure_on_display",
        "wait_for",
        "assert_region",
        "match_visual",
        "read_screen_text",
        "release_environment",
    };

    public static bool IsBrokerServer =>
        string.Equals(Environment.GetEnvironmentVariable("VSP_BROKER_SERVER"), "1", StringComparison.Ordinal);

    public static string? PipeName
    {
        get
        {
            string? configured = Environment.GetEnvironmentVariable("VSP_BROKER_PIPE");
            return string.IsNullOrWhiteSpace(configured) ? null : configured.Trim();
        }
    }

    public static Func<JsonElement, ToolResponse> Wrap(
        string tool, Func<JsonElement, ToolResponse> inner)
    {
        if (IsBrokerServer || PipeName is null || !Whitelist.Contains(tool))
        {
            return inner;
        }

        return arguments => Forward(tool, arguments);
    }

    public static bool CanForward(string tool) =>
        !IsBrokerServer && PipeName is not null && Whitelist.Contains(tool);

    public static bool IsAllowed(string tool) =>
        Whitelist.Contains(tool) || string.Equals(tool, "get_environment", StringComparison.Ordinal);

    /// <summary>主 daemon 的 get_environment 叠加 broker 的 apps/foreground，避免“broker 启动了但主环境看不到”。</summary>
    public static bool TryQueryEnvironment(out JsonObject? environment)
    {
        environment = null;
        string? pipeName = PipeName;

        if (IsBrokerServer || pipeName is null)
        {
            return false;
        }

        try
        {
            using var pipe = new NamedPipeClientStream(
                ".", pipeName, PipeDirection.InOut, PipeOptions.Asynchronous);
            pipe.Connect(1500);

            using var writer = new StreamWriter(pipe, new UTF8Encoding(false), 4096, leaveOpen: true)
            {
                AutoFlush = true,
            };
            using var reader = new StreamReader(pipe, new UTF8Encoding(false), false, 4096, leaveOpen: true);

            writer.WriteLine(new JsonObject
            {
                ["vsp"] = 1,
                ["op"] = "call",
                ["tool"] = "get_environment",
                ["args"] = new JsonObject(),
            }.ToJsonString());
            writer.Flush();

            Task<string?> read = reader.ReadLineAsync();

            if (!read.Wait(TimeSpan.FromSeconds(3)))
            {
                return false;
            }

            if (read.Result is null ||
                JsonNode.Parse(read.Result) is not JsonObject response ||
                response["ok"]?.GetValue<bool>() != true)
            {
                return false;
            }

            environment = response["structured_content"] as JsonObject;
            return environment is not null;
        }
        catch (Exception exception)
        {
            LogSink.Debug($"broker 环境查询失败: {exception.Message}");
            return false;
        }
    }

    private static ToolResponse Forward(string tool, JsonElement arguments)
    {
        string pipeName = PipeName!;

        try
        {
            using var pipe = new NamedPipeClientStream(
                ".", pipeName, PipeDirection.InOut, PipeOptions.Asynchronous);
            pipe.Connect(2000);

            using var writer = new StreamWriter(pipe, new UTF8Encoding(false), 4096, leaveOpen: true)
            {
                AutoFlush = true,
            };
            using var reader = new StreamReader(pipe, new UTF8Encoding(false), false, 4096, leaveOpen: true);

            var request = new JsonObject
            {
                ["vsp"] = 1,
                ["op"] = "call",
                ["tool"] = tool,
                ["args"] = ParseNode(arguments),
            };

            writer.WriteLine(request.ToJsonString());
            writer.Flush();

            Task<string?> read = reader.ReadLineAsync();

            if (!read.Wait(TimeSpan.FromSeconds(60)))
            {
                return BrokerLost(tool, "broker_timeout");
            }

            string? line = read.Result;

            if (line is null || JsonNode.Parse(line) is not JsonObject response)
            {
                return BrokerLost(tool, "broker_bad_response");
            }

            if (response["ok"]?.GetValue<bool>() == true)
            {
                var content = response["content"] as JsonArray;
                JsonNode? structured = response["structured_content"];
                bool isError = response["is_error"]?.GetValue<bool>() ?? false;
                return ToolResponse.FromParts(content, structured, isError);
            }

            string code = response["code"]?.GetValue<string>() ?? "E_DAEMON_DOWN";
            JsonNode? details = response["details"]?.DeepClone();

            if (details is JsonObject detailObject)
            {
                detailObject["via_broker"] = true;
            }

            return ToolResponse.Error(
                code,
                response["message"]?.GetValue<string>() ?? "broker 调用失败",
                details,
                retryable: response["retryable"]?.GetValue<bool>(),
                hint: response["hint"]?.GetValue<string>(),
                stage: "broker");
        }
        catch (Exception exception)
        {
            return BrokerLost(tool, exception.Message);
        }
    }

    private static ToolResponse BrokerLost(string tool, string reason) =>
        ToolResponse.Error(
            "E_DAEMON_DOWN",
            $"elevated broker 不可用: {reason}",
            new JsonObject
            {
                ["via_broker"] = true,
                ["reason"] = "broker_lost",
                ["tool"] = tool,
                ["detail"] = reason,
            },
            retryable: true,
            hint: "重新启动 --elevated-broker（UAC 一次），或改用相同权限运行主服务端",
            stage: "broker",
            autoRetry: true);

    private static JsonNode? ParseNode(JsonElement arguments)
    {
        if (arguments.ValueKind is JsonValueKind.Undefined or JsonValueKind.Null)
        {
            return new JsonObject();
        }

        return JsonNode.Parse(arguments.GetRawText());
    }
}

using System.Text.Json;
using System.Text.Json.Nodes;
using ModelContextProtocol.Protocol;
using ModelContextProtocol.Server;
using VScreenPilot.Errors;
using VScreenPilot.Ipc;
using VScreenPilot.Tools;

namespace VScreenPilot.Mcp;

/// <summary>
/// MCP 前端的工具管线：tools/list 来自本地 schema，tools/call 转发到 daemon ToolRpc。
/// daemon 不可用时保持 tools/list 可用，并立即返回 E_DAEMON_DOWN。
/// </summary>
internal sealed class ToolRpcFrontendPipeline
{
    private readonly ToolRegistry _tools;
    private readonly DaemonSupervisor _supervisor;
    private readonly bool _readOnly;

    public ToolRpcFrontendPipeline(
        ToolRegistry tools, DaemonSupervisor supervisor, bool readOnly)
    {
        _tools = tools;
        _supervisor = supervisor;
        _readOnly = readOnly;
    }

    public ValueTask<ListToolsResult> HandleListToolsAsync(
        RequestContext<ListToolsRequestParams> context, CancellationToken cancellationToken)
    {
        var list = new List<Tool>(_tools.Count);

        foreach (ToolDescriptor definition in _tools.All.OrderBy(item => item.Name, StringComparer.Ordinal))
        {
            list.Add(new Tool
            {
                Name = definition.Name,
                Title = definition.Title,
                Description = definition.Description,
                InputSchema = JsonSerializer.SerializeToElement(definition.InputSchema),
                OutputSchema = JsonSerializer.SerializeToElement(definition.OutputSchema),
                Annotations = new ToolAnnotations
                {
                    ReadOnlyHint = definition.ReadOnly,
                    DestructiveHint = definition.Destructive,
                    OpenWorldHint = !definition.ReadOnly,
                    IdempotentHint = definition.ReadOnly,
                },
            });
        }

        return ValueTask.FromResult(new ListToolsResult { Tools = list });
    }

    public async ValueTask<CallToolResult> HandleCallToolAsync(
        RequestContext<CallToolRequestParams> context, CancellationToken cancellationToken)
    {
        string name = context.Params?.Name ?? string.Empty;
        string requestId = Guid.NewGuid().ToString("N")[..12];

        if (!_tools.TryGet(name, out ToolDescriptor? tool))
        {
            ToolResponse unknown = ToolResponse.Error(
                "E_UNKNOWN_TOOL",
                $"Unknown tool: {name}",
                new JsonObject { ["tool"] = name },
                retryable: false,
                hint: "调用 tools/list 查看可用工具名；工具名区分大小写",
                stage: "validate").SetRequestId(requestId);
            return ToolResultMapper.ToResult(unknown);
        }

        JsonElement arguments = ToArguments(context.Params?.Arguments);

        if (_readOnly)
        {
            arguments = ToolReadOnlyPolicy.NormalizeForReadOnly(tool, arguments);
        }

        if (_readOnly && !ToolReadOnlyPolicy.Allows(tool, arguments, _tools))
        {
            ToolResponse denied = ToolResponse.Error(
                "E_READ_ONLY",
                $"只读会话拒绝写工具: {name}",
                new JsonObject { ["tool"] = name },
                retryable: false,
                hint: "结束只读会话后以默认可写模式重启；观察与断言工具不受影响",
                stage: "policy").SetRequestId(requestId);
            return ToolResultMapper.ToResult(denied);
        }

        try
        {
            ArgumentValidator.Validate(tool.InputSchema, arguments);
        }
        catch (ToolException exception)
        {
            return ToolResultMapper.ToResult(
                ToolResponse.FromException(exception).SetRequestId(requestId));
        }

        int timeoutMs = ResolveTimeoutMs(tool, arguments);
        Action<int, int, string?>? progress = BuildProgress(context);
        bool retryOnDaemonDown = tool.ReadOnly ||
                                 tool.Name == "run_actions" &&
                                 ToolReadOnlyPolicy.Allows(tool, arguments, _tools);

        try
        {
            JsonObject result = await _supervisor.CallAsync(
                name, arguments, timeoutMs, progress, cancellationToken, retryOnDaemonDown)
                .ConfigureAwait(false);

            var content = result["content"] as JsonArray;
            JsonNode? structured = result["structured_content"]?.DeepClone();
            bool isError = result["is_error"]?.GetValue<bool>() ?? false;
            ToolResponse response = ToolResponse.FromParts(content, structured, isError)
                .SetRequestId(requestId);
            return ToolResultMapper.ToResult(response);
        }
        catch (ToolRpcException exception)
        {
            JsonObject details = exception.Details?.DeepClone().AsObject() ?? new JsonObject();
            details["tool"] = name;

            if (exception.Code is "E_DAEMON_DOWN" or "E_DAEMON_STARTING")
            {
                details["retry_after_ms"] = 1000;
                details["retryable"] = retryOnDaemonDown;
            }

            ToolResponse failure = ToolResponse.Error(
                exception.Code,
                exception.Message,
                details,
                retryable: retryOnDaemonDown &&
                           exception.Code is "E_DAEMON_DOWN" or "E_DAEMON_STARTING",
                hint: exception.Code is "E_DAEMON_DOWN"
                    ? "daemon 会自动重启；若刚执行过 --cli stop，请重新启动 MCP 前端"
                    : exception.Code is "E_DAEMON_STARTING"
                        ? "先查 --cli status；只读工具可等待 retry_after_ms 后重试，写工具需确认上一次是否已执行"
                        : null,
                stage: "daemon",
                autoRetry: retryOnDaemonDown &&
                           exception.Code is "E_DAEMON_DOWN" or "E_DAEMON_STARTING")
                .SetRequestId(requestId);
            return ToolResultMapper.ToResult(failure);
        }
        catch (OperationCanceledException exception)
        {
            return ToolResultMapper.ToResult(
                ToolResponse.Error(
                    "E_CANCELLED",
                    $"请求已取消: {exception.GetType().Name}",
                    retryable: false,
                    stage: "tool")
                .SetRequestId(requestId));
        }
    }

    private static Action<int, int, string?>? BuildProgress(
        RequestContext<CallToolRequestParams> context)
    {
        JsonNode? token = context.Params?.Meta?["progressToken"];

        if (token is null || !VScreenPilot.Server.Infrastructure.ProgressPolicy.Enabled)
        {
            return null;
        }

        return (current, total, message) =>
        {
            try
            {
                _ = context.Server.SendNotificationAsync(
                    "notifications/progress",
                    new JsonObject
                    {
                        ["progressToken"] = token.DeepClone(),
                        ["progress"] = current,
                        ["total"] = total,
                        ["message"] = message,
                    });
            }
            catch
            {
                // 通知失败不影响工具调用。
            }
        };
    }

    private static int ResolveTimeoutMs(ToolDescriptor tool, JsonElement arguments)
    {
        if (tool.Name == "run_actions" &&
            arguments.TryGetProperty("total_timeout_ms", out JsonElement value) &&
            value.TryGetInt32(out int total))
        {
            return Math.Clamp(total, 1000, 600_000);
        }

        return tool.TimeoutMs;
    }

    private static JsonElement ToArguments(IDictionary<string, JsonElement>? arguments)
    {
        var obj = new JsonObject();

        if (arguments is not null)
        {
            foreach ((string key, JsonElement value) in arguments)
            {
                obj[key] = JsonNode.Parse(value.GetRawText());
            }
        }

        using JsonDocument document = JsonDocument.Parse(obj.ToJsonString());
        return document.RootElement.Clone();
    }
}

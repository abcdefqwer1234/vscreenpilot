using System.Collections.Concurrent;
using System.Diagnostics;
using System.IO.Pipes;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using VScreenPilot.Errors;
using VScreenPilot.Infrastructure;
using VScreenPilot.Mcp;
using VScreenPilot.Server.Infrastructure;
using VScreenPilot.Services;
using VScreenPilot.Session;
using VScreenPilot.Tools;

namespace VScreenPilot.Ipc;

/// <summary>
/// daemon 侧 ToolRpc 服务：按工具名执行 ToolDescriptor.Handler，
/// 复用 ToolExecutor 的租约/超时/取消。MCP 生命周期完全在前端，daemon 不解析 MCP。
/// </summary>
internal sealed class ToolRpcServer
{
    private readonly SessionManager _session;
    private readonly LogRing _log;
    private readonly TraceLog _trace;
    private readonly bool _readOnly;

    public ToolRpcServer(
        SessionManager session, LogRing log, TraceLog trace, bool readOnly)
    {
        _session = session;
        _log = log;
        _trace = trace;
        _readOnly = readOnly;
    }

    public async Task ServeAsync(
        NamedPipeServerStream connection,
        ClientContext client,
        CancellationToken cancellationToken)
    {
        var reader = new StreamReader(
            connection, new UTF8Encoding(false), detectEncodingFromByteOrderMarks: false);
        var writer = new StreamWriter(connection, new UTF8Encoding(false)) { AutoFlush = true };
        var writeLock = new SemaphoreSlim(1, 1);
        var running = new ConcurrentDictionary<string, CancellationTokenSource>(StringComparer.Ordinal);

        ClientInfo clientInfo = new(
            client.Id, client.Cwd, client.Roots, client.Name, client.IncludeAllApps)
        {
            Context = client,
        };
        var runtime = new McpRuntime(_session);
        int inflight = 0;
        var lifecycle = new McpClientLifecycle(
            runtime, _log, () => Volatile.Read(ref inflight), clientInfo);
        lifecycle.Begin(clientInfo);
        ToolServices services = ToolServices.Create(_session);
        var control = new SessionExecutionControl(_session);
        ToolRegistry registry = ToolHandlerMap.Build(services, _log, clientInfo, control);
        McpTelemetry telemetry = new(_session.Metrics, _trace, client.Id);
        bool readOnly = _readOnly || client.ReadOnly;

        try
        {
            while (!cancellationToken.IsCancellationRequested)
            {
                string? line = await reader.ReadLineAsync(cancellationToken).ConfigureAwait(false);

                if (line is null)
                {
                    break;
                }

                JsonObject? message;

                try
                {
                    message = JsonNode.Parse(line) as JsonObject;
                }
                catch (JsonException)
                {
                    // 非法 JSON 行不杀掉整条连接；下一行继续。
                    continue;
                }

                if (message is null ||
                    message["kind"]?.GetValue<string>() != "toolrpc")
                {
                    continue;
                }

                string op = message["op"]?.GetValue<string>() ?? string.Empty;
                string callId = message["call_id"]?.GetValue<string>() ?? string.Empty;

                if (string.IsNullOrWhiteSpace(callId))
                {
                    continue;
                }

                if (op == "cancel")
                {
                    if (running.TryGetValue(callId, out CancellationTokenSource? cancel))
                    {
                        try
                        {
                            cancel.Cancel();
                        }
                        catch (ObjectDisposedException)
                        {
                        }
                    }

                    continue;
                }

                if (op == "resource_list")
                {
                    JsonObject result;

                    try
                    {
                        result = BuildResourceList(
                            services, client.Id, message["cursor"]?.GetValue<string>());
                    }
                    catch (Exception exception)
                    {
                        result = new JsonObject
                        {
                            ["code"] = "E_IO",
                            ["message"] = exception.Message,
                        };
                    }

                    await WriteRawResultAsync(callId, result, writer, writeLock).ConfigureAwait(false);
                    continue;
                }

                if (op == "resource_read")
                {
                    JsonObject result;

                    try
                    {
                        result = BuildResourceRead(
                            services, client.Id, message["uri"]?.GetValue<string>() ?? string.Empty);
                    }
                    catch (Exception exception)
                    {
                        result = new JsonObject
                        {
                            ["code"] = "E_IO",
                            ["message"] = exception.Message,
                        };
                    }

                    await WriteRawResultAsync(callId, result, writer, writeLock).ConfigureAwait(false);
                    continue;
                }

                if (op != "call")
                {
                    continue;
                }

                string toolName = message["tool"]?.GetValue<string>() ?? string.Empty;
                JsonElement arguments = message["arguments"] is JsonNode argsNode
                    ? JsonSerializer.SerializeToElement(argsNode)
                    : JsonSerializer.SerializeToElement(new JsonObject());
                int timeoutMs = message["timeout_ms"]?.GetValue<int>() ?? 120_000;

                var callCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
                running[callId] = callCts;
                Interlocked.Increment(ref inflight);

                _ = Task.Run(
                    () => ExecuteCallAsync(
                        callId, toolName, arguments, timeoutMs, clientInfo, control,
                        registry, telemetry, readOnly, callCts, running, writer, writeLock,
                        () => Interlocked.Decrement(ref inflight),
                        cancellationToken),
                    CancellationToken.None);
            }
        }
        finally
        {
            foreach (CancellationTokenSource cancel in running.Values)
            {
                try
                {
                    cancel.Cancel();
                }
                catch (ObjectDisposedException)
                {
                }
            }

            lifecycle.End(clientInfo.Id);
            writeLock.Dispose();
        }
    }

    private async Task ExecuteCallAsync(
        string callId,
        string toolName,
        JsonElement arguments,
        int timeoutMs,
        ClientInfo clientInfo,
        SessionExecutionControl control,
        ToolRegistry registry,
        McpTelemetry telemetry,
        bool readOnly,
        CancellationTokenSource callCts,
        ConcurrentDictionary<string, CancellationTokenSource> running,
        StreamWriter writer,
        SemaphoreSlim writeLock,
        Action onDone,
        CancellationToken cancellationToken)
    {
        ToolResponse response = ToolResponse.Error(
            "E_INTERNAL", "ToolRpc 未产生结果", retryable: true, stage: "toolrpc");

        try
        {
            if (!registry.TryGet(toolName, out ToolDescriptor? tool))
            {
                response = ToolResponse.Error(
                    "E_UNKNOWN_TOOL",
                    $"Unknown tool: {toolName}",
                    new JsonObject { ["tool"] = toolName },
                    retryable: false,
                    hint: "调用 tools/list 查看可用工具名",
                    stage: "validate");
            }
            else if (readOnly && !ToolReadOnlyPolicy.Allows(tool, arguments, registry))
            {
                response = ToolResponse.Error(
                    "E_READ_ONLY",
                    $"只读会话拒绝写工具: {toolName}",
                    new JsonObject { ["tool"] = toolName },
                    retryable: false,
                    hint: "结束只读会话后以默认可写模式重启",
                    stage: "policy");
            }
            else
            {
                bool valid = true;

                try
                {
                    ArgumentValidator.Validate(tool.InputSchema, arguments);
                }
                catch (ToolException exception)
                {
                    response = ToolResponse.FromException(exception);
                    valid = false;
                }

                if (valid)
                {
                    var executor = new ToolExecutor(
                        _log,
                        _session.Scheduler,
                        telemetry.Trace,
                        (current, total, message) => _ = WriteEventAsync(
                            callId, current, total, message, writer, writeLock),
                        () => { },
                        () => { });

                    int effectiveTimeout = ResolveTimeoutMs(tool, arguments, timeoutMs);
                    var context = new ToolContext(
                        control, clientInfo, arguments, callId, null, callCts.Token);
                    response = await executor.ExecuteAsync(tool, context).ConfigureAwait(false);
                }
            }
        }
        catch (OperationCanceledException exception)
        {
            response = ToolResponse.Error(
                "E_CANCELLED",
                $"ToolRpc 调用已取消: {exception.GetType().Name}",
                retryable: false,
                stage: "tool");
        }
        catch (Exception exception)
        {
            _log.Error($"ToolRpc 工具 {toolName} 失败", exception);
            response = ToolResponse.FromException(exception, "toolrpc");
        }
        finally
        {
            running.TryRemove(callId, out _);
            callCts.Dispose();
            onDone();
        }

        await WriteResultAsync(callId, response, writer, writeLock).ConfigureAwait(false);
    }

    private static int ResolveTimeoutMs(
        ToolDescriptor tool, JsonElement arguments, int requested)
    {
        if (tool.Name == "run_actions" &&
            arguments.TryGetProperty("total_timeout_ms", out JsonElement value) &&
            value.TryGetInt32(out int total))
        {
            return Math.Clamp(total, 1000, 600_000);
        }

        return requested > 0 ? Math.Clamp(requested, 1000, 600_000) : tool.TimeoutMs;
    }

    private static async Task WriteEventAsync(
        string callId, int current, int total, string? message,
        StreamWriter writer, SemaphoreSlim writeLock)
    {
        try
        {
            await writeLock.WaitAsync().ConfigureAwait(false);

            try
            {
                await writer.WriteLineAsync(new JsonObject
                {
                    ["vsp"] = 1,
                    ["kind"] = "toolrpc",
                    ["type"] = "event",
                    ["event"] = "progress",
                    ["call_id"] = callId,
                    ["current"] = current,
                    ["total"] = total,
                    ["message"] = message,
                }.ToJsonString()).ConfigureAwait(false);
            }
            finally
            {
                writeLock.Release();
            }
        }
        catch (IOException)
        {
        }
        catch (ObjectDisposedException)
        {
        }
    }

    private static JsonObject BuildResourceList(
        ToolServices services, string clientId, string? cursor)
    {
        var resources = new JsonArray();
        int offset = int.TryParse(cursor, out int parsed) ? Math.Max(0, parsed) : 0;
        string? nextCursor = null;

        try
        {
            string directory = services.Artifacts.DirectoryFor(clientId);
            List<string> files = Directory
                .EnumerateFiles(directory, "*.png")
                .Where(file => !file.EndsWith(".preview.png", StringComparison.OrdinalIgnoreCase))
                .OrderByDescending(File.GetLastWriteTimeUtc)
                .ToList();

            foreach (string file in files.Skip(offset).Take(50))
            {
                string name = Path.GetFileName(file);
                resources.Add((JsonNode)new JsonObject
                {
                    ["uri"] = "vsp://artifacts/" + name,
                    ["name"] = name,
                    ["mimeType"] = "image/png",
                    ["size"] = new FileInfo(file).Length,
                });
            }

            if (offset + resources.Count < files.Count)
            {
                nextCursor = (offset + resources.Count).ToString();
            }
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
            // 空列表比资源接口整体失败更有用。
        }

        return new JsonObject
        {
            ["resources"] = resources,
            ["next_cursor"] = nextCursor,
        };
    }

    private static JsonObject BuildResourceRead(
        ToolServices services, string clientId, string uri)
    {
        const string prefix = "vsp://artifacts/";

        if (!uri.StartsWith(prefix, StringComparison.Ordinal))
        {
            throw new ToolException("E_INVALID_ARG", $"未知资源: {uri}");
        }

        string raw = uri[prefix.Length..];
        bool preview = raw.Contains("?preview=1", StringComparison.OrdinalIgnoreCase);
        string name = raw.Split('?')[0];

        if (name.Length == 0 || name.Contains('/') || name.Contains('\\') || name.Contains(".."))
        {
            throw new ToolException("E_INVALID_ARG", $"非法资源名: {name}");
        }

        string directory = services.Artifacts.DirectoryFor(clientId);
        string path = Path.Combine(directory, name);

        if (preview)
        {
            string previewPath = Path.ChangeExtension(path, ".preview.png");

            if (File.Exists(previewPath))
            {
                path = previewPath;
            }
        }

        if (!File.Exists(path))
        {
            throw new ToolException("E_IO", $"资源不存在: {uri}");
        }

        return new JsonObject
        {
            ["uri"] = uri,
            ["mimeType"] = "image/png",
            ["content_base64"] = Convert.ToBase64String(File.ReadAllBytes(path)),
        };
    }

    private static async Task WriteRawResultAsync(
        string callId, JsonObject result, StreamWriter writer, SemaphoreSlim writeLock)
    {
        try
        {
            await writeLock.WaitAsync().ConfigureAwait(false);

            try
            {
                await writer.WriteLineAsync(new JsonObject
                {
                    ["vsp"] = 1,
                    ["kind"] = "toolrpc",
                    ["type"] = "result",
                    ["call_id"] = callId,
                    ["result"] = result,
                }.ToJsonString()).ConfigureAwait(false);
            }
            finally
            {
                writeLock.Release();
            }
        }
        catch (IOException)
        {
        }
        catch (ObjectDisposedException)
        {
        }
    }

    private static async Task WriteResultAsync(
        string callId, ToolResponse response, StreamWriter writer, SemaphoreSlim writeLock)
    {
        try
        {
            await writeLock.WaitAsync().ConfigureAwait(false);

            try
            {
                await writer.WriteLineAsync(new JsonObject
                {
                    ["vsp"] = 1,
                    ["kind"] = "toolrpc",
                    ["type"] = "result",
                    ["call_id"] = callId,
                    ["is_error"] = response.IsError,
                    ["content"] = response.Content.DeepClone(),
                    ["structured_content"] = response.StructuredContent?.DeepClone(),
                }.ToJsonString()).ConfigureAwait(false);
            }
            finally
            {
                writeLock.Release();
            }
        }
        catch (IOException)
        {
        }
        catch (ObjectDisposedException)
        {
        }
    }
}

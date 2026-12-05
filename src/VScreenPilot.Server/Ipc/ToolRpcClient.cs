using System.Collections.Concurrent;
using System.IO.Pipes;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using VScreenPilot.Infrastructure;
using VScreenPilot.Platform.Logging;
using VScreenPilot.Server.Infrastructure;

namespace VScreenPilot.Ipc;

/// <summary>ToolRpc 调用失败；Code 用于前端映射 E_DAEMON_DOWN/E_TIMEOUT 等。</summary>
internal sealed class ToolRpcException : Exception
{
    public ToolRpcException(string code, string message, Exception? inner = null)
        : base(message, inner) => Code = code;

    public string Code { get; }

    /// <summary>可选的诊断细节；前端会合并进 ToolResponse.details。</summary>
    public JsonObject? Details { get; init; }
}

/// <summary>
/// 前端到 daemon 的工具 RPC 客户端。协议是行分隔 JSON：
/// <c>{"vsp":1,"kind":"toolrpc","op":"call",...}</c>。
/// </summary>
internal sealed class ToolRpcClient : IAsyncDisposable
{
    private sealed class PendingCall
    {
        public required TaskCompletionSource<JsonObject> Completion { get; init; }
        public Action<int, int, string?>? Progress { get; init; }
    }

    private readonly NamedPipeClientStream _pipe;
    private readonly StreamReader _reader;
    private readonly StreamWriter _writer;
    private readonly SemaphoreSlim _writeLock = new(1, 1);
    private readonly ConcurrentDictionary<string, PendingCall> _pending = new(StringComparer.Ordinal);
    private readonly CancellationTokenSource _cts = new();
    private readonly Task _readLoop;
    private int _disposed;

    private ToolRpcClient(NamedPipeClientStream pipe, string clientId, string daemonVersion)
    {
        _pipe = pipe;
        ClientId = clientId;
        DaemonVersion = daemonVersion;
        _reader = new StreamReader(pipe, new UTF8Encoding(false), detectEncodingFromByteOrderMarks: false);
        _writer = new StreamWriter(pipe, new UTF8Encoding(false)) { AutoFlush = true };
        _readLoop = Task.Run(() => ReadLoopAsync(_cts.Token));
    }

    public string ClientId { get; }

    public string DaemonVersion { get; }

    public bool IsConnected => _pipe.IsConnected && Volatile.Read(ref _disposed) == 0;

    public static async Task<ToolRpcClient> ConnectAsync(
        string profile,
        JsonObject hello,
        TimeSpan timeout,
        CancellationToken cancellationToken)
    {
        var pipe = new NamedPipeClientStream(
            ".", PipeNames.Mcp(profile), PipeDirection.InOut, PipeOptions.Asynchronous);

        try
        {
            using var connectCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            connectCts.CancelAfter(timeout);
            await pipe.ConnectAsync(connectCts.Token).ConfigureAwait(false);

            await Handshake.WriteLineAsync(pipe, hello, cancellationToken).ConfigureAwait(false);

            using var ackCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            ackCts.CancelAfter(TimeSpan.FromSeconds(5));
            string? line = await Handshake.ReadLineAsync(pipe, ackCts.Token).ConfigureAwait(false);
            JsonObject ack = line is null
                ? throw new ToolRpcException("E_DAEMON_DOWN", "daemon 握手无响应")
                : JsonNode.Parse(line) as JsonObject
                    ?? throw new ToolRpcException("E_DAEMON_DOWN", "daemon 握手响应不是 JSON 对象");

            if (ack["ok"]?.GetValue<bool>() != true)
            {
                throw new ToolRpcException(
                    ack["code"]?.GetValue<string>() ?? "E_DAEMON_DOWN",
                    ack["message"]?.GetValue<string>() ?? "daemon 拒绝连接");
            }

            string clientId = ack["client_id"]?.GetValue<string>() ?? "c0";
            string daemonVersion = ack["daemon_version"]?.GetValue<string>() ?? string.Empty;

            if (!string.IsNullOrEmpty(daemonVersion) &&
                !string.Equals(daemonVersion, BuildInfo.Version, StringComparison.Ordinal))
            {
                throw new ToolRpcException(
                    "E_VERSION_MISMATCH",
                    $"daemon={daemonVersion} client={BuildInfo.Version}；请关闭旧实例后重试");
            }

            return new ToolRpcClient(pipe, clientId, daemonVersion);
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
        {
            pipe.Dispose();
            throw new ToolRpcException("E_DAEMON_DOWN", "连接 daemon 超时");
        }
        catch
        {
            pipe.Dispose();
            throw;
        }
    }

    public async Task<JsonObject> CallAsync(
        string tool,
        JsonElement arguments,
        int timeoutMs,
        Action<int, int, string?>? progress,
        CancellationToken cancellationToken)
    {
        if (!IsConnected)
        {
            throw new ToolRpcException("E_DAEMON_DOWN", "daemon 未连接");
        }

        string callId = Guid.NewGuid().ToString("N")[..12];
        var completion = new TaskCompletionSource<JsonObject>(
            TaskCreationOptions.RunContinuationsAsynchronously);
        var pending = new PendingCall { Completion = completion, Progress = progress };

        if (!_pending.TryAdd(callId, pending))
        {
            throw new ToolRpcException("E_INTERNAL", "call_id 冲突");
        }

        try
        {
            await SendAsync(new JsonObject
            {
                ["vsp"] = 1,
                ["kind"] = "toolrpc",
                ["op"] = "call",
                ["call_id"] = callId,
                ["tool"] = tool,
                ["arguments"] = JsonNode.Parse(arguments.GetRawText()),
                ["timeout_ms"] = timeoutMs,
            }, cancellationToken).ConfigureAwait(false);

            using var waitCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            waitCts.CancelAfter(TimeSpan.FromMilliseconds(timeoutMs + 2000));

            try
            {
                return await completion.Task.WaitAsync(waitCts.Token).ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
            {
                await TryCancelAsync(callId).ConfigureAwait(false);
                throw new ToolRpcException(
                    "E_TIMEOUT", $"工具 {tool} 超过 {timeoutMs}ms 未返回");
            }
            catch (OperationCanceledException)
            {
                await TryCancelAsync(callId).ConfigureAwait(false);
                throw;
            }
        }
        finally
        {
            _pending.TryRemove(callId, out _);
        }
    }

    public async Task<JsonObject> RequestAsync(
        string op,
        JsonObject payload,
        int timeoutMs,
        CancellationToken cancellationToken)
    {
        if (!IsConnected)
        {
            throw new ToolRpcException("E_DAEMON_DOWN", "daemon 未连接");
        }

        string callId = Guid.NewGuid().ToString("N")[..12];
        var completion = new TaskCompletionSource<JsonObject>(
            TaskCreationOptions.RunContinuationsAsynchronously);
        var pending = new PendingCall { Completion = completion };
        _pending[callId] = pending;

        try
        {
            payload["vsp"] = 1;
            payload["kind"] = "toolrpc";
            payload["op"] = op;
            payload["call_id"] = callId;
            await SendAsync(payload, cancellationToken).ConfigureAwait(false);

            using var waitCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            waitCts.CancelAfter(TimeSpan.FromMilliseconds(timeoutMs));

            try
            {
                return await completion.Task.WaitAsync(waitCts.Token).ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
            {
                throw new ToolRpcException("E_TIMEOUT", $"{op} 超过 {timeoutMs}ms 未返回");
            }
        }
        finally
        {
            _pending.TryRemove(callId, out _);
        }
    }

    private async Task TryCancelAsync(string callId)
    {
        try
        {
            await SendAsync(new JsonObject
            {
                ["vsp"] = 1,
                ["kind"] = "toolrpc",
                ["op"] = "cancel",
                ["call_id"] = callId,
            }, CancellationToken.None).ConfigureAwait(false);
        }
        catch
        {
            // daemon 已断开。
        }
    }

    private async Task SendAsync(JsonObject message, CancellationToken cancellationToken)
    {
        await _writeLock.WaitAsync(cancellationToken).ConfigureAwait(false);

        try
        {
            await _writer.WriteLineAsync(message.ToJsonString()).ConfigureAwait(false);
        }
        catch (Exception exception) when (exception is IOException or ObjectDisposedException)
        {
            throw new ToolRpcException("E_DAEMON_DOWN", "daemon 连接已断开", exception);
        }
        finally
        {
            _writeLock.Release();
        }
    }

    private async Task ReadLoopAsync(CancellationToken cancellationToken)
    {
        try
        {
            while (!cancellationToken.IsCancellationRequested)
            {
                string? line = await _reader.ReadLineAsync(cancellationToken).ConfigureAwait(false);

                if (line is null)
                {
                    break;
                }

                if (JsonNode.Parse(line) is not JsonObject message ||
                    message["kind"]?.GetValue<string>() != "toolrpc")
                {
                    continue;
                }

                string? callId = message["call_id"]?.GetValue<string>();

                if (string.IsNullOrWhiteSpace(callId) ||
                    !_pending.TryGetValue(callId, out PendingCall? pending))
                {
                    continue;
                }

                string? type = message["type"]?.GetValue<string>();

                if (type == "event")
                {
                    pending.Progress?.Invoke(
                        message["current"]?.GetValue<int>() ?? 0,
                        message["total"]?.GetValue<int>() ?? 0,
                        message["message"]?.GetValue<string?>());
                    continue;
                }

                if (type == "result")
                {
                    pending.Completion.TrySetResult(message);
                }
            }
        }
        catch (Exception exception) when (
            exception is IOException or ObjectDisposedException or OperationCanceledException)
        {
            LogSink.Debug($"ToolRpc 读循环结束: {exception.Message}");
        }
        finally
        {
            FailPending(new ToolRpcException("E_DAEMON_DOWN", "daemon 连接已断开"));
        }
    }

    private void FailPending(ToolRpcException exception)
    {
        foreach ((string callId, PendingCall pending) in _pending)
        {
            if (_pending.TryRemove(callId, out _))
            {
                pending.Completion.TrySetException(exception);
            }
        }
    }

    public async ValueTask DisposeAsync()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0)
        {
            return;
        }

        try
        {
            _cts.Cancel();
        }
        catch (ObjectDisposedException)
        {
        }

        try
        {
            await _pipe.DisposeAsync().ConfigureAwait(false);
        }
        catch
        {
        }

        _cts.Dispose();
        _writeLock.Dispose();
    }
}

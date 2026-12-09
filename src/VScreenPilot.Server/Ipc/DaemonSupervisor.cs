using System.Diagnostics;
using System.Text.Json;
using System.Text.Json.Nodes;
using VScreenPilot.Infrastructure;
using VScreenPilot.Platform.Logging;
using VScreenPilot.Server.Infrastructure;
using VScreenPilot.Session;

namespace VScreenPilot.Ipc;

/// <summary>
/// 前端侧的 daemon 生命周期：连接、按需拉起、崩溃后重启、stop_intent 抑制。
/// daemon 只提供 ToolRpc；MCP 生命周期始终留在前端。
/// </summary>
internal sealed class DaemonSupervisor : IAsyncDisposable
{
    private readonly string _profile;
    private readonly LogRing _log;
    private readonly bool _allowScript;
    private readonly bool _readOnly;
    private readonly SemaphoreSlim _gate = new(1, 1);
    private ToolRpcClient? _client;
    private Process? _spawned;
    private int _restarts;
    private int _consecutiveFailures;
    private int _disposed;

    public DaemonSupervisor(string profile, LogRing log, bool allowScript, bool readOnly)
    {
        _profile = profile;
        _log = log;
        _allowScript = allowScript;
        _readOnly = readOnly;
    }

    public bool IsConnected => _client?.IsConnected == true;

    /// <summary>
    /// 前端进程即将退出时通知 daemon：本次是宿主退出，不是普通断连。
    /// 只传 client_id/proxy_pid，daemon 会校验并只在最后一个客户端时启用 5s 宽限。
    /// </summary>
    public void NotifyHostExit()
    {
        ToolRpcClient? client = _client;

        if (client is null || !client.IsConnected)
        {
            return;
        }

        try
        {
            ControlClient.TryInvoke(_profile, new JsonObject
            {
                ["vsp"] = 1,
                ["op"] = "host-exit",
                ["client_id"] = client.ClientId,
                ["proxy_pid"] = Environment.ProcessId,
            }, timeoutMs: 1000, connectTimeoutMs: 300, retries: 1);
        }
        catch (Exception exception)
        {
            _log.Warn($"host-exit 上报失败: {exception.Message}");
        }
    }

    public async Task<JsonObject> CallAsync(
        string tool,
        JsonElement arguments,
        int timeoutMs,
        Action<int, int, string?>? progress,
        CancellationToken cancellationToken,
        bool retryOnDaemonDown = true)
    {
        ToolRpcClient client = await EnsureClientAsync(cancellationToken).ConfigureAwait(false);

        try
        {
            JsonObject result = await client.CallAsync(tool, arguments, timeoutMs, progress, cancellationToken)
                .ConfigureAwait(false);
            _consecutiveFailures = 0;
            return result;
        }
        catch (ToolRpcException exception) when (
            exception.Code is "E_DAEMON_DOWN" or "E_DAEMON_STARTING" &&
            !cancellationToken.IsCancellationRequested)
        {
            await InvalidateAsync(client).ConfigureAwait(false);
            _consecutiveFailures++;

            if (!retryOnDaemonDown || _consecutiveFailures >= 5)
            {
                throw new ToolRpcException(
                    "E_DAEMON_DOWN",
                    retryOnDaemonDown
                        ? "daemon 连续失败 5 次，停止自动重试"
                        : "daemon 不可用；写工具不会自动重试",
                    exception)
                {
                    Details = new JsonObject
                    {
                        ["crash_count"] = _consecutiveFailures,
                        ["last_error"] = exception.Message,
                        ["retry_after_ms"] = retryOnDaemonDown ? 2000 : 0,
                    },
                };
            }

            if (InstanceRegistry.HasStopIntent(_profile))
            {
                throw new ToolRpcException(
                    "E_DAEMON_DOWN", "daemon 已由 --cli stop 停止；新会话启动后会重新拉起");
            }

            ToolRpcClient retry = await EnsureClientAsync(cancellationToken).ConfigureAwait(false);
            JsonObject result = await retry.CallAsync(tool, arguments, timeoutMs, progress, cancellationToken)
                .ConfigureAwait(false);
            _consecutiveFailures = 0;
            return result;
        }
    }

    public async Task<JsonObject> RequestAsync(
        string op,
        JsonObject payload,
        int timeoutMs,
        CancellationToken cancellationToken)
    {
        ToolRpcClient client = await EnsureClientAsync(cancellationToken).ConfigureAwait(false);
        return await client.RequestAsync(op, payload, timeoutMs, cancellationToken)
            .ConfigureAwait(false);
    }

    private async Task<ToolRpcClient> EnsureClientAsync(CancellationToken cancellationToken)
    {
        if (_client is { IsConnected: true } connected)
        {
            return connected;
        }

        await _gate.WaitAsync(cancellationToken).ConfigureAwait(false);

        try
        {
            if (_client is { IsConnected: true } current)
            {
                return current;
            }

            if (_client is not null)
            {
                await InvalidateLockedAsync().ConfigureAwait(false);
            }

            if (InstanceRegistry.HasStopIntent(_profile))
            {
                throw new ToolRpcException(
                    "E_DAEMON_DOWN", "daemon 已由 --cli stop 停止；新会话启动后会重新拉起");
            }

            if (_restarts >= 5)
            {
                throw new ToolRpcException(
                    "E_DAEMON_DOWN", "daemon 连续启动失败 5 次，停止自动重启");
            }

            JsonObject hello = BuildHello();
            Exception? last = null;
            long deadline = Environment.TickCount64 + 10_000;

            // 先尝试已有 daemon；没有则拉起，再按 200→400→800→…（上限 2s）等待管道就绪。
            int delayMs = BackoffDelayMs(0);

            for (int attempt = 0; ; attempt++)
            {
                try
                {
                    _client = await ToolRpcClient.ConnectAsync(
                        _profile, hello, TimeSpan.FromMilliseconds(250), cancellationToken)
                        .ConfigureAwait(false);
                    _restarts = 0;
                    _log.Info($"已连接 daemon ToolRpc: client_id={_client.ClientId}");
                    return _client;
                }
                catch (Exception exception) when (
                    exception is ToolRpcException or TimeoutException or IOException)
                {
                    last = exception;
                }

                if (attempt == 0)
                {
                    _spawned?.Dispose();
                    _spawned = DaemonSpawner.TryStart(_profile, _log);
                    _log.Info(_spawned is null
                        ? "daemon 拉起失败，继续等待现有实例"
                        : $"已请求拉起 daemon pid={_spawned.Id}");
                }

                if (Environment.TickCount64 + delayMs >= deadline)
                {
                    break;
                }

                await Task.Delay(delayMs, cancellationToken).ConfigureAwait(false);
                delayMs = BackoffDelayMs(attempt + 1);
            }

            _restarts++;
            throw new ToolRpcException(
                "E_DAEMON_STARTING",
                $"daemon 在 10s 内未就绪: {last?.Message ?? "unknown"}",
                last);
        }
        finally
        {
            _gate.Release();
        }
    }

    /// <summary>daemon 启动等待退避：200 → 400 → 800 → 1600 → 2000ms（上限）。</summary>
    internal static int BackoffDelayMs(int attempt) =>
        Math.Min(200 << Math.Min(Math.Max(attempt, 0), 4), 2000);

    private JsonObject BuildHello()
    {
        string cwd = Environment.GetEnvironmentVariable("VSP_CLIENT_CWD") is { Length: > 0 } configured
            ? configured
            : Environment.CurrentDirectory;

        try
        {
            cwd = Path.GetFullPath(cwd);
        }
        catch (Exception exception)
        {
            LogSink.Debug($"忽略异常: {exception.Message}");
            cwd = Environment.CurrentDirectory;
        }

        var roots = new JsonArray(cwd);
        var allowlist = new JsonArray();

        foreach (string part in (Environment.GetEnvironmentVariable("VSP_APP_ALLOWLIST") ?? string.Empty)
                     .Split(';', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
        {
            allowlist.Add(part);
        }

        return new JsonObject
        {
            ["vsp"] = 1,
            ["kind"] = "toolrpc",
            ["client"] = "toolrpc",
            ["client_key"] = ClientSessionRegistry.ComputeClientKey(cwd, new[] { cwd }),
            ["proxy_pid"] = Environment.ProcessId,
            ["cwd"] = cwd,
            ["roots"] = roots,
            ["version"] = BuildInfo.Version,
            ["capabilities"] = new JsonObject
            {
                ["allow_script"] = _allowScript,
                ["allow_unsafe_script"] = EnvFlags.IsTruthy(
                    Environment.GetEnvironmentVariable("VSP_ALLOW_UNSAFE_SCRIPT")),
                ["read_only"] = _readOnly,
                ["app_allowlist"] = allowlist,
            },
        };
    }

    private async Task InvalidateAsync(ToolRpcClient client)
    {
        if (!ReferenceEquals(_client, client))
        {
            return;
        }

        await _gate.WaitAsync().ConfigureAwait(false);

        try
        {
            if (ReferenceEquals(_client, client))
            {
                await InvalidateLockedAsync().ConfigureAwait(false);
            }
        }
        finally
        {
            _gate.Release();
        }
    }

    private async Task InvalidateLockedAsync()
    {
        ToolRpcClient? old = _client;
        _client = null;

        if (old is not null)
        {
            await old.DisposeAsync().ConfigureAwait(false);
        }
    }

    public async ValueTask DisposeAsync()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0)
        {
            return;
        }

        await _gate.WaitAsync().ConfigureAwait(false);

        try
        {
            await InvalidateLockedAsync().ConfigureAwait(false);
            _spawned?.Dispose();
            _spawned = null;
        }
        finally
        {
            _gate.Release();
        }

        _gate.Dispose();
    }
}

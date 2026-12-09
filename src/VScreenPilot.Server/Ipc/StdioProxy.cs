using System.IO.Pipes;
using System.Text.Json.Nodes;
using VScreenPilot.Infrastructure;
using VScreenPilot.Server.Infrastructure;
using VScreenPilot.Mcp;
using VScreenPilot.Platform.Logging;

namespace VScreenPilot.Ipc;

/// <summary>
/// 非首个 MCP 客户端的瘦代理：握手后把 stdio 原样转发到 daemon 的 MCP 管道。
/// 不做 JSON 解析，不碰互斥体/会话/显示。
/// </summary>
internal static class StdioProxy
{
    public static int? TryRun(string profile, LogRing log, bool allowScript)
    {
        NamedPipeClientStream? pipe = null;
        bool connected = false;

        try
        {
            pipe = new NamedPipeClientStream(
                ".", PipeNames.Mcp(profile), PipeDirection.InOut, PipeOptions.Asynchronous);
            pipe.Connect(300);
            connected = true;

            HandshakeResult result = SendHandshake(pipe, allowScript, log);

            if (result.ExitCode is not null)
            {
                return result.ExitCode;
            }

            return Relay(pipe, profile, result.ClientId, log);
        }
        catch (TimeoutException)
        {
            return connected ? Fail("共享实例握手超时") : null;
        }
        catch (IOException exception)
        {
            // 已经连上再失败，说明 daemon 中途退出/管道断开；此时不能回退成新 daemon，
            // 否则已经被消费的 initialize 会丢失，客户端只能等到超时。
            return connected ? Fail($"共享实例连接中断: {exception.Message}") : null;
        }
        catch (Exception exception)
        {
            return ReportFatal(exception);
        }
        finally
        {
            pipe?.Dispose();
        }
    }

    private static int? Relay(NamedPipeClientStream pipe, string profile, string? clientId, LogRing log)
    {
        Stream stdin = Console.OpenStandardInput();
        Stream stdout = Console.OpenStandardOutput();

        Task up = stdin.CopyToAsync(pipe);
        Task down = pipe.CopyToAsync(stdout);
        Task completed = Task.WhenAny(up, down).GetAwaiter().GetResult();

        if (completed == up)
        {
            // MCP 宿主关闭 stdio：区分“宿主退出”和普通断连，交给 daemon 做 5s 快速清理。
            SendHostExit(profile, clientId, log);
        }

        if (completed == up && up.IsFaulted)
        {
            return Fail($"共享实例写入失败: {Describe(up.Exception)}");
        }

        if (completed == down)
        {
            // daemon 在客户端 stdin 仍打开时结束：正常 stop 或崩溃都属于“连接中断”，
            // 不能返回 0，否则客户端会误以为 MCP 服务正常退出。
            return Fail(
                down.IsFaulted
                    ? $"共享实例连接中断: {Describe(down.Exception)}"
                    : "共享实例已断开（daemon 退出或崩溃）");
        }

        return AwaitDaemonOutput(down);
    }

    private static int? AwaitDaemonOutput(Task down)
    {
        // 客户端 stdin EOF：等待 daemon 把剩余输出写完一小段时间。
        // 若 daemon 在这段时间内崩溃，必须返回 3，而不是伪装成正常退出。
        try
        {
            down.WaitAsync(TimeSpan.FromSeconds(2)).GetAwaiter().GetResult();
            return 0;
        }
        catch (TimeoutException)
        {
            return 0;
        }
        catch (Exception exception)
        {
            return Fail($"共享实例连接中断: {exception.GetBaseException().Message}");
        }
    }

    private static int ReportFatal(Exception exception)
    {
        try
        {
            Console.Error.WriteLine($"VScreenPilot: 代理失败: {exception.Message}");
        }
        catch (Exception writeError)
        {
            // 无控制台时忽略。
            _ = writeError;
        }

        return 3;
    }

    private static string Describe(Exception? exception) =>
        exception?.GetBaseException().Message ?? "unknown error";

    private static int Fail(string message)
    {
        try
        {
            Console.Error.WriteLine($"VScreenPilot: {message}");
        }
        catch (Exception exception)
        {
            // 无控制台时忽略。
            LogSink.Debug($"忽略异常: {exception.Message}");
        }

        return 3;
    }

    private sealed record HandshakeResult(int? ExitCode, string? ClientId);

    private static void SendHostExit(string profile, string? clientId, LogRing log)
    {
        if (string.IsNullOrWhiteSpace(clientId))
        {
            return;
        }

        try
        {
            JsonObject? response = ControlClient.TryInvoke(profile, new JsonObject
            {
                ["vsp"] = 1,
                ["op"] = "host-exit",
                ["client_id"] = clientId,
                ["proxy_pid"] = Environment.ProcessId,
            }, timeoutMs: 1000, connectTimeoutMs: 300, retries: 1);

            bool accepted = response?["result"]?["accepted"]?.GetValue<bool>() == true;

            if (!accepted)
            {
                log.Warn($"host-exit 未接受: client_id={clientId}");
            }
        }
        catch (Exception exception)
        {
            log.Warn($"host-exit 上报失败: {exception.Message}");
        }
    }

    private static HandshakeResult SendHandshake(
        NamedPipeClientStream pipe, bool allowScript, LogRing log)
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

        var allowlist = new JsonArray();

        foreach (string part in (Environment.GetEnvironmentVariable("VSP_APP_ALLOWLIST") ?? string.Empty)
                     .Split(';', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
        {
            allowlist.Add(part);
        }

        Handshake.WriteLineAsync(pipe, new JsonObject
        {
            ["vsp"] = 1,
            ["client"] = "mcp",
            ["proxy_pid"] = Environment.ProcessId,
            ["cwd"] = cwd,
            ["roots"] = new JsonArray(cwd),
            ["version"] = BuildInfo.Version,
            ["capabilities"] = new JsonObject
            {
                ["allow_script"] = allowScript,
                ["allow_unsafe_script"] = EnvFlags.IsTruthy(
                    Environment.GetEnvironmentVariable("VSP_ALLOW_UNSAFE_SCRIPT")),
                ["read_only"] = EnvFlags.IsTruthy(
                    Environment.GetEnvironmentVariable("VSP_READ_ONLY")),
                ["app_allowlist"] = allowlist,
            },
        }).GetAwaiter().GetResult();

        using var responseCts = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        string? responseLine = Handshake.ReadLineAsync(pipe, responseCts.Token)
            .GetAwaiter().GetResult();
        JsonObject? response = responseLine is null
            ? null
            : JsonNode.Parse(responseLine) as JsonObject;

        if (response?["ok"]?.GetValue<bool>() != true)
        {
            Console.Error.WriteLine(
                $"VScreenPilot: 无法加入已有实例: {responseLine ?? "no handshake response"}");
            return new HandshakeResult(3, null);
        }

        string daemonVersion = response["daemon_version"]?.GetValue<string>() ?? string.Empty;

        if (!string.Equals(daemonVersion, BuildInfo.Version, StringComparison.Ordinal))
        {
            Console.Error.WriteLine(
                $"VScreenPilot: E_VERSION_MISMATCH daemon={daemonVersion} client={BuildInfo.Version}；" +
                "请关闭旧实例后重试");
            return new HandshakeResult(3, null);
        }

        string? clientId = response["client_id"]?.GetValue<string>();
        log.Info($"已连接到共享实例: client_id={clientId}");

        return new HandshakeResult(null, clientId);
    }

}

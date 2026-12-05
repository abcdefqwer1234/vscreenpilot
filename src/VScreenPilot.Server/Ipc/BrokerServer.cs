using System.Diagnostics;
using System.IO.Pipes;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using VScreenPilot.Mcp;
using VScreenPilot.Server.Infrastructure;
using VScreenPilot.Services;
using VScreenPilot.Session;
using VScreenPilot.Tools;
using VScreenPilot.Infrastructure;
using VScreenPilot.Platform.Logging;

namespace VScreenPilot.Ipc;

/// <summary>
/// 高完整性窄口代理。只暴露 BrokerRouter 白名单里的 UIA/输入/启动工具；
/// 不提供脚本、任意路径写文件、注册表等能力。主 daemon 保持 Medium。
/// </summary>
internal sealed class BrokerServer : IDisposable
{
    private const int MaxRequestBytes = 8 * 1024 * 1024;
    private const int MaxInstances = 4;

    private readonly SessionManager _session;
    private readonly LogRing _log;
    private readonly string _pipeName;
    private readonly ToolRegistry _tools;
    private readonly CancellationTokenSource _cts = new();
    private Task[]? _loops;
    private int _disposed;

    public BrokerServer(SessionManager session, LogRing log, string profile)
    {
        _session = session;
        _log = log;
        _pipeName = PipeNames.Broker(profile);
        _tools = ToolHandlerMap.Build(
            ToolServices.Create(session),
            log,
            new ClientInfo("broker", Environment.CurrentDirectory, [], "broker", true),
            new SessionExecutionControl(session));
    }

    public string PipeName => _pipeName;

    public int Run()
    {
        Start();

        using var stop = new ManualResetEventSlim(false);
        Console.CancelKeyPress += (_, eventArgs) =>
        {
            eventArgs.Cancel = true;
            stop.Set();
        };

        _log.Info($"elevated broker 已启动: {_pipeName}");
        Console.Error.WriteLine($"VScreenPilot elevated broker listening on {_pipeName}");

        stop.Wait();
        Dispose();
        return 0;
    }

    public void Start()
    {
        int listeners = 2;
        _loops = Enumerable.Range(0, listeners)
            .Select(_ => Task.Run(() => LoopAsync(_cts.Token)))
            .ToArray();
    }

    private async Task LoopAsync(CancellationToken cancellationToken)
    {
        while (!cancellationToken.IsCancellationRequested)
        {
            try
            {
#pragma warning disable CA2007 // await using 无法附加 ConfigureAwait
                await using var pipe = BrokerPipeFactory.Create(_pipeName, MaxInstances, _log);
#pragma warning restore CA2007

                await pipe.WaitForConnectionAsync(cancellationToken).ConfigureAwait(false);

                if (!TryValidateCaller(pipe, out string reason))
                {
                    _log.Warn($"拒绝 broker 连接：{reason}");
                    await WriteAsync(pipe, new JsonObject
                    {
                        ["ok"] = false,
                        ["code"] = "E_UIPI",
                        ["message"] = $"broker 拒绝调用方：{reason}",
                    }, cancellationToken).ConfigureAwait(false);
                    continue;
                }

                await HandleAsync(pipe, cancellationToken).ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
                if (cancellationToken.IsCancellationRequested)
                {
                    return;
                }
            }
            catch (Exception exception)
            {
                _log.Warn($"broker 管道连接失败: {exception.Message}");
                await Task.Delay(200, cancellationToken).ConfigureAwait(false);
            }
        }
    }

    private async Task HandleAsync(NamedPipeServerStream pipe, CancellationToken cancellationToken)
    {
        using var reader = new StreamReader(pipe, new UTF8Encoding(false), false, 4096, leaveOpen: true);
        using var writer = new StreamWriter(pipe, new UTF8Encoding(false), 4096, leaveOpen: true)
        {
            AutoFlush = true,
        };

        string? line = await ReadLineAsync(reader, MaxRequestBytes, cancellationToken).ConfigureAwait(false);

        if (string.IsNullOrWhiteSpace(line))
        {
            return;
        }

        JsonObject response;

        try
        {
            JsonNode? node = JsonNode.Parse(line);

            response = node is JsonObject request
                ? Dispatch(request)
                : Error("E_INVALID_ARG", "broker 请求不是有效 JSON");
        }
        catch (Exception exception)
        {
            response = Error("E_INTERNAL", exception.Message);
        }

        await WriteAsync(pipe, response, cancellationToken).ConfigureAwait(false);
    }

    private JsonObject Dispatch(JsonObject request)
    {
        string op = request["op"]?.GetValue<string>() ?? string.Empty;

        if (op == "ping")
        {
            return new JsonObject
            {
                ["ok"] = true,
                ["pid"] = Environment.ProcessId,
                ["version"] = BuildInfo.Version,
                ["elevated"] = VScreenPilot.Platform.Security.Elevation.IsProcessElevated(),
                ["display_mode"] = SessionManager.HostDisplayMode.ToString().ToLowerInvariant(),
            };
        }

        if (op != "call")
        {
            return Error("E_INVALID_ARG", $"未知 broker 操作: {op}");
        }

        string tool = request["tool"]?.GetValue<string>() ?? string.Empty;

        if (!BrokerRouter.IsAllowed(tool))
        {
            return Error("E_NOT_SUPPORTED", $"broker 不允许调用工具: {tool}");
        }

        if (!_tools.TryGet(tool, out ToolDescriptor? descriptor))
        {
            return Error("E_UNKNOWN_TOOL", $"未知工具: {tool}");
        }

        JsonElement arguments = ParseArguments(request["args"] as JsonObject);
        ToolResponse response = descriptor.Handler(arguments);
        JsonNode? structured = response.StructuredContent?.DeepClone();

        if (response.IsError)
        {
            _log.Warn(
                $"broker 工具 {tool} 返回错误: code={structured?["code"]}, message={structured?["message"]}, " +
                $"cwd={Environment.CurrentDirectory}, temp={Path.GetTempPath()}");
        }

        if (structured is JsonObject structuredObject)
        {
            structuredObject["via_broker"] = true;
        }

        var payload = new JsonObject
        {
            ["ok"] = true,
            ["content"] = response.Content.DeepClone(),
            ["structured_content"] = structured,
            ["is_error"] = response.IsError,
            ["via_broker"] = true,
        };

        return payload;
    }

    private static JsonElement ParseArguments(JsonObject? arguments)
    {
        using JsonDocument document = JsonDocument.Parse(
            arguments?.ToJsonString() ?? "{}");
        return document.RootElement.Clone();
    }

    private static bool TryValidateCaller(NamedPipeServerStream pipe, out string reason)
    {
        reason = string.Empty;

        if (!VScreenPilot.Interop.NativeMethods.GetNamedPipeClientProcessId(
                pipe.SafePipeHandle.DangerousGetHandle(), out uint pid))
        {
            reason = "无法获取调用方 pid";
            return false;
        }

        try
        {
            using Process process = Process.GetProcessById((int)pid);
            string path = process.MainModule?.FileName ?? string.Empty;
            string name = Path.GetFileNameWithoutExtension(path);
            string brokerPath = Environment.ProcessPath ?? string.Empty;
            reason = $"pid={pid} path={path}";

            bool samePath = !string.IsNullOrWhiteSpace(path) &&
                            !string.IsNullOrWhiteSpace(brokerPath) &&
                            string.Equals(
                                Path.GetFullPath(path),
                                Path.GetFullPath(brokerPath),
                                StringComparison.OrdinalIgnoreCase);

            if (samePath && name.Equals("VScreenPilot", StringComparison.OrdinalIgnoreCase))
            {
                return true;
            }

            // 仅调试/特殊宿主：显式允许 dotnet 宿主；生产默认拒绝任意 dotnet 进程。
            bool allowDotnet = string.Equals(
                Environment.GetEnvironmentVariable("VSP_BROKER_ALLOW_DOTNET"),
                "1",
                StringComparison.Ordinal);

            return allowDotnet && name.Equals("dotnet", StringComparison.OrdinalIgnoreCase);
        }
        catch (Exception exception)
        {
            reason = $"读取调用方进程失败: {exception.Message}";
            return false;
        }
    }

    private static async Task<string?> ReadLineAsync(
        StreamReader reader, int maxChars, CancellationToken cancellationToken)
    {
        var line = new StringBuilder();
        char[] buffer = new char[4096];

        while (true)
        {
            int read = await reader.ReadAsync(buffer.AsMemory(), cancellationToken).ConfigureAwait(false);

            if (read == 0)
            {
                return line.Length == 0 ? null : line.ToString().TrimEnd('\r');
            }

            for (int index = 0; index < read; index++)
            {
                char value = buffer[index];

                if (value == '\n')
                {
                    return line.ToString().TrimEnd('\r');
                }

                if (line.Length >= maxChars)
                {
                    return null;
                }

                line.Append(value);
            }
        }
    }

    private static async Task WriteAsync(
        NamedPipeServerStream pipe, JsonObject payload, CancellationToken cancellationToken)
    {
        string json = payload.ToJsonString();
        byte[] bytes = Encoding.UTF8.GetBytes(json + "\n");
        await pipe.WriteAsync(bytes, cancellationToken).ConfigureAwait(false);
        await pipe.FlushAsync(cancellationToken).ConfigureAwait(false);
    }

    private static JsonObject Error(string code, string message) => new()
    {
        ["ok"] = false,
        ["code"] = code,
        ["message"] = message,
    };

    public void Dispose()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0)
        {
            return;
        }

        try
        {
            _cts.Cancel();
        }
        catch (Exception exception)
        {
            LogSink.Debug($"broker cancel 失败: {exception.Message}");
        }
    }
}

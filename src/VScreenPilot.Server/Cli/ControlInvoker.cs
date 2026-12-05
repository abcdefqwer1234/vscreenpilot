using System.Text.Json.Nodes;
using VScreenPilot.Composition;
using VScreenPilot.Infrastructure;
using VScreenPilot.Server.Infrastructure;
using static VScreenPilot.Composition.InstanceGuard;
using VScreenPilot.Ipc;
using VScreenPilot.Platform.Logging;
using static VScreenPilot.Cli.ControlOutput;

namespace VScreenPilot.Cli;

/// <summary>c tl 子命令参数。</summary>
internal sealed record ControlCommand(
    string Name, string Profile, bool ForceStop, bool Ensure, bool IncludeAll);

/// <summary>有实例时通过 ctl 管道执行 env/snapshot/screen/status/stop。</summary>
internal static class ControlInvoker
{
    public static int Run(ControlCommand request, LogRing log, out bool needsLocalSession)
    {
        string command = request.Name;
        string profile = request.Profile;
        bool forceStop = request.ForceStop;
        bool ensure = request.Ensure;
        bool includeAll = request.IncludeAll;
        needsLocalSession = false;
        string op = command.Trim().ToLowerInvariant();
        int retries = ResolveRetries(profile);

        switch (op)
        {
            case "env":
                return RunEnv(profile, log, ensure, retries);
            case "snapshot":
            case "screen":
                return RunCapture(op, profile, log, includeAll, retries, out needsLocalSession);
            case "status":
                return RunStatus(profile, log, retries);
            case "stop":
                return RunStop(profile, log, forceStop, retries);
            default:
                return Unknown(command);
        }
    }

    /// <summary>有实例时多试几次，覆盖 daemon 刚启动/ctl 刚处理完上一个请求的窗口。</summary>
    private static int ResolveRetries(string profile)
    {
        InstanceRegistry.Entry? known = IsMutexHeld(profile)
            ? new InstanceRegistry(profile).Read()
            : null;
        bool starting = known is { Ready: false } &&
                        string.Equals(known.Version, BuildInfo.Version, StringComparison.Ordinal);
        return starting ? 25 : IsMutexHeld(profile) ? 5 : 1;
    }

    private static JsonObject? Invoke(string profile, JsonObject request, int retries, int timeoutMs = 5000) =>
        ControlClient.TryInvoke(profile, request, timeoutMs: timeoutMs, retries: retries);

    private static int RunEnv(string profile, LogRing log, bool ensure, int retries)
    {
        JsonObject? response = Invoke(profile, new JsonObject
        {
            ["vsp"] = 1,
            ["op"] = "env",
            ["ensure"] = ensure,
        }, retries);

        if (response is not null)
        {
            return PrintControlResponse(response);
        }

        if (IsMutexHeld(profile))
        {
            ReportInstanceBusy(profile, "已有活跃实例，但没有可用的控制管道（可能是旧版本）", log);
            return 3;
        }

        PrintJson(CliEnvironment.ReadOnly(ensure));
        return 0;
    }

    private static int RunCapture(
        string op, string profile, LogRing log, bool includeAll, int retries, out bool needsLocalSession)
    {
        needsLocalSession = false;
        JsonObject? response = Invoke(profile, new JsonObject
        {
            ["vsp"] = 1,
            ["op"] = op,
            ["interactive_only"] = !includeAll,
        }, retries, timeoutMs: 30000);

        if (response is not null)
        {
            return PrintControlResponse(response);
        }

        if (IsMutexHeld(profile))
        {
            ReportInstanceBusy(profile, "已有活跃实例，但没有可用的控制管道（可能是旧版本）", log);
            return 3;
        }

        needsLocalSession = true;
        return -1;
    }

    private static int RunStatus(string profile, LogRing log, int retries)
    {
        JsonObject? response = Invoke(profile, new JsonObject
        {
            ["vsp"] = 1,
            ["op"] = "status",
        }, retries);

        if (response is not null)
        {
            return PrintControlResponse(response);
        }

        if (IsMutexHeld(profile))
        {
            ReportInstanceBusy(profile, "实例存在，但没有可用的控制管道（可能是旧版本）", log);
            return 3;
        }

        PrintNoInstance();
        return 3;
    }

    private static int RunStop(string profile, LogRing log, bool forceStop, int retries)
    {
        JsonObject? response = Invoke(profile, new JsonObject
        {
            ["vsp"] = 1,
            ["op"] = "stop",
            ["force"] = forceStop,
        }, retries);

        if (response is not null)
        {
            JsonObject? result = response["result"] as JsonObject;

            if (result is null || response["ok"]?.GetValue<bool>() != true)
            {
                return PrintControlResponse(response);
            }

            if (result["stopped"]?.GetValue<bool>() == true)
            {
                return PrintControlResponse(response);
            }

            int pid = result["pid"]?.GetValue<int>() ?? 0;

            if (pid <= 0)
            {
                pid = new InstanceRegistry(profile).ReadRaw()?.Pid ?? 0;
            }

            // ctl 只返回 stopping；等待进程真正退出必须放在 ctl 调用之外，
            // 不能用 5s 的 ctl timeout 去等 10s。
            const int waitMs = 10_000;
            int waitedMs = 0;

            if (pid > 0 && WaitForProcessExit(pid, waitMs, out waitedMs))
            {
                PrintJson(new JsonObject
                {
                    ["ok"] = true,
                    ["stopped"] = true,
                    ["pid"] = pid,
                    ["forced"] = false,
                    ["waited_ms"] = waitedMs,
                });
                return 0;
            }

            if (forceStop && pid > 0 && TryKill(pid, log) &&
                WaitForProcessExit(pid, 5_000, out int forcedWaitedMs))
            {
                PrintJson(new JsonObject
                {
                    ["ok"] = true,
                    ["stopped"] = true,
                    ["pid"] = pid,
                    ["forced"] = true,
                    ["waited_ms"] = waitedMs + forcedWaitedMs,
                });
                return 0;
            }

            PrintJson(new JsonObject
            {
                ["ok"] = false,
                ["stopped"] = false,
                ["code"] = "E_DAEMON_STOP_TIMEOUT",
                ["pid"] = pid,
                ["forced"] = forceStop,
                ["waited_ms"] = waitMs,
                ["hint"] = "再次执行 --cli stop --force，或检查 pid 是否仍存活",
            });
            return 1;
        }

        if (forceStop && TryForceStop(profile, log))
        {
            return 0;
        }

        if (IsMutexHeld(profile))
        {
            ReportInstanceBusy(profile, "实例存在，但控制管道不可用（可能是旧版本）", log);
            return 3;
        }

        PrintNoInstance();
        return 3;
    }

    private static bool WaitForProcessExit(int pid, int timeoutMs, out int waitedMs)
    {
        waitedMs = 0;

        if (pid <= 0)
        {
            return true;
        }

        var stopwatch = System.Diagnostics.Stopwatch.StartNew();

        try
        {
            using System.Diagnostics.Process process = System.Diagnostics.Process.GetProcessById(pid);
            bool exited = process.WaitForExit(timeoutMs) || process.HasExited;
            stopwatch.Stop();
            waitedMs = (int)Math.Min(int.MaxValue, stopwatch.ElapsedMilliseconds);
            return exited;
        }
        catch (ArgumentException)
        {
            // 进程已经不存在。
            return true;
        }
        catch (Exception exception)
        {
            stopwatch.Stop();
            waitedMs = (int)Math.Min(int.MaxValue, stopwatch.ElapsedMilliseconds);
            LogSink.Debug($"等待 pid={pid} 退出失败: {exception.Message}");
            return false;
        }
    }

    private static bool TryKill(int pid, LogRing log)
    {
        try
        {
            using System.Diagnostics.Process process = System.Diagnostics.Process.GetProcessById(pid);
            process.Kill();
            return true;
        }
        catch (Exception exception)
        {
            log.Warn($"强制结束 pid={pid} 失败: {exception.Message}");
            return false;
        }
    }

    /// <summary>`--cli stop --force`：控制管道不可用时按 registry 的 pid 结束进程。</summary>
    private static bool TryForceStop(string profile, LogRing log)
    {
        InstanceRegistry.Entry? owner = new InstanceRegistry(profile).Read();

        if (owner is null || owner.Pid <= 0 || owner.Pid == Environment.ProcessId)
        {
            return false;
        }

        if (!TryKill(owner.Pid, log) || !WaitForProcessExit(owner.Pid, 5_000, out _))
        {
            return false;
        }

        PrintJson(new JsonObject
        {
            ["ok"] = true,
            ["stopped"] = true,
            ["forced"] = true,
            ["pid"] = owner.Pid,
        });
        return true;
    }

    private static void PrintNoInstance() =>
        PrintJson(new JsonObject
        {
            ["ok"] = false,
            ["code"] = "E_NO_INSTANCE",
            ["message"] = "当前 profile 没有活跃实例",
        });

    private static int Unknown(string command)
    {
        Console.Error.WriteLine($"未知 --cli 命令: {command}（可选 env|snapshot|screen|status|stop）");
        return 2;
    }
}

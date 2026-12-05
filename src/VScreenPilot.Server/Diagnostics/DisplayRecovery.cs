using System.Diagnostics;
using System.Text.Json;
using System.Text.Json.Nodes;
using VScreenPilot.Infrastructure;
using VScreenPilot.Platform.Displays;
using VScreenPilot.Platform.Logging;
using VScreenPilot.Platform.Security;
using VScreenPilot.Server.Infrastructure;

namespace VScreenPilot.Diagnostics;

/// <summary>
/// 显式恢复 VDD：只重启 PnP 设备，不重装驱动。VDD 是机器级共享设备，
/// 因此恢复必须全局串行，并且默认不在 daemon 启动时自动执行。
/// </summary>
internal static class DisplayRecovery
{
    private const string DeviceInstanceId = @"ROOT\DISPLAY\0000";

    public static int Run(LogRing log)
    {
        VddStatusDetail before = VddDevice.QueryStatusDetail();

        if (before.IsOk && before.InterfacePresent)
        {
            Console.Out.WriteLine(new JsonObject
            {
                ["ok"] = true,
                ["recovered"] = false,
                ["reason"] = "already_ok",
                ["before"] = Describe(before),
                ["after"] = Describe(before),
            }.ToJsonString(new JsonSerializerOptions { WriteIndented = true }));
            return 0;
        }

        if (!Elevation.IsProcessElevated())
        {
            Console.Out.WriteLine(new JsonObject
            {
                ["ok"] = false,
                ["code"] = "E_ELEVATION_REQUIRED",
                ["message"] = "恢复 VDD 需要管理员权限",
                ["before"] = Describe(before),
                ["hint"] = "以管理员身份运行 --recover-display",
            }.ToJsonString(new JsonSerializerOptions { WriteIndented = true }));
            return 1;
        }

        using var mutex = new Mutex(false, @"Global\VScreenPilot_DisplayRecovery");
        bool held = false;

        try
        {
            try
            {
                held = mutex.WaitOne(TimeSpan.Zero);
            }
            catch (AbandonedMutexException)
            {
                held = true;
            }

            if (!held)
            {
                Console.Out.WriteLine(new JsonObject
                {
                    ["ok"] = false,
                    ["code"] = "E_BUSY",
                    ["message"] = "另一个 profile 正在恢复显示设备",
                    ["details"] = new JsonObject
                    {
                        ["reason"] = "recovery_in_progress",
                        ["retry_after_ms"] = 5000,
                    },
                    ["before"] = Describe(before),
                }.ToJsonString(new JsonSerializerOptions { WriteIndented = true }));
                return 3;
            }

            if (!TryPassCooldown(out long retryAfterMs))
            {
                Console.Out.WriteLine(new JsonObject
                {
                    ["ok"] = false,
                    ["code"] = "E_BUSY",
                    ["message"] = "恢复冷却中，避免反复重启共享设备",
                    ["details"] = new JsonObject
                    {
                        ["reason"] = "recovery_cooldown",
                        ["retry_after_ms"] = retryAfterMs,
                    },
                    ["before"] = Describe(before),
                }.ToJsonString(new JsonSerializerOptions { WriteIndented = true }));
                return 3;
            }

            log.Warn($"显式恢复 VDD: {DeviceInstanceId}");

            var startInfo = new ProcessStartInfo
            {
                FileName = "pnputil.exe",
                Arguments = $"/restart-device \"{DeviceInstanceId}\"",
                UseShellExecute = false,
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                CreateNoWindow = true,
            };

            string output = string.Empty;
            string errorOutput = string.Empty;
            int exitCode = -1;
            bool timedOut = false;

            Process? pnputil;

            try
            {
                pnputil = Process.Start(startInfo);
            }
            catch (Exception exception)
            {
                Console.Out.WriteLine(new JsonObject
                {
                    ["ok"] = false,
                    ["code"] = "E_VDD_RECOVERY_REQUIRED",
                    ["message"] = $"无法启动 pnputil.exe: {exception.Message}",
                    ["before"] = Describe(before),
                    ["hint"] = "确认系统存在 pnputil.exe，或手动重启设备",
                }.ToJsonString(new JsonSerializerOptions { WriteIndented = true }));
                return 1;
            }

            if (pnputil is null)
            {
                Console.Out.WriteLine(new JsonObject
                {
                    ["ok"] = false,
                    ["code"] = "E_VDD_RECOVERY_REQUIRED",
                    ["message"] = "无法启动 pnputil.exe",
                    ["before"] = Describe(before),
                }.ToJsonString(new JsonSerializerOptions { WriteIndented = true }));
                return 1;
            }

            using (pnputil)
            {
                // 先启动异步读取，避免子进程输出填满管道后阻塞 WaitForExit。
                Task<string> outputTask = pnputil.StandardOutput.ReadToEndAsync();
                Task<string> errorTask = pnputil.StandardError.ReadToEndAsync();

                timedOut = !pnputil.WaitForExit(30_000);

                if (timedOut)
                {
                    try
                    {
                        pnputil.Kill();
                    }
                    catch (Exception exception)
                    {
                        LogSink.Debug($"pnputil Kill 失败: {exception.Message}");
                    }
                }
                else
                {
                    exitCode = pnputil.ExitCode;
                }

                output = ReadTaskSafely(outputTask);
                errorOutput = ReadTaskSafely(errorTask);
            }

            VddStatusDetail after = before;
            DateTime deadline = DateTime.UtcNow.AddSeconds(10);

            while (DateTime.UtcNow < deadline)
            {
                after = VddDevice.QueryStatusDetail();

                if (after.IsOk && after.InterfacePresent)
                {
                    break;
                }

                Thread.Sleep(500);
            }

            bool recovered = after.IsOk && after.InterfacePresent;
            var result = new JsonObject
            {
                ["ok"] = recovered,
                ["recovered"] = recovered,
                ["device"] = DeviceInstanceId,
                ["exit_code"] = exitCode,
                ["timed_out"] = timedOut,
                ["stdout"] = string.IsNullOrWhiteSpace(output) ? null : output.Trim(),
                ["stderr"] = string.IsNullOrWhiteSpace(errorOutput) ? null : errorOutput.Trim(),
                ["before"] = Describe(before),
                ["after"] = Describe(after),
            };

            if (!recovered)
            {
                result["code"] = "E_VDD_RECOVERY_REQUIRED";
                result["hint"] = "重启设备失败；检查驱动是否损坏，必要时重启系统或重装 Parsec VDD";
            }

            Console.Out.WriteLine(result.ToJsonString(new JsonSerializerOptions { WriteIndented = true }));
            return recovered ? 0 : 1;
        }
        finally
        {
            if (held)
            {
                try
                {
                    mutex.ReleaseMutex();
                }
                catch (Exception exception)
                {
                    LogSink.Debug($"ReleaseMutex 失败: {exception.Message}");
                }
            }
        }
    }

    private static string ReadTaskSafely(Task<string> task)
    {
        try
        {
            return task.Wait(TimeSpan.FromSeconds(5)) ? task.Result : string.Empty;
        }
        catch (Exception exception)
        {
            LogSink.Debug($"读取 pnputil 输出失败: {exception.Message}");
            return string.Empty;
        }
    }

    private static bool TryPassCooldown(out long retryAfterMs)
    {
        retryAfterMs = 0;
        string path = Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
            "VScreenPilot", "display-recovery.json");

        try
        {
            if (File.Exists(path))
            {
                using JsonDocument document = JsonDocument.Parse(File.ReadAllText(path));

                if (document.RootElement.TryGetProperty("at", out JsonElement atElement) &&
                    DateTimeOffset.TryParse(atElement.GetString(), out DateTimeOffset at))
                {
                    TimeSpan age = DateTimeOffset.UtcNow - at;

                    if (age < TimeSpan.FromSeconds(10))
                    {
                        retryAfterMs = (long)(TimeSpan.FromSeconds(10) - age).TotalMilliseconds;
                        return false;
                    }
                }
            }

            Directory.CreateDirectory(Path.GetDirectoryName(path)!);
            File.WriteAllText(path, new JsonObject
            {
                ["at"] = DateTimeOffset.UtcNow.ToString("O"),
                ["device"] = DeviceInstanceId,
            }.ToJsonString());
            return true;
        }
        catch (Exception exception)
        {
            // 冷却文件写不了不阻塞恢复；全局 mutex 仍然有效。
            LogSink.Debug($"恢复冷却文件失败: {exception.Message}");
            return true;
        }
    }

    private static JsonObject Describe(VddStatusDetail detail) => new()
    {
        ["status"] = detail.Status.ToString(),
        ["pnp_problem_code"] = detail.ProblemCode == 0 ? null : detail.ProblemCode,
        ["device_present"] = detail.DevicePresent,
        ["interface_present"] = detail.InterfacePresent,
    };
}

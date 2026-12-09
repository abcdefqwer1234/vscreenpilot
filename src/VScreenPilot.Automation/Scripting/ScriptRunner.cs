using System.Diagnostics;
using System.Text;
using VScreenPilot.Views;
using VScreenPilot.Errors;
using VScreenPilot.Platform.Logging;

namespace VScreenPilot.Scripting;

/// <summary>一次脚本调用的策略与外部依赖，由会话在调用点装配。</summary>
internal sealed record ScriptRunContext(
    bool AllowScript,
    bool AllowUnsafeScript,
    Action<Process> AssignToJob,
    Action<string> Warn,
    CancellationToken Cancellation);

/// <summary>
/// PowerShell 脚本执行：临时目录 + UTF-8 BOM、危险命令黑名单、输出 64KB 截断、
/// 超时/取消时杀掉整棵进程树。行为与 `SessionManager.Script.cs` 保持一致。
/// </summary>
internal sealed class ScriptRunner
{
    private const int OutputCap = 64 * 1024;

    private static readonly string[] UnsafeScriptTokens =
    {
        "Invoke-WebRequest", "Invoke-RestMethod", "DownloadString", "DownloadFile",
        "Start-Process", "Start-Job", "New-Service", "sc.exe", "schtasks", "bcdedit",
        "reg add", "reg delete", "Format-Volume", "Clear-Disk", "Remove-Partition",
        "Set-MpPreference", "Add-MpPreference", "Disable-WindowsOptionalFeature",
        "Set-ExecutionPolicy", "New-LocalUser", "net user", "wmic", "bitsadmin",
        "certutil", "Remove-Item -Recurse", "rm -r", "Add-Type", "Reflection.Assembly",
    };

    public ScriptView Run(string code, int timeoutMs, ScriptRunContext context)
    {
        if (!context.AllowScript)
        {
            throw new ToolException(
                "E_DISABLED",
                "run_script 默认关闭；请以 --allow-script 或环境变量 VSP_ALLOW_SCRIPT=1 启动 VScreenPilot");
        }

        if (string.IsNullOrWhiteSpace(code))
        {
            throw new ToolException("E_INVALID_ARG", "code 不能为空");
        }

        EnsureScriptSafe(code, context.AllowUnsafeScript);
        timeoutMs = Math.Clamp(timeoutMs, 1000, 120_000);

        var prepared = PrepareScript(code, timeoutMs);
        var stopwatch = Stopwatch.StartNew();
        var (exitCode, stdout, stderr, timedOut) = ExecuteScript(prepared, context, stopwatch, timeoutMs);

        return new ScriptView(
            Stdout: Truncate(stdout, OutputCap),
            Stderr: Truncate(stderr, OutputCap),
            ExitCode: timedOut ? -1 : exitCode,
            TimedOut: timedOut,
            DurationMs: stopwatch.ElapsedMilliseconds,
            Policy: "blocklist",
            Sandbox: false);
    }

    private (string Root, string ScriptPath, string Powershell) PrepareScript(string code, int timeoutMs)
    {
        string root = Path.Combine(
            Path.GetTempPath(), "VScreenPilot", "scripts", Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(root);
        string scriptPath = Path.Combine(root, "script.ps1");
        // Windows PowerShell 5.1 无 BOM 时按系统 ANSI 解码，中文脚本会乱码，必须写 BOM；
        // 同时强制控制台输出为 UTF-8，否则重定向的 stdout 会按 GBK 输出后被按 UTF-8 解码。
        string script = "$OutputEncoding = [Console]::OutputEncoding = [Text.Encoding]::UTF8\n" + code;
        File.WriteAllText(scriptPath, script, new UTF8Encoding(encoderShouldEmitUTF8Identifier: true));

        string powershell = Path.Combine(
            Environment.SystemDirectory, @"WindowsPowerShell\v1.0\powershell.exe");

        if (!File.Exists(powershell))
        {
            powershell = "powershell.exe";
        }

        return (root, scriptPath, powershell);
    }

    private (int ExitCode, string Stdout, string Stderr, bool TimedOut) ExecuteScript(
        (string Root, string ScriptPath, string Powershell) prepared,
        ScriptRunContext context, Stopwatch stopwatch, int timeoutMs)
    {
        bool timedOut = false;
        int exitCode = -1;
        string stdout = string.Empty;
        string stderr = string.Empty;

        try
        {
            using var process = StartPowerShell(prepared);
            context.AssignToJob(process);

            Task<string> stdoutTask = ReadCappedAsync(process.StandardOutput, OutputCap);
            Task<string> stderrTask = ReadCappedAsync(process.StandardError, OutputCap);

            (exitCode, timedOut, bool cancelled, string killReason) =
                WaitForCompletion(process, context, stopwatch, timeoutMs);

            if (cancelled || timedOut)
            {
                KillProcessTree(process);
            }

            stdout = ReadTask(stdoutTask);
            stderr = ReadTask(stderrTask);

            if (cancelled)
            {
                throw new ToolException("E_CANCELLED", killReason);
            }

            if (timedOut)
            {
                context.Warn($"run_script {killReason}");
            }
        }
        catch (ToolException)
        {
            throw;
        }
        catch (Exception exception)
        {
            throw new ToolException("E_SCRIPT", $"执行脚本失败: {exception.Message}");
        }
        finally
        {
            CleanupScriptDirectory(prepared.Root);
        }

        return (exitCode, stdout, stderr, timedOut);
    }

    private static Process StartPowerShell(
        (string Root, string ScriptPath, string Powershell) prepared)
    {
        var startInfo = new ProcessStartInfo
        {
            FileName = prepared.Powershell,
            Arguments = $"-NoProfile -NonInteractive -ExecutionPolicy Bypass -File \"{prepared.ScriptPath}\"",
            WorkingDirectory = prepared.Root,
            UseShellExecute = false,
            CreateNoWindow = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            StandardOutputEncoding = new UTF8Encoding(false),
            StandardErrorEncoding = new UTF8Encoding(false),
        };

        var process = new Process { StartInfo = startInfo };
        process.Start();
        return process;
    }

    private static (int ExitCode, bool TimedOut, bool Cancelled, string KillReason) WaitForCompletion(
        Process process, ScriptRunContext context, Stopwatch stopwatch, int timeoutMs)
    {
        while (true)
        {
            if (process.WaitForExit(100))
            {
                return (process.ExitCode, false, false, string.Empty);
            }

            if (context.Cancellation.IsCancellationRequested)
            {
                return (-1, false, true, "请求已取消");
            }

            if (stopwatch.ElapsedMilliseconds > timeoutMs)
            {
                return (-1, true, false, $"执行超时 ({timeoutMs}ms)");
            }
        }
    }

    private static void KillProcessTree(Process process)
    {
        try
        {
            process.Kill(entireProcessTree: true);
        }
        catch (Exception exception)
        {
            // 进程可能已退出。
            LogSink.Debug($"忽略异常: {exception.Message}");
        }

        process.WaitForExit(2000);
    }

    private static void CleanupScriptDirectory(string root)
    {
        try
        {
            Directory.Delete(root, recursive: true);
        }
        catch (Exception exception)
        {
            // 临时目录清理失败不影响结果。
            LogSink.Debug($"忽略异常: {exception.Message}");
        }
    }

    /// <summary>
    /// run_script 默认关闭；启用后也只做危险命令黑名单 + 超时 + Job Object。
    /// 这不是安全边界，需要真隔离请用 VM/容器。
    /// </summary>
    private static void EnsureScriptSafe(string code, bool unsafeAllowed)
    {
        if (unsafeAllowed)
        {
            return;
        }

        foreach (string token in UnsafeScriptTokens)
        {
            if (code.Contains(token, StringComparison.OrdinalIgnoreCase))
            {
                throw new ToolException(
                    "E_DISABLED",
                    $"run_script 黑名单拒绝命令: {token}",
                    ToolDetails.ScriptToken(token),
                    retryable: false,
                    hint: "该能力不是沙箱；如确需执行，设置 VSP_ALLOW_UNSAFE_SCRIPT=1 并自行承担风险",
                    stage: "script");
            }
        }
    }

    private static string ReadTask(Task<string> task)
    {
        try
        {
            return task.Wait(2000) ? task.Result : string.Empty;
        }
        catch (Exception exception)
        {
            LogSink.Debug($"忽略异常: {exception.Message}");
            return string.Empty;
        }
    }

    /// <summary>读取 stdout/stderr，超过上限的内容直接丢弃，避免脚本刷屏撑爆内存。</summary>
    private static Task<string> ReadCappedAsync(StreamReader reader, int cap) =>
        Task.Run(() =>
        {
            var builder = new StringBuilder(cap);
            var buffer = new char[4096];
            bool truncated = false;
            int read;

            try
            {
                while ((read = reader.Read(buffer, 0, buffer.Length)) > 0)
                {
                    if (builder.Length < cap)
                    {
                        int take = Math.Min(read, cap - builder.Length);
                        builder.Append(buffer, 0, take);
                        truncated |= take < read;
                    }
                    else
                    {
                        truncated = true;
                    }
                }
            }
            catch (Exception exception)
            {
                // 进程被杀时读取可能中断，保留已读内容。
                LogSink.Debug($"忽略异常: {exception.Message}");
            }

            if (truncated)
            {
                builder.Append("\n...[truncated]");
            }

            return builder.ToString();
        });

    private static string Truncate(string value, int maxLength) =>
        value.Length <= maxLength ? value : value[..maxLength] + "\n...[truncated]";
}

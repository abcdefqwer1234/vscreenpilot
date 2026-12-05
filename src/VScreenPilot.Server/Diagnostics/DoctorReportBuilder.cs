using System.Runtime.InteropServices;
using System.Text.Json;
using System.Text.Json.Nodes;
using VScreenPilot.Infrastructure;
using VScreenPilot.Server.Infrastructure;
using VScreenPilot.Ipc;
using VScreenPilot.Platform.Displays;
using VScreenPilot.Platform.Interop;
using VScreenPilot.Platform.Security;
using VScreenPilot.Interop;
using VScreenPilot.Session;
using VScreenPilot.Platform.Logging;

namespace VScreenPilot.Diagnostics;

/// <summary>驱动相关检查事实。</summary>
internal sealed record DoctorDriverFacts(JsonObject? Status, bool Ok, bool Open);

/// <summary>环境相关检查事实。</summary>
internal sealed record DoctorEnvFacts(
    bool PowerPointFound, string PowerPointDetail, bool ArtifactsWritable, string ArtifactsDetail,
    DisplayInfo? Parsec, bool OcrReady = true, string OcrDetail = "ok");

/// <summary>`--doctor` 的只读诊断输出。字段、checks 与退出码属于冻结契约。</summary>
internal static class DoctorReportBuilder
{
    public static int Run(LogRing log, bool allowScript, string profile)
    {
        var checks = new JsonArray();
        JsonObject result = BuildBase(log, allowScript, profile);
        result["instances"] = BuildInstances();
        JsonObject? process = ProbeProcess();

        if (process is not null)
        {
            result["process"] = process;
        }


        (JsonObject driver, bool driverOk, bool driverOpen) = ProbeDriver();
        result["driver"] = driver;

        DisplayInfo? parsec = BuildEnvironmentSections(result, profile, log);

        bool powerPointFound = ProbePowerPoint(out string powerPointDetail);
        (bool artifactsWritable, string artifactsDetail) = ProbeArtifactsWritable();
        (bool ocrReady, string ocrDetail) = ProbeOcrAssets();

        AddChecks(
            checks,
            new DoctorDriverFacts(driver, driverOk, driverOpen),
            new DoctorEnvFacts(
                powerPointFound, powerPointDetail, artifactsWritable, artifactsDetail,
                parsec, ocrReady, ocrDetail));
        result["checks"] = checks;

        string mode = (Environment.GetEnvironmentVariable("VSP_DISPLAY_MODE") ?? "virtual")
            .Trim().ToLowerInvariant();
        bool physical = mode == "physical";
        bool displayReady = physical || parsec is not null;

        // 驱动、交互桌面、artifact 与 OCR 资产是必须项；Office/虚拟屏只作为可选检查。
        // physical 模式不依赖 VDD，因此 VDD 故障不应让 overall_ready 永久失败。
        bool ok = (!physical ? driverOk && driverOpen : true) &&
                  Environment.UserInteractive && artifactsWritable && ocrReady;
        result["ok"] = ok;
        result["display_mode"] = mode;
        result["display_ready"] = displayReady;
        result["overall_ready"] = ok && displayReady;

        if (result["display"] is JsonObject display)
        {
            display["mode"] = mode;
            display["ready"] = displayReady;
            display["state"] = parsec is not null ? "ready" : physical ? "ready" : "absent";
        }

        if (!ok || !displayReady)
        {
            uint problem = driver["pnp_problem_code"]?.GetValue<uint>() ?? 0;

            result["hint"] = problem == 43
                ? "VDD 设备处于 CM_PROB_FAILED_POST_START(43)；运行 --recover-display 重启设备"
                : !driverOk
                    ? "驱动未就绪；先运行 --doctor 查看设备/接口状态，必要时 --recover-display 或 install-driver.ps1"
                    : !driverOpen
                        ? "驱动状态正常但控制句柄打不开；检查权限或设备占用"
                        : !displayReady
                            ? "当前没有可操作工作区；运行 ensure_display 挂载虚拟屏，或使用 VSP_DISPLAY_MODE=physical"
                            : "有检查项失败；查看 checks[]";
        }

        Console.Out.WriteLine(result.ToJsonString(new JsonSerializerOptions { WriteIndented = true }));
        return result["ok"]?.GetValue<bool>() == true ? 0 : 1;
    }

    private static JsonObject BuildBase(LogRing log, bool allowScript, string profile)
    {
        var result = new JsonObject
        {
            ["ok"] = true,
            ["version"] = BuildInfo.Version,
            ["profile"] = profile,
            ["platform"] = Environment.OSVersion.Platform.ToString(),
            ["os"] = RuntimeInformation.OSDescription,
            ["arch"] = RuntimeInformation.ProcessArchitecture.ToString(),
            ["elevated"] = Elevation.IsProcessElevated(),
            ["interactive"] = Environment.UserInteractive,
            ["run_script_enabled"] = allowScript,
            ["app_allowlist"] = ReadAppAllowlist(),
            ["log_file"] = log.FilePath,
        };

        if (log.DroppedCount > 0)
        {
            result["log_dropped"] = log.DroppedCount;
        }

        var registry = new InstanceRegistry(profile);
        result["registry"] = registry.Read()?.ToJson();

        JsonObject? ctlStatus = ControlClient.TryInvoke(
            profile,
            new JsonObject { ["vsp"] = 1, ["op"] = "status" },
            timeoutMs: 800,
            connectTimeoutMs: 150,
            retries: 1);

        if (ctlStatus?["ok"]?.GetValue<bool>() == true && ctlStatus["result"] is JsonObject status)
        {
            result["daemon"] = status.DeepClone();
        }

        return result;
    }

    private static JsonArray BuildInstances()
    {
        var instances = new JsonArray();
        var seenPids = new HashSet<int>();

        void AddInstance(InstanceRegistry.Entry instance)
        {
            if (seenPids.Add(instance.Pid))
            {
                instances.Add((JsonNode)instance.ToJson());
            }
        }

        foreach (InstanceRegistry.Entry instance in InstanceRegistry.ListAll())
        {
            AddInstance(instance);
        }

        foreach (InstanceRegistry.Entry instance in InstanceRegistry.ListStateEntries())
        {
            AddInstance(instance);
        }

        return instances;
    }

    private static JsonObject? ProbeProcess()
    {
        try
        {
            using var process = System.Diagnostics.Process.GetCurrentProcess();
            return new JsonObject
            {
                ["pid"] = Environment.ProcessId,
                ["working_set_mb"] = Math.Round(process.WorkingSet64 / 1048576.0, 1),
                ["handles"] = process.HandleCount,
            };
        }
        catch (Exception exception)
        {
            // 诊断字段缺失不影响其余结果。
            LogSink.Debug($"忽略异常: {exception.Message}");
            return null;
        }
    }

    private static (JsonObject Driver, bool Ok, bool Open) ProbeDriver()
    {
        VddStatusDetail detail;

        try
        {
            detail = VddDevice.QueryStatusDetail();
        }
        catch (Exception exception)
        {
            detail = new VddStatusDetail(
                VddDeviceStatus.NotInstalled, 0, DevicePresent: false, InterfacePresent: false);
            LogSink.Debug($"QueryStatusDetail 失败: {exception.Message}");
        }

        var driver = new JsonObject
        {
            ["status"] = detail.Status.ToString(),
            ["device_present"] = detail.DevicePresent,
            ["interface_present"] = detail.InterfacePresent,
            ["pnp_problem_code"] = detail.ProblemCode == 0 ? null : detail.ProblemCode,
        };

        try
        {
            using var vdd = new VddDevice();
            if (vdd.TryOpen(out int openError))
            {
                int version = vdd.GetVersion();
                driver["open"] = true;
                driver["version"] = version >= 0
                    ? $"{((version >> 16) & 0xFFFF)}.{version & 0xFFFF}"
                    : null;
                driver["faulted"] = vdd.IsFaulted;
                driver["last_io_ms"] = vdd.LastIoMs;
                driver["last_io_error"] = vdd.LastIoError;
            }
            else
            {
                driver["open"] = false;
                driver["open_error"] = openError;
                driver["open_error_kind"] = detail.InterfacePresent ? "win32" : "interface_absent";
            }
        }
        catch (Exception exception)
        {
            driver["open"] = false;
            driver["open_error"] = exception.Message;
            driver["open_error_kind"] = "hresult";
        }

        bool driverOk = detail.IsOk;
        bool driverOpen = driver["open"]?.GetValue<bool>() == true;
        return (driver, driverOk, driverOpen);
    }

    /// <summary>virtual_display / primary / virtual_screen / state / artifacts 五段；返回本次枚举到的虚拟屏。</summary>
    private static DisplayInfo? BuildEnvironmentSections(JsonObject result, string profile, LogRing log)
    {
        string? ownDevice = new StateStore(log).Load()?.DisplayDevice;
        DisplayInfo? parsec = !string.IsNullOrWhiteSpace(ownDevice)
            ? DisplayTopology.FindParsecDisplayByDevice(ownDevice)
            : string.Equals(profile, "default", StringComparison.Ordinal)
                ? DisplayTopology.FindParsecDisplay()
                : null;

        result["virtual_display"] = parsec is null
            ? new JsonObject { ["enabled"] = false }
            : new JsonObject
            {
                ["enabled"] = true,
                ["device"] = parsec.DeviceName,
                ["x"] = parsec.X,
                ["y"] = parsec.Y,
                ["width"] = parsec.Width,
                ["height"] = parsec.Height,
                ["dpi"] = parsec.Dpi,
            };

        DisplayInfo? primary = DisplayTopology.FindPrimary();
        result["primary"] = primary is null
            ? null
            : new JsonObject
            {
                ["device"] = primary.DeviceName,
                ["x"] = primary.X,
                ["y"] = primary.Y,
                ["width"] = primary.Width,
                ["height"] = primary.Height,
                ["dpi"] = primary.Dpi,
            };

        // virtual_screen 只表示当前虚拟屏；桌面并集放 desktop_bounds。
        result["virtual_screen"] = parsec is null
            ? new JsonObject { ["monitors"] = 0 }
            : new JsonObject
            {
                ["x"] = parsec.X,
                ["y"] = parsec.Y,
                ["width"] = parsec.Width,
                ["height"] = parsec.Height,
                ["monitors"] = 1,
            };

        DisplayTopology.WorkAreaInfo workArea = DisplayTopology.PrimaryWorkArea();
        result["work_area"] = new JsonObject
        {
            ["x"] = workArea.X,
            ["y"] = workArea.Y,
            ["width"] = workArea.Width,
            ["height"] = workArea.Height,
            ["dpi"] = workArea.Dpi,
            ["device"] = workArea.Device,
        };

        (int x, int y, int width, int height) = DisplayTopology.VirtualScreenBounds();
        result["desktop_bounds"] = new JsonObject
        {
            ["x"] = x,
            ["y"] = y,
            ["width"] = width,
            ["height"] = height,
            ["monitors"] = NativeMethods.GetSystemMetrics(80),
        };
        result["supported_modes"] = new JsonArray(
            DisplayTopology.EnumerateModes(parsec?.DeviceName)
                .Select(mode => (JsonNode?)JsonValue.Create(mode))
                .ToArray());

        uint? lastWudfEventId = WudfEventProbe.TryGetLastEventId(out uint wudfEventId)
            ? wudfEventId
            : null;

        result["display"] = new JsonObject
        {
            ["device"] = parsec?.DeviceName,
            ["device_present"] = null,
            ["interface_present"] = null,
            ["device_status"] = null,
            ["pnp_problem_code"] = null,
            ["control_open"] = null,
            ["open_error_kind"] = null,
            ["last_wudf_event_id"] = lastWudfEventId,
            ["last_geometry"] = parsec is null
                ? null
                : new JsonObject
                {
                    ["x"] = parsec.X,
                    ["y"] = parsec.Y,
                    ["width"] = parsec.Width,
                    ["height"] = parsec.Height,
                },
            ["last_io_ms"] = null,
            ["last_io_error"] = null,
            ["recovery_attempts"] = 0,
            ["recovery_stage"] = null,
            ["last_recovery_result"] = null,
            ["last_recovery_error"] = null,
        };

        // display 段与 driver 段共享同一份 PnP 事实。
        if (result["driver"] is JsonObject driver)
        {
            var display = (JsonObject)result["display"]!;
            display["device_present"] = driver["device_present"]?.DeepClone();
            display["interface_present"] = driver["interface_present"]?.DeepClone();
            display["device_status"] = driver["status"]?.DeepClone();
            display["pnp_problem_code"] = driver["pnp_problem_code"]?.DeepClone();
            display["control_open"] = driver["open"]?.DeepClone();
            display["open_error_kind"] = driver["open_error_kind"]?.DeepClone();
            display["last_io_ms"] = driver["last_io_ms"]?.DeepClone();
            display["last_io_error"] = driver["last_io_error"]?.DeepClone();
        }

        StateStore stateStore = new(log);
        result["state_file"] = stateStore.FilePath;
        result["state"] = stateStore.Describe();
        result["artifacts"] = ArtifactSummary.Describe(profile);
        return parsec;
    }

    private static bool ProbePowerPoint(out string detail)
    {
        string powerPointPath = Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles),
            "Microsoft Office", "root", "Office16", "POWERPNT.EXE");
        bool found = File.Exists(powerPointPath);
        detail = found ? powerPointPath : "not found (Office 未安装或路径不同)";
        return found;
    }

    private static (bool Writable, string Detail) ProbeArtifactsWritable()
    {
        try
        {
            string probeDirectory = Path.Combine(
                Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
                "VScreenPilot", "artifacts", "doctor");
            Directory.CreateDirectory(probeDirectory);
            string probeFile = Path.Combine(probeDirectory, $"probe-{Guid.NewGuid():N}.tmp");
            File.WriteAllText(probeFile, "ok");
            File.Delete(probeFile);
            return (true, probeDirectory);
        }
        catch (Exception exception)
        {
            return (false, exception.Message);
        }
    }

    /// <summary>安装包/portable 必须自带 PaddleOCR 原生库与模型；只检查资产，不加载引擎。</summary>
    private static (bool Ok, string Detail) ProbeOcrAssets()
    {
        string baseDir = AppContext.BaseDirectory;
        string[] required =
        {
            Path.Combine(baseDir, "PaddleOCR.dll"),
            Path.Combine(baseDir, "paddle_inference.dll"),
            Path.Combine(baseDir, "inference", "ppocr_keys.txt"),
        };
        var missing = required
            .Where(path => !File.Exists(path))
            .Select(path => Path.GetRelativePath(baseDir, path))
            .ToList();

        return missing.Count == 0
            ? (true, "PaddleOCR.dll + inference present")
            : (false, $"missing: {string.Join(", ", missing)}");
    }

    private static void AddChecks(
        JsonArray checks, DoctorDriverFacts driver, DoctorEnvFacts env)
    {
        AddCheck(checks, "driver.status", driver.Ok, driver.Status?["status"]?.GetValue<string>());
        AddCheck(
            checks,
            "driver.open",
            driver.Open,
            driver.Open
                ? driver.Status?["version"]?.GetValue<string>()
                : driver.Status?["open_error"]?.ToString());
        AddCheck(
            checks,
            "display.device",
            driver.Ok,
            driver.Status?["status"]?.GetValue<string>());
        AddCheck(
            checks,
            "display.control_open",
            driver.Open,
            driver.Status?["open_error_kind"]?.GetValue<string>()
                ?? driver.Status?["version"]?.GetValue<string>());
        AddCheck(
            checks,
            "session.interactive",
            Environment.UserInteractive,
            Environment.UserInteractive ? "ok" : "non-interactive session");
        AddCheck(checks, "office.powerpoint", env.PowerPointFound, env.PowerPointDetail);
        AddCheck(checks, "artifacts.writable", env.ArtifactsWritable, env.ArtifactsDetail);
        AddCheck(checks, "ocr.paddle", env.OcrReady, env.OcrDetail);
        AddCheck(
            checks,
            "display.mounted",
            env.Parsec is not null,
            env.Parsec is null
                ? "not mounted"
                : $"{(int)env.Parsec.X},{(int)env.Parsec.Y} {env.Parsec.Width}x{env.Parsec.Height}");
        AddCheck(
            checks,
            "virtual_display",
            env.Parsec is not null,
            env.Parsec is null
                ? "not mounted"
                : $"{(int)env.Parsec.X},{(int)env.Parsec.Y} {env.Parsec.Width}x{env.Parsec.Height}");
    }

    private static void AddCheck(JsonArray checks, string id, bool ok, string? detail) =>
        checks.Add((JsonNode)new JsonObject
        {
            ["id"] = id,
            ["ok"] = ok,
            ["detail"] = detail,
        });

    private static JsonArray ReadAppAllowlist()
    {
        var array = new JsonArray();
        string? raw = Environment.GetEnvironmentVariable("VSP_APP_ALLOWLIST");

        if (string.IsNullOrWhiteSpace(raw))
        {
            return array;
        }

        foreach (string part in raw.Split(
                     ';', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
        {
            array.Add(part);
        }

        return array;
    }
}

using System.Text.Json.Nodes;
using VScreenPilot.Platform.Displays;
using VScreenPilot.Infrastructure;
using VScreenPilot.Server.Infrastructure;
using VScreenPilot.Interop;
using VScreenPilot.Diagnostics;
using VScreenPilot.Platform.Logging;
using VScreenPilot.Session;

namespace VScreenPilot.Cli;

/// <summary>
/// 无 daemon 时的只读环境查询：不构造 SessionManager，因此不会触发
/// RecoverFromPreviousCrash、不会挂屏，也不会清 state。
/// </summary>
internal static class CliEnvironment
{
    public static JsonObject ReadOnly(bool ensure = false)
    {
        using var log = new LogRing();
        var state = new StateStore(log);
        string profile = Profile.Resolve();

        var result = new JsonObject
        {
            ["ok"] = true,
            ["version"] = BuildInfo.Version,
            ["ensure_ignored"] = ensure,

            ["profile"] = profile,
            ["mutex"] = $@"Global\{Profile.MutexName(profile)}",
            ["cwd"] = Environment.CurrentDirectory,
            ["log_file"] = log.FilePath,
            ["state_file"] = state.FilePath,
            ["state"] = state.Describe(),
            ["artifacts"] = ArtifactSummary.Describe(profile),
        };

        if (ensure)
        {
            result["warning"] = "无 daemon 的本地只读查询不会挂载虚拟屏；请在 MCP 中调用 get_environment{ensure:true}";
        }

        result["driver"] = BuildDriver();
        DisplayInfo? parsec = FindParsecDisplay(state.Load()?.DisplayDevice, profile);
        result["virtual_display"] = BuildVirtualDisplay(parsec);
        result["virtual_screen"] = BuildVirtualScreen(parsec);
        result["primary"] = BuildPrimary();
        result["work_area"] = BuildWorkArea();
        result["desktop_bounds"] = BuildDesktopBounds();
        result["display_mode"] = (Environment.GetEnvironmentVariable("VSP_DISPLAY_MODE") ?? "virtual")
            .Trim().ToLowerInvariant();

        return result;
    }

    private static JsonObject BuildDriver()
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

        return driver;
    }

    private static JsonObject BuildVirtualDisplay(DisplayInfo? parsec)
    {
        if (parsec is null)
        {
            return new JsonObject { ["enabled"] = false };
        }

        return new JsonObject
        {
            ["enabled"] = true,
            ["device"] = parsec.DeviceName,
            ["x"] = parsec.X,
            ["y"] = parsec.Y,
            ["width"] = parsec.Width,
            ["height"] = parsec.Height,
            ["dpi"] = parsec.Dpi,
        };
    }

    private static DisplayInfo? FindParsecDisplay(string? ownDevice, string profile)
    {
        if (!string.IsNullOrWhiteSpace(ownDevice))
        {
            return DisplayTopology.FindParsecDisplayByDevice(ownDevice);
        }

        return string.Equals(profile, "default", StringComparison.Ordinal)
            ? DisplayTopology.FindParsecDisplay()
            : null;
    }

    private static JsonObject? BuildPrimary()
    {
        DisplayInfo? primary = DisplayTopology.FindPrimary();

        if (primary is null)
        {
            return null;
        }

        return new JsonObject
        {
            ["device"] = primary.DeviceName,
            ["x"] = primary.X,
            ["y"] = primary.Y,
            ["width"] = primary.Width,
            ["height"] = primary.Height,
            ["dpi"] = primary.Dpi,
        };
    }

    private static JsonObject BuildVirtualScreen(DisplayInfo? parsec)
    {
        // virtual_screen 只表示当前虚拟屏；没有虚拟屏时不要回落到主屏。
        return parsec is null
            ? new JsonObject { ["monitors"] = 0 }
            : new JsonObject
            {
                ["x"] = parsec.X,
                ["y"] = parsec.Y,
                ["width"] = parsec.Width,
                ["height"] = parsec.Height,
                ["monitors"] = 1,
            };
    }

    private static JsonObject BuildWorkArea()
    {
        DisplayTopology.WorkAreaInfo area = DisplayTopology.PrimaryWorkArea();
        return new JsonObject
        {
            ["x"] = area.X,
            ["y"] = area.Y,
            ["width"] = area.Width,
            ["height"] = area.Height,
            ["dpi"] = area.Dpi,
            ["device"] = area.Device,
        };
    }

    private static JsonObject BuildDesktopBounds()
    {
        (int x, int y, int width, int height) = DisplayTopology.VirtualScreenBounds();

        return new JsonObject
        {
            ["x"] = x,
            ["y"] = y,
            ["width"] = width,
            ["height"] = height,
            ["monitors"] = NativeMethods.GetSystemMetrics(80),
        };
    }
}

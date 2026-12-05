using System.Text.Json;
using System.Text.Json.Nodes;
using VScreenPilot.Errors;
using VScreenPilot.Diagnostics;
using VScreenPilot.Ipc;
using VScreenPilot.Mcp;
using VScreenPilot.Options;
using VScreenPilot.Platform.Displays;
using VScreenPilot.Platform.Interop;
using VScreenPilot.Server.Infrastructure;
using VScreenPilot.Session;
using VScreenPilot.Tools;
using Xunit;

namespace VScreenPilot.Tests;

/// <summary>CCW 实测修复的回归用例：问题码、错误契约、physical 模式、broker 降级。</summary>
public sealed class CcwFixTests
{
    [Fact]
    public void PnpProblemCodesMatchWindows()
    {
        Assert.Equal(43u, Win32.CmProbFailedPostStart);
        Assert.Equal(10u, Win32.CmProbFailedStart);
        Assert.NotEqual(Win32.CmProbFailedPostStart, Win32.CmProbFailedStart);
    }

    [Fact]
    public void NewErrorCodesExistAndAutoRetryIsSeparateFromRetryable()
    {
        foreach (string code in new[]
                 {
                     "E_DISPLAY_LOST", "E_VDD_DEVICE", "E_VDD_IO", "E_VDD_NOT_MOUNTED",
                     "E_VDD_OPEN", "E_VDD_RECOVERY_REQUIRED", "E_DAEMON_STOP_TIMEOUT",
                     "E_NO_WINDOW",
                 })
        {
            Assert.True(ErrorCatalog.All.ContainsKey(code), code);
        }

        Assert.True(ErrorCatalog.Get("E_VDD_DEVICE").Retryable == false);
        Assert.True(ErrorCatalog.Get("E_VDD_IO").AutoRetry);
        Assert.True(ErrorCatalog.Get("E_DAEMON_STARTING").AutoRetry);
        Assert.False(ErrorCatalog.Get("E_DAEMON_STOP_TIMEOUT").AutoRetry);
        Assert.False(ErrorCatalog.Get("E_NO_WINDOW").AutoRetry);
    }

    [Fact]
    public void VddFaultIsTimeBasedAndClearsOnSuccess()
    {
        using var device = new VddDevice();
        Assert.False(device.NeedsReopen);

        device.NoteIoFailure(250, 258, timedOut: true, reason: "ioctl_timeout");
        Assert.True(device.IsFaulted);
        Assert.True(device.NeedsReopen);
        Assert.Equal(250, device.LastIoMs);

        device.NoteIoSuccess(1);
        Assert.False(device.IsFaulted);
        Assert.False(device.NeedsReopen);
        Assert.Equal(0, device.LastIoError);
    }

    [Fact]
    public void DisplayModeEnvironmentIsClampedToKnownValues()
    {
        string? original = Environment.GetEnvironmentVariable("VSP_DISPLAY_MODE");

        try
        {
            Environment.SetEnvironmentVariable("VSP_DISPLAY_MODE", "PHYSICAL");
            Assert.Equal("physical", VspOptions.FromEnvironment().DisplayMode);

            Environment.SetEnvironmentVariable("VSP_DISPLAY_MODE", "nonsense");
            Assert.Equal("virtual", VspOptions.FromEnvironment().DisplayMode);

            Environment.SetEnvironmentVariable("VSP_DISPLAY_MODE", "auto");
            Environment.SetEnvironmentVariable("VSP_ALLOW_PHYSICAL_FALLBACK", "1");
            VspOptions options = VspOptions.FromEnvironment();
            Assert.Equal("auto", options.DisplayMode);
            Assert.True(options.AllowPhysicalFallback);
        }
        finally
        {
            Environment.SetEnvironmentVariable("VSP_DISPLAY_MODE", original);
            Environment.SetEnvironmentVariable("VSP_ALLOW_PHYSICAL_FALLBACK", null);
        }
    }

    [Fact]
    public void PrimaryWorkAreaIsPositive()
    {
        DisplayTopology.WorkAreaInfo area = DisplayTopology.PrimaryWorkArea();
        Assert.True(area.Width > 0);
        Assert.True(area.Height > 0);
    }

    [Fact]
    public void TargetAccessPolicyAllowsSameIntegrity()
    {
        Assert.False(TargetAccessPolicy.IsHigherIntegrity(Environment.ProcessId));
        TargetAccessPolicy.RequireAccessible(
            Environment.ProcessId, IntPtr.Zero, "test", "uia");
    }

    [Fact]
    public void BrokerUnavailableReturnsDaemonDownWithViaBroker()
    {
        string? originalPipe = Environment.GetEnvironmentVariable("VSP_BROKER_PIPE");
        string? originalServer = Environment.GetEnvironmentVariable("VSP_BROKER_SERVER");

        try
        {
            Environment.SetEnvironmentVariable("VSP_BROKER_SERVER", null);
            Environment.SetEnvironmentVariable(
                "VSP_BROKER_PIPE", $"VScreenPilot-test-missing-{Guid.NewGuid():N}");

            Func<JsonElement, ToolResponse> handler = BrokerRouter.Wrap(
                "snapshot", _ => throw new InvalidOperationException("should not run locally"));
            using JsonDocument document = JsonDocument.Parse("{}");
            ToolResponse response = handler(document.RootElement);
            JsonObject payload = JsonNode.Parse(
                response.StructuredContent!.ToJsonString())!.AsObject();

            Assert.True(response.IsError);
            Assert.Equal("E_DAEMON_DOWN", payload["code"]!.GetValue<string>());
            Assert.True(payload["details"]!["via_broker"]!.GetValue<bool>());
            Assert.Equal("broker_lost", payload["details"]!["reason"]!.GetValue<string>());
            Assert.True(payload["auto_retry"]!.GetValue<bool>());
        }
        finally
        {
            Environment.SetEnvironmentVariable("VSP_BROKER_PIPE", originalPipe);
            Environment.SetEnvironmentVariable("VSP_BROKER_SERVER", originalServer);
        }
    }

    [Fact]
    public void StaleStoppingRegistryIsCleanedUp()
    {
        string profile = $"test-stopping-{Guid.NewGuid():N}";
        var registry = new InstanceRegistry(profile);

        try
        {
            InstanceRegistry.Entry entry = InstanceRegistry.Create(profile, ready: false);
            entry.Pid = 999_999; // 不存在
            entry.Stopping = true;
            entry.StoppingSince = DateTimeOffset.UtcNow.AddMinutes(-10).ToString("O");
            registry.Write(entry);

            Assert.NotNull(registry.ReadRaw());
            InstanceRegistry.CleanupStaleStopping(profile, TimeSpan.FromSeconds(1));
            Assert.Null(registry.ReadRaw());
        }
        finally
        {
            registry.Delete();
        }
    }

    [Fact]
    public void EnsureDisplayIsPublishedAsAWriteTool()
    {
        ToolRegistry catalog = ToolHandlerMap.Build(null!, null, null);
        Assert.True(catalog.TryGet("ensure_display", out ToolDescriptor? descriptor));
        Assert.False(descriptor!.ReadOnly);
        Assert.True(catalog.TryGet("get_environment", out ToolDescriptor? environment));
        Assert.True(environment!.ReadOnly);
    }

    [Fact]
    public void BrokerEnvironmentQueryIsQuietWhenBrokerIsNotConfigured()
    {
        string? original = Environment.GetEnvironmentVariable("VSP_BROKER_PIPE");

        try
        {
            Environment.SetEnvironmentVariable("VSP_BROKER_PIPE", null);
            Assert.False(BrokerRouter.TryQueryEnvironment(out JsonObject? environment));
            Assert.Null(environment);
        }
        finally
        {
            Environment.SetEnvironmentVariable("VSP_BROKER_PIPE", original);
        }
    }

    [Fact]
    public void WudfEventProbeNeverThrows()
    {
        _ = WudfEventProbe.TryGetLastEventId(out _);
    }
}

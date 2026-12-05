using System.Text.Json.Nodes;
using VScreenPilot.Mcp;
using VScreenPilot.Tools;
using Xunit;

namespace VScreenPilot.Tests.Contract;

/// <summary>
/// 显式参数契约：新增/修改参数必须在这里写明由哪个 handler 消费，
/// 并确认输出 schema 同步出现对应字段。
/// </summary>
public sealed class ToolParameterContractTests
{
    private static Dictionary<string, ToolDescriptor> Catalog() =>
        ToolHandlerMap.Build(null!, null, null).All.ToDictionary(item => item.Name);

    private static JsonObject Properties(JsonNode schema) =>
        schema["properties"]?.AsObject()
        ?? throw new InvalidOperationException("schema 缺少 properties");

    private static void AssertHas(ToolDescriptor tool, params string[] names)
    {
        JsonObject properties = Properties(tool.InputSchema);

        foreach (string name in names)
        {
            Assert.True(
                properties.ContainsKey(name),
                $"{tool.Name}.inputSchema 缺少 {name}");
        }
    }

    private static void AssertOutputHas(ToolDescriptor tool, params string[] names)
    {
        JsonObject properties = Properties(tool.OutputSchema);

        foreach (string name in names)
        {
            Assert.True(
                properties.ContainsKey(name),
                $"{tool.Name}.outputSchema 缺少 {name}");
        }
    }

    [Fact]
    public void ClickRefExposesHitVerificationParameters()
    {
        ToolDescriptor tool = Catalog()["click_ref"];

        AssertHas(tool, "at", "select_only", "max_attempts");
        AssertOutputHas(tool, "attempts", "hit_match", "hit_source", "suspect_noop");
    }

    [Fact]
    public void ClickExposesCoordinateDiagnostics()
    {
        ToolDescriptor tool = Catalog()["click"];

        AssertOutputHas(tool, "hit_element", "hit_source", "hit_match", "bounds_source", "dpi_scale");
    }

    [Fact]
    public void FindElementExposesFreshnessAndValueFields()
    {
        ToolDescriptor tool = Catalog()["find_element"];

        AssertHas(tool, "backend", "freshness", "refresh", "quiet_ms", "include_values");
        AssertOutputHas(
            tool, "source", "readable", "stable", "warnings", "snapshot_generation");
    }

    [Fact]
    public void EnsureOnDisplayExposesModeAndGuardTtl()
    {
        ToolDescriptor tool = Catalog()["ensure_on_display"];

        AssertHas(tool, "mode", "guard_ttl_ms", "guard");
        AssertOutputHas(tool, "mode", "guard_ttl_ms", "guard");
    }

    [Fact]
    public void LaunchOrPlaceAppExposesOwnershipAndClosePolicy()
    {
        ToolDescriptor tool = Catalog()["launch_or_place_app"];

        AssertHas(
            tool,
            "ownership", "close_policy", "close_on_release",
            "takeover", "attach_only", "position_guard_ttl_ms");
    }

    [Fact]
    public void ReleaseEnvironmentExposesClosePolicyOverride()
    {
        ToolDescriptor tool = Catalog()["release_environment"];

        AssertHas(tool, "close_policy");
    }

    [Fact]
    public void SnapshotExposesRootAndDisplayFields()
    {
        ToolDescriptor tool = Catalog()["snapshot"];

        AssertOutputHas(tool, "root_ref", "root_reason", "semantic_only", "on_display");
    }

    [Fact]
    public void EnvironmentExposesWindowListAndPolicyFields()
    {
        ToolDescriptor tool = Catalog()["get_environment"];
        JsonObject apps = Properties(tool.OutputSchema)["apps"]!.AsObject();
        JsonObject item = apps["items"]!.AsObject()["properties"]!.AsObject();

        Assert.True(item.ContainsKey("windows"));
        Assert.True(item.ContainsKey("ownership"));
        Assert.True(item.ContainsKey("close_policy"));
        Assert.True(item.ContainsKey("owner_alive"));
        Assert.True(item.ContainsKey("on_display"));
    }

    [Fact]
    public void ReadTableSupportsLabelValueModeAndTableViewShape()
    {
        ToolDescriptor tool = Catalog()["read_table"];
        string mode = Properties(tool.InputSchema)["mode"]!
            .AsObject()["enum"]!.ToJsonString();

        Assert.Contains("label_value", mode);
        AssertOutputHas(tool, "control_type", "columns", "rows");
    }

    [Fact]
    public void WaitForExposesNewConditionTypes()
    {
        ToolDescriptor tool = Catalog()["wait_for"];
        string condition = Properties(tool.InputSchema)["condition"]!.ToJsonString();

        Assert.Contains("ui_idle", condition);
        Assert.Contains("element_stable", condition);
        Assert.Contains("element_value", condition);
        Assert.Contains("\"ref\"", condition);
        Assert.Contains("\"hwnd\"", condition);
    }
}

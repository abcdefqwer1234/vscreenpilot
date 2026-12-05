using System.Text.Json;
using VScreenPilot.Ipc;
using VScreenPilot.Server.Infrastructure;
using VScreenPilot.Services;
using VScreenPilot.Tools;

namespace VScreenPilot.Mcp;

/// <summary>40 个工具名 → handler 的唯一装配点；与连接生命周期解耦，便于契约测试。</summary>
internal static class ToolHandlerMap
{
    public static ToolRegistry Build(
        ToolServices? services, LogRing? log, ClientInfo? client,
        IExecutionControl? control = null)
    {
        EnvironmentTools environment = new(services?.Environment!, client);
        SnapshotTools snapshot = new(services?.Snapshot!, services?.Artifacts!);
        ElementTools elements = new(services?.Elements!);
        ClipboardTools clipboard = new(services?.Elements!);
        SystemTools system = new(services?.ScreenText!, services?.Script!);
        InputTools input = new(services?.Input!);
        VisualTools visual = new(services?.Visual!, services?.Wait!);
        var handlers = new Dictionary<string, Func<JsonElement, ToolResponse>>(StringComparer.Ordinal)
        {
            ["get_environment"] = environment.GetEnvironment,
            ["ensure_display"] = environment.EnsureDisplay,
            ["list_windows"] = environment.ListWindows,
            ["get_processes"] = environment.GetProcesses,
            ["set_display"] = environment.SetDisplay,
            ["launch_or_place_app"] = new AppTools(services?.App!).LaunchOrPlace,
            ["snapshot"] = snapshot.Snapshot,
            ["capture_screen"] = snapshot.CaptureScreen,
            ["find_element"] = elements.FindElement,
            ["read_table"] = elements.ReadTable,
            ["read_property_grid"] = elements.ReadPropertyGrid,
            ["read_element"] = elements.ReadElement,
            ["refresh_element"] = elements.RefreshElement,
            ["read_clipboard"] = clipboard.ReadClipboard,
            ["write_clipboard"] = clipboard.WriteClipboard,
            ["copy_text"] = clipboard.CopyText,
            ["wait_for_clipboard_change"] = clipboard.WaitForClipboardChange,
            ["get_ui_tree"] = elements.GetUiTree,
            ["invoke_element"] = elements.InvokeElement,
            ["set_element_value"] = elements.SetElementValue,
            ["get_element_text"] = elements.GetElementText,
            ["select_element"] = elements.SelectElement,
            ["expand_element"] = elements.ExpandElement,
            ["ensure_on_display"] = elements.EnsureOnDisplay,
            ["select_tab"] = elements.SelectTab,
            ["close_tab"] = elements.CloseTab,
            ["read_screen_text"] = system.ReadScreenText,
            ["click"] = input.Click,
            ["click_ref"] = input.ClickRef,
            ["gesture"] = input.Gesture,
            ["click_text"] = input.ClickText,
            ["type_text"] = input.TypeText,
            ["press_keys"] = input.PressKeys,
            ["lease_input"] = input.LeaseInput,
            ["wait_for"] = visual.WaitFor,
            ["assert_region"] = visual.AssertRegion,
            ["match_visual"] = visual.MatchVisual,
            ["release_environment"] = environment.ReleaseEnvironment,
            ["get_log"] = new LogTool(log!, () => client?.Id ?? "c0").GetLog,
            ["run_script"] = system.RunScript,
        };

        var actionTools = new ActionTools(handlers, services?.Input, services?.Elements, control);
        handlers["run_actions"] = actionTools.RunActions;

        // 显式配置 VSP_BROKER_PIPE 时，白名单工具转发到高完整性 broker。
        var routed = new Dictionary<string, Func<JsonElement, ToolResponse>>(StringComparer.Ordinal);

        foreach ((string name, Func<JsonElement, ToolResponse> handler) in handlers)
        {
            routed[name] = BrokerRouter.Wrap(name, handler);
        }

        ToolRegistry registry = ToolCatalog.Build(routed);
        actionTools.BindRegistry(registry);
        return registry;
    }
}

using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using ModelContextProtocol;
using ModelContextProtocol.Protocol;
using ModelContextProtocol.Server;
using VScreenPilot.Infrastructure;
using VScreenPilot.Ipc;
using VScreenPilot.Platform.Logging;
using VScreenPilot.Server.Infrastructure;
using VScreenPilot.Tools;

namespace VScreenPilot.Mcp;

/// <summary>
/// 每个 MCP 客户端进程的前端：持有 stdio、tools/list 与 MCP 生命周期；
/// daemon 只通过 ToolRpc 执行工具，因此 daemon 崩溃不会让客户端工具列表消失。
/// </summary>
internal sealed class McpFrontend : IAsyncDisposable
{
    private readonly LogRing _log;
    private readonly DaemonSupervisor _supervisor;
    private readonly ToolRpcFrontendPipeline _pipeline;

    internal McpFrontend(string profile, LogRing log, bool allowScript, bool readOnly)
    {
        _log = log;
        ToolRegistry schemas = ToolCatalog.LoadSchemas();
        _supervisor = new DaemonSupervisor(profile, log, allowScript, readOnly);
        _pipeline = new ToolRpcFrontendPipeline(schemas, _supervisor, readOnly);
    }

    public async Task<int> RunAsync(
        Stream? input, Stream? output, CancellationToken cancellationToken = default)
    {
        var builder = Host.CreateApplicationBuilder();
        builder.Logging.ClearProviders();

        IMcpServerBuilder mcp = builder.Services
            .AddMcpServer(options =>
            {
                options.ServerInfo = new Implementation
                {
                    Name = "vscreenpilot",
                    Version = BuildInfo.Version,
                };
                options.ServerInstructions = Instructions;
                options.Capabilities = new ServerCapabilities
                {
                    Tools = new ToolsCapability { ListChanged = false },
                    Resources = new ResourcesCapability { ListChanged = false, Subscribe = false },
                };
            });

        if (input is null || output is null)
        {
            mcp.WithStdioServerTransport();
        }
        else
        {
            mcp.WithStreamServerTransport(input, output);
        }

        var resources = new FrontendResourceProxy(_supervisor, _log);
        mcp.WithListToolsHandler(_pipeline.HandleListToolsAsync)
            .WithListResourcesHandler(resources.ListAsync)
            .WithReadResourceHandler(resources.ReadAsync)
            .WithCallToolHandler(_pipeline.HandleCallToolAsync);

        try
        {
            await builder.Build().RunAsync(cancellationToken).ConfigureAwait(false);
            return 0;
        }
        finally
        {
            _supervisor.NotifyHostExit();
            _log.Info("MCP 前端退出");
        }
    }

    public async ValueTask DisposeAsync()
    {
        await _supervisor.DisposeAsync().ConfigureAwait(false);
    }

    internal const string Instructions =
        "Virtual-display automation for Windows apps. The server mounts a virtual display on demand " +
        "(default 1280x720; override at startup with VSP_DISPLAY_WIDTH/HEIGHT/REFRESH, or at runtime with " +
        "`set_display`) and only operates windows it has tracked. Start with `snapshot` (semantic tree + " +
        "dialogs + optional screenshot); it returns a snapshot_id and refs. Prefer semantic actions " +
        "(click_ref/invoke_element/set_element_value) over pixel coordinates. Coordinates must stay inside " +
        "the virtual display. Chromium/WebView2 apps ignore window messages; for click/click_ref/click_text " +
        "pass `channel=input` or `fallback_input=true`, and for gesture pass `mode=input`. `auto` never " +
        "moves the real cursor unless fallback_input or VSP_INPUT_AUTOFALLBACK=1 enables it. If a dialog is " +
        "not reachable, use `list_windows` then `launch_or_place_app(hwnd=...)`; use `get_processes` and " +
        "`wait_for(type=process)` for long-running installers/builds instead of polling from the shell. Run " +
        "`release_environment` when finished; the display is kept by default. This is a shared desktop " +
        "session, not a security sandbox; use a VM for untrusted work. run_script is disabled unless the " +
        "server was started with --allow-script.";
}

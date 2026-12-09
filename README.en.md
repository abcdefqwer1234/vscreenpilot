# VScreenPilot

Run Windows desktop apps on a **throwaway virtual display** so an AI agent can screenshot, click,
type, locate elements and verify results — without stealing your cursor or covering your desktop.

- One MCP server, 41 tools (including `snapshot`, `click_ref`, `select_tab`, `read_table`,
  `lease_input`, `run_actions`, `list_windows`, `get_processes`, `set_display`, `read_screen_text`, `click_text`).
- Stable session: frontend MCP + daemon ToolRpc. `tools/list` survives daemon crashes; unavailable daemon returns `E_DAEMON_DOWN` immediately.
- Deep inspection: property grids, clipboard primitives, `read_element`, and PaddleOCR `mode=verbatim` with per-line confidence.
- UIA first, MSAA for legacy Office dialogs, Windows OCR for canvas-style apps.
- Virtual display, focus/cursor guards, write scheduler, snapshot-scoped refs, unified error catalog.
- Multi-client shared instance: each MCP client process runs a `McpFrontend`; on the first tool call it connects to or spawns the shared daemon. Later processes join the same daemon as frontend clients (the `--legacy-mcp` path still uses a thin proxy).
- CLI companion: `VScreenPilot.exe --cli env|snapshot|screen|status|stop`.

> Current version 0.6.1. This is a **0.x technical preview**: tool names and parameters are
> frozen by contract, but 0.x may still contain breaking changes. For as-built details see
> [技术文档.md](技术文档.md); the documentation index is [docs/README.md](docs/README.md).

## Requirements

- Windows 10/11 x64, interactive desktop session.
- [Parsec VDD](https://github.com/parsec-cloud/parsec-vdd) installed once:
  `winget install --id Parsec.ParsecVDD -e`
- Runtime does **not** require administrator rights.
- .NET 10 SDK only when building from source.

## Install

**Installer (recommended).** Download `VScreenPilot-Setup-0.6.1.exe` from Releases and run it.
It installs per-user to `%LOCALAPPDATA%\Programs\VScreenPilot` (no administrator prompt) and can add
that folder to the current user `PATH`. Silent install:
`VScreenPilot-Setup-0.6.1.exe /VERYSILENT /SUPPRESSMSGBOXES /NORESTART /SP-`.
The installer is not code-signed yet; verify the SHA256 from the release before running.

**Portable.** Download `VScreenPilot-win-x64-v0.6.1.zip`, extract it to a stable folder and run
`VScreenPilot.exe`. Symbols ship separately as `VScreenPilot-symbols-v0.6.1.zip`.

From source:

```powershell
.\scripts\release.ps1 -Version 0.6.1   # portable zip + installer + symbols
```

## MCP client configuration

```json
{
  "mcp": {
    "servers": {
      "vscreenpilot": {
        "type": "local",
        "command": ["C:\\Users\\<you>\\AppData\\Local\\Programs\\VScreenPilot\\VScreenPilot.exe"],
        "codemode": false,
        "timeout": { "startup": 120000, "catalog": 60000, "execution": 600000 }
      }
    }
  }
}
```

`run_script` is disabled by default; enable it with `--allow-script` only if you trust the model output.

## Documentation

- [Technical manual](技术文档.md) (single as-built source: architecture, 41 tools, acceptance, design rationale)
- [Documentation index](docs/README.md)
- [Error catalog](docs/errors.md)
- [Release guide](docs/发布手册.md)
- [Known failure modes and mitigations](docs/故障模式与对策.md)

## Limits

- Windows 10/11 x64 only; one interactive user session.
- Newly started dedicated debug instances are `ephemeral` and close on release/disconnect/daemon exit; attached/reused user windows, `managed`, `detached`, and `attach_only` only restore placement.
- Normal client disconnect keeps the display for `VSP_DAEMON_IDLE_MS` (default 300s); MCP host exit uses `VSP_HOST_EXIT_GRACE_MS` (default 5s).
- The driver install triggers one UAC prompt; mounting/removing the display does not.
- Chromium/Electron/WebView2 may ignore window messages; for click/click_ref/click_text use `channel=input` or `fallback_input=true`, and for gesture use `mode=input`.
- Elevated windows cannot be automated from a medium-integrity process (UIPI).
- Canvas apps (PowerPoint, games) expose little UIA text; use OCR/visual tools.
- Screenshots are written to `%LOCALAPPDATA%\VScreenPilot\artifacts\<profile>\<client_id>\<timestamp>-<pid>\` and kept for 7 days
  by default (`VSP_ARTIFACT_RETENTION_DAYS`, `0` disables cleanup).

## Security

VScreenPilot is **not a sandbox** and runs with your user token. `VSP_DISPLAY_MODE=virtual` operates on the virtual display; `physical` mode intentionally operates on the main-screen `work_area` (`isolation=none`). See [SECURITY.md](SECURITY.md).

## License

MIT. Third-party components and driver notices: [THIRD-PARTY-NOTICES.md](THIRD-PARTY-NOTICES.md).


"""Shared helpers for tools/TestTool/verification.

These scripts are manual hardware/integration checks; they are not part of CI.
They start a real daemon, may move the mouse, and may change display scaling.
"""

from __future__ import annotations

import ctypes
import json
import os
import subprocess
import sys
import time
from pathlib import Path

REPO = Path(__file__).resolve().parents[3]
AUDIT = REPO / "tools" / "audit"

if str(AUDIT) not in sys.path:
    sys.path.insert(0, str(AUDIT))

from vsp_client import McpClient  # noqa: E402

DEFAULT_VSP = (
    REPO
    / "src/VScreenPilot.Server/bin/Debug/net10.0-windows10.0.19041.0/win-x64/VScreenPilot.exe"
)
UITARGET_CANDIDATES = (
    REPO / "artifacts/uitarget/UiTarget.exe",
    REPO / "tools/TestTool/targets/UiTarget/bin/Release/net10.0-windows/win-x64/UiTarget.exe",
    REPO / "tools/TestTool/targets/UiTarget/bin/Debug/net10.0-windows/UiTarget.exe",
)

SPI_SETLOGICALDPIOVERRIDE = 0x009F
SPI_GETLOGICALDPIOVERRIDE = 0x009E
SPIF_UPDATEINIFILE = 0x01
SPIF_SENDCHANGE = 0x02


def vsp_exe() -> str:
    path = Path(os.environ.get("VSP_EXE") or DEFAULT_VSP)
    if not path.is_file():
        raise FileNotFoundError(
            f"VSP_EXE not found: {path}\n"
            "Build Debug first: dotnet build VScreenPilot.slnx -c Debug"
        )
    return str(path.resolve())


def ui_target() -> str:
    configured = os.environ.get("UITARGET")
    if configured:
        path = Path(configured)
        if not path.is_file():
            raise FileNotFoundError(f"UITARGET not found: {path}")
        return str(path.resolve())

    for candidate in UITARGET_CANDIDATES:
        if candidate.is_file():
            return str(candidate)

    raise FileNotFoundError(
        "UiTarget.exe not found.\n"
        "Build it first: dotnet build tools/TestTool/targets/UiTarget/UiTarget.csproj -c Release\n"
        "or set UITARGET=/path/to/UiTarget.exe"
    )


def client(profile: str, display_mode: str = "physical", **extra: str) -> McpClient:
    env = {
        "VSP_PROFILE": profile,
        "VSP_DISPLAY_MODE": display_mode,
        "VSP_NO_WARMUP": "1",
        "VSP_DAEMON_IDLE_MS": "0",
        "VSP_LOG_LEVEL": "warn",
    }
    env.update(extra)
    return McpClient(vsp_exe(), env=env).start()


def pnp_status(instance: str = r"ROOT\DISPLAY\0000") -> str:
    try:
        completed = subprocess.run(
            [
                "powershell",
                "-NoProfile",
                "-Command",
                f"(Get-PnpDevice -InstanceId '{instance}').Status",
            ],
            capture_output=True,
            text=True,
            timeout=30,
        )
        return (completed.stdout or "").strip()
    except Exception:
        return "unknown"


def set_dpi(index: int) -> bool:
    ok = ctypes.windll.user32.SystemParametersInfoW(
        SPI_SETLOGICALDPIOVERRIDE,
        int(index),
        0,
        SPIF_UPDATEINIFILE | SPIF_SENDCHANGE,
    )
    time.sleep(2.5)
    return bool(ok)


def get_dpi_override(default: int = 3) -> int:
    value = ctypes.c_int(default)
    try:
        ok = ctypes.windll.user32.SystemParametersInfoW(
            SPI_GETLOGICALDPIOVERRIDE, 0, ctypes.byref(value), 0
        )
        return int(value.value) if ok else default
    except Exception:
        return default


def foreground(hwnd: int | None) -> None:
    if not hwnd:
        return
    try:
        ctypes.windll.user32.SwitchToThisWindow(int(hwnd), False)
        ctypes.windll.user32.SetForegroundWindow(int(hwnd))
    except Exception:
        pass
    time.sleep(0.4)


def flat(tree: dict | None) -> list[dict]:
    out: list[dict] = []

    def walk(node):
        if isinstance(node, dict):
            out.append(node)
            for child in node.get("children") or []:
                walk(child)

    walk(tree)
    return out


def dump(path: str, payload) -> None:
    Path(path).parent.mkdir(parents=True, exist_ok=True)
    with open(path, "w", encoding="utf-8") as handle:
        json.dump(payload, handle, ensure_ascii=False, indent=2)


def stop_client(instance: McpClient | None, keep_display: bool = True) -> None:
    if instance is None:
        return
    try:
        instance.call(
            "release_environment",
            {
                "keep_display": keep_display,
                "on_dirty": "force",
                "allow_data_loss": True,
                "close_policy": "on_release",
            },
            60,
        )
    except Exception:
        pass
    try:
        instance.stop()
    except Exception:
        pass

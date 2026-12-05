"""DPI scaling matrix verification.

Changes the primary monitor's logical DPI override (SPI_SETLOGICALDPIOVERRIDE),
launches UiTarget, and clicks the Submit button using the UIA bounds center.
Restores the original override in finally.

Typical levels: 0=100%, 1=125%, 2=150%, 3=175%, 4=200%.
Expected: each level's click hits Submit and verified=true.
"""

from __future__ import annotations

import argparse
import json
import sys
import time

import common

LEVELS = [(0, 100), (1, 125), (2, 150), (3, 175), (4, 200)]


def find_element(instance, pid: int, name: str, control_type: str):
    result = instance.call(
        "find_element",
        {"pid": pid, "name": name, "control_type": control_type},
        30,
    )
    data = result.data if isinstance(result.data, dict) else {}
    elements = data.get("elements") or ([data] if data.get("ref") and data.get("bounds") else [])
    return elements[0] if elements else None


def run_level(instance, percent: int) -> dict:
    environment = instance.call("get_environment", {}, 30)
    env_data = environment.data if isinstance(environment.data, dict) else {}
    primary = env_data.get("primary") or {}

    launch = instance.call(
        "launch_or_place_app",
        {
            "path": common.ui_target(),
            "new_instance": True,
            "ensure_document": False,
            "place": False,
            "maximize": False,
            "close_on_release": True,
            "wait_ms": 15000,
        },
        60,
    )
    data = launch.data if isinstance(launch.data, dict) else {}
    pid = data.get("pid")
    hwnd = data.get("hwnd")
    time.sleep(1.2)
    common.foreground(hwnd)

    submit = find_element(instance, pid, "Submit", "Button") if pid else None
    hit = None
    verified = None
    code = None

    if submit:
        bounds = submit["bounds"]
        x = bounds["x"] + bounds["width"] // 2
        y = bounds["y"] + bounds["height"] // 2
        result = instance.call(
            "click",
            {"x": x, "y": y, "channel": "input", "keep_foreground": True},
            30,
        )
        click_data = result.data if isinstance(result.data, dict) else {}
        code = result.code
        verified = click_data.get("verified")
        hit = (click_data.get("hit_element") or {}).get("name")

    return {
        "percent": percent,
        "dpi": primary.get("dpi"),
        "primary": [primary.get("width"), primary.get("height")],
        "window": data.get("bounds"),
        "submit": submit.get("bounds") if submit else None,
        "click_code": code,
        "hit": hit,
        "verified": verified,
    }


def main() -> int:
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("--levels", default="0,1,2,3,4", help="comma-separated DPI indices")
    parser.add_argument("--original", type=int, default=3, help="override to restore (default 3=175%%)")
    parser.add_argument("--keep-display", action="store_true")
    args = parser.parse_args()

    original = args.original

    levels = [int(part) for part in args.levels.split(",") if part.strip()]
    results: list[dict] = []

    try:
        for index in levels:
            percent = dict(LEVELS).get(index, index)
            common.set_dpi(index)
            instance = common.client(f"vsp-verify-dpi-{percent}")
            try:
                row = run_level(instance, percent)
                results.append(row)
                print(json.dumps(row, ensure_ascii=False))
            finally:
                common.stop_client(instance, keep_display=args.keep_display)
    finally:
        common.set_dpi(original)
        print(json.dumps({"restored_dpi_override": original}))

    failed = [row for row in results if row.get("hit") != "Submit" or not row.get("verified")]
    print(json.dumps({"ok": not failed, "failed": failed}, ensure_ascii=False, indent=2))
    return 0 if not failed else 1


if __name__ == "__main__":
    sys.exit(main())

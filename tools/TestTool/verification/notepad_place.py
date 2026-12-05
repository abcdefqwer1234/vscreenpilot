"""Windows 11 packaged Notepad placement check under mixed DPI + VDD.

Default: verify the safe path (place=false -> ensure_on_display(mode=move)).
Opt-in: --try-place-true also tries place=true. On 175% primary + VDD this has
been observed to fault the Parsec VDD (43), so use it with care.

Expected safe path: ensure_on_display -> on_display=true, moved=true, PnP OK.
"""

from __future__ import annotations

import argparse
import json
import sys
import time

import common

NOTEPAD = r"C:\Windows\System32\notepad.exe"


def launch(instance, place: bool) -> dict:
    result = instance.call(
        "launch_or_place_app",
        {
            "path": NOTEPAD,
            "new_instance": True,
            "ensure_document": False,
            "place": place,
            "maximize": False,
            "close_on_release": True,
            "wait_ms": 20000,
        },
        60,
    )
    data = result.data if isinstance(result.data, dict) else {}
    return {
        "ok": result.ok,
        "code": result.code,
        "pid": data.get("pid"),
        "hwnd": data.get("hwnd"),
        "placed": data.get("placed"),
        "bounds": data.get("bounds"),
        "warnings": data.get("warnings"),
    }


def main() -> int:
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("--try-place-true", action="store_true")
    parser.add_argument("--profile", default="vsp-verify-notepad")
    parser.add_argument("--keep-display", action="store_true")
    args = parser.parse_args()

    instance = common.client(args.profile, display_mode="virtual")
    output: dict = {"pnp_before": common.pnp_status()}

    try:
        instance.call("ensure_display", {}, 90)

        if args.try_place_true:
            output["place_true"] = launch(instance, place=True)
            # 同一进程可能已启动；后续 workaround 仍使用新实例/接管。
            time.sleep(1)

        result = launch(instance, place=False)
        output["place_false"] = result
        pid = result.get("pid")

        if pid:
            moved = instance.call("ensure_on_display", {"mode": "move", "pid": pid}, 60)
            data = moved.data if isinstance(moved.data, dict) else {}
            output["ensure_on_display"] = {
                "ok": moved.ok,
                "code": moved.code,
                "on_display": data.get("on_display"),
                "moved": data.get("moved"),
                "bounds": data.get("bounds"),
            }

        time.sleep(1)
        output["pnp_after"] = common.pnp_status()
    finally:
        common.stop_client(instance, keep_display=args.keep_display)

    print(json.dumps(output, ensure_ascii=False, indent=2))
    return 0


if __name__ == "__main__":
    sys.exit(main())

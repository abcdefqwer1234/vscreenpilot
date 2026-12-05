"""VDD mount/unmount cycle verification.

Runs N same-daemon cycles: ensure_display -> launch UiTarget -> capture ->
tree -> release_environment -> PnP status. Stops when PnP is not OK.

On this project machine the Parsec VDD (WUDF) commonly faults after about
6 cycles with error=1291 -> code 43; that is a driver/environment boundary,
not a VSP failure. Recover with (admin):

  VScreenPilot.exe --recover-display

This script does not elevate; it only records the fault.
"""

from __future__ import annotations

import argparse
import json
import sys
import time

import common


def main() -> int:
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("--cycles", type=int, default=6)
    parser.add_argument("--rows", type=int, default=8)
    parser.add_argument("--profile", default="vsp-verify-vdd")
    args = parser.parse_args()

    instance = common.client(args.profile, display_mode="virtual")
    results: list[dict] = []

    try:
        for index in range(args.cycles):
            row = {"cycle": index, "pnp_before": common.pnp_status()}

            started = time.perf_counter()
            ensure = instance.call("ensure_display", {}, 90)
            row["ensure_ms"] = round((time.perf_counter() - started) * 1000)
            row["ensure_ok"] = ensure.ok
            row["ensure_code"] = ensure.code
            data = ensure.data if isinstance(ensure.data, dict) else {}
            row["display"] = data.get("virtual_screen")

            started = time.perf_counter()
            launch = instance.call(
                "launch_or_place_app",
                {
                    "path": common.ui_target(),
                    "args": f"--mode=reveal-grid --rows={args.rows}",
                    "new_instance": True,
                    "ensure_document": False,
                    "place": True,
                    "maximize": False,
                    "close_on_release": True,
                    "wait_ms": 15000,
                },
                60,
            )
            row["launch_ms"] = round((time.perf_counter() - started) * 1000)
            row["launch_ok"] = launch.ok
            row["launch_code"] = launch.code
            launch_data = launch.data if isinstance(launch.data, dict) else {}
            row["placed"] = launch_data.get("placed")
            row["pid"] = launch_data.get("pid")

            if launch.ok:
                capture = instance.call("capture_screen", {"scale": 0.5}, 30)
                row["capture_ok"] = capture.ok
                row["capture_code"] = capture.code

                tree = instance.call(
                    "get_ui_tree",
                    {
                        "pid": row["pid"],
                        "max_depth": 5,
                        "max_nodes": 400,
                        "time_budget_ms": 8000,
                    },
                    30,
                )
                row["tree_ok"] = tree.ok
                row["tree_nodes"] = (tree.data or {}).get("nodes") if isinstance(tree.data, dict) else None

            release = instance.call(
                "release_environment",
                {
                    "keep_display": False,
                    "on_dirty": "force",
                    "allow_data_loss": True,
                    "close_policy": "on_release",
                },
                60,
            )
            row["release_ok"] = release.ok
            row["release_code"] = release.code

            time.sleep(1)
            row["pnp_after"] = common.pnp_status()
            results.append(row)
            print(json.dumps(row, ensure_ascii=False))

            if row["pnp_after"] not in ("OK", "Ok"):
                print(json.dumps({
                    "stopped": True,
                    "reason": "pnp_error",
                    "recovery_hint": "VScreenPilot.exe --recover-display (admin)",
                }))
                break
    finally:
        common.stop_client(instance, keep_display=False)

    output = {
        "cycles": len(results),
        "ok": all(row.get("pnp_after") in ("OK", "Ok") for row in results),
        "results": results,
    }
    print(json.dumps(output, ensure_ascii=False, indent=2))
    return 0 if output["ok"] else 1


if __name__ == "__main__":
    sys.exit(main())

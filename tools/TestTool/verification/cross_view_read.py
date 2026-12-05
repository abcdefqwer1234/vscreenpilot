"""Cross-viewport property-grid verification.

Starts a real daemon in physical mode, opens UiTarget --mode=reveal-grid with
N rows, then checks read_property_grid across viewports and pages.

Expected (N=500, 100% DPI, deterministic target):
  auto40   -> 40/40 values
  auto120  -> most values, occluded rows may be partial
  page120  -> 20/20 values
  page480  -> 20/20 values
  never500 -> 500 labels (no values)
"""

from __future__ import annotations

import argparse
import json
import sys
import time

import common


def run_case(client, label: str, payload: dict) -> dict:
    started = time.perf_counter()
    result = client.call("read_property_grid", payload, 180)
    data = result.data if isinstance(result.data, dict) else {}
    rows = data.get("rows") or []
    bad = []
    missing = 0

    for row in rows:
        index = row.get("index")
        expected = f"Value{index + 1}"
        value = row.get("value")
        if value is None:
            missing += 1
        elif value != expected:
            bad.append((index, row.get("name"), value, expected))

    return {
        "case": label,
        "ok": result.ok,
        "code": result.code,
        "ms": round((time.perf_counter() - started) * 1000),
        "row_count": data.get("row_count"),
        "row_start": data.get("row_start"),
        "truncated": data.get("truncated"),
        "source": data.get("source"),
        "warnings": data.get("warnings"),
        "missing": missing,
        "bad": bad[:5],
    }


def main() -> int:
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("--rows", type=int, default=500)
    parser.add_argument("--profile", default="vsp-verify-cross-view")
    parser.add_argument("--keep-display", action="store_true")
    parser.add_argument("--dpi", type=int, default=None,
                        help="temporarily set DPI override (0=100%%..4=200%%)")
    parser.add_argument("--restore-dpi", type=int, default=3,
                        help="override to restore after --dpi (default 3=175%%)")
    args = parser.parse_args()

    original_dpi = None
    if args.dpi is not None:
        original_dpi = args.restore_dpi
        common.set_dpi(args.dpi)

    instance = common.client(args.profile)
    results: list[dict] = []

    try:
        launch = instance.call(
            "launch_or_place_app",
            {
                "path": common.ui_target(),
                "args": f"--mode=reveal-grid --rows={args.rows}",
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
        print(json.dumps({"launch": launch.ok, "code": launch.code, "pid": pid}, ensure_ascii=False))
        if not launch.ok or not pid:
            raise RuntimeError(f"launch failed: {launch.code}")

        time.sleep(1.5)

        cases = [
            ("auto40", {"pid": pid, "max_rows": 40, "reveal": "auto"}),
            ("auto120", {"pid": pid, "max_rows": 120, "reveal": "auto"}),
            ("page120", {"pid": pid, "max_rows": 20, "row_start": 120, "reveal": "auto"}),
        ]
        if args.rows >= 500:
            cases.append(("page480", {"pid": pid, "max_rows": 20, "row_start": 480, "reveal": "auto"}))
        cases.append(("never500", {"pid": pid, "max_rows": min(args.rows, 500), "reveal": "never"}))

        for label, payload in cases:
            row = run_case(instance, label, payload)
            results.append(row)
            print(json.dumps(row, ensure_ascii=False))
    finally:
        common.stop_client(instance, keep_display=args.keep_display)

        if original_dpi is not None:
            common.set_dpi(original_dpi)

    bad = [row for row in results if row["bad"]]
    summary = {"ok": not bad, "bad_cases": [row["case"] for row in bad], "results": results}
    print(json.dumps(summary, ensure_ascii=False, indent=2))
    return 0 if not bad else 1


if __name__ == "__main__":
    sys.exit(main())

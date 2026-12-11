#!/usr/bin/env python3
"""
Rebuild Double Top/Bottom symbol blacklist from a BT fills/result file.

IMPORTANT (look-ahead / in-sample bias):
  Build the list only from a PAST train window, then apply it on a LATER
  holdout/live window. Never build from period T and re-score the same period T.

Default rule:
  - symbol has >= min_trades
  - total pnl_usd < 0
  - optional: winRate <= max_wr and/or sl_rate >= min_sl_rate

Examples:
  python3 scripts/update_dtb_blacklist.py --fills <train_window_fills.jsonl>
  python3 scripts/update_dtb_blacklist.py --merge
"""

from __future__ import annotations

import argparse
import json
from collections import defaultdict
from datetime import datetime, timezone
from pathlib import Path

REPO = Path(__file__).resolve().parents[1]
OUT = REPO / "artifacts" / "backtests" / "double_tb_4h"
DEFAULT_FILLS = OUT / "bt_365d_locked_allcache_be12_fills.jsonl"
BLACKLIST = OUT / "symbol_blacklist.json"
CHRONIC = OUT / "chronic_losers.json"


def load_fills(path: Path) -> list[dict]:
    rows = []
    with path.open() as f:
        for line in f:
            line = line.strip()
            if line:
                rows.append(json.loads(line))
    return rows


def summarize(fills: list[dict]) -> list[dict]:
    by: dict[str, list] = defaultdict(list)
    for r in fills:
        by[str(r["symbol"]).upper()].append(r)
    out = []
    for sym, rows in by.items():
        n = len(rows)
        pnl = sum(float(x["pnl_usd"]) for x in rows)
        wins = sum(1 for x in rows if float(x["pnl_usd"]) > 0)
        sl = sum(1 for x in rows if x.get("outcome") == "SL")
        out.append(
            {
                "symbol": sym,
                "trades": n,
                "pnl": round(pnl, 2),
                "wr": round(wins / n * 100, 1) if n else 0.0,
                "sl_rate": round(sl / n * 100, 1) if n else 0.0,
            }
        )
    return sorted(out, key=lambda x: x["pnl"])


def main() -> int:
    ap = argparse.ArgumentParser(description="Update DT/DB chronic symbol blacklist")
    ap.add_argument("--fills", type=Path, default=DEFAULT_FILLS, help="fills.jsonl from a BT run")
    ap.add_argument("--min-trades", type=int, default=15)
    ap.add_argument("--max-wr", type=float, default=100.0, help="Also require WR%% <= this (optional)")
    ap.add_argument("--min-sl-rate", type=float, default=0.0, help="Also require SL%% >= this")
    ap.add_argument(
        "--merge",
        action="store_true",
        help="Union new losers with existing blacklist symbols",
    )
    ap.add_argument(
        "--prune-missing",
        action="store_true",
        help="With --merge: drop symbols no longer failing the rule on this fills file",
    )
    args = ap.parse_args()

    if not args.fills.exists():
        raise SystemExit(f"fills not found: {args.fills}")

    stats = summarize(load_fills(args.fills))
    chronic = [
        s
        for s in stats
        if s["trades"] >= args.min_trades
        and s["pnl"] < 0
        and s["wr"] <= args.max_wr
        and s["sl_rate"] >= args.min_sl_rate
    ]
    new_syms = {s["symbol"] for s in chronic}

    old_syms: set[str] = set()
    if args.merge and BLACKLIST.exists():
        prev = json.loads(BLACKLIST.read_text())
        old_syms = {str(x).upper() for x in (prev.get("symbols") or [])}
        if args.prune_missing:
            # keep only symbols that still fail OR were not in this fills universe
            present = {s["symbol"] for s in stats}
            kept_absent = old_syms - present
            final = new_syms | kept_absent
        else:
            final = old_syms | new_syms
    else:
        final = new_syms

    chronic_rows = [s for s in chronic if s["symbol"] in final]
    # include merge-only symbols with placeholder stats if needed
    have = {s["symbol"] for s in chronic_rows}
    for sym in sorted(final - have):
        chronic_rows.append(
            {"symbol": sym, "trades": 0, "pnl": 0.0, "wr": 0.0, "sl_rate": 0.0, "note": "merged"}
        )
    chronic_rows.sort(key=lambda x: (x.get("pnl", 0), x["symbol"]))

    payload = {
        "name": "chronic_behavior_blacklist",
        "updatedAt": datetime.now(timezone.utc).isoformat(),
        "sourceFills": str(args.fills),
        "rule": {
            "minTrades": args.min_trades,
            "pnl": "<0",
            "maxWr": args.max_wr,
            "minSlRate": args.min_sl_rate,
            "merge": bool(args.merge),
            "pruneMissing": bool(args.prune_missing),
        },
        "count": len(final),
        "added": sorted(new_syms - old_syms),
        "removed": sorted(old_syms - final) if args.merge else [],
        "symbols": sorted(final),
    }
    BLACKLIST.write_text(json.dumps(payload, indent=2))
    CHRONIC.write_text(json.dumps(chronic_rows, indent=2))

    print(f"blacklist → {BLACKLIST} ({payload['count']} symbols)")
    print(f"chronic   → {CHRONIC} ({len(chronic_rows)} rows)")
    if payload["added"]:
        print(f"added ({len(payload['added'])}): " + ", ".join(payload["added"][:20]) + ("…" if len(payload["added"]) > 20 else ""))
    if payload["removed"]:
        print(f"removed ({len(payload['removed'])}): " + ", ".join(payload["removed"][:20]) + ("…" if len(payload["removed"]) > 20 else ""))
    return 0


if __name__ == "__main__":
    raise SystemExit(main())

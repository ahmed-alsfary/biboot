#!/usr/bin/env python3
"""
Paper-only Magnet S2 simulation across all available heatmap artifacts.

Does NOT place real orders. Writes JSON under artifacts/paper/magnet_s2/
for the dashboard winners/losers preview.

Usage:
  python3 scripts/magnet_paper_sim.py
  python3 scripts/magnet_paper_sim.py --symbol EDENUSDT --date 2026-12-01
"""

from __future__ import annotations

import argparse
import json
import sys
from datetime import datetime, timezone
from pathlib import Path
from typing import Any, Dict, List, Tuple

REPO = Path(__file__).resolve().parents[1]
sys.path.insert(0, str(REPO / "scripts"))
from bookmap_strategies_bt import Book, load_heatmap, make_magnet, run_strategy  # noqa: E402

OUT_DIR = REPO / "artifacts" / "paper" / "magnet_s2"


def discover_heatmaps() -> List[Tuple[str, str]]:
    root = REPO / "artifacts" / "tardis"
    found: List[Tuple[str, str]] = []
    if not root.exists():
        return found
    for sym_dir in sorted(root.iterdir()):
        if not sym_dir.is_dir():
            continue
        for hm in sorted(sym_dir.glob("heatmap_*.json")):
            day = hm.stem.replace("heatmap_", "", 1)
            found.append((sym_dir.name.upper(), day))
    return found


def magnet_s2(book: Book, sl_pct: float):
    return make_magnet(
        book,
        wall_ratio=0.80,
        near_pct=0.55,
        min_dist=0.22,
        max_opp=0.45,
        min_asym=0.45,
        min_persist=0.65,
        magnet_tp_frac=0.60,
        min_rr=2.0,
        sl_pct=sl_pct,
    )


def run_one(
    symbol: str,
    day: str,
    *,
    capital: float,
    risk_frac: float,
    tp: float,
    sl: float,
    cooldown: int,
) -> Dict[str, Any]:
    hm = load_heatmap(symbol, day)
    book = Book(hm)
    result = run_strategy(
        book,
        "magnet_S2_paper",
        magnet_s2(book, sl),
        capital=capital,
        risk_frac=risk_frac,
        tp_pct=tp,
        sl_pct=sl,
        cooldown=cooldown,
        max_trades=800,
        include_fills=True,
    )
    fills = result.get("fills") or []
    wins = [f for f in fills if f["result"] == "win"]
    losses = [f for f in fills if f["result"] == "loss"]
    return {
        "mode": "paper",
        "liveOrders": False,
        "strategy": "magnet_S2",
        "symbol": symbol.upper(),
        "date": day,
        "capital": capital,
        "riskFrac": risk_frac,
        "notional": result["notional"],
        "tpPct": tp,
        "slPct": sl,
        "cooldown": cooldown,
        "source": hm.get("source"),
        "runAt": datetime.now(timezone.utc).isoformat(),
        "summary": {
            "trades": result["trades"],
            "wins": result["wins"],
            "losses": result["trades"] - result["wins"],
            "winRate": result["winRate"],
            "profitFactor": result["profitFactor"],
            "pnlUsd": result["pnlUsd"],
            "endEquity": result["endEquity"],
            "avgR": result["avgR"],
            "tpHits": result["tp"],
            "slHits": result["sl"],
            "timeExits": result["timeExits"],
        },
        "winners": wins,
        "losers": losses,
        "fills": fills,
    }


def write_index(runs: List[Dict[str, Any]]) -> Dict[str, Any]:
    by_symbol = []
    total_trades = total_wins = 0
    total_pnl = 0.0
    for r in runs:
        s = r["summary"]
        total_trades += s["trades"]
        total_wins += s["wins"]
        total_pnl += s["pnlUsd"]
        by_symbol.append(
            {
                "symbol": r["symbol"],
                "date": r["date"],
                "trades": s["trades"],
                "wins": s["wins"],
                "losses": s["losses"],
                "winRate": s["winRate"],
                "profitFactor": s["profitFactor"],
                "pnlUsd": s["pnlUsd"],
                "endEquity": s["endEquity"],
                "file": f"{r['symbol']}_{r['date']}.json",
            }
        )
    uni = None
    uni_path = OUT_DIR / "futures_universe.json"
    if uni_path.exists():
        try:
            uni = json.loads(uni_path.read_text())
        except Exception:
            uni = None
    index = {
        "mode": "paper",
        "liveOrders": False,
        "strategy": "magnet_S2",
        "universe": "binance_usdtm_perpetual",
        "universeNote": "All Binance USDT-M perpetual futures — not the 75 bakeoff list",
        "universeCount": (uni or {}).get("count"),
        "updatedAt": datetime.now(timezone.utc).isoformat(),
        "capitalPerSymbol": runs[0]["capital"] if runs else 1000,
        "totals": {
            "symbols": len(runs),
            "trades": total_trades,
            "wins": total_wins,
            "losses": total_trades - total_wins,
            "winRate": (total_wins / total_trades * 100) if total_trades else 0.0,
            "pnlUsd": total_pnl,
            "endEquityPool": (runs[0]["capital"] if runs else 1000) * len(runs) + total_pnl,
        },
        "runs": by_symbol,
    }
    OUT_DIR.mkdir(parents=True, exist_ok=True)
    (OUT_DIR / "index.json").write_text(json.dumps(index, indent=2))
    return index


def main() -> int:
    ap = argparse.ArgumentParser(description="Paper Magnet S2 sim (no live orders)")
    ap.add_argument("--symbol", default="")
    ap.add_argument("--date", default="")
    ap.add_argument("--capital", type=float, default=1000)
    ap.add_argument("--risk-frac", type=float, default=0.05)
    ap.add_argument("--tp", type=float, default=0.40)
    ap.add_argument("--sl", type=float, default=0.12)
    ap.add_argument("--cooldown", type=int, default=22)
    args = ap.parse_args()

    if args.symbol and args.date:
        targets = [(args.symbol.upper(), args.date)]
    elif args.symbol:
        targets = [(s, d) for s, d in discover_heatmaps() if s == args.symbol.upper()]
    else:
        targets = discover_heatmaps()

    if not targets:
        print("No heatmap artifacts found.")
        return 1

    OUT_DIR.mkdir(parents=True, exist_ok=True)
    runs: List[Dict[str, Any]] = []
    uni_path = OUT_DIR / "futures_universe.json"
    uni_n = None
    if uni_path.exists():
        try:
            uni_n = json.loads(uni_path.read_text()).get("count")
        except Exception:
            uni_n = None

    print("=== Magnet S2 PAPER sim (no live orders) ===")
    print(
        f"Heatmaps ready: {len(targets)}"
        + (f" · universe USDT-M perps: {uni_n}" if uni_n else "")
        + " · NOT the 75 bakeoff list"
    )
    print(f"{'symbol':<12} {'date':<12} {'n':>5} {'WR%':>7} {'PF':>7} {'PnL$':>8} {'end$':>9}")
    for sym, day in targets:
        try:
            data = run_one(
                sym,
                day,
                capital=args.capital,
                risk_frac=args.risk_frac,
                tp=args.tp,
                sl=args.sl,
                cooldown=args.cooldown,
            )
        except FileNotFoundError as exc:
            print(f"{sym:<10} {day:<12} SKIP {exc}")
            continue
        path = OUT_DIR / f"{sym}_{day}.json"
        path.write_text(json.dumps(data, indent=2))
        s = data["summary"]
        print(
            f"{sym:<10} {day:<12} {s['trades']:>5} {s['winRate']:>6.1f}% "
            f"{s['profitFactor']:>7.2f} {s['pnlUsd']:>8.2f} {s['endEquity']:>9.2f}"
        )
        print(f"  → {path} · wins={s['wins']} losses={s['losses']}")
        runs.append(data)

    index = write_index(runs)
    t = index["totals"]
    print(
        f"\nTOTAL paper · symbols={t['symbols']} trades={t['trades']} "
        f"WR={t['winRate']:.1f}% PnL=${t['pnlUsd']:+.2f} "
        f"pool=${t['endEquityPool']:.2f}"
    )
    print(f"Index: {OUT_DIR / 'index.json'}")
    print("NOTE: simulation only — no real Binance orders.")
    return 0


if __name__ == "__main__":
    raise SystemExit(main())

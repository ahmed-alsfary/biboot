#!/usr/bin/env python3
"""
Bakeoff trade-management styles on the same BEST entries.

A - Baseline: BE@1.2R → stop to entry; full TP at pattern ×2.5
B - Fixed TP: close 100% at +1.2R
C - Partial TP: 50% at +1.2R, runner to +2.5R (risk multiples)
D / D1 - Trail after 1.2R (peak − 0.8R); hard TP pattern ×2.5
D2 - Trail after 1.5R (peak − 0.8R); hard TP pattern ×2.5
D3* - ATR trail grid (arm_r × atr_mult), hard TP pattern ×2.5

Usage:
  python3 scripts/dtb_manage_bakeoff.py
  python3 scripts/dtb_manage_bakeoff.py --modes D1,D2,D3
  python3 scripts/dtb_manage_bakeoff.py --modes D3-A,D3-B,D3-C,D3-D,D3-E,D3-F,D3-G --out-tag D3grid
"""

from __future__ import annotations

import argparse
import json
import sys
from collections import Counter
from dataclasses import dataclass
from datetime import datetime, timezone
from pathlib import Path
from typing import Dict, List, Optional, Tuple

REPO = Path(__file__).resolve().parents[1]
sys.path.insert(0, str(REPO / "scripts"))
from double_top_bottom_4h_bt import agg_4h, load_5m  # noqa: E402

OUT = REPO / "artifacts" / "backtests" / "double_tb_4h"
BEST_FILLS = OUT / "bt_365d_BEST_fills.jsonl"
CAPITAL = 3000.0
NOTIONAL = 300.0  # fixed ticket for fair manage compare
TRAIL_R = 0.8
ATR_PERIOD = 14

# mode -> (arm_r, atr_mult|None). atr_mult=None → fixed trail distance TRAIL_R × risk
TRAIL_SPECS: Dict[str, Tuple[float, Optional[float]]] = {
    "D": (1.2, None),
    "D1": (1.2, None),
    "D2": (1.5, None),
    "D3": (1.2, 1.0),
    "D3-A": (1.0, 0.8),
    "D3-B": (1.2, 0.8),
    "D3-C": (1.2, 1.0),
    "D3-D": (1.2, 1.2),
    "D3-E": (1.2, 1.5),
    "D3-F": (1.5, 1.0),
    "D3-G": (1.5, 1.2),
    # Local search around D3-A
    "D3A-08-06": (0.8, 0.6),
    "D3A-08-08": (0.8, 0.8),
    "D3A-08-10": (0.8, 1.0),
    "D3A-09-07": (0.9, 0.7),
    "D3A-09-08": (0.9, 0.8),
    "D3A-10-06": (1.0, 0.6),
    "D3A-10-07": (1.0, 0.7),
    "D3A-10-08": (1.0, 0.8),  # ≡ D3-A
    "D3A-10-09": (1.0, 0.9),
    "D3A-10-10": (1.0, 1.0),
    "D3A-11-08": (1.1, 0.8),
    "D3A-12-08": (1.2, 0.8),  # ≡ D3-B (boundary)
}


@dataclass
class MFill:
    mode: str
    symbol: str
    side: str
    t_entry: int
    t_exit: int
    entry: float
    stop: float
    take: float
    exit: float
    outcome: str
    pnl_usd: float
    pnl_r: float
    bars_held: int


def find_idx(bars: List[dict], t: int) -> int:
    for i, b in enumerate(bars):
        if int(b["t"]) == t:
            return i
    return min(range(len(bars)), key=lambda i: abs(int(bars[i]["t"]) - t))


def wilder_atr(bars: List[dict], period: int = ATR_PERIOD) -> List[float]:
    """Wilder ATR aligned to bars; pre-seed bars use expanding mean of TR."""
    n = len(bars)
    if n == 0:
        return []
    trs: List[float] = []
    for i, b in enumerate(bars):
        h, l = float(b["h"]), float(b["l"])
        if i == 0:
            trs.append(max(h - l, 0.0))
        else:
            pc = float(bars[i - 1]["c"])
            trs.append(max(h - l, abs(h - pc), abs(l - pc)))
    atr = [0.0] * n
    for i in range(n):
        if i + 1 < period:
            atr[i] = sum(trs[: i + 1]) / (i + 1)
        elif i + 1 == period:
            atr[i] = sum(trs[:period]) / period
        else:
            atr[i] = (atr[i - 1] * (period - 1) + trs[i]) / period
    return atr


def trail_arm_r(mode: str) -> float:
    return TRAIL_SPECS[mode][0]


def trail_distance(mode: str, risk: float, atr_j: float) -> float:
    atr_mult = TRAIL_SPECS[mode][1]
    if atr_mult is not None:
        return max(atr_mult * atr_j, 1e-12)
    return TRAIL_R * risk


def is_trail_mode(mode: str) -> bool:
    return mode in TRAIL_SPECS


def needs_atr(mode: str) -> bool:
    return mode in TRAIL_SPECS and TRAIL_SPECS[mode][1] is not None


def simulate_mode(
    mode: str,
    bars: List[dict],
    i: int,
    side: str,
    entry: float,
    stop: float,
    take_pat: float,
    atr: Optional[List[float]] = None,
    notional: float = NOTIONAL,
) -> Optional[MFill]:
    risk = abs(entry - stop)
    if risk <= 0 or i >= len(bars) - 1:
        return None
    qty = notional / entry
    cur_stop = stop
    armed = False
    peak = entry  # favorable extreme
    hit_partial = False
    pnl = 0.0
    qty_left = qty
    outcome = "OPEN"
    exit_px = entry
    t_exit = i
    arm_r = trail_arm_r(mode) if is_trail_mode(mode) else 1.2

    # R-based levels
    if side == "long":
        lvl_arm = entry + arm_r * risk
        lvl_12 = entry + 1.2 * risk
        lvl_25r = entry + 2.5 * risk
    else:
        lvl_arm = entry - arm_r * risk
        lvl_12 = entry - 1.2 * risk
        lvl_25r = entry - 2.5 * risk

    def add(px: float, q: float) -> None:
        nonlocal pnl
        pnl += ((px - entry) if side == "long" else (entry - px)) * q

    def atr_at(j: int) -> float:
        if not atr or j >= len(atr):
            return risk
        return atr[j] if atr[j] > 0 else risk

    for j in range(i + 1, len(bars)):
        h, l, c = float(bars[j]["h"]), float(bars[j]["l"]), float(bars[j]["c"])
        if side == "long":
            peak = max(peak, h)
            # stop first
            if l <= cur_stop:
                tag = "BE" if armed and abs(cur_stop - entry) < 1e-12 else (
                    "TRAIL" if armed and is_trail_mode(mode) else "SL"
                )
                if hit_partial and mode == "C":
                    tag = f"P1_{tag}"
                add(cur_stop, qty_left)
                outcome, exit_px, t_exit = tag, cur_stop, j
                qty_left = 0.0
                break

            if mode == "A":
                if h >= take_pat:
                    add(take_pat, qty_left)
                    outcome, exit_px, t_exit = "TP", take_pat, j
                    qty_left = 0.0
                    break
                if not armed and h >= lvl_12:
                    cur_stop = entry
                    armed = True

            elif mode == "B":
                if h >= lvl_12:
                    add(lvl_12, qty_left)
                    outcome, exit_px, t_exit = "TP_1.2R", lvl_12, j
                    qty_left = 0.0
                    break

            elif mode == "C":
                if not hit_partial and h >= lvl_12:
                    q1 = qty * 0.5
                    add(lvl_12, q1)
                    qty_left = qty - q1
                    hit_partial = True
                    cur_stop = entry
                    armed = True
                    if qty_left > 0 and h >= lvl_25r:
                        add(lvl_25r, qty_left)
                        outcome, exit_px, t_exit = "P1_TP2.5R", lvl_25r, j
                        qty_left = 0.0
                        break
                elif hit_partial and h >= lvl_25r:
                    add(lvl_25r, qty_left)
                    outcome, exit_px, t_exit = "P1_TP2.5R", lvl_25r, j
                    qty_left = 0.0
                    break

            elif is_trail_mode(mode):
                if h >= take_pat:
                    add(take_pat, qty_left)
                    outcome, exit_px, t_exit = "TP", take_pat, j
                    qty_left = 0.0
                    break
                dist = trail_distance(mode, risk, atr_at(j))
                if not armed and h >= lvl_arm:
                    armed = True
                    cur_stop = max(entry, peak - dist)
                elif armed:
                    cur_stop = max(cur_stop, entry, peak - dist)

        else:  # short
            peak = min(peak, l)
            if h >= cur_stop:
                tag = "BE" if armed and abs(cur_stop - entry) < 1e-12 else (
                    "TRAIL" if armed and is_trail_mode(mode) else "SL"
                )
                if hit_partial and mode == "C":
                    tag = f"P1_{tag}"
                add(cur_stop, qty_left)
                outcome, exit_px, t_exit = tag, cur_stop, j
                qty_left = 0.0
                break

            if mode == "A":
                if l <= take_pat:
                    add(take_pat, qty_left)
                    outcome, exit_px, t_exit = "TP", take_pat, j
                    qty_left = 0.0
                    break
                if not armed and l <= lvl_12:
                    cur_stop = entry
                    armed = True

            elif mode == "B":
                if l <= lvl_12:
                    add(lvl_12, qty_left)
                    outcome, exit_px, t_exit = "TP_1.2R", lvl_12, j
                    qty_left = 0.0
                    break

            elif mode == "C":
                if not hit_partial and l <= lvl_12:
                    q1 = qty * 0.5
                    add(lvl_12, q1)
                    qty_left = qty - q1
                    hit_partial = True
                    cur_stop = entry
                    armed = True
                    if qty_left > 0 and l <= lvl_25r:
                        add(lvl_25r, qty_left)
                        outcome, exit_px, t_exit = "P1_TP2.5R", lvl_25r, j
                        qty_left = 0.0
                        break
                elif hit_partial and l <= lvl_25r:
                    add(lvl_25r, qty_left)
                    outcome, exit_px, t_exit = "P1_TP2.5R", lvl_25r, j
                    qty_left = 0.0
                    break

            elif is_trail_mode(mode):
                if l <= take_pat:
                    add(take_pat, qty_left)
                    outcome, exit_px, t_exit = "TP", take_pat, j
                    qty_left = 0.0
                    break
                dist = trail_distance(mode, risk, atr_at(j))
                if not armed and l <= lvl_arm:
                    armed = True
                    cur_stop = min(entry, peak + dist)
                elif armed:
                    cur_stop = min(cur_stop, entry, peak + dist)

        exit_px, t_exit = c, j

    if qty_left > 1e-12:
        add(exit_px, qty_left)
        if hit_partial:
            outcome = "P1_OPEN"
        qty_left = 0.0

    return MFill(
        mode=mode,
        symbol="",
        side=side,
        t_entry=int(bars[i]["t"]),
        t_exit=int(bars[t_exit]["t"]),
        entry=entry,
        stop=stop,
        take=take_pat,
        exit=exit_px,
        outcome=outcome,
        pnl_usd=pnl,
        pnl_r=pnl / (risk * qty) if risk * qty else 0.0,
        bars_held=t_exit - i,
    )


def summarize(fills: List[MFill]) -> Dict:
    n = len(fills)
    wins = sum(1 for f in fills if f.pnl_usd > 0)
    losses = sum(1 for f in fills if f.pnl_usd < 0)
    gp = sum(f.pnl_usd for f in fills if f.pnl_usd > 0)
    gl = abs(sum(f.pnl_usd for f in fills if f.pnl_usd < 0))
    pnl = sum(f.pnl_usd for f in fills)
    pf = gp / gl if gl > 1e-9 else (999.0 if gp > 0 else 0.0)
    # equity DD chronological
    eq = CAPITAL
    peak = CAPITAL
    max_dd = 0.0
    for f in sorted(fills, key=lambda x: (x.t_exit, x.t_entry, x.symbol)):
        eq += f.pnl_usd
        if eq > peak:
            peak = eq
        max_dd = max(max_dd, peak - eq)
    oc = Counter(f.outcome for f in fills)
    return {
        "trades": n,
        "wins": wins,
        "losses": losses,
        "flats": n - wins - losses,
        "winRate": round(wins / n * 100, 2) if n else 0,
        "profitFactor": round(pf, 3),
        "pnlUsd": round(pnl, 2),
        "endEquity": round(CAPITAL + pnl, 2),
        "avgR": round(sum(f.pnl_r for f in fills) / n, 3) if n else 0,
        "avgHoldBars": round(sum(f.bars_held for f in fills) / n, 2) if n else 0,
        "maxDrawdownUsd": round(max_dd, 2),
        "maxDrawdownPct": round(max_dd / peak * 100, 2) if peak else 0,
        "outcomes": dict(oc),
        "expectancyUsd": round(pnl / n, 3) if n else 0,
    }


def mode_label(mode: str) -> str:
    if mode in ("A", "B", "C"):
        return {
            "A": "A Baseline BE@1.2 → entry, TP pattern×2.5",
            "B": "B Fixed TP full close @1.2R",
            "C": "C Partial 50%@1.2R + runner @2.5R",
        }[mode]
    if mode not in TRAIL_SPECS:
        return mode
    arm, atr_m = TRAIL_SPECS[mode]
    if atr_m is None:
        return f"{mode} Trail @{arm}R (peak−{TRAIL_R}R), hard TP×2.5"
    return f"{mode} Trail @{arm}R (peak−{atr_m}×ATR{ATR_PERIOD}), hard TP×2.5"


KNOWN_MODES = {"A", "B", "C", *TRAIL_SPECS}


def main() -> int:
    ap = argparse.ArgumentParser(description="Manage-style bakeoff on BEST entries")
    ap.add_argument(
        "--modes",
        default="A,B,C,D",
        help="Comma-separated modes (default A,B,C,D). Example: D3-A,D3-B,D3-C",
    )
    ap.add_argument(
        "--out-tag",
        default="",
        help="Artifact suffix, e.g. D3grid → manage_bakeoff_D3grid.json",
    )
    args = ap.parse_args()
    modes = [m.strip().upper() for m in args.modes.split(",") if m.strip()]
    unknown = [m for m in modes if m not in KNOWN_MODES]
    if unknown:
        raise SystemExit(f"unknown modes: {unknown}; known={sorted(KNOWN_MODES)}")
    tag = args.out_tag.strip() or "".join(m.replace("-", "") for m in modes)
    out_json = OUT / f"manage_bakeoff_{tag}.json"
    out_md = OUT / f"manage_bakeoff_{tag}.md"

    if not BEST_FILLS.exists():
        raise SystemExit(f"missing {BEST_FILLS}")
    raw = [json.loads(l) for l in BEST_FILLS.read_text().splitlines() if l.strip()]
    print(f"Replaying {len(raw)} BEST entries · notional ${NOTIONAL:.0f} · capital ${CAPITAL:.0f}")
    print(f"Modes: {', '.join(modes)}")

    cache4: Dict[str, List[dict]] = {}
    atr_cache: Dict[str, List[float]] = {}
    by_mode: Dict[str, List[MFill]] = {m: [] for m in modes}
    skipped = 0
    use_atr = any(needs_atr(m) for m in modes)

    for r in raw:
        sym = r["symbol"]
        if sym not in cache4:
            b5 = load_5m(sym)
            cache4[sym] = agg_4h(b5) if b5 else []
            if use_atr and cache4[sym]:
                atr_cache[sym] = wilder_atr(cache4[sym])
        bars = cache4[sym]
        if not bars:
            skipped += 1
            continue
        i = find_idx(bars, int(r["t_entry"]))
        atr = atr_cache.get(sym)
        for mode in modes:
            mf = simulate_mode(
                mode,
                bars,
                i,
                r["side"],
                float(r["entry"]),
                float(r["stop"]),
                float(r["take"]),
                atr=atr,
            )
            if not mf:
                continue
            mf.symbol = sym
            by_mode[mode].append(mf)

    results = {}
    print("\n===== MANAGE BAKEOFF =====")
    print(
        f"{'Mode':<12} {'Trig':>5} {'ATRm':>5} {'Trades':>7} {'WR%':>7} {'PF':>6} "
        f"{'PnL$':>10} {'End$':>10} {'Exp$':>7} {'avgR':>7} {'DD$':>8} {'avgHold':>8}"
    )
    for m in modes:
        s = summarize(by_mode[m])
        arm, atr_m = TRAIL_SPECS.get(m, (None, None))
        trig = f"{arm}R" if arm is not None else "-"
        atrs = f"{atr_m}" if atr_m is not None else ("-" if m in ("A", "B", "C") else f"{TRAIL_R}R")
        results[m] = {
            "label": mode_label(m),
            "triggerR": arm,
            "atrMult": atr_m,
            "aggregate": s,
        }
        print(
            f"{m:<12} {trig:>5} {atrs:>5} {s['trades']:>7} {s['winRate']:>7.1f} {s['profitFactor']:>6.2f} "
            f"{s['pnlUsd']:>+10.2f} {s['endEquity']:>10.2f} {s['expectancyUsd']:>+7.2f} "
            f"{s['avgR']:>+7.2f} {s['maxDrawdownUsd']:>8.2f} {s['avgHoldBars']:>8.1f}"
        )
        print(f"       outcomes: {s['outcomes']}")

    ranked = sorted(modes, key=lambda m: results[m]["aggregate"]["pnlUsd"], reverse=True)
    print("\nRank by PnL:", " > ".join(ranked))
    ranked_pf = sorted(modes, key=lambda m: results[m]["aggregate"]["profitFactor"], reverse=True)
    print("Rank by PF:", " > ".join(ranked_pf))
    ranked_dd = sorted(modes, key=lambda m: results[m]["aggregate"]["maxDrawdownUsd"])
    print("Rank by lowest DD:", " > ".join(ranked_dd))

    out = {
        "sourceEntries": str(BEST_FILLS),
        "capital": CAPITAL,
        "notional": NOTIONAL,
        "trailR": TRAIL_R,
        "atrPeriod": ATR_PERIOD,
        "trailSpecs": {k: {"armR": v[0], "atrMult": v[1]} for k, v in TRAIL_SPECS.items()},
        "modes": modes,
        "skipped": skipped,
        "results": results,
        "rankPnl": ranked,
        "rankPf": ranked_pf,
        "rankDd": ranked_dd,
        "updatedAt": datetime.now(timezone.utc).isoformat(),
    }
    out_json.write_text(json.dumps(out, indent=2))

    md = [
        f"# Manage bakeoff {tag} (same BEST entries)",
        "",
        f"Entries from `{BEST_FILLS.name}` · ticket ${NOTIONAL:.0f} · start ${CAPITAL:.0f} · ATR({ATR_PERIOD})",
        "",
        "| Mode | Trigger | ATR Mult | Trades | WR% | PF | PnL $ | End $ | Exp $/trade | avgR | MaxDD $ |",
        "|---|---:|---:|---:|---:|---:|---:|---:|---:|---:|---:|",
    ]
    for m in modes:
        s = results[m]["aggregate"]
        arm = results[m]["triggerR"]
        atr_m = results[m]["atrMult"]
        trig = f"{arm}R" if arm is not None else "—"
        atrs = f"{atr_m}" if atr_m is not None else "—"
        md.append(
            f"| **{m}** | {trig} | {atrs} | {s['trades']} | {s['winRate']:.1f} | {s['profitFactor']:.2f} | "
            f"{s['pnlUsd']:+,.2f} | {s['endEquity']:,.2f} | {s['expectancyUsd']:+.2f} | "
            f"{s['avgR']:+.2f} | {s['maxDrawdownUsd']:,.2f} |"
        )
    md += [
        "",
        f"**Best PnL:** {ranked[0]} · **Best PF:** {ranked_pf[0]} · **Lowest DD:** {ranked_dd[0]}",
        "",
        "Notes:",
        "- ATR trail distance updates each bar; stop floors at entry once armed",
        "- Hard TP remains pattern ×2.5 for all trail modes",
        "- D3-C ≡ previous D3 (1.2R × 1.0 ATR)",
    ]
    out_md.write_text("\n".join(md) + "\n")
    print(f"\nSaved {out_json}")
    print(f"Saved {out_md}")
    return 0


if __name__ == "__main__":
    raise SystemExit(main())

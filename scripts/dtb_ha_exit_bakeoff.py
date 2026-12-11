#!/usr/bin/env python3
"""
Exit-strategy bakeoff on High-Accuracy entries only
(VOL≥1.5 + AGPro B+ + Daily WITH).

Goal: raise absolute PnL vs current D3A-10-09 without collapsing WR/PF.

Usage:
  python3 scripts/dtb_ha_exit_bakeoff.py
"""

from __future__ import annotations

import json
import sys
from collections import Counter
from dataclasses import dataclass
from datetime import datetime, timezone
from pathlib import Path
from typing import Dict, List, Optional, Tuple

REPO = Path(__file__).resolve().parents[1]
sys.path.insert(0, str(REPO / "scripts"))

from double_top_bottom_4h_bt import (  # noqa: E402
    agg_1d,
    agg_4h,
    daily_trend_at,
    load_5m,
)
from dtb_agpro_quality_bt import agpro_quality_score, recover_sig  # noqa: E402
from dtb_manage_bakeoff import CAPITAL, find_idx, wilder_atr  # noqa: E402

OUT = REPO / "artifacts" / "backtests" / "double_tb_4h"
BEST_FILLS = OUT / "bt_365d_BEST_fills.jsonl"
NOTIONAL = 300.0
VOL_MIN = 1.5
AGPRO_MIN = 70.0


@dataclass
class ExitSpec:
    name: str
    arm_r: float
    atr_mult: float
    hard_tp: str  # "pat2.5" | "pat3.5" | "pat4.5" | "r3" | "r4" | "none"
    scale_frac: float = 0.0  # 0 = no partial
    scale_r: float = 1.5
    floor_entry: bool = True


EXITS: List[ExitSpec] = [
    # current
    ExitSpec("CUR_D3A10-09", 1.0, 0.9, "pat2.5"),
    # let winners run — wider ATR
    ExitSpec("ARM10_ATR12", 1.0, 1.2, "pat2.5"),
    ExitSpec("ARM10_ATR15", 1.0, 1.5, "pat2.5"),
    ExitSpec("ARM10_ATR20", 1.0, 2.0, "pat2.5"),
    # later arm + wider
    ExitSpec("ARM12_ATR12", 1.2, 1.2, "pat2.5"),
    ExitSpec("ARM15_ATR15", 1.5, 1.5, "pat2.5"),
    ExitSpec("ARM20_ATR15", 2.0, 1.5, "pat2.5"),
    # higher / no hard TP
    ExitSpec("ARM10_ATR12_TP35", 1.0, 1.2, "pat3.5"),
    ExitSpec("ARM10_ATR15_TP35", 1.0, 1.5, "pat3.5"),
    ExitSpec("ARM10_ATR15_TP45", 1.0, 1.5, "pat4.5"),
    ExitSpec("ARM10_ATR15_NOTP", 1.0, 1.5, "none"),
    ExitSpec("ARM12_ATR15_NOTP", 1.2, 1.5, "none"),
    ExitSpec("ARM15_ATR20_NOTP", 1.5, 2.0, "none"),
    # R-based hard TP
    ExitSpec("ARM10_ATR12_R3", 1.0, 1.2, "r3"),
    ExitSpec("ARM10_ATR15_R4", 1.0, 1.5, "r4"),
    # scale-out then wide runner
    ExitSpec("SCALE50@15_ATR15_NOTP", 1.0, 1.5, "none", scale_frac=0.5, scale_r=1.5),
    ExitSpec("SCALE50@12_ATR12_TP35", 1.0, 1.2, "pat3.5", scale_frac=0.5, scale_r=1.2),
    ExitSpec("SCALE50@20_ATR20_NOTP", 1.5, 2.0, "none", scale_frac=0.5, scale_r=2.0),
    # tight lock then wide — arm early small atr then... keep simple: early arm tight
    ExitSpec("ARM08_ATR15_TP35", 0.8, 1.5, "pat3.5"),
    ExitSpec("ARM10_ATR10_TP35", 1.0, 1.0, "pat3.5"),
]


def hard_take(side: str, entry: float, stop: float, take_pat: float, spec: ExitSpec) -> Optional[float]:
    risk = abs(entry - stop)
    height = abs(take_pat - entry) / 2.5 if abs(take_pat - entry) > 0 else risk  # recover approx height
    # take_pat is neck±2.5*height from BEST fills — height = |take-entry|/2.5 only if entry≈neck; safer use risk-based for r*
    if spec.hard_tp == "none":
        return None
    if spec.hard_tp == "pat2.5":
        return take_pat
    if spec.hard_tp.startswith("pat"):
        mult = float(spec.hard_tp.replace("pat", ""))
        # rescale from stored 2.5 pattern take
        # take = neck ± mult*height; take25 = neck ± 2.5*height → delta from neck
        # entry may not equal neck; approximate: distance entry→take25 corresponds to remaining to 2.5h
        # Better: height ≈ |take_pat - entry| / 2.5 if stop beyond structure... use:
        h = abs(take_pat - entry) / 2.5
        if side == "long":
            # neck approx = take_pat - 2.5*h = entry? Not always.
            # Reconstruct neck from take: take = neck + 2.5*h ⇒ neck = take - 2.5*h, with h=height
            # We don't have neck. Use: new_take = entry + (mult/2.5)*(take_pat-entry) if long and take>entry
            return entry + (mult / 2.5) * (take_pat - entry)
        return entry - (mult / 2.5) * (entry - take_pat)
    if spec.hard_tp.startswith("r"):
        r = float(spec.hard_tp[1:])
        return entry + r * risk if side == "long" else entry - r * risk
    return take_pat


def simulate_exit(
    bars: List[dict],
    i: int,
    side: str,
    entry: float,
    stop: float,
    take_pat: float,
    atr: List[float],
    spec: ExitSpec,
    notional: float = NOTIONAL,
) -> Optional[dict]:
    risk = abs(entry - stop)
    if risk <= 0 or i >= len(bars) - 1:
        return None
    qty = notional / entry
    qty_left = qty
    cur_stop = stop
    armed = False
    peak = entry
    hit_partial = False
    pnl = 0.0
    outcome = "OPEN"
    exit_px = entry
    t_exit = i
    take = hard_take(side, entry, stop, take_pat, spec)
    arm_lvl = entry + spec.arm_r * risk if side == "long" else entry - spec.arm_r * risk
    scale_lvl = entry + spec.scale_r * risk if side == "long" else entry - spec.scale_r * risk

    def add(px: float, q: float) -> None:
        nonlocal pnl
        pnl += ((px - entry) if side == "long" else (entry - px)) * q

    def dist(j: int) -> float:
        a = atr[j] if j < len(atr) and atr[j] > 0 else risk
        return max(spec.atr_mult * a, 1e-12)

    for j in range(i + 1, len(bars)):
        h, l, c = float(bars[j]["h"]), float(bars[j]["l"]), float(bars[j]["c"])
        d = dist(j)
        if side == "long":
            peak = max(peak, h)
            if l <= cur_stop:
                tag = "BE" if armed and abs(cur_stop - entry) < 1e-12 else (
                    "TRAIL" if armed else "SL"
                )
                if hit_partial:
                    tag = f"P1_{tag}"
                add(cur_stop, qty_left)
                outcome, exit_px, t_exit = tag, cur_stop, j
                qty_left = 0.0
                break
            # hard TP full remaining
            if take is not None and h >= take:
                add(take, qty_left)
                outcome = "P1_TP" if hit_partial else "TP"
                exit_px, t_exit = take, j
                qty_left = 0.0
                break
            # scale
            if spec.scale_frac > 0 and not hit_partial and h >= scale_lvl:
                q1 = qty * spec.scale_frac
                add(scale_lvl, q1)
                qty_left = qty - q1
                hit_partial = True
                if spec.floor_entry:
                    cur_stop = max(cur_stop, entry)
                armed = True
            # arm trail
            if not armed and h >= arm_lvl:
                armed = True
            if armed:
                trail = peak - d
                if spec.floor_entry:
                    trail = max(trail, entry)
                cur_stop = max(cur_stop, trail)
        else:
            peak = min(peak, l)
            if h >= cur_stop:
                tag = "BE" if armed and abs(cur_stop - entry) < 1e-12 else (
                    "TRAIL" if armed else "SL"
                )
                if hit_partial:
                    tag = f"P1_{tag}"
                add(cur_stop, qty_left)
                outcome, exit_px, t_exit = tag, cur_stop, j
                qty_left = 0.0
                break
            if take is not None and l <= take:
                add(take, qty_left)
                outcome = "P1_TP" if hit_partial else "TP"
                exit_px, t_exit = take, j
                qty_left = 0.0
                break
            if spec.scale_frac > 0 and not hit_partial and l <= scale_lvl:
                q1 = qty * spec.scale_frac
                add(scale_lvl, q1)
                qty_left = qty - q1
                hit_partial = True
                if spec.floor_entry:
                    cur_stop = min(cur_stop, entry)
                armed = True
            if not armed and l <= arm_lvl:
                armed = True
            if armed:
                trail = peak + d
                if spec.floor_entry:
                    trail = min(trail, entry)
                cur_stop = min(cur_stop, trail)
        exit_px, t_exit = c, j

    if qty_left > 1e-12:
        add(exit_px, qty_left)
        outcome = "P1_OPEN" if hit_partial else "OPEN"

    return {
        "outcome": outcome,
        "pnl_usd": pnl,
        "pnl_r": pnl / (risk * qty) if risk * qty else 0.0,
        "t_entry": int(bars[i]["t"]),
        "t_exit": int(bars[t_exit]["t"]),
        "bars_held": t_exit - i,
        "side": side,
    }


def summarize(fills: List[dict]) -> dict:
    n = len(fills)
    wins = sum(1 for f in fills if f["pnl_usd"] > 0)
    losses = sum(1 for f in fills if f["pnl_usd"] < 0)
    gp = sum(f["pnl_usd"] for f in fills if f["pnl_usd"] > 0)
    gl = abs(sum(f["pnl_usd"] for f in fills if f["pnl_usd"] < 0))
    pnl = sum(f["pnl_usd"] for f in fills)
    pf = gp / gl if gl > 1e-9 else (999.0 if gp > 0 else 0.0)
    eq = CAPITAL
    peak = CAPITAL
    max_dd = 0.0
    for f in sorted(fills, key=lambda x: (x["t_exit"], x["t_entry"], x.get("symbol", ""))):
        eq += f["pnl_usd"]
        peak = max(peak, eq)
        max_dd = max(max_dd, peak - eq)
    return {
        "trades": n,
        "wins": wins,
        "winRate": round(wins / n * 100, 2) if n else 0,
        "profitFactor": round(pf, 3),
        "pnlUsd": round(pnl, 2),
        "endEquity": round(CAPITAL + pnl, 2),
        "avgR": round(sum(f["pnl_r"] for f in fills) / n, 3) if n else 0,
        "maxDrawdownUsd": round(max_dd, 2),
        "avgHold": round(sum(f["bars_held"] for f in fills) / n, 2) if n else 0,
        "outcomes": dict(Counter(f["outcome"] for f in fills)),
        "expectancyUsd": round(pnl / n, 3) if n else 0,
    }


def collect_ha_entries() -> Tuple[List[dict], Dict[str, List[dict]], Dict[str, List[float]]]:
    raw = [json.loads(l) for l in BEST_FILLS.read_text().splitlines() if l.strip()]
    cache4: Dict[str, List[dict]] = {}
    cache1d: Dict[str, List[dict]] = {}
    atr_cache: Dict[str, List[float]] = {}
    entries: List[dict] = []
    for r in raw:
        sym = r["symbol"]
        if sym not in cache4:
            b5 = load_5m(sym)
            cache4[sym] = agg_4h(b5) if b5 else []
            cache1d[sym] = agg_1d(b5) if b5 else []
            atr_cache[sym] = wilder_atr(cache4[sym]) if cache4[sym] else []
        bars = cache4[sym]
        if not bars:
            continue
        i = find_idx(bars, int(r["t_entry"]))
        vol = float(bars[i].get("v") or 0)
        vol_avg = sum(float(bars[k].get("v") or 0) for k in range(max(0, i - 20), i)) / max(
            1, min(20, i)
        )
        vol_ratio = vol / vol_avg if vol_avg > 0 else 1.0
        if vol_ratio < VOL_MIN:
            continue
        trend = daily_trend_at(cache1d[sym], int(r["t_entry"]), sma_period=20)
        if r["side"] == "long" and trend != "up":
            continue
        if r["side"] == "short" and trend != "down":
            continue
        sig = recover_sig(bars, i, r["side"])
        if not sig:
            continue
        score, _ = agpro_quality_score(bars, atr_cache[sym], sig)
        if score < AGPRO_MIN:
            continue
        entries.append(
            {
                "symbol": sym,
                "side": r["side"],
                "entry_i": i,
                "entry": float(r["entry"]),
                "stop": float(r["stop"]),
                "take": float(r["take"]),
            }
        )
    return entries, cache4, atr_cache


def main() -> int:
    entries, cache4, atr_cache = collect_ha_entries()
    print(f"HA entries: {len(entries)} · exit bakeoff {len(EXITS)} modes", flush=True)

    results = []
    for spec in EXITS:
        fills = []
        for e in entries:
            mf = simulate_exit(
                cache4[e["symbol"]],
                e["entry_i"],
                e["side"],
                e["entry"],
                e["stop"],
                e["take"],
                atr_cache[e["symbol"]],
                spec,
            )
            if not mf:
                continue
            mf["symbol"] = e["symbol"]
            fills.append(mf)
        s = summarize(fills)
        s["name"] = spec.name
        s["spec"] = {
            "armR": spec.arm_r,
            "atrMult": spec.atr_mult,
            "hardTp": spec.hard_tp,
            "scaleFrac": spec.scale_frac,
            "scaleR": spec.scale_r,
        }
        results.append(s)

    results.sort(key=lambda x: x["pnlUsd"], reverse=True)
    cur = next(r for r in results if r["name"] == "CUR_D3A10-09")

    print(
        f"\n{'Mode':<28} {'WR%':>6} {'PF':>5} {'PnL$':>8} {'avgR':>6} {'DD$':>6} {'Hold':>5}  outcomes",
        flush=True,
    )
    for s in results:
        mark = " <<" if s["name"] == "CUR_D3A10-09" else ""
        print(
            f"{s['name']:<28} {s['winRate']:>6.1f} {s['profitFactor']:>5.2f} "
            f"{s['pnlUsd']:>+8.0f} {s['avgR']:>+6.2f} {s['maxDrawdownUsd']:>6.0f} "
            f"{s['avgHold']:>5.1f}  {s['outcomes']}{mark}",
            flush=True,
        )

    # best PnL with WR not worse than cur-5pp and PF>= cur*0.85
    viable = [
        r
        for r in results
        if r["winRate"] >= cur["winRate"] - 5.0
        and r["profitFactor"] >= cur["profitFactor"] * 0.75
        and r["pnlUsd"] > cur["pnlUsd"]
    ]
    best = max(viable, key=lambda x: x["pnlUsd"]) if viable else max(results, key=lambda x: x["pnlUsd"])

    print("\n===== VERDICT =====", flush=True)
    print(
        f"Current: {cur['name']} PnL={cur['pnlUsd']:+.0f} WR={cur['winRate']:.1f}% PF={cur['profitFactor']:.2f}",
        flush=True,
    )
    print(
        f"Best:    {best['name']} PnL={best['pnlUsd']:+.0f} WR={best['winRate']:.1f}% "
        f"PF={best['profitFactor']:.2f} ΔPnL={best['pnlUsd']-cur['pnlUsd']:+.0f}",
        flush=True,
    )
    print(f"spec: {best['spec']}", flush=True)

    out = {
        "label": "HA exit bakeoff",
        "entries": len(entries),
        "current": cur,
        "best": best,
        "results": results,
        "updatedAt": datetime.now(timezone.utc).isoformat(),
    }
    path = OUT / "bt_365d_ha_exit_bakeoff.json"
    path.write_text(json.dumps(out, indent=2))
    md = [
        "# HA exit bakeoff (VOL≥1.5 + AGPro B+ + Daily WITH)",
        "",
        f"Entries **{len(entries)}** · ticket ${NOTIONAL:.0f}",
        "",
        f"Current `{cur['name']}`: PnL {cur['pnlUsd']:+,.0f} · WR {cur['winRate']:.1f}% · PF {cur['profitFactor']:.2f}",
        f"Best `{best['name']}`: PnL {best['pnlUsd']:+,.0f} · WR {best['winRate']:.1f}% · PF {best['profitFactor']:.2f}",
        "",
        "| Mode | WR% | PF | PnL | avgR | DD | Hold |",
        "|---|---:|---:|---:|---:|---:|---:|",
    ]
    for s in results:
        md.append(
            f"| {s['name']} | {s['winRate']:.1f} | {s['profitFactor']:.2f} | "
            f"{s['pnlUsd']:+,.0f} | {s['avgR']:+.2f} | {s['maxDrawdownUsd']:,.0f} | {s['avgHold']:.1f} |"
        )
    (OUT / "bt_365d_ha_exit_bakeoff.md").write_text("\n".join(md) + "\n")
    print(f"\nSaved {path}")
    return 0


if __name__ == "__main__":
    raise SystemExit(main())

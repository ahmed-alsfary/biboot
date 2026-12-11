#!/usr/bin/env python3
"""
Strategy 1 dual-TF: merge H4 + H1 entries (VOL≥1.3 + AGPro≥60 + Daily WITH).

- H4: reuse locked high-accuracy probes from BEST → HA filter
- H1: filter existing H1 D3A fills with same HA stack, resimulate D3A-10-09
- Merge: keep all non-overlapping H4 first, then add H1 only when symbol is free
- Sizing: fixed $300 + compound 10%

Usage:
  PYTHONUNBUFFERED=1 python3 scripts/dtb_h4h1_ha_merge_bt.py
"""

from __future__ import annotations

import json
import sys
from collections import Counter, defaultdict
from datetime import datetime, timezone
from pathlib import Path
from typing import Dict, List, Optional, Tuple

REPO = Path(__file__).resolve().parents[1]
sys.path.insert(0, str(REPO / "scripts"))

from double_top_bottom_4h_bt import (  # noqa: E402
    agg_1d,
    agg_1h,
    agg_4h,
    daily_trend_at,
    detect_double_bottom,
    detect_double_top,
    find_swings,
    load_5m,
    resolve_quality_entry,
)
from dtb_agpro_quality_bt import agpro_quality_score, recover_sig  # noqa: E402
from dtb_h1_year_bt import (  # noqa: E402
    MAX_AFTER_I2,
    MAX_SEP,
    MIN_SEP,
    RETEST_BARS,
    SWING_LOOKBACK,
    compound_replay,
    month_key,
    summarize_fills,
)
from dtb_manage_bakeoff import find_idx, simulate_mode, wilder_atr  # noqa: E402

OUT4 = REPO / "artifacts" / "backtests" / "double_tb_4h"
OUT1 = REPO / "artifacts" / "backtests" / "double_tb_1h"
OUT_DUAL = REPO / "artifacts" / "backtests" / "double_tb_h4h1"
OUT_DUAL.mkdir(parents=True, exist_ok=True)

BEST_H4 = OUT4 / "bt_365d_BEST_fills.jsonl"
H1_BASE = OUT1 / "bt_365d_H1_D3A1009_compound_fills.jsonl"

CAPITAL = 3000.0
NOTIONAL = 300.0
RISK_FRAC = 0.10
MODE = "D3A-10-09"
VOL_MIN = 1.3
AGPRO_MIN = 60.0


def build_h4_ha() -> Tuple[List[dict], Counter]:
    raw = [json.loads(l) for l in BEST_H4.read_text().splitlines() if l.strip()]
    cache4: Dict[str, List[dict]] = {}
    cache1d: Dict[str, List[dict]] = {}
    atr_cache: Dict[str, List[float]] = {}
    probes: List[dict] = []
    rejected: Counter = Counter()

    for r in raw:
        sym = r["symbol"]
        if sym not in cache4:
            b5 = load_5m(sym)
            cache4[sym] = agg_4h(b5) if b5 else []
            cache1d[sym] = agg_1d(b5) if b5 else []
            atr_cache[sym] = wilder_atr(cache4[sym]) if cache4[sym] else []
        bars = cache4[sym]
        if not bars:
            rejected["no_bars"] += 1
            continue
        i = find_idx(bars, int(r["t_entry"]))
        vol = float(bars[i].get("v") or 0)
        vol_avg = sum(float(bars[k].get("v") or 0) for k in range(max(0, i - 20), i)) / max(
            1, min(20, i)
        )
        vol_ratio = vol / vol_avg if vol_avg > 0 else 1.0
        if vol_ratio < VOL_MIN:
            rejected["vol"] += 1
            continue
        sig = recover_sig(bars, i, r["side"])
        if not sig:
            rejected["no_sig"] += 1
            continue
        agpro, _ = agpro_quality_score(bars, atr_cache[sym], sig)
        if agpro < AGPRO_MIN:
            rejected["agpro"] += 1
            continue
        trend = daily_trend_at(cache1d[sym], int(r["t_entry"]), sma_period=20)
        if r["side"] == "long" and trend != "up":
            rejected["daily"] += 1
            continue
        if r["side"] == "short" and trend != "down":
            rejected["daily"] += 1
            continue
        mf = simulate_mode(
            MODE,
            bars,
            i,
            r["side"],
            float(r["entry"]),
            float(r["stop"]),
            float(r["take"]),
            atr=atr_cache.get(sym),
            notional=1.0,
        )
        if not mf:
            rejected["sim"] += 1
            continue
        probes.append(
            {
                "symbol": sym,
                "side": r["side"],
                "tf": "4h",
                "t_entry": mf.t_entry,
                "t_exit": mf.t_exit,
                "outcome": mf.outcome,
                "pnl_per_usd": mf.pnl_usd,
                "pnl_r": mf.pnl_r,
                "bars_held": mf.bars_held,
                "agpro": agpro,
                "vol_ratio": round(vol_ratio, 3),
                "daily_trend": trend,
            }
        )
    return probes, rejected


def recover_h1(bars: List[dict], entry_i: int, side: str) -> Optional[dict]:
    highs, lows = find_swings(bars)
    det_kw = dict(
        tol=0.018,
        min_sep=MIN_SEP,
        max_sep=MAX_SEP,
        max_after_i2=MAX_AFTER_I2,
        swing_lookback=SWING_LOOKBACK,
    )
    for bi in range(entry_i, max(60, entry_i - 50), -1):
        sig = (
            detect_double_bottom(bars, bi, lows, **det_kw)
            if side == "long"
            else detect_double_top(bars, bi, highs, **det_kw)
        )
        if sig and sig["side"] == side and int(sig["break_i"]) <= entry_i:
            return sig
    return None


def build_h1_ha() -> Tuple[List[dict], Counter]:
    raw = [json.loads(l) for l in H1_BASE.read_text().splitlines() if l.strip()]
    seen = set()
    rows = []
    for r in raw:
        k = (r["symbol"], r["t_entry"], r["side"])
        if k in seen:
            continue
        seen.add(k)
        rows.append(r)

    cache1: Dict[str, List[dict]] = {}
    atr_c: Dict[str, List[float]] = {}
    d1: Dict[str, List[dict]] = {}
    probes: List[dict] = []
    rej: Counter = Counter()

    for n, r in enumerate(rows, 1):
        sym = r["symbol"]
        if sym not in cache1:
            b5 = load_5m(sym)
            cache1[sym] = agg_1h(b5) if b5 else []
            atr_c[sym] = wilder_atr(cache1[sym]) if cache1[sym] else []
            d1[sym] = agg_1d(b5) if b5 else []
        bars = cache1[sym]
        if not bars:
            rej["no_bars"] += 1
            continue
        i = find_idx(bars, int(r["t_entry"]))
        vol = float(bars[i].get("v") or 0)
        vol_avg = sum(float(bars[k].get("v") or 0) for k in range(max(0, i - 20), i)) / max(
            1, min(20, i)
        )
        vol_ratio = vol / vol_avg if vol_avg > 0 else 1.0
        if vol_ratio < VOL_MIN:
            rej["vol"] += 1
            continue
        sig = recover_h1(bars, i, r["side"])
        if not sig:
            rej["no_sig"] += 1
            continue
        score, _ = agpro_quality_score(bars, atr_c[sym], sig)
        if score < AGPRO_MIN:
            rej["agpro"] += 1
            continue
        trend = daily_trend_at(d1[sym], int(r["t_entry"]), sma_period=20)
        if r["side"] == "long" and trend != "up":
            rej["daily"] += 1
            continue
        if r["side"] == "short" and trend != "down":
            rej["daily"] += 1
            continue
        resolved = resolve_quality_entry(bars, sig, retest_bars=RETEST_BARS, retest_only=True)
        if not resolved:
            rej["retest"] += 1
            continue
        entry_i, entry, entry_mode = resolved
        if abs(int(bars[entry_i]["t"]) - int(r["t_entry"])) > 2 * 3600 * 1000:
            entry_i = i
            entry = float(bars[i]["c"])
            entry_mode = "retest"
        sl_buffer = 0.003
        tp_mult = 2.5
        rr_fallback = 2.5
        neck = float(sig["neck"])
        height = float(sig["height"])
        if r["side"] == "long":
            stop = float(sig["trough"]) * (1 - sl_buffer)
            if entry_mode == "retest":
                stop = min(stop, float(bars[entry_i]["l"]) * (1 - sl_buffer))
            take = neck + height * tp_mult
            if take <= entry:
                take = entry + rr_fallback * (entry - stop)
        else:
            stop = float(sig["peak"]) * (1 + sl_buffer)
            if entry_mode == "retest":
                stop = max(stop, float(bars[entry_i]["h"]) * (1 + sl_buffer))
            take = neck - height * tp_mult
            if take >= entry:
                take = entry - rr_fallback * (stop - entry)
        risk = abs(entry - stop)
        if risk <= 0 or risk / entry > 0.08:
            if r["side"] == "long":
                stop = entry * (1 - 0.035)
                take = max(take, entry + rr_fallback * (entry - stop))
            else:
                stop = entry * (1 + 0.035)
                take = min(take, entry - rr_fallback * (stop - entry))
        mf = simulate_mode(
            MODE,
            bars,
            entry_i,
            r["side"],
            entry,
            stop,
            take,
            atr=atr_c[sym],
            notional=1.0,
        )
        if not mf:
            rej["sim"] += 1
            continue
        probes.append(
            {
                "symbol": sym,
                "side": r["side"],
                "tf": "1h",
                "t_entry": mf.t_entry,
                "t_exit": mf.t_exit,
                "outcome": mf.outcome,
                "pnl_per_usd": mf.pnl_usd,
                "pnl_r": mf.pnl_r,
                "bars_held": mf.bars_held,
                "agpro": score,
                "vol_ratio": round(vol_ratio, 3),
                "daily_trend": trend,
            }
        )
        if n % 1000 == 0:
            print(
                f"… H1 screened {n}/{len(rows)} · keep {len(probes)} · rej {dict(rej)}",
                flush=True,
            )
    return probes, rej


def merge_h4_priority(h4: List[dict], h1: List[dict]) -> Tuple[List[dict], dict]:
    """Keep all non-overlapping H4, then add H1 only when symbol free."""
    selected: List[dict] = []
    busy: Dict[str, int] = {}
    skipped_h1_overlap = 0

    for p in sorted(h4, key=lambda x: (x["t_entry"], x["t_exit"], x["symbol"])):
        sym = p["symbol"]
        if p["t_entry"] < busy.get(sym, 0):
            continue  # rare within H4 set
        selected.append(p)
        busy[sym] = max(busy.get(sym, 0), p["t_exit"])

    h4_n = len(selected)
    for p in sorted(h1, key=lambda x: (x["t_entry"], x["t_exit"], x["symbol"])):
        sym = p["symbol"]
        if p["t_entry"] < busy.get(sym, 0):
            skipped_h1_overlap += 1
            continue
        selected.append(p)
        busy[sym] = max(busy.get(sym, 0), p["t_exit"])

    selected.sort(key=lambda x: (x["t_entry"], x["t_exit"], x["symbol"]))
    return selected, {
        "h4Kept": h4_n,
        "h1Added": len(selected) - h4_n,
        "h1SkippedOverlap": skipped_h1_overlap,
        "total": len(selected),
    }


def tf_breakdown(fills: List[dict]) -> dict:
    by = defaultdict(list)
    for f in fills:
        by[f.get("tf", "?")].append(f)
    out = {}
    for tf, rows in by.items():
        wins = sum(1 for f in rows if f["pnl_usd"] > 0)
        out[tf] = {
            "trades": len(rows),
            "winRate": round(wins / len(rows) * 100, 2) if rows else 0,
            "pnlUsd": round(sum(f["pnl_usd"] for f in rows), 2),
        }
    return out


def main() -> int:
    print("=== Dual TF HA-strict · H4 + H1 · D3A-10-09 ===", flush=True)
    print("Building H4 HA…", flush=True)
    h4, rej4 = build_h4_ha()
    print(f"H4 HA: {len(h4)} · rejected {dict(rej4)}", flush=True)

    print("Building H1 HA (filter base fills)…", flush=True)
    h1, rej1 = build_h1_ha()
    print(f"H1 HA: {len(h1)} · rejected {dict(rej1)}", flush=True)

    merged, merge_meta = merge_h4_priority(h4, h1)
    print(f"Merged: {merge_meta}", flush=True)

    fixed_fills = [
        {**p, "notional": NOTIONAL, "pnl_usd": p["pnl_per_usd"] * NOTIONAL} for p in merged
    ]
    fixed = summarize_fills(fixed_fills, CAPITAL)
    # summarize_fills may require bars_held — present
    comp_fills, comp = compound_replay(merged, CAPITAL, RISK_FRAC)

    # also persist standalone H1 HA fills for reuse
    h1_fixed = [{**p, "notional": NOTIONAL, "pnl_usd": p["pnl_per_usd"] * NOTIONAL} for p in h1]
    h1_sum = summarize_fills(h1_fixed, CAPITAL)
    _, h1_comp = compound_replay(h1, CAPITAL, RISK_FRAC)
    with (OUT1 / "bt_365d_H1_HA_strict_compound_fills.jsonl").open("w") as fh:
        for f in [{**p, "notional": NOTIONAL, "pnl_usd": p["pnl_per_usd"] * NOTIONAL} for p in h1]:
            fh.write(json.dumps(f, default=float) + "\n")
    OUT1.joinpath("bt_365d_H1_HA_strict.json").write_text(
        json.dumps(
            {
                "label": "H1 HA-strict VOL≥1.5 + AGPro B+ + Daily WITH + D3A-10-09",
                "method": "filter existing H1 D3A fills then resimulate",
                "fixed": h1_sum,
                "compound": {
                    "endEquity": h1_comp["endEquity"],
                    "pnlTotal": h1_comp["pnlTotal"],
                    "maxDrawdownUsd": h1_comp["maxDrawdownUsd"],
                    "maxConcurrentOpens": h1_comp["maxConcurrentOpens"],
                    "months": h1_comp["months"],
                },
                "rejected": dict(rej1),
                "updatedAt": datetime.now(timezone.utc).isoformat(),
            },
            indent=2,
        )
    )

    payload = {
        "label": "H4+H1 HA-strict · VOL≥1.5 + AGPro B+ + Daily WITH · D3A-10-09",
        "timeframes": ["4h", "1h"],
        "mergePolicy": "H4_first_then_H1_nonoverlap_same_symbol",
        "filters": {"volMin": VOL_MIN, "agproMin": AGPRO_MIN, "dailyTrend": "WITH"},
        "manage": MODE,
        "capital": CAPITAL,
        "merge": merge_meta,
        "rejected": {"h4": dict(rej4), "h1": dict(rej1)},
        "fixed": fixed,
        "fixedByTf": tf_breakdown(fixed_fills),
        "compound": {
            "endEquity": comp["endEquity"],
            "pnlTotal": comp["pnlTotal"],
            "maxDrawdownUsd": comp["maxDrawdownUsd"],
            "maxConcurrentOpens": comp["maxConcurrentOpens"],
            "months": comp["months"],
        },
        "compare": {
            "h4Only": {"trades": len(h4), "note": "HA-strict locked prior"},
            "h1Only": {"trades": len(h1), "fixedWR": h1_sum["winRate"], "compoundEnd": h1_comp["endEquity"]},
        },
        "updatedAt": datetime.now(timezone.utc).isoformat(),
    }
    out_json = OUT_DUAL / "bt_365d_HA_strict_H4H1.json"
    out_json.write_text(json.dumps(payload, indent=2))

    md = [
        "# Dual TF · H4 + H1 · HA-strict",
        "",
        "فلاتر: VOL≥1.5 + AGPro≥70 + Daily WITH · Manage **D3A-10-09**",
        "دمج: كل صفقات H4 أولاً، ثم H1 إن لم يتداخل نفس الرمز.",
        "",
        f"Fixed: n=**{fixed['trades']}** · WR **{fixed['winRate']:.1f}%** · "
        f"PF **{fixed['profitFactor']:.2f}** · PnL **{fixed['pnlUsd']:+,.0f}** · "
        f"DD ${fixed['maxDrawdownUsd']:,.0f}",
        "",
        f"By TF (fixed): {json.dumps(payload['fixedByTf'])}",
        "",
        f"Compound: End **${comp['endEquity']:,.2f}** · PnL **{comp['pnlTotal']:+,.2f}** · "
        f"DD ${comp['maxDrawdownUsd']:,.2f} · concurrent {comp['maxConcurrentOpens']}",
        "",
        f"Merge meta: {merge_meta}",
        "",
        "| الشهر | بداية | N | WR% | PnL | نهاية |",
        "|---|---:|---:|---:|---:|---:|",
    ]
    for m in comp["months"]:
        md.append(
            f"| {m['month']} | ${m['startEquity']:,.0f} | {m['trades']} | {m['winRate']:.1f} | "
            f"{m['pnlUsd']:+,.0f} | ${m['endEquity']:,.0f} |"
        )
    out_md = OUT_DUAL / "bt_365d_HA_strict_H4H1_monthly.md"
    out_md.write_text("\n".join(md) + "\n")

    with (OUT_DUAL / "bt_365d_HA_strict_H4H1_compound_fills.jsonl").open("w") as fh:
        for f in comp_fills:
            fh.write(json.dumps({k: f[k] for k in f if k != "parts"}, default=float) + "\n")

    # also mirror under 4h folder for strategy artifacts pointer convenience
    (OUT4 / "bt_365d_HA_strict_H4H1.json").write_text(json.dumps(payload, indent=2))
    (OUT4 / "bt_365d_HA_strict_H4H1_monthly.md").write_text("\n".join(md) + "\n")

    print("\n===== DUAL FIXED =====", flush=True)
    print(
        f"n={fixed['trades']} WR={fixed['winRate']:.1f}% PF={fixed['profitFactor']:.2f} "
        f"PnL={fixed['pnlUsd']:+.2f} DD=${fixed['maxDrawdownUsd']:.2f} "
        f"outcomes={fixed['outcomes']}",
        flush=True,
    )
    print(f"by TF: {payload['fixedByTf']}", flush=True)
    print("\n===== DUAL COMPOUND =====", flush=True)
    print(
        f"End ${comp['endEquity']:,.2f} · PnL {comp['pnlTotal']:+,.2f} · "
        f"DD ${comp['maxDrawdownUsd']:,.2f} · concurrent {comp['maxConcurrentOpens']}",
        flush=True,
    )
    for m in comp["months"]:
        print(
            f"  {m['month']} n={m['trades']:>3} WR={m['winRate']:5.1f} "
            f"PnL={m['pnlUsd']:+8.0f} {m['startEquity']:.0f}->{m['endEquity']:.0f}",
            flush=True,
        )
    print("Saved", out_json, flush=True)
    return 0


if __name__ == "__main__":
    raise SystemExit(main())

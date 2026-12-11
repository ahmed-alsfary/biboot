#!/usr/bin/env python3
"""
Year backtest: BEST + D3A-10-09 + high-accuracy entry stack
  VOL_BREAK ≥ 1.5× · AGPro score ≥ 70 (B+) · Daily trend WITH

Fixed $300 + compound 10% + monthly.

Usage:
  python3 scripts/dtb_high_accuracy_year_bt.py
"""

from __future__ import annotations

import json
import sys
from collections import Counter, defaultdict
from datetime import datetime, timezone
from pathlib import Path
from typing import Dict, List, Tuple

REPO = Path(__file__).resolve().parents[1]
sys.path.insert(0, str(REPO / "scripts"))

from double_top_bottom_4h_bt import (  # noqa: E402
    agg_1d,
    agg_4h,
    daily_trend_at,
    load_5m,
)
from dtb_agpro_quality_bt import agpro_quality_score, recover_sig  # noqa: E402
from dtb_manage_bakeoff import CAPITAL, find_idx, simulate_mode, wilder_atr  # noqa: E402

OUT = REPO / "artifacts" / "backtests" / "double_tb_4h"
BEST_FILLS = OUT / "bt_365d_BEST_fills.jsonl"
MODE = "D3A-10-09"
NOTIONAL = 300.0
RISK_FRAC = 0.10
VOL_MIN = 1.5
AGPRO_MIN = 70.0


def month_key(ms: int) -> str:
    return datetime.fromtimestamp(ms / 1000, tz=timezone.utc).strftime("%Y-%m")


def passes(side: str, vol_ratio: float, agpro: float, trend: str) -> bool:
    if vol_ratio < VOL_MIN:
        return False
    if agpro < AGPRO_MIN:
        return False
    if side == "long" and trend != "up":
        return False
    if side == "short" and trend != "down":
        return False
    return True


def summarize(fills: List[dict], capital: float = CAPITAL) -> dict:
    n = len(fills)
    wins = sum(1 for f in fills if f["pnl_usd"] > 0)
    losses = sum(1 for f in fills if f["pnl_usd"] < 0)
    gp = sum(f["pnl_usd"] for f in fills if f["pnl_usd"] > 0)
    gl = abs(sum(f["pnl_usd"] for f in fills if f["pnl_usd"] < 0))
    pnl = sum(f["pnl_usd"] for f in fills)
    pf = gp / gl if gl > 1e-9 else (999.0 if gp > 0 else 0.0)
    eq = capital
    peak = capital
    max_dd = 0.0
    for f in sorted(fills, key=lambda x: (x["t_exit"], x["t_entry"], x["symbol"])):
        eq += f["pnl_usd"]
        peak = max(peak, eq)
        max_dd = max(max_dd, peak - eq)
    return {
        "trades": n,
        "wins": wins,
        "losses": losses,
        "winRate": round(wins / n * 100, 2) if n else 0,
        "profitFactor": round(pf, 3),
        "pnlUsd": round(pnl, 2),
        "endEquity": round(capital + pnl, 2),
        "avgR": round(sum(f["pnl_r"] for f in fills) / n, 3) if n else 0,
        "maxDrawdownUsd": round(max_dd, 2),
        "outcomes": dict(Counter(f["outcome"] for f in fills)),
        "longs": sum(1 for f in fills if f["side"] == "long"),
        "shorts": sum(1 for f in fills if f["side"] == "short"),
        "expectancyUsd": round(pnl / n, 3) if n else 0,
    }


def compound(probes: List[dict]) -> Tuple[List[dict], dict]:
    equity = CAPITAL
    peak = equity
    max_dd = 0.0
    open_tr: List[dict] = []
    fills: List[dict] = []
    max_conc = 0

    def close_due(ts: int) -> None:
        nonlocal equity, peak, max_dd
        due = sorted(
            [t for t in open_tr if t["t_exit"] <= ts],
            key=lambda x: (x["t_exit"], x["t_entry"], x["symbol"]),
        )
        open_tr[:] = [t for t in open_tr if t["t_exit"] > ts]
        for t in due:
            equity += t["pnl_usd"]
            peak = max(peak, equity)
            max_dd = max(max_dd, peak - equity)
            fills.append(t)

    for p in sorted(probes, key=lambda x: (x["t_entry"], x["t_exit"], x["symbol"])):
        close_due(p["t_entry"])
        notional = max(10.0, equity * RISK_FRAC)
        open_tr.append(
            {
                **{
                    k: p[k]
                    for k in (
                        "symbol",
                        "side",
                        "t_entry",
                        "t_exit",
                        "outcome",
                        "pnl_r",
                        "agpro",
                        "vol_ratio",
                        "daily_trend",
                    )
                },
                "notional": round(notional, 4),
                "pnl_usd": p["pnl_per_usd"] * notional,
            }
        )
        max_conc = max(max_conc, len(open_tr))
    if open_tr:
        close_due(max(t["t_exit"] for t in open_tr))
    fills.sort(key=lambda x: (x["t_exit"], x["t_entry"], x["symbol"]))

    by_m: Dict[str, List[dict]] = defaultdict(list)
    for f in fills:
        by_m[month_key(f["t_exit"])].append(f)
    months = []
    eq = CAPITAL
    start_eq: Dict[str, float] = {}
    for f in fills:
        mk = month_key(f["t_exit"])
        if mk not in start_eq:
            start_eq[mk] = eq
        eq += f["pnl_usd"]
    for mk in sorted(by_m):
        rows = by_m[mk]
        m_pnl = sum(f["pnl_usd"] for f in rows)
        wins = sum(1 for f in rows if f["pnl_usd"] > 0)
        months.append(
            {
                "month": mk,
                "trades": len(rows),
                "wins": wins,
                "losses": sum(1 for f in rows if f["pnl_usd"] < 0),
                "winRate": round(wins / len(rows) * 100, 1),
                "pnlUsd": round(m_pnl, 2),
                "avgNotional": round(sum(f["notional"] for f in rows) / len(rows), 2),
                "avgAgpro": round(sum(f["agpro"] for f in rows) / len(rows), 1),
                "startEquity": round(start_eq[mk], 2),
                "endEquity": round(start_eq[mk] + m_pnl, 2),
                "longs": sum(1 for f in rows if f["side"] == "long"),
                "shorts": sum(1 for f in rows if f["side"] == "short"),
                "outcomes": dict(Counter(f["outcome"] for f in rows)),
            }
        )
    return fills, {
        "endEquity": round(equity, 2),
        "pnlTotal": round(equity - CAPITAL, 2),
        "maxDrawdownUsd": round(max_dd, 2),
        "maxConcurrentOpens": max_conc,
        "months": months,
    }


def main() -> int:
    raw = [json.loads(l) for l in BEST_FILLS.read_text().splitlines() if l.strip()]
    print(
        f"High-accuracy stack · VOL≥{VOL_MIN} + AGPro≥{AGPRO_MIN} + Daily WITH · "
        f"{MODE} · {len(raw)} BEST entries",
        flush=True,
    )

    cache4: Dict[str, List[dict]] = {}
    cache1d: Dict[str, List[dict]] = {}
    atr_cache: Dict[str, List[float]] = {}
    probes: List[dict] = []
    rejected = Counter()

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
        trend = daily_trend_at(cache1d[sym], int(r["t_entry"]), sma_period=20)
        sig = recover_sig(bars, i, r["side"])
        if not sig:
            rejected["no_sig"] += 1
            continue
        agpro, parts = agpro_quality_score(bars, atr_cache[sym], sig)

        if vol_ratio < VOL_MIN:
            rejected["vol"] += 1
            continue
        if agpro < AGPRO_MIN:
            rejected["agpro"] += 1
            continue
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
                "t_entry": mf.t_entry,
                "t_exit": mf.t_exit,
                "outcome": mf.outcome,
                "pnl_per_usd": mf.pnl_usd,
                "pnl_r": mf.pnl_r,
                "agpro": agpro,
                "vol_ratio": round(vol_ratio, 3),
                "daily_trend": trend,
                "parts": parts,
            }
        )

    print(f"Accepted {len(probes)} · rejected {dict(rejected)}", flush=True)

    fixed_fills = [
        {
            **p,
            "pnl_usd": p["pnl_per_usd"] * NOTIONAL,
            "notional": NOTIONAL,
        }
        for p in probes
    ]
    fixed = summarize(fixed_fills)
    comp_fills, comp = compound(probes)

    payload = {
        "label": "VOL≥1.5 + AGPro B+ + Daily WITH · D3A-10-09",
        "filters": {"volMin": VOL_MIN, "agproMin": AGPRO_MIN, "dailyTrend": "WITH"},
        "manage": MODE,
        "capital": CAPITAL,
        "rejected": dict(rejected),
        "fixed": fixed,
        "compound": {
            **{k: comp[k] for k in ("endEquity", "pnlTotal", "maxDrawdownUsd", "maxConcurrentOpens")},
            "months": comp["months"],
            "aggregateLikeFixed": summarize(
                [
                    {
                        "symbol": f["symbol"],
                        "side": f["side"],
                        "t_entry": f["t_entry"],
                        "t_exit": f["t_exit"],
                        "outcome": f["outcome"],
                        "pnl_usd": f["pnl_usd"],
                        "pnl_r": f["pnl_r"],
                    }
                    for f in comp_fills
                ]
            ),
        },
        "compareBase": {
            "fixedPnl": 8367.61,
            "fixedWR": 61.0,
            "compoundEnd": 41920.03,
        },
        "updatedAt": datetime.now(timezone.utc).isoformat(),
    }
    path = OUT / "bt_365d_high_accuracy_VOL15_AGPROB_DAILY.json"
    path.write_text(json.dumps(payload, indent=2))

    md = [
        "# High accuracy · VOL≥1.5 + AGPro B+ + Daily WITH",
        "",
        f"Manage **{MODE}** · Start ${CAPITAL:,.0f}",
        "",
        f"Fixed ${NOTIONAL:.0f}: n=**{fixed['trades']}** · WR **{fixed['winRate']:.1f}%** · "
        f"PF **{fixed['profitFactor']:.2f}** · PnL **{fixed['pnlUsd']:+,.0f}** · "
        f"DD ${fixed['maxDrawdownUsd']:,.0f} · L/S {fixed['longs']}/{fixed['shorts']}",
        "",
        f"Compound 10%: End **${comp['endEquity']:,.2f}** · PnL **{comp['pnlTotal']:+,.2f}** · "
        f"DD ${comp['maxDrawdownUsd']:,.2f} · concurrent {comp['maxConcurrentOpens']}",
        "",
        "| الشهر | بداية | N | WR% | L/S | avgScore | PnL | نهاية |",
        "|---|---:|---:|---:|---:|---:|---:|---:|",
    ]
    for m in comp["months"]:
        md.append(
            f"| {m['month']} | ${m['startEquity']:,.0f} | {m['trades']} | {m['winRate']:.1f} | "
            f"{m['longs']}/{m['shorts']} | {m['avgAgpro']:.0f} | {m['pnlUsd']:+,.0f} | "
            f"${m['endEquity']:,.0f} |"
        )
    md_path = OUT / "bt_365d_high_accuracy_VOL15_AGPROB_DAILY_monthly.md"
    md_path.write_text("\n".join(md) + "\n")

    with (OUT / "bt_365d_high_accuracy_VOL15_AGPROB_DAILY_compound_fills.jsonl").open("w") as fh:
        for f in comp_fills:
            fh.write(json.dumps(f, default=float) + "\n")

    print("\n===== FIXED =====", flush=True)
    print(
        f"n={fixed['trades']} WR={fixed['winRate']:.1f}% PF={fixed['profitFactor']:.2f} "
        f"PnL={fixed['pnlUsd']:+.2f} End=${fixed['endEquity']:.2f} DD=${fixed['maxDrawdownUsd']:.2f} "
        f"L/S={fixed['longs']}/{fixed['shorts']}",
        flush=True,
    )
    print(f"outcomes: {fixed['outcomes']}", flush=True)
    print("\n===== COMPOUND =====", flush=True)
    print(
        f"End ${comp['endEquity']:,.2f} · PnL {comp['pnlTotal']:+,.2f} · "
        f"DD ${comp['maxDrawdownUsd']:,.2f} · concurrent {comp['maxConcurrentOpens']}",
        flush=True,
    )
    print(f"{'Month':<9} {'Start':>8} {'N':>4} {'WR%':>5} {'PnL':>9} {'End':>8}", flush=True)
    for m in comp["months"]:
        print(
            f"{m['month']:<9} {m['startEquity']:>8.0f} {m['trades']:>4} "
            f"{m['winRate']:>5.1f} {m['pnlUsd']:>+9.0f} {m['endEquity']:>8.0f}",
            flush=True,
        )
    print(f"\nSaved {path}")
    print(f"Saved {md_path}")
    return 0


if __name__ == "__main__":
    raise SystemExit(main())

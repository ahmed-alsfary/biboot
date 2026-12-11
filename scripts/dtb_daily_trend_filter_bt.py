#!/usr/bin/env python3
"""
Compare BEST H4 entries under daily-trend alignment filters.

Trend (causal): last closed daily bar close vs SMA(20)
  WITH     — long only if up, short only if down
  AGAINST  — long only if down, short only if up
  ALL      — no filter (baseline)

Manage: D3A-10-09 · fixed $300 + compound 10%

Usage:
  python3 scripts/dtb_daily_trend_filter_bt.py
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
from dtb_manage_bakeoff import (  # noqa: E402
    CAPITAL,
    find_idx,
    simulate_mode,
    wilder_atr,
)

OUT = REPO / "artifacts" / "backtests" / "double_tb_4h"
BEST_FILLS = OUT / "bt_365d_BEST_fills.jsonl"
MODE = "D3A-10-09"
NOTIONAL = 300.0
RISK_FRAC = 0.10
SMA = 20


def month_key(ms: int) -> str:
    return datetime.fromtimestamp(ms / 1000, tz=timezone.utc).strftime("%Y-%m")


def aligned(side: str, trend: str, policy: str) -> bool:
    if policy == "ALL":
        return True
    if trend == "flat":
        return False
    with_trend = (side == "long" and trend == "up") or (side == "short" and trend == "down")
    if policy == "WITH":
        return with_trend
    if policy == "AGAINST":
        return not with_trend
    raise ValueError(policy)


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
    sides = Counter(f["side"] for f in fills)
    oc = Counter(f["outcome"] for f in fills)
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
        "longs": sides.get("long", 0),
        "shorts": sides.get("short", 0),
        "outcomes": dict(oc),
        "expectancyUsd": round(pnl / n, 3) if n else 0,
    }


def compound(probes: List[dict], capital: float = CAPITAL, risk_frac: float = RISK_FRAC) -> Tuple[List[dict], dict]:
    equity = capital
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
        notional = max(10.0, equity * risk_frac)
        tr = {
            **{k: p[k] for k in ("symbol", "side", "t_entry", "t_exit", "outcome", "pnl_r", "trend")},
            "notional": round(notional, 4),
            "pnl_usd": p["pnl_per_usd"] * notional,
        }
        open_tr.append(tr)
        max_conc = max(max_conc, len(open_tr))
    if open_tr:
        close_due(max(t["t_exit"] for t in open_tr))
    fills.sort(key=lambda x: (x["t_exit"], x["t_entry"], x["symbol"]))

    by_m: Dict[str, List[dict]] = defaultdict(list)
    for f in fills:
        by_m[month_key(f["t_exit"])].append(f)
    months = []
    eq = capital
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
                "startEquity": round(start_eq[mk], 2),
                "endEquity": round(start_eq[mk] + m_pnl, 2),
                "longs": sum(1 for f in rows if f["side"] == "long"),
                "shorts": sum(1 for f in rows if f["side"] == "short"),
            }
        )
    return fills, {
        "endEquity": round(equity, 2),
        "pnlTotal": round(equity - capital, 2),
        "maxDrawdownUsd": round(max_dd, 2),
        "maxConcurrentOpens": max_conc,
        "months": months,
    }


def main() -> int:
    if not BEST_FILLS.exists():
        raise SystemExit(f"missing {BEST_FILLS}")
    raw = [json.loads(l) for l in BEST_FILLS.read_text().splitlines() if l.strip()]
    print(
        f"Daily trend filter bakeoff · {len(raw)} BEST entries · "
        f"SMA{SMA} daily · manage {MODE} · capital ${CAPITAL:.0f}",
        flush=True,
    )

    cache4: Dict[str, List[dict]] = {}
    cache1d: Dict[str, List[dict]] = {}
    atr_cache: Dict[str, List[float]] = {}
    probes_all: List[dict] = []
    trend_counts = Counter()
    skipped = 0

    for r in raw:
        sym = r["symbol"]
        if sym not in cache4:
            b5 = load_5m(sym)
            if not b5:
                skipped += 1
                continue
            cache4[sym] = agg_4h(b5)
            cache1d[sym] = agg_1d(b5)
            atr_cache[sym] = wilder_atr(cache4[sym]) if cache4[sym] else []
        bars = cache4[sym]
        if not bars:
            skipped += 1
            continue
        i = find_idx(bars, int(r["t_entry"]))
        trend = daily_trend_at(cache1d[sym], int(r["t_entry"]), sma_period=SMA)
        trend_counts[trend] += 1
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
            continue
        probes_all.append(
            {
                "symbol": sym,
                "side": r["side"],
                "t_entry": mf.t_entry,
                "t_exit": mf.t_exit,
                "outcome": mf.outcome,
                "pnl_per_usd": mf.pnl_usd,
                "pnl_r": mf.pnl_r,
                "trend": trend,
            }
        )

    print(f"Probes {len(probes_all)} · daily trends at entry: {dict(trend_counts)} · skipped {skipped}", flush=True)

    results = {}
    for policy in ("ALL", "WITH", "AGAINST"):
        probes = [p for p in probes_all if aligned(p["side"], p["trend"], policy)]
        fixed_fills = [
            {**p, "pnl_usd": p["pnl_per_usd"] * NOTIONAL, "notional": NOTIONAL} for p in probes
        ]
        fixed = summarize(fixed_fills)
        comp_fills, comp_meta = compound(probes)
        comp_fixed_like = summarize(
            [{**f, "pnl_r": next(p["pnl_r"] for p in probes if p["t_entry"] == f["t_entry"] and p["symbol"] == f["symbol"])} for f in comp_fills]
            if False
            else [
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
        )
        # Prefer event-path equity/DD from compound()
        comp_sum = {
            **comp_fixed_like,
            "endEquity": comp_meta["endEquity"],
            "pnlUsd": comp_meta["pnlTotal"],
            "maxDrawdownUsd": comp_meta["maxDrawdownUsd"],
            "maxConcurrentOpens": comp_meta["maxConcurrentOpens"],
            "months": comp_meta["months"],
        }
        results[policy] = {
            "label": {
                "ALL": "No daily filter",
                "WITH": f"With daily trend (close ≷ SMA{SMA})",
                "AGAINST": f"Against daily trend",
            }[policy],
            "fixed": fixed,
            "compound": comp_sum,
        }
        print(
            f"\n{policy:<8} n={fixed['trades']:<5} WR={fixed['winRate']:.1f}% "
            f"PF={fixed['profitFactor']:.2f} fixedPnL={fixed['pnlUsd']:+.0f} "
            f"DD={fixed['maxDrawdownUsd']:.0f} · "
            f"compound End=${comp_sum['endEquity']:,.0f} PnL={comp_sum['pnlUsd']:+,.0f} "
            f"DD=${comp_sum['maxDrawdownUsd']:,.0f} "
            f"L/S={fixed['longs']}/{fixed['shorts']}",
            flush=True,
        )

    # April focus for WITH vs ALL
    print("\n===== April 2026 (compound months) =====", flush=True)
    for policy in ("ALL", "WITH", "AGAINST"):
        apr = next((m for m in results[policy]["compound"]["months"] if m["month"] == "2026-04"), None)
        if apr:
            print(
                f"{policy:<8} n={apr['trades']} WR={apr['winRate']:.1f}% "
                f"PnL={apr['pnlUsd']:+.2f} L/S={apr['longs']}/{apr['shorts']} "
                f"{apr['startEquity']:.0f}→{apr['endEquity']:.0f}",
                flush=True,
            )

    out = {
        "sourceEntries": str(BEST_FILLS),
        "manage": MODE,
        "dailyTrend": f"SMA{SMA}_close_causal",
        "capital": CAPITAL,
        "notionalFixed": NOTIONAL,
        "trendCountsAtEntry": dict(trend_counts),
        "results": results,
        "updatedAt": datetime.now(timezone.utc).isoformat(),
    }
    path = OUT / "bt_365d_daily_trend_filter.json"
    path.write_text(json.dumps(out, indent=2))

    md = [
        f"# Daily trend filter · H4 BEST + {MODE}",
        "",
        f"Trend = last closed daily close vs SMA({SMA}) · causal (no look-ahead)",
        "",
        "| Policy | Trades | WR% | PF | Fixed PnL | Fixed DD | Compound End | Compound PnL | Comp DD | Long | Short |",
        "|---|---:|---:|---:|---:|---:|---:|---:|---:|---:|---:|",
    ]
    for policy in ("ALL", "WITH", "AGAINST"):
        f = results[policy]["fixed"]
        c = results[policy]["compound"]
        md.append(
            f"| **{policy}** | {f['trades']} | {f['winRate']:.1f} | {f['profitFactor']:.2f} | "
            f"{f['pnlUsd']:+,.0f} | {f['maxDrawdownUsd']:,.0f} | "
            f"${c['endEquity']:,.0f} | {c['pnlUsd']:+,.0f} | {c['maxDrawdownUsd']:,.0f} | "
            f"{f['longs']} | {f['shorts']} |"
        )
    md += ["", "## WITH · monthly compound", "", "| Month | Start | N | WR% | L/S | PnL | End |", "|---|---:|---:|---:|---:|---:|---:|"]
    for m in results["WITH"]["compound"]["months"]:
        md.append(
            f"| {m['month']} | ${m['startEquity']:,.0f} | {m['trades']} | {m['winRate']:.1f} | "
            f"{m['longs']}/{m['shorts']} | {m['pnlUsd']:+,.0f} | ${m['endEquity']:,.0f} |"
        )
    md_path = OUT / "bt_365d_daily_trend_filter.md"
    md_path.write_text("\n".join(md) + "\n")
    print(f"\nSaved {path}")
    print(f"Saved {md_path}")
    return 0


if __name__ == "__main__":
    raise SystemExit(main())

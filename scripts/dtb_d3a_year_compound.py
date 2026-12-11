#!/usr/bin/env python3
"""
Year backtest: BEST entries + D3A-10-09 manage (arm@1.0R, trail 0.9×ATR14)
with compound 10% notional of live equity at entry (equity updates on exit).

Usage:
  python3 scripts/dtb_d3a_year_compound.py
  python3 scripts/dtb_d3a_year_compound.py --mode D3A-10-09
"""

from __future__ import annotations

import argparse
import json
import sys
from collections import defaultdict
from datetime import datetime, timezone
from pathlib import Path
from typing import Dict, List, Optional, Tuple

REPO = Path(__file__).resolve().parents[1]
sys.path.insert(0, str(REPO / "scripts"))
from double_top_bottom_4h_bt import agg_4h, load_5m  # noqa: E402
from dtb_manage_bakeoff import (  # noqa: E402
    CAPITAL,
    TRAIL_SPECS,
    find_idx,
    needs_atr,
    simulate_mode,
    wilder_atr,
)

OUT = REPO / "artifacts" / "backtests" / "double_tb_4h"
BEST_FILLS = OUT / "bt_365d_BEST_fills.jsonl"
RISK_FRAC = 0.10
UNIT_NOTIONAL = 1.0  # probe size → scale by compound ticket


def month_key(ms: int) -> str:
    return datetime.fromtimestamp(ms / 1000, tz=timezone.utc).strftime("%Y-%m")


def main() -> int:
    ap = argparse.ArgumentParser()
    ap.add_argument("--mode", default="D3A-10-09", help="Trail mode from TRAIL_SPECS")
    ap.add_argument("--capital", type=float, default=CAPITAL)
    ap.add_argument("--risk-frac", type=float, default=RISK_FRAC)
    args = ap.parse_args()
    mode = args.mode.strip().upper()
    if mode not in TRAIL_SPECS:
        raise SystemExit(f"unknown mode {mode}; known trail={sorted(TRAIL_SPECS)}")

    if not BEST_FILLS.exists():
        raise SystemExit(f"missing {BEST_FILLS}")
    raw = [json.loads(l) for l in BEST_FILLS.read_text().splitlines() if l.strip()]
    arm, atr_m = TRAIL_SPECS[mode]
    print(
        f"Year compound · mode {mode} (arm@{arm}R · {atr_m}×ATR14) · "
        f"start ${args.capital:.0f} · risk {args.risk_frac:.0%} · {len(raw)} BEST entries"
    )

    cache4: Dict[str, List[dict]] = {}
    atr_cache: Dict[str, List[float]] = {}
    use_atr = needs_atr(mode)

    # Phase 1: simulate with unit notional → pnl per $1 ticket + exit time
    probes: List[dict] = []
    skipped = 0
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
        mf = simulate_mode(
            mode,
            bars,
            i,
            r["side"],
            float(r["entry"]),
            float(r["stop"]),
            float(r["take"]),
            atr=atr_cache.get(sym),
            notional=UNIT_NOTIONAL,
        )
        if not mf:
            skipped += 1
            continue
        probes.append(
            {
                "symbol": sym,
                "side": r["side"],
                "t_entry": mf.t_entry,
                "t_exit": mf.t_exit,
                "outcome": mf.outcome,
                "pnl_per_usd": mf.pnl_usd / UNIT_NOTIONAL,
                "pnl_r": mf.pnl_r,
                "bars_held": mf.bars_held,
                "entry": mf.entry,
                "stop": mf.stop,
                "exit": mf.exit,
            }
        )

    probes.sort(key=lambda x: (x["t_entry"], x["t_exit"], x["symbol"]))

    # Phase 2: compound replay — equity updates on exit; ticket = equity × risk at entry
    equity = float(args.capital)
    peak_eq = equity
    max_dd = 0.0
    open_trades: List[dict] = []  # scheduled exits
    fills: List[dict] = []
    max_concurrent = 0

    def close_due(before_ms: int) -> None:
        nonlocal equity, peak_eq, max_dd
        due = [t for t in open_trades if t["t_exit"] <= before_ms]
        if not due:
            return
        due.sort(key=lambda x: (x["t_exit"], x["t_entry"], x["symbol"]))
        remaining = [t for t in open_trades if t["t_exit"] > before_ms]
        for t in due:
            equity += t["pnl_usd"]
            if equity > peak_eq:
                peak_eq = equity
            max_dd = max(max_dd, peak_eq - equity)
            fills.append(t)
        open_trades[:] = remaining

    for p in probes:
        close_due(p["t_entry"])
        notional = max(10.0, equity * args.risk_frac)
        pnl = p["pnl_per_usd"] * notional
        trade = {
            **p,
            "notional": round(notional, 4),
            "pnl_usd": pnl,
            "equity_at_entry": round(equity, 4),
        }
        open_trades.append(trade)
        max_concurrent = max(max_concurrent, len(open_trades))

    # flush remaining
    if open_trades:
        last = max(t["t_exit"] for t in open_trades)
        close_due(last)

    fills.sort(key=lambda x: (x["t_exit"], x["t_entry"], x["symbol"]))
    n = len(fills)
    wins = sum(1 for f in fills if f["pnl_usd"] > 0)
    losses = sum(1 for f in fills if f["pnl_usd"] < 0)
    flats = n - wins - losses
    gp = sum(f["pnl_usd"] for f in fills if f["pnl_usd"] > 0)
    gl = abs(sum(f["pnl_usd"] for f in fills if f["pnl_usd"] < 0))
    pf = gp / gl if gl > 1e-9 else (999.0 if gp > 0 else 0.0)
    pnl_total = equity - args.capital

    # Fixed-ticket reference (same as bakeoff)
    fixed_pnl = sum(p["pnl_per_usd"] * (args.capital * args.risk_frac) for p in probes)

    # Monthly by exit month
    by_m: Dict[str, List[dict]] = defaultdict(list)
    for f in fills:
        by_m[month_key(f["t_exit"])].append(f)
    months_sorted = sorted(by_m)
    months = []
    # start equity per month = end of previous (chronological by exit)
    # rebuild equity path month by month from fills order
    eq = float(args.capital)
    month_start_eq: Dict[str, float] = {}
    for f in fills:
        mk = month_key(f["t_exit"])
        if mk not in month_start_eq:
            month_start_eq[mk] = eq
        eq += f["pnl_usd"]

    for mk in months_sorted:
        rows = by_m[mk]
        m_pnl = sum(f["pnl_usd"] for f in rows)
        m_wins = sum(1 for f in rows if f["pnl_usd"] > 0)
        m_loss = sum(1 for f in rows if f["pnl_usd"] < 0)
        oc = defaultdict(int)
        for f in rows:
            oc[f["outcome"]] += 1
        start_e = month_start_eq[mk]
        end_e = start_e + m_pnl
        months.append(
            {
                "month": mk,
                "trades": len(rows),
                "wins": m_wins,
                "losses": m_loss,
                "flats": len(rows) - m_wins - m_loss,
                "winRate": round(m_wins / len(rows) * 100, 1) if rows else 0,
                "pnlUsd": round(m_pnl, 2),
                "avgNotional": round(sum(f["notional"] for f in rows) / len(rows), 2),
                "startEquity": round(start_e, 2),
                "endEquity": round(end_e, 2),
                "outcomes": dict(oc),
            }
        )

    tag = mode.replace("-", "")
    out_json = OUT / f"bt_365d_{tag}_compound.json"
    out_md = OUT / f"bt_365d_{tag}_compound_monthly.md"
    fills_path = OUT / f"bt_365d_{tag}_compound_fills.jsonl"

    payload = {
        "label": f"{mode} compound {args.risk_frac:.0%}",
        "settings": {
            "mode": mode,
            "triggerR": arm,
            "atrMult": atr_m,
            "atrPeriod": 14,
            "hardTp": "pattern×2.5",
            "sourceEntries": "bt_365d_BEST_fills.jsonl",
            "retestOnly": True,
            "coinGate": True,
        },
        "capitalStart": args.capital,
        "endEquity": round(equity, 2),
        "pnlTotal": round(pnl_total, 2),
        "trades": n,
        "wins": wins,
        "losses": losses,
        "flats": flats,
        "winRate": round(wins / n * 100, 2) if n else 0,
        "profitFactor": round(pf, 3),
        "avgR": round(sum(f["pnl_r"] for f in fills) / n, 3) if n else 0,
        "expectancyUsd": round(pnl_total / n, 3) if n else 0,
        "maxDrawdownUsd": round(max_dd, 2),
        "maxDrawdownPct": round(max_dd / peak_eq * 100, 2) if peak_eq else 0,
        "maxConcurrentOpens": max_concurrent,
        "skipped": skipped,
        "fixedTicket": {
            "notional": args.capital * args.risk_frac,
            "pnl": round(fixed_pnl, 2),
            "end": round(args.capital + fixed_pnl, 2),
        },
        "outcomes": {
            k: sum(1 for f in fills if f["outcome"] == k)
            for k in sorted({f["outcome"] for f in fills})
        },
        "months": months,
        "updatedAt": datetime.now(timezone.utc).isoformat(),
    }
    out_json.write_text(json.dumps(payload, indent=2))
    with fills_path.open("w") as fh:
        for f in fills:
            fh.write(
                json.dumps(
                    {
                        "symbol": f["symbol"],
                        "side": f["side"],
                        "t_entry": f["t_entry"],
                        "t_exit": f["t_exit"],
                        "outcome": f["outcome"],
                        "notional": f["notional"],
                        "pnl_usd": round(f["pnl_usd"], 4),
                        "pnl_r": round(f["pnl_r"], 4),
                        "equity_at_entry": f["equity_at_entry"],
                        "bars_held": f["bars_held"],
                    }
                )
                + "\n"
            )

    md = [
        f"# {mode} · مركّب {args.risk_frac:.0%} · نتائج شهرية",
        "",
        f"إدارة: Trailing بعد **{arm}R** · مسافة **{atr_m}×ATR(14)** · TP صلب pattern×2.5",
        f"مداخل: BEST (retest + coin-gate) · تذكرة = {args.risk_frac:.0%} من رأس المال الحي عند الدخول",
        "",
        f"Start **${args.capital:,.0f}** → End **${equity:,.2f}** · PnL **{pnl_total:+,.2f}**",
        "",
        f"الإجمالي: صفقات **{n}** · رابحة **{wins}** · خاسرة **{losses}** · "
        f"flat **{flats}** · WR **{wins/n*100:.1f}%** · PF **{pf:.2f}** · "
        f"MaxDD **${max_dd:,.2f}** ({max_dd/peak_eq*100:.1f}%) · أقصى تزامن **{max_concurrent}**",
        "",
        f"مرجع تذكرة ثابتة ${args.capital * args.risk_frac:.0f}: PnL **{fixed_pnl:+,.2f}** → "
        f"**${args.capital + fixed_pnl:,.2f}**",
        "",
        "| الشهر | رأس بداية | صفقات | رابحة | خاسرة | WR% | avgTicket | PnL | رأس نهاية | outcomes |",
        "|---|---:|---:|---:|---:|---:|---:|---:|---:|---|",
    ]
    for m in months:
        oc = ", ".join(f"{k}:{v}" for k, v in sorted(m["outcomes"].items()))
        md.append(
            f"| {m['month']} | ${m['startEquity']:,.2f} | {m['trades']} | {m['wins']} | "
            f"{m['losses']} | {m['winRate']:.1f} | ${m['avgNotional']:,.0f} | "
            f"{m['pnlUsd']:+,.2f} | ${m['endEquity']:,.2f} | {oc} |"
        )
    md += [
        "",
        "ملاحظات:",
        "- حجم الصفقة = 10% من equity وقت الدخول (قبل احتساب صفقات مفتوحة)",
        "- equity يتحدث عند الإغلاق فقط",
        f"- outcomes: TRAIL=خروج بالتتبع · TP=ضرب الهدف · SL=وقف أولي · BE≈صفر بعد التسليح",
    ]
    out_md.write_text("\n".join(md) + "\n")

    print(f"\n===== {mode} COMPOUND YEAR =====")
    print(f"Start ${args.capital:,.0f} → End ${equity:,.2f} · PnL {pnl_total:+,.2f}")
    print(
        f"Trades {n} · WR {wins/n*100:.1f}% · PF {pf:.2f} · "
        f"DD ${max_dd:,.2f} · concurrent {max_concurrent}"
    )
    print(f"Fixed ticket ref: {fixed_pnl:+,.2f}")
    print(
        f"\n{'Month':<9} {'Start$':>10} {'N':>5} {'WR%':>6} {'PnL$':>10} {'End$':>10} {'Ticket$':>8}"
    )
    for m in months:
        print(
            f"{m['month']:<9} {m['startEquity']:>10.2f} {m['trades']:>5} "
            f"{m['winRate']:>6.1f} {m['pnlUsd']:>+10.2f} {m['endEquity']:>10.2f} "
            f"{m['avgNotional']:>8.0f}"
        )
    print(f"\nSaved {out_json}")
    print(f"Saved {out_md}")
    print(f"Saved {fills_path}")
    return 0


if __name__ == "__main__":
    raise SystemExit(main())

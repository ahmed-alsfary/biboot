#!/usr/bin/env python3
"""
Year report Strategy 01 + 02:
  - Monthly: WR, PF, MaxDD%, Sharpe
  - Compound vs fixed size
  - Fees + slippage (S01)
  - MM: queue priority + adverse selection + fees
"""

from __future__ import annotations

import json
import math
import sys
from collections import Counter, defaultdict
from datetime import datetime, timezone
from pathlib import Path
from typing import Dict, List, Optional, Tuple

REPO = Path(__file__).resolve().parents[1]
sys.path.insert(0, str(REPO / "scripts"))

from double_top_bottom_4h_bt import load_5m  # noqa: E402
from dtb_h1_year_bt import compound_replay, month_key, summarize_fills  # noqa: E402
from mm_inventory_bt import run_mm  # noqa: E402

OUT = REPO / "artifacts" / "backtests" / "year_compound_reports"
OUT.mkdir(parents=True, exist_ok=True)

S01_FILLS = (
    REPO
    / "artifacts"
    / "backtests"
    / "double_tb_h4h1"
    / "bt_365d_HA_relax_H4H1_risk20_compound_fills.jsonl"
)

CAPITAL = 3000.0
# Binance-ish futures: maker ~2bps, taker ~4bps; use round-trip on exit+entry
S01_FEE_BPS = 4.0  # per side taker-ish for marketable entries
S01_SLIP_BPS = 3.0  # adverse slip per side
S01_RT_COST = (S01_FEE_BPS + S01_SLIP_BPS) * 2 / 10000.0  # fraction of notional


def sharpe_from_returns(rets: List[float]) -> float:
    if len(rets) < 2:
        return 0.0
    m = sum(rets) / len(rets)
    var = sum((x - m) ** 2 for x in rets) / (len(rets) - 1)
    sd = math.sqrt(var) if var > 0 else 0.0
    if sd < 1e-12:
        return 0.0
    # trade-Sharpe annualized roughly with ~sqrt(252) if daily; here per-trade * sqrt(n)
    return round((m / sd) * math.sqrt(len(rets)), 3)


def enrich_months(fills: List[dict], capital: float) -> List[dict]:
    """Build monthly stats with PF, MaxDD%, Sharpe from chronological fills."""
    by_m: Dict[str, List[dict]] = defaultdict(list)
    for f in sorted(fills, key=lambda x: (x["t_exit"], x["t_entry"], x["symbol"])):
        by_m[month_key(int(f["t_exit"]))].append(f)

    # global equity path for month start
    eq = capital
    month_start: Dict[str, float] = {}
    for f in sorted(fills, key=lambda x: (x["t_exit"], x["t_entry"], x["symbol"])):
        mk = month_key(int(f["t_exit"]))
        if mk not in month_start:
            month_start[mk] = eq
        eq += float(f["pnl_usd"])

    months = []
    for mk in sorted(by_m):
        rows = by_m[mk]
        start_e = month_start[mk]
        peak = start_e
        cur = start_e
        max_dd = 0.0
        gp = gl = 0.0
        rets = []
        for f in rows:
            pnl = float(f["pnl_usd"])
            notional = float(f.get("notional") or 0) or 1.0
            cur += pnl
            peak = max(peak, cur)
            max_dd = max(max_dd, peak - cur)
            if pnl > 0:
                gp += pnl
            elif pnl < 0:
                gl += abs(pnl)
            rets.append(pnl / notional)
        wins = sum(1 for f in rows if float(f["pnl_usd"]) > 0)
        losses = sum(1 for f in rows if float(f["pnl_usd"]) < 0)
        m_pnl = sum(float(f["pnl_usd"]) for f in rows)
        pf = gp / gl if gl > 1e-9 else (999.0 if gp > 0 else 0.0)
        months.append(
            {
                "month": mk,
                "trades": len(rows),
                "wins": wins,
                "losses": losses,
                "winRate": round(wins / len(rows) * 100, 1) if rows else 0.0,
                "profitFactor": round(pf, 3),
                "sharpe": sharpe_from_returns(rets),
                "pnlUsd": round(m_pnl, 2),
                "avgNotional": round(sum(float(f.get("notional") or 0) for f in rows) / len(rows), 2),
                "startEquity": round(start_e, 2),
                "endEquity": round(start_e + m_pnl, 2),
                "maxDrawdownUsd": round(max_dd, 2),
                "maxDrawdownPct": round(max_dd / peak * 100, 2) if peak else 0.0,
            }
        )
    return months


def apply_cost_to_probe(pnl_per_usd: float) -> float:
    """Subtract round-trip fee+slip as fraction of notional from return."""
    return pnl_per_usd - S01_RT_COST


def load_s01_probes() -> List[dict]:
    fills = []
    with S01_FILLS.open() as fh:
        for line in fh:
            line = line.strip()
            if not line:
                continue
            f = json.loads(line)
            notional = float(f.get("notional") or 1.0)
            raw = float(f["pnl_usd"]) / notional if notional else 0.0
            fills.append({**f, "pnl_per_usd_raw": raw, "pnl_per_usd": apply_cost_to_probe(raw)})
    return fills


def fixed_replay(probes: List[dict], capital: float, notional: float) -> Tuple[List[dict], dict]:
    fills = []
    equity = capital
    peak = capital
    max_dd = 0.0
    for p in sorted(probes, key=lambda x: (x["t_exit"], x["t_entry"], x["symbol"])):
        pnl = p["pnl_per_usd"] * notional
        trade = {
            **{k: p[k] for k in p if not k.startswith("pnl_per_usd")},
            "notional": notional,
            "pnl_usd": pnl,
            "equity_at_entry": round(equity, 4),
        }
        equity += pnl
        peak = max(peak, equity)
        max_dd = max(max_dd, peak - equity)
        fills.append(trade)
    months = enrich_months(fills, capital)
    fixed = summarize_fills(fills, capital)
    meta = {
        "endEquity": round(equity, 2),
        "pnlTotal": round(equity - capital, 2),
        "maxDrawdownUsd": round(max_dd, 2),
        "maxDrawdownPct": round(max_dd / peak * 100, 2) if peak else 0,
        "maxConcurrentOpens": None,
        "months": months,
        "summary": fixed,
    }
    return fills, meta


def run_s01() -> dict:
    probes = load_s01_probes()
    # Compound 20% with costs
    c_fills, c_meta = compound_replay(probes, CAPITAL, 0.2)
    c_meta["months"] = enrich_months(c_fills, CAPITAL)
    c_sum = summarize_fills(c_fills, CAPITAL)
    # Fixed $300 notional (=10% of initial, constant)
    f_fills, f_meta = fixed_replay(probes, CAPITAL, notional=300.0)
    return {
        "strategy": "strategy_01_dtb_H4H1",
        "nameAr": "دبل توب/بوتوم H4+H1",
        "capital": CAPITAL,
        "costs": {
            "feeBpsPerSide": S01_FEE_BPS,
            "slipBpsPerSide": S01_SLIP_BPS,
            "roundTripFrac": S01_RT_COST,
            "note": "Applied on every trade return (entry+exit).",
        },
        "compound": {
            "riskFrac": 0.2,
            "summary": {
                "trades": c_sum["trades"],
                "winRate": c_sum["winRate"],
                "profitFactor": c_sum["profitFactor"],
                "sharpe": sharpe_from_returns(
                    [float(f["pnl_usd"]) / float(f["notional"]) for f in c_fills if f.get("notional")]
                ),
                "endEquity": c_meta["endEquity"],
                "pnlUsd": c_meta["pnlTotal"],
                "maxDrawdownUsd": c_meta["maxDrawdownUsd"],
                "maxDrawdownPct": c_meta["maxDrawdownPct"],
            },
            "months": c_meta["months"],
        },
        "fixed": {
            "notional": 300.0,
            "summary": {
                "trades": f_meta["summary"]["trades"],
                "winRate": f_meta["summary"]["winRate"],
                "profitFactor": f_meta["summary"]["profitFactor"],
                "sharpe": sharpe_from_returns(
                    [float(f["pnl_usd"]) / 300.0 for f in f_fills]
                ),
                "endEquity": f_meta["endEquity"],
                "pnlUsd": f_meta["pnlTotal"],
                "maxDrawdownUsd": f_meta["maxDrawdownUsd"],
                "maxDrawdownPct": f_meta["maxDrawdownPct"],
            },
            "months": f_meta["months"],
        },
    }


def run_s02() -> dict:
    symbols = ["BTCUSDT", "ETHUSDT", "SOLUSDT", "BNBUSDT", "ADAUSDT"]
    days = 365
    common = dict(
        capital=CAPITAL,
        half_spread_bps=8.0,
        skew_bps_per_inv=8.0,
        max_inv_usd=600.0,
        order_usd=120.0,
        maker_fee_bps=2.0,  # realistic maker fee (not rebate)
        vol_widen_atr=0.15,
        flatten_end=True,
        adverse_selection=True,
        queue_priority=True,
        touch_fill_prob=0.35,
        through_fill_prob=0.85,
        adverse_markout_bps=6.0,
    )

    def bundle(scale: bool, tag: str) -> dict:
        per = []
        for sym in symbols:
            bars = load_5m(sym)
            if not bars:
                continue
            end_ms = int(bars[-1]["t"])
            start_ms = end_ms - days * 86_400_000
            window = [b for b in bars if int(b["t"]) >= start_ms]
            if len(window) < 1000:
                continue
            print(f"S02 {tag} {sym} …", flush=True)
            r = run_mm(
                window,
                scale_with_equity=scale,
                order_frac=0.04,
                max_inv_frac=0.20,
                **common,
            )
            r["symbol"] = sym
            per.append(r)
            print(
                f"  end=${r['endEquity']} pnl=${r['pnlUsd']} fills={r['trades']} DD%={r['maxDrawdownPct']}",
                flush=True,
            )
        avg_end = sum(r["endEquity"] for r in per) / len(per) if per else CAPITAL
        avg_pnl = sum(r["pnlUsd"] for r in per) / len(per) if per else 0.0
        avg_dd = sum(r["maxDrawdownUsd"] for r in per) / len(per) if per else 0.0
        avg_ddp = sum(r["maxDrawdownPct"] for r in per) / len(per) if per else 0.0
        # merge monthly averages
        month_map: Dict[str, dict] = {}
        for r in per:
            for m in r.get("months") or []:
                mk = m["month"]
                if mk not in month_map:
                    month_map[mk] = {
                        "month": mk,
                        "fills": 0,
                        "pnlUsd": 0.0,
                        "startEquity": 0.0,
                        "endEquity": 0.0,
                        "maxDrawdownUsd": 0.0,
                        "maxDrawdownPct": 0.0,
                        "n": 0,
                    }
                month_map[mk]["fills"] += m.get("fills", 0)
                month_map[mk]["pnlUsd"] += m["pnlUsd"]
                month_map[mk]["startEquity"] += m["startEquity"]
                month_map[mk]["endEquity"] += m["endEquity"]
                month_map[mk]["maxDrawdownUsd"] += m.get("maxDrawdownUsd", 0)
                month_map[mk]["maxDrawdownPct"] += m.get("maxDrawdownPct", 0)
                month_map[mk]["n"] += 1
        months = []
        for mk in sorted(month_map):
            row = month_map[mk]
            n = max(row["n"], 1)
            months.append(
                {
                    "month": mk,
                    "fills": row["fills"],
                    "pnlUsd": round(row["pnlUsd"] / n, 2),  # avg per symbol
                    "pnlUsdSum": round(row["pnlUsd"], 2),
                    "startEquity": round(row["startEquity"] / n, 2),
                    "endEquity": round(row["endEquity"] / n, 2),
                    "maxDrawdownPct": round(row["maxDrawdownPct"] / n, 2),
                    "winRate": None,
                    "profitFactor": None,
                    "sharpe": None,
                }
            )
        return {
            "tag": tag,
            "scaleWithEquity": scale,
            "summary": {
                "avgEndEquity": round(avg_end, 2),
                "avgPnlUsd": round(avg_pnl, 2),
                "avgMaxDrawdownUsd": round(avg_dd, 2),
                "avgMaxDrawdownPct": round(avg_ddp, 2),
                "totalFills": sum(r["trades"] for r in per),
            },
            "perSymbol": [
                {
                    "symbol": r["symbol"],
                    "endEquity": r["endEquity"],
                    "pnlUsd": r["pnlUsd"],
                    "fills": r["trades"],
                    "maxDrawdownUsd": r["maxDrawdownUsd"],
                    "maxDrawdownPct": r["maxDrawdownPct"],
                }
                for r in per
            ],
            "months": months,
        }

    return {
        "strategy": "strategy_02_mm_v0",
        "nameAr": "Market Making",
        "capital": CAPITAL,
        "model": {
            "makerFeeBps": 2.0,
            "queuePriority": True,
            "adverseSelection": True,
            "touchFillProb": 0.35,
            "throughFillProb": 0.85,
            "adverseMarkoutBps": 6.0,
            "note": "OHLC proxy: touch rarely fills; through more likely; markout vs next close.",
        },
        "compound": bundle(True, "compound"),
        "fixed": bundle(False, "fixed"),
    }


def md_s01_months(months: List[dict]) -> str:
    lines = [
        "| الشهر | صفقات | WR% | PF | Sharpe | MaxDD% | PnL $ | نهاية |",
        "|---|---:|---:|---:|---:|---:|---:|---:|",
    ]
    for m in months:
        lines.append(
            f"| {m['month']} | {m['trades']} | {m['winRate']} | {m['profitFactor']} | "
            f"{m['sharpe']} | {m['maxDrawdownPct']} | {m['pnlUsd']} | {m['endEquity']} |"
        )
    return "\n".join(lines)


def md_s02_months(months: List[dict]) -> str:
    lines = [
        "| الشهر | fills | MaxDD% | PnL $ (متوسط رمز) | نهاية متوسط |",
        "|---|---:|---:|---:|---:|",
    ]
    for m in months:
        lines.append(
            f"| {m['month']} | {m['fills']} | {m.get('maxDrawdownPct', '—')} | "
            f"{m['pnlUsd']} | {m['endEquity']} |"
        )
    return "\n".join(lines)


def main() -> int:
    print("===== Strategy 01 =====", flush=True)
    s01 = run_s01()
    print(
        f"S01 compound end=${s01['compound']['summary']['endEquity']} "
        f"WR={s01['compound']['summary']['winRate']} DD%={s01['compound']['summary']['maxDrawdownPct']}",
        flush=True,
    )
    print(
        f"S01 fixed    end=${s01['fixed']['summary']['endEquity']} "
        f"WR={s01['fixed']['summary']['winRate']} DD%={s01['fixed']['summary']['maxDrawdownPct']}",
        flush=True,
    )

    print("===== Strategy 02 =====", flush=True)
    s02 = run_s02()

    report = {
        "generatedAt": datetime.now(timezone.utc).isoformat().replace("+00:00", "Z"),
        "capital": CAPITAL,
        "strategy01": s01,
        "strategy02": s02,
    }
    (OUT / "bt_365d_s01_s02_compound.json").write_text(json.dumps(report, indent=2))

    c1 = s01["compound"]["summary"]
    f1 = s01["fixed"]["summary"]
    c2 = s02["compound"]["summary"]
    f2 = s02["fixed"]["summary"]
    md = [
        "# تقرير سنة · $3000 · مركب مقابل ثابت · رسوم/انزلاق",
        "",
        f"توليد: {report['generatedAt']}",
        "",
        "## التكاليف (Strategy 01)",
        f"- رسوم {S01_FEE_BPS} bps + انزلاق {S01_SLIP_BPS} bps لكل جهة → تكلفة ذهاب/إياب **{S01_RT_COST*10000:.0f} bps** من حجم الصفقة.",
        "",
        "## Strategy 01 — دبل توب/بوتوم",
        "",
        "### مركب (20% من الملكية الحية)",
        f"- صفقات **{c1['trades']}** · WR **{c1['winRate']}%** · PF **{c1['profitFactor']}** · Sharpe **{c1['sharpe']}**",
        f"- نهاية **${c1['endEquity']}** · MaxDD **${c1['maxDrawdownUsd']} ({c1['maxDrawdownPct']}%)**",
        "",
        md_s01_months(s01["compound"]["months"]),
        "",
        "### ثابت (حجم $300) — جودة الإشارة بمعزل عن التركيب",
        f"- صفقات **{f1['trades']}** · WR **{f1['winRate']}%** · PF **{f1['profitFactor']}** · Sharpe **{f1['sharpe']}**",
        f"- نهاية **${f1['endEquity']}** · MaxDD **${f1['maxDrawdownUsd']} ({f1['maxDrawdownPct']}%)**",
        "",
        md_s01_months(s01["fixed"]["months"]),
        "",
        "## Strategy 02 — Market Making (طابور + اختيار عكسي + رسوم صانع 2bps)",
        "",
        "### مركب (أمر 4% / مخزون 20% من الملكية)",
        f"- متوسط نهاية **${c2['avgEndEquity']}** · PnL **${c2['avgPnlUsd']}** · MaxDD% **{c2['avgMaxDrawdownPct']}**",
        "",
        md_s02_months(s02["compound"]["months"]),
        "",
        "### ثابت (أمر $120 / مخزون $600)",
        f"- متوسط نهاية **${f2['avgEndEquity']}** · PnL **${f2['avgPnlUsd']}** · MaxDD% **{f2['avgMaxDrawdownPct']}**",
        "",
        md_s02_months(s02["fixed"]["months"]),
        "",
        "### لكل رمز (مركب)",
        "",
        "| رمز | fills | PnL $ | نهاية | MaxDD% |",
        "|---|---:|---:|---:|---:|",
    ]
    for r in s02["compound"]["perSymbol"]:
        md.append(
            f"| {r['symbol']} | {r['fills']} | {r['pnlUsd']} | {r['endEquity']} | {r['maxDrawdownPct']} |"
        )
    md += [
        "",
        "### لكل رمز (ثابت)",
        "",
        "| رمز | fills | PnL $ | نهاية | MaxDD% |",
        "|---|---:|---:|---:|---:|",
    ]
    for r in s02["fixed"]["perSymbol"]:
        md.append(
            f"| {r['symbol']} | {r['fills']} | {r['pnlUsd']} | {r['endEquity']} | {r['maxDrawdownPct']} |"
        )
    md.append("")
    (OUT / "bt_365d_s01_s02_compound_monthly.md").write_text("\n".join(md) + "\n")
    print(f"Saved {OUT / 'bt_365d_s01_s02_compound_monthly.md'}", flush=True)
    return 0


if __name__ == "__main__":
    raise SystemExit(main())

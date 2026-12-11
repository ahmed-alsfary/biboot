#!/usr/bin/env python3
"""
Out-of-sample split for Strategy 01 + 02.
Default: train = first 8 months of window, test = last 4 months.
Uses same costs / MM realism as year_compound_s01_s02_report.py.
"""

from __future__ import annotations

import json
import sys
from datetime import datetime, timezone
from pathlib import Path
from typing import Dict, List, Tuple

REPO = Path(__file__).resolve().parents[1]
sys.path.insert(0, str(REPO / "scripts"))

from double_top_bottom_4h_bt import load_5m  # noqa: E402
from dtb_h1_year_bt import compound_replay, month_key  # noqa: E402
from mm_inventory_bt import run_mm  # noqa: E402
from year_compound_s01_s02_report import (  # noqa: E402
    CAPITAL,
    S01_RT_COST,
    apply_cost_to_probe,
    enrich_months,
    fixed_replay,
    load_s01_probes,
    md_s01_months,
    md_s02_months,
    sharpe_from_returns,
)
from dtb_h1_year_bt import summarize_fills  # noqa: E402

OUT = REPO / "artifacts" / "backtests" / "year_compound_reports"
OUT.mkdir(parents=True, exist_ok=True)


def split_months(all_months: List[str], train_n: int = 8, test_n: int = 4) -> Tuple[List[str], List[str]]:
    months = sorted(all_months)
    if len(months) < train_n + test_n:
        # take last test_n as OOS, rest IS
        test = months[-test_n:] if len(months) >= test_n else months
        train = [m for m in months if m not in test]
        return train, test
    train = months[:train_n]
    test = months[train_n : train_n + test_n]
    return train, test


def filter_probes_by_exit_month(probes: List[dict], months: List[str]) -> List[dict]:
    allow = set(months)
    return [p for p in probes if month_key(int(p["t_exit"])) in allow]


def summarize_block(fills: List[dict], capital: float, months_meta: List[dict]) -> dict:
    if not fills:
        return {
            "trades": 0,
            "winRate": 0.0,
            "profitFactor": 0.0,
            "sharpe": 0.0,
            "endEquity": capital,
            "pnlUsd": 0.0,
            "maxDrawdownUsd": 0.0,
            "maxDrawdownPct": 0.0,
            "months": months_meta,
        }
    s = summarize_fills(fills, capital)
    rets = [float(f["pnl_usd"]) / float(f.get("notional") or 1) for f in fills]
    return {
        "trades": s["trades"],
        "winRate": s["winRate"],
        "profitFactor": s["profitFactor"],
        "sharpe": sharpe_from_returns(rets),
        "endEquity": s["endEquity"],
        "pnlUsd": s["pnlUsd"],
        "maxDrawdownUsd": s["maxDrawdownUsd"],
        "maxDrawdownPct": s["maxDrawdownPct"],
        "months": months_meta,
    }


def run_s01_oos(train_months: List[str], test_months: List[str]) -> dict:
    probes = load_s01_probes()
    # Determine calendar from data if caller passed empty
    all_m = sorted({month_key(int(p["t_exit"])) for p in probes})
    if not train_months or not test_months:
        train_months, test_months = split_months(all_m, 8, 4)

    train_p = filter_probes_by_exit_month(probes, train_months)
    test_p = filter_probes_by_exit_month(probes, test_months)

    def pack(probes_sub: List[dict], label: str) -> dict:
        c_fills, c_meta = compound_replay(probes_sub, CAPITAL, 0.2)
        c_months = enrich_months(c_fills, CAPITAL)
        f_fills, f_meta = fixed_replay(probes_sub, CAPITAL, 300.0)
        return {
            "label": label,
            "months": sorted({month_key(int(p["t_exit"])) for p in probes_sub}),
            "compound": summarize_block(c_fills, CAPITAL, c_months),
            "fixed": summarize_block(f_fills, CAPITAL, f_meta["months"]),
        }

    return {
        "strategy": "strategy_01_dtb_H4H1",
        "split": {"trainMonths": train_months, "testMonths": test_months, "allMonths": all_m},
        "costsRoundTripFrac": S01_RT_COST,
        "inSample": pack(train_p, "IS_8m"),
        "outOfSample": pack(test_p, "OOS_4m"),
    }


def run_s02_oos(train_months: List[str], test_months: List[str]) -> dict:
    symbols = ["BTCUSDT", "ETHUSDT", "SOLUSDT", "BNBUSDT", "ADAUSDT"]
    days = 365
    common = dict(
        capital=CAPITAL,
        half_spread_bps=8.0,
        skew_bps_per_inv=8.0,
        max_inv_usd=600.0,
        order_usd=120.0,
        maker_fee_bps=2.0,
        vol_widen_atr=0.15,
        flatten_end=True,
        adverse_selection=True,
        queue_priority=True,
        touch_fill_prob=0.35,
        through_fill_prob=0.85,
        adverse_markout_bps=6.0,
    )

    # Run full year once per symbol, then slice months
    per_full = []
    for sym in symbols:
        bars = load_5m(sym)
        if not bars:
            continue
        end_ms = int(bars[-1]["t"])
        start_ms = end_ms - days * 86_400_000
        window = [b for b in bars if int(b["t"]) >= start_ms]
        if len(window) < 1000:
            continue
        print(f"S02 OOS preload {sym} …", flush=True)
        fixed = run_mm(window, scale_with_equity=False, **common)
        compound = run_mm(
            window,
            scale_with_equity=True,
            order_frac=0.04,
            max_inv_frac=0.20,
            **common,
        )
        per_full.append({"symbol": sym, "fixed": fixed, "compound": compound})

    all_m = sorted(
        {
            m["month"]
            for r in per_full
            for m in (r["fixed"].get("months") or [])
        }
    )
    if not train_months or not test_months:
        train_months, test_months = split_months(all_m, 8, 4)

    def slice_mode(mode: str, months: List[str]) -> dict:
        allow = set(months)
        rows = []
        month_acc: Dict[str, dict] = {}
        for r in per_full:
            block = r[mode]
            mlist = [m for m in (block.get("months") or []) if m["month"] in allow]
            pnl = sum(m["pnlUsd"] for m in mlist)
            # reconstruct approximate end from chain within slice
            if mlist:
                start = mlist[0]["startEquity"]
                end = mlist[-1]["endEquity"]
                # Prefer sum of month pnls from capital for slice isolation
                end_iso = CAPITAL + pnl
            else:
                start = end = end_iso = CAPITAL
            dd = max((m.get("maxDrawdownPct") or 0) for m in mlist) if mlist else 0
            rows.append(
                {
                    "symbol": r["symbol"],
                    "pnlUsd": round(pnl, 2),
                    "startEquity": round(start, 2),
                    "endEquity": round(end_iso, 2),
                    "maxDrawdownPct": round(dd, 2),
                    "fills": sum(m.get("fills", 0) for m in mlist),
                }
            )
            for m in mlist:
                mk = m["month"]
                if mk not in month_acc:
                    month_acc[mk] = {
                        "month": mk,
                        "fills": 0,
                        "pnlUsd": 0.0,
                        "startEquity": 0.0,
                        "endEquity": 0.0,
                        "maxDrawdownPct": 0.0,
                        "n": 0,
                    }
                month_acc[mk]["fills"] += m.get("fills", 0)
                month_acc[mk]["pnlUsd"] += m["pnlUsd"]
                month_acc[mk]["startEquity"] += m["startEquity"]
                month_acc[mk]["endEquity"] += m["endEquity"]
                month_acc[mk]["maxDrawdownPct"] += m.get("maxDrawdownPct", 0)
                month_acc[mk]["n"] += 1
        months_out = []
        for mk in sorted(month_acc):
            row = month_acc[mk]
            n = max(row["n"], 1)
            months_out.append(
                {
                    "month": mk,
                    "fills": row["fills"],
                    "pnlUsd": round(row["pnlUsd"] / n, 2),
                    "startEquity": round(row["startEquity"] / n, 2),
                    "endEquity": round(row["endEquity"] / n, 2),
                    "maxDrawdownPct": round(row["maxDrawdownPct"] / n, 2),
                }
            )
        n = max(len(rows), 1)
        return {
            "avgPnlUsd": round(sum(x["pnlUsd"] for x in rows) / n, 2),
            "avgEndEquity": round(sum(x["endEquity"] for x in rows) / n, 2),
            "avgMaxDrawdownPct": round(sum(x["maxDrawdownPct"] for x in rows) / n, 2),
            "totalFills": sum(x["fills"] for x in rows),
            "perSymbol": rows,
            "months": months_out,
        }

    return {
        "strategy": "strategy_02_mm_v0",
        "split": {"trainMonths": train_months, "testMonths": test_months, "allMonths": all_m},
        "inSample": {
            "fixed": slice_mode("fixed", train_months),
            "compound": slice_mode("compound", train_months),
        },
        "outOfSample": {
            "fixed": slice_mode("fixed", test_months),
            "compound": slice_mode("compound", test_months),
        },
    }


def main() -> int:
    print("===== OOS 8m / 4m =====", flush=True)
    # First pass S01 to discover months
    probes = load_s01_probes()
    all_m = sorted({month_key(int(p["t_exit"])) for p in probes})
    train_m, test_m = split_months(all_m, 8, 4)
    print(f"IS months ({len(train_m)}): {train_m}", flush=True)
    print(f"OOS months ({len(test_m)}): {test_m}", flush=True)

    s01 = run_s01_oos(train_m, test_m)
    print(
        f"S01 IS  compound end=${s01['inSample']['compound']['endEquity']} WR={s01['inSample']['compound']['winRate']}%",
        flush=True,
    )
    print(
        f"S01 OOS compound end=${s01['outOfSample']['compound']['endEquity']} WR={s01['outOfSample']['compound']['winRate']}%",
        flush=True,
    )

    s02 = run_s02_oos(train_m, test_m)
    print(
        f"S02 IS  fixed avgPnl=${s02['inSample']['fixed']['avgPnlUsd']} | "
        f"OOS fixed avgPnl=${s02['outOfSample']['fixed']['avgPnlUsd']}",
        flush=True,
    )

    report = {
        "generatedAt": datetime.now(timezone.utc).isoformat().replace("+00:00", "Z"),
        "capital": CAPITAL,
        "protocol": "train_first_8_months / test_last_4_months by exit month",
        "strategy01": s01,
        "strategy02": s02,
    }
    (OUT / "bt_365d_s01_s02_oos_8_4.json").write_text(json.dumps(report, indent=2))

    def s01_line(block: dict, title: str) -> List[str]:
        c, f = block["compound"], block["fixed"]
        return [
            f"### {title}",
            f"- أشهر: {', '.join(block['months'])}",
            f"- مركب: صفقات **{c['trades']}** · WR **{c['winRate']}%** · PF **{c['profitFactor']}** · "
            f"Sharpe **{c['sharpe']}** · نهاية **${c['endEquity']}** · MaxDD **{c['maxDrawdownPct']}%**",
            f"- ثابت $300: صفقات **{f['trades']}** · WR **{f['winRate']}%** · PF **{f['profitFactor']}** · "
            f"Sharpe **{f['sharpe']}** · نهاية **${f['endEquity']}** · MaxDD **{f['maxDrawdownPct']}%**",
            "",
            "**مركب شهري**",
            md_s01_months(c["months"]),
            "",
            "**ثابت شهري**",
            md_s01_months(f["months"]),
            "",
        ]

    def s02_line(block: dict, title: str) -> List[str]:
        fx, cp = block["fixed"], block["compound"]
        return [
            f"### {title}",
            f"- ثابت: متوسط PnL **${fx['avgPnlUsd']}** · نهاية **${fx['avgEndEquity']}** · MaxDD% **{fx['avgMaxDrawdownPct']}**",
            f"- مركب: متوسط PnL **${cp['avgPnlUsd']}** · نهاية **${cp['avgEndEquity']}** · MaxDD% **{cp['avgMaxDrawdownPct']}**",
            "",
            "**ثابت شهري**",
            md_s02_months(fx["months"]),
            "",
            "**مركب شهري**",
            md_s02_months(cp["months"]),
            "",
        ]

    md = [
        "# اختبار خارج العينة · 8 أشهر تدريب / 4 أشهر اختبار",
        "",
        f"توليد: {report['generatedAt']}",
        f"تقسيم: IS={train_m} · OOS={test_m}",
        f"رأس المال: ${CAPITAL} · تكاليف S01: {S01_RT_COST*10000:.0f} bps RT",
        "",
        "## Strategy 01",
        "",
        *s01_line(s01["inSample"], "داخل العينة (IS)"),
        *s01_line(s01["outOfSample"], "خارج العينة (OOS)"),
        "## Strategy 02",
        "",
        *s02_line(s02["inSample"], "داخل العينة (IS)"),
        *s02_line(s02["outOfSample"], "خارج العينة (OOS)"),
        "## حكم سريع",
        "",
    ]
    # verdict helpers
    oos_wr = s01["outOfSample"]["compound"]["winRate"]
    is_wr = s01["inSample"]["compound"]["winRate"]
    oos_pf = s01["outOfSample"]["fixed"]["profitFactor"]
    md.append(
        f"- S01 OOS WR **{oos_wr}%** (IS **{is_wr}%**) · ثابت OOS PF **{oos_pf}** · "
        f"{'يمرّ بوابة WR>50%' if oos_wr > 50 else 'يفشل بوابة WR>50%'}"
    )
    md.append(
        f"- S02 OOS ثابت متوسط PnL **${s02['outOfSample']['fixed']['avgPnlUsd']}** "
        f"(IS **${s02['inSample']['fixed']['avgPnlUsd']}**)"
    )
    md.append("")
    path_md = OUT / "bt_365d_s01_s02_oos_8_4.md"
    path_md.write_text("\n".join(md) + "\n")
    print(f"Saved {path_md}", flush=True)
    print(f"Saved {OUT / 'bt_365d_s01_s02_oos_8_4.json'}", flush=True)
    return 0


if __name__ == "__main__":
    raise SystemExit(main())

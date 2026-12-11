#!/usr/bin/env python3
"""
Rolling walk-forward for Strategy 01 + 02.
Default: train 6 months / test 2 months / step 2 months.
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
from dtb_h1_year_bt import compound_replay, month_key, summarize_fills  # noqa: E402
from mm_inventory_bt import run_mm  # noqa: E402
from year_compound_s01_s02_report import (  # noqa: E402
    CAPITAL,
    S01_RT_COST,
    enrich_months,
    fixed_replay,
    load_s01_probes,
    sharpe_from_returns,
)

OUT = REPO / "artifacts" / "backtests" / "year_compound_reports"
OUT.mkdir(parents=True, exist_ok=True)


def rolling_windows(months: List[str], train_n: int, test_n: int, step: int) -> List[dict]:
    months = sorted(months)
    out = []
    i = 0
    while i + train_n + test_n <= len(months):
        train = months[i : i + train_n]
        test = months[i + train_n : i + train_n + test_n]
        out.append({"train": train, "test": test, "startIdx": i})
        i += step
    return out


def filter_by_months(probes: List[dict], months: List[str]) -> List[dict]:
    allow = set(months)
    return [p for p in probes if month_key(int(p["t_exit"])) in allow]


def s01_block(probes: List[dict]) -> dict:
    if not probes:
        empty = {
            "trades": 0,
            "winRate": 0.0,
            "profitFactor": 0.0,
            "sharpe": 0.0,
            "endEquity": CAPITAL,
            "pnlUsd": 0.0,
            "maxDrawdownUsd": 0.0,
            "maxDrawdownPct": 0.0,
        }
        return {"compound": empty, "fixed": empty}
    c_fills, _ = compound_replay(probes, CAPITAL, 0.2)
    c_sum = summarize_fills(c_fills, CAPITAL)
    f_fills, f_meta = fixed_replay(probes, CAPITAL, 300.0)
    f_sum = f_meta["summary"]
    return {
        "compound": {
            "trades": c_sum["trades"],
            "winRate": c_sum["winRate"],
            "profitFactor": c_sum["profitFactor"],
            "sharpe": sharpe_from_returns(
                [float(f["pnl_usd"]) / float(f["notional"]) for f in c_fills if f.get("notional")]
            ),
            "endEquity": round(sum(float(f["pnl_usd"]) for f in c_fills) + CAPITAL, 2),
            "pnlUsd": round(sum(float(f["pnl_usd"]) for f in c_fills), 2),
            "maxDrawdownUsd": c_sum["maxDrawdownUsd"],
            "maxDrawdownPct": c_sum["maxDrawdownPct"],
        },
        "fixed": {
            "trades": f_sum["trades"],
            "winRate": f_sum["winRate"],
            "profitFactor": f_sum["profitFactor"],
            "sharpe": sharpe_from_returns([float(f["pnl_usd"]) / 300.0 for f in f_fills]),
            "endEquity": f_meta["endEquity"],
            "pnlUsd": f_meta["pnlTotal"],
            "maxDrawdownUsd": f_meta["maxDrawdownUsd"],
            "maxDrawdownPct": f_meta["maxDrawdownPct"],
        },
    }


def mm_slice(per_full: List[dict], mode: str, months: List[str]) -> dict:
    allow = set(months)
    rows = []
    for r in per_full:
        block = r[mode]
        mlist = [m for m in (block.get("months") or []) if m["month"] in allow]
        pnl = sum(m["pnlUsd"] for m in mlist)
        dd = max((m.get("maxDrawdownPct") or 0) for m in mlist) if mlist else 0.0
        rows.append(
            {
                "symbol": r["symbol"],
                "pnlUsd": round(pnl, 2),
                "endEquity": round(CAPITAL + pnl, 2),
                "maxDrawdownPct": round(dd, 2),
                "fills": sum(m.get("fills", 0) for m in mlist),
            }
        )
    n = max(len(rows), 1)
    return {
        "avgPnlUsd": round(sum(x["pnlUsd"] for x in rows) / n, 2),
        "avgEndEquity": round(sum(x["endEquity"] for x in rows) / n, 2),
        "avgMaxDrawdownPct": round(sum(x["maxDrawdownPct"] for x in rows) / n, 2),
        "totalFills": sum(x["fills"] for x in rows),
        "perSymbol": rows,
    }


def main() -> int:
    train_n, test_n, step = 6, 2, 2
    print(f"===== Walk-forward train={train_n}m test={test_n}m step={step}m =====", flush=True)

    probes = load_s01_probes()
    months = sorted({month_key(int(p["t_exit"])) for p in probes})
    windows = rolling_windows(months, train_n, test_n, step)
    print(f"calendar months={months}", flush=True)
    print(f"windows={len(windows)}", flush=True)
    if not windows:
        raise SystemExit("not enough months for walk-forward")

    # Preload MM once
    symbols = ["BTCUSDT", "ETHUSDT", "SOLUSDT", "BNBUSDT", "ADAUSDT"]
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
    per_full = []
    for sym in symbols:
        bars = load_5m(sym)
        if not bars:
            continue
        end_ms = int(bars[-1]["t"])
        start_ms = end_ms - 365 * 86_400_000
        window = [b for b in bars if int(b["t"]) >= start_ms]
        if len(window) < 1000:
            continue
        print(f"MM preload {sym} …", flush=True)
        per_full.append(
            {
                "symbol": sym,
                "fixed": run_mm(window, scale_with_equity=False, **common),
                "compound": run_mm(
                    window,
                    scale_with_equity=True,
                    order_frac=0.04,
                    max_inv_frac=0.20,
                    **common,
                ),
            }
        )

    folds = []
    for wi, w in enumerate(windows, 1):
        print(f"--- fold {wi}/{len(windows)} IS={w['train']} OOS={w['test']} ---", flush=True)
        is_p = filter_by_months(probes, w["train"])
        oos_p = filter_by_months(probes, w["test"])
        s01_is = s01_block(is_p)
        s01_oos = s01_block(oos_p)
        s02_is = {
            "fixed": mm_slice(per_full, "fixed", w["train"]),
            "compound": mm_slice(per_full, "compound", w["train"]),
        }
        s02_oos = {
            "fixed": mm_slice(per_full, "fixed", w["test"]),
            "compound": mm_slice(per_full, "compound", w["test"]),
        }
        fold = {
            "fold": wi,
            "trainMonths": w["train"],
            "testMonths": w["test"],
            "strategy01": {"inSample": s01_is, "outOfSample": s01_oos},
            "strategy02": {"inSample": s02_is, "outOfSample": s02_oos},
            "passWrGateOOS": s01_oos["fixed"]["winRate"] > 50,
        }
        folds.append(fold)
        print(
            f"  S01 OOS fixed WR={s01_oos['fixed']['winRate']}% PF={s01_oos['fixed']['profitFactor']} "
            f"pnl=${s01_oos['fixed']['pnlUsd']} | S02 OOS fixed avgPnl=${s02_oos['fixed']['avgPnlUsd']}",
            flush=True,
        )

    # Aggregate OOS
    s01_oos_wrs = [f["strategy01"]["outOfSample"]["fixed"]["winRate"] for f in folds]
    s01_oos_pfs = [f["strategy01"]["outOfSample"]["fixed"]["profitFactor"] for f in folds]
    s01_oos_pnls = [f["strategy01"]["outOfSample"]["fixed"]["pnlUsd"] for f in folds]
    s02_oos_pnls = [f["strategy02"]["outOfSample"]["fixed"]["avgPnlUsd"] for f in folds]
    passes = sum(1 for f in folds if f["passWrGateOOS"])

    def avg(xs: List[float]) -> float:
        return round(sum(xs) / len(xs), 3) if xs else 0.0

    summary = {
        "folds": len(folds),
        "s01_oos_fixed": {
            "avgWinRate": avg(s01_oos_wrs),
            "avgPF": avg(s01_oos_pfs),
            "avgPnlUsd": avg(s01_oos_pnls),
            "minWinRate": min(s01_oos_wrs) if s01_oos_wrs else 0,
            "maxWinRate": max(s01_oos_wrs) if s01_oos_wrs else 0,
            "foldsPassWr50": passes,
        },
        "s02_oos_fixed": {
            "avgPnlUsd": avg(s02_oos_pnls),
            "minPnlUsd": min(s02_oos_pnls) if s02_oos_pnls else 0,
            "maxPnlUsd": max(s02_oos_pnls) if s02_oos_pnls else 0,
        },
    }

    report = {
        "generatedAt": datetime.now(timezone.utc).isoformat().replace("+00:00", "Z"),
        "protocol": {
            "trainMonths": train_n,
            "testMonths": test_n,
            "stepMonths": step,
            "capital": CAPITAL,
            "s01CostsRoundTripFrac": S01_RT_COST,
        },
        "calendarMonths": months,
        "summary": summary,
        "folds": folds,
    }
    (OUT / "bt_365d_s01_s02_walkforward_6_2_step2.json").write_text(json.dumps(report, indent=2))

    lines = [
        "# Walk-Forward متدحرج · تدريب 6 / اختبار 2 / إزاحة 2",
        "",
        f"توليد: {report['generatedAt']}",
        f"أشهر التقويم: {', '.join(months)}",
        f"عدد النوافذ: **{len(folds)}**",
        "",
        "## ملخص OOS المجمّع",
        "",
        f"- S01 ثابت: متوسط WR **{summary['s01_oos_fixed']['avgWinRate']}%** "
        f"(min {summary['s01_oos_fixed']['minWinRate']} / max {summary['s01_oos_fixed']['maxWinRate']}) · "
        f"متوسط PF **{summary['s01_oos_fixed']['avgPF']}** · متوسط PnL **${summary['s01_oos_fixed']['avgPnlUsd']}**",
        f"- نوافذ S01 تمرّ WR>50%: **{passes}/{len(folds)}**",
        f"- S02 ثابت: متوسط PnL **${summary['s02_oos_fixed']['avgPnlUsd']}** "
        f"(min ${summary['s02_oos_fixed']['minPnlUsd']} / max ${summary['s02_oos_fixed']['maxPnlUsd']})",
        "",
        "## النوافذ",
        "",
        "| # | تدريب | اختبار | S01 OOS WR | S01 OOS PF | S01 OOS PnL$ | S02 OOS PnL$ | بوابة |",
        "|---:|---|---|---:|---:|---:|---:|:---:|",
    ]
    for f in folds:
        o1 = f["strategy01"]["outOfSample"]["fixed"]
        o2 = f["strategy02"]["outOfSample"]["fixed"]
        gate = "✅" if f["passWrGateOOS"] else "❌"
        lines.append(
            f"| {f['fold']} | {f['trainMonths'][0]}→{f['trainMonths'][-1]} | "
            f"{f['testMonths'][0]}→{f['testMonths'][-1]} | {o1['winRate']} | {o1['profitFactor']} | "
            f"{o1['pnlUsd']} | {o2['avgPnlUsd']} | {gate} |"
        )

    lines += ["", "## تفاصيل كل نافذة", ""]
    for f in folds:
        o1c = f["strategy01"]["outOfSample"]["compound"]
        o1f = f["strategy01"]["outOfSample"]["fixed"]
        i1f = f["strategy01"]["inSample"]["fixed"]
        lines += [
            f"### نافذة {f['fold']}: IS {f['trainMonths'][0]}–{f['trainMonths'][-1]} · "
            f"OOS {f['testMonths'][0]}–{f['testMonths'][-1]}",
            f"- S01 IS ثابت: WR {i1f['winRate']}% · PF {i1f['profitFactor']} · PnL ${i1f['pnlUsd']}",
            f"- S01 OOS ثابت: WR **{o1f['winRate']}%** · PF **{o1f['profitFactor']}** · "
            f"Sharpe {o1f['sharpe']} · PnL **${o1f['pnlUsd']}** · MaxDD% {o1f['maxDrawdownPct']}",
            f"- S01 OOS مركب: WR {o1c['winRate']}% · نهاية ${o1c['endEquity']} · MaxDD% {o1c['maxDrawdownPct']}",
            f"- S02 OOS ثابت متوسط PnL **${f['strategy02']['outOfSample']['fixed']['avgPnlUsd']}** · "
            f"مركب **${f['strategy02']['outOfSample']['compound']['avgPnlUsd']}**",
            "",
        ]

    path_md = OUT / "bt_365d_s01_s02_walkforward_6_2_step2.md"
    path_md.write_text("\n".join(lines) + "\n")
    print(f"Saved {path_md}", flush=True)
    print(json.dumps(summary, indent=2), flush=True)
    return 0


if __name__ == "__main__":
    raise SystemExit(main())

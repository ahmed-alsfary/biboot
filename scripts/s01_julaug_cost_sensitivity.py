#!/usr/bin/env python3
"""
S01 cost sensitivity on the Jul–Aug walk-forward OOS fold (fold 1 of 6/2 step2).
Reports fixed $300 at 14 / 28 / 40 bps round-trip, plus random-sign null @28/40.
"""

from __future__ import annotations

import json
import sys
from datetime import datetime, timezone
from pathlib import Path

REPO = Path(__file__).resolve().parents[1]
sys.path.insert(0, str(REPO / "scripts"))

from oos_baseline_cost_sensitivity import (  # noqa: E402
    BASE_RT,
    fixed_stats,
    probes_with_rt,
    random_baseline_mc,
)
from oos_s01_s02_report import filter_probes_by_exit_month  # noqa: E402
from year_compound_s01_s02_report import load_s01_probes  # noqa: E402

OUT = REPO / "artifacts" / "backtests" / "year_compound_reports"
OUT.mkdir(parents=True, exist_ok=True)

WINDOW = ["2026-07", "2026-08"]
BPS_LEVELS = [14, 28, 40]


def main() -> int:
    probes = []
    for p in load_s01_probes():
        if "pnl_per_usd_raw" in p:
            probes.append(p)
        else:
            raw = float(p["pnl_per_usd"]) + BASE_RT
            probes.append({**p, "pnl_per_usd_raw": raw})

    win = filter_probes_by_exit_month(probes, WINDOW)
    print(f"Jul–Aug trades={len(win)}", flush=True)

    by_bps = {}
    for bps in BPS_LEVELS:
        rt = bps / 10000.0
        st = fixed_stats(probes_with_rt(win, rt))
        by_bps[bps] = st
        print(
            f"  {bps} bps · N={st['trades']} WR={st['winRate']} PF={st['profitFactor']} "
            f"PnL=${st['pnlUsd']} MaxDD%={st['maxDrawdownPct']}",
            flush=True,
        )

    print("Random null @28 bps …", flush=True)
    null28 = random_baseline_mc(win, 28 / 10000.0, n_sims=1000, seed=11)
    print("Random null @40 bps …", flush=True)
    null40 = random_baseline_mc(win, 40 / 10000.0, n_sims=1000, seed=11)

    report = {
        "generatedAt": datetime.now(timezone.utc).isoformat().replace("+00:00", "Z"),
        "window": WINDOW,
        "note": "Walk-forward fold 1 OOS (train Jan–Jun → test Jul–Aug). Fixed $300.",
        "costSensitivity": {str(b): by_bps[b] for b in BPS_LEVELS},
        "pnlDrop14to28": round(by_bps[28]["pnlUsd"] - by_bps[14]["pnlUsd"], 2),
        "pnlDrop14to40": round(by_bps[40]["pnlUsd"] - by_bps[14]["pnlUsd"], 2),
        "passWrGate": {str(b): by_bps[b]["winRate"] > 50 for b in BPS_LEVELS},
        "stillProfitable": {str(b): by_bps[b]["pnlUsd"] > 0 and by_bps[b]["profitFactor"] > 1 for b in BPS_LEVELS},
        "randomBaseline": {"rt28bps": null28, "rt40bps": null40},
    }
    (OUT / "bt_365d_s01_julaug_cost_sensitivity.json").write_text(json.dumps(report, indent=2))

    lines = [
        "# S01 — حساسية التكاليف · يوليو–أغسطس 2026",
        "",
        f"توليد: {report['generatedAt']}",
        f"النافذة: **{'–'.join(WINDOW)}** (طية walk-forward الأولى · OOS بعد تدريب 6 أشهر)",
        "حجم ثابت $300 · بدون إعادة ضبط معلمات",
        "",
        "## النتائج",
        "",
        "| RT bps | صفقات | WR% | PF | Sharpe | PnL $ | MaxDD% | WR>50؟ | ربح؟ |",
        "|---:|---:|---:|---:|---:|---:|---:|:---:|:---:|",
    ]
    for b in BPS_LEVELS:
        st = by_bps[b]
        lines.append(
            f"| {b} | {st['trades']} | {st['winRate']} | {st['profitFactor']} | {st['sharpe']} | "
            f"{st['pnlUsd']} | {st['maxDrawdownPct']} | "
            f"{'نعم' if report['passWrGate'][str(b)] else 'لا'} | "
            f"{'نعم' if report['stillProfitable'][str(b)] else 'لا'} |"
        )
    lines += [
        "",
        f"- ΔPnL 14→28 bps: **${report['pnlDrop14to28']}**",
        f"- ΔPnL 14→40 bps: **${report['pnlDrop14to40']}**",
        "",
        "## مقابل خط أساس عشوائي",
        "",
        f"- @28 bps: فعلي ${null28['actual']['pnlUsd']} · عشوائي متوسط ${null28['null']['meanPnlUsd']} · "
        f"مئينيه **{null28['actualPnlPercentile']}%**",
        f"- @40 bps: فعلي ${null40['actual']['pnlUsd']} · عشوائي متوسط ${null40['null']['meanPnlUsd']} · "
        f"مئينيه **{null40['actualPnlPercentile']}%**",
        "",
        "## خلاصة",
        "",
        "نافذة يوليو–أغسطس هي الأضعف شهريًا في سنة 2026؛ هذا الاختبار يقيس تحمّل التكاليف هناك.",
        "",
    ]
    path = OUT / "bt_365d_s01_julaug_cost_sensitivity.md"
    path.write_text("\n".join(lines) + "\n")
    print(f"Saved {path}", flush=True)
    return 0


if __name__ == "__main__":
    raise SystemExit(main())

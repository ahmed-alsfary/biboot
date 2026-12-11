#!/usr/bin/env python3
"""Growth backtest for S01 on 2025 and 2026 with current ops caps (compound 20%, concurrent 15)."""

from __future__ import annotations

import json
import sys
from datetime import datetime, timezone
from pathlib import Path

REPO = Path(__file__).resolve().parents[1]
sys.path.insert(0, str(REPO / "scripts"))

from s01_fixed_mtm_stress import all_stops_stress  # noqa: E402
from s01_risk_overlay import (  # noqa: E402
    compound_replay_with_risk,
    fixed_replay_with_risk,
    month_key,
)

CFG = json.loads((REPO / "artifacts/strategies/01_double_top_bottom/config.json").read_text())
RISK = CFG["riskManagement"]
CAPITAL = 3000.0
RT = 14.0
OUT = REPO / "artifacts/backtests/year_compound_reports"

P2026 = REPO / "artifacts/backtests/double_tb_h4h1/bt_365d_HA_relax_H4H1_risk20_compound_fills.jsonl"
P2025 = REPO / "artifacts/backtests/year_compound_reports/bt_pre2026_s01_locked_fills.jsonl"


def load(path: Path, exclude=None):
    exclude = set(exclude or [])
    rows = []
    with path.open() as f:
        for line in f:
            if not line.strip():
                continue
            r = json.loads(line)
            if month_key(int(r["t_exit"])) in exclude:
                continue
            if "pnl_per_usd_raw" not in r:
                if "pnl_usd" in r and r.get("notional"):
                    raw = float(r["pnl_usd"]) / float(r["notional"])
                elif "pnl_per_usd" in r:
                    raw = float(r.get("pnl_per_usd_raw", float(r["pnl_per_usd"]) + 0.0014))
                else:
                    raw = 0.0
                r = {**r, "pnl_per_usd_raw": raw}
            rows.append(r)
    return rows


def pack_compound(meta):
    s = meta["summary"]
    return {
        "trades": s["trades"],
        "winRate": s["winRate"],
        "profitFactor": s["profitFactor"],
        "pnlUsd": meta["pnlTotal"],
        "endEquity": meta["endEquity"],
        "maxDD_pct": meta["maxDrawdownPct"],
        "maxDD_usd": meta["maxDrawdownUsd"],
        "maxConcurrent": meta["maxConcurrentOpens"],
        "skipped": meta.get("skipped") or {},
        "growthMult": round(meta["endEquity"] / CAPITAL, 3),
        "growthPct": round((meta["endEquity"] / CAPITAL - 1) * 100, 1),
        "months": meta.get("months") or [],
    }


def run(rows: list) -> dict:
    fills_r, meta_r = compound_replay_with_risk(
        rows, CAPITAL, 0.2, rt_bps=RT, risk_cfg=RISK, apply_risk=True
    )
    _, meta_b = compound_replay_with_risk(
        rows, CAPITAL, 0.2, rt_bps=RT, risk_cfg=RISK, apply_risk=False
    )
    _, meta_f = fixed_replay_with_risk(
        rows, CAPITAL, 300.0, rt_bps=RT, risk_cfg=RISK, apply_risk=True
    )
    stress = all_stops_stress(fills_r, CAPITAL)
    return {
        "compound_risk": pack_compound(meta_r),
        "compound_base_noCap": {
            "trades": meta_b["summary"]["trades"],
            "winRate": meta_b["summary"]["winRate"],
            "profitFactor": meta_b["summary"]["profitFactor"],
            "pnlUsd": meta_b["pnlTotal"],
            "endEquity": meta_b["endEquity"],
            "maxDD_pct": meta_b["maxDrawdownPct"],
            "maxConcurrent": meta_b["maxConcurrentOpens"],
            "growthPct": round((meta_b["endEquity"] / CAPITAL - 1) * 100, 1),
        },
        "fixed300_risk": {
            "trades": meta_f["summary"]["trades"],
            "winRate": meta_f["summary"]["winRate"],
            "profitFactor": meta_f["summary"]["profitFactor"],
            "pnlUsd": meta_f["pnlTotal"],
            "endEquity": meta_f["endEquity"],
            "maxDD_pct": meta_f["maxDrawdownPct"],
            "maxConcurrent": meta_f["maxConcurrentOpens"],
            "growthPct": round((meta_f["endEquity"] / CAPITAL - 1) * 100, 1),
        },
        "allStops": stress,
    }


def main() -> int:
    rows26 = load(P2026)
    rows25_full = load(P2025)
    rows25 = load(P2025, exclude={"2025-12"})
    print(
        f"caps concurrent={RISK['maxConcurrentOpens']} exposure={RISK['maxGrossExposureFrac']} "
        f"n2026={len(rows26)} n2025={len(rows25_full)}",
        flush=True,
    )

    results = {
        "2026": run(rows26),
        "2025_full": run(rows25_full),
        "2025_exDec": run(rows25),
    }
    report = {
        "generatedAt": datetime.now(timezone.utc).isoformat().replace("+00:00", "Z"),
        "capital": CAPITAL,
        "rtBps": RT,
        "sizing": "compound_20pct",
        "riskManagement": {
            "maxConcurrentOpens": RISK["maxConcurrentOpens"],
            "maxGrossExposureFrac": RISK["maxGrossExposureFrac"],
            "maxDrawdownPausePct": RISK["pause"]["maxDrawdownPausePct"],
        },
        "results": results,
    }
    (OUT / "bt_s01_growth_2025_2026.json").write_text(json.dumps(report, indent=2))

    lines = [
        "# S01 — نمو وباك تست · 2025 و 2026",
        "",
        f"توليد: {report['generatedAt']}",
        f"رأس المال: **${CAPITAL:,.0f}** · حجم: **مركّب 20%** · تكاليف: **{RT:.0f} bps**",
        f"سقف: متزامن ≤ **{RISK['maxConcurrentOpens']}** · تعرض ≤ **{RISK['maxGrossExposureFrac']*100:.0f}%** · "
        f"إيقاف DD عند **{RISK['pause']['maxDrawdownPausePct']:.0f}%**",
        "",
        "## ملخص النمو (مركّب + السقف الحالي)",
        "",
        "| نافذة | صفقات | WR% | PF | من $3k → | PnL $ | نمو% | MaxDD% | متزامن |",
        "|---|---:|---:|---:|---:|---:|---:|---:|---:|",
    ]
    for key, title in [
        ("2026", "2026"),
        ("2025_full", "2025 كامل"),
        ("2025_exDec", "2025 بلا ديسمبر"),
    ]:
        r = results[key]["compound_risk"]
        lines.append(
            f"| {title} | {r['trades']} | {r['winRate']} | {r['profitFactor']} | "
            f"**${r['endEquity']:,.0f}** | {r['pnlUsd']:,.0f} | **{r['growthPct']}%** | "
            f"{r['maxDD_pct']} | {r['maxConcurrent']} |"
        )

    r26 = results["2026"]
    lines += [
        "",
        "## مقارنة @2026",
        "",
        "| وضع | End $ | نمو% | MaxDD% | متزامن |",
        "|---|---:|---:|---:|---:|",
    ]
    for label, key in [
        ("مركّب + سقف 15", "compound_risk"),
        ("مركّب بلا سقف", "compound_base_noCap"),
        ("ثابت $300 + سقف", "fixed300_risk"),
    ]:
        x = r26[key]
        lines.append(
            f"| {label} | {x['endEquity']:,.0f} | {x['growthPct']}% | {x['maxDD_pct']} | {x['maxConcurrent']} |"
        )

    lines += [
        "",
        "## شهري — 2026",
        "",
        "| الشهر | N | WR% | PnL $ | بداية | نهاية |",
        "|---|---:|---:|---:|---:|---:|",
    ]
    for m in results["2026"]["compound_risk"]["months"]:
        lines.append(
            f"| {m['month']} | {m['trades']} | {m['winRate']} | {m['pnlUsd']} | "
            f"{m['startEquity']} | {m['endEquity']} |"
        )

    lines += [
        "",
        "## شهري — 2025 كامل",
        "",
        "| الشهر | N | WR% | PnL $ | بداية | نهاية |",
        "|---|---:|---:|---:|---:|---:|",
    ]
    for m in results["2025_full"]["compound_risk"]["months"]:
        lines.append(
            f"| {m['month']} | {m['trades']} | {m['winRate']} | {m['pnlUsd']} | "
            f"{m['startEquity']} | {m['endEquity']} |"
        )

    a26 = results["2026"]["allStops"]
    a25 = results["2025_full"]["allStops"]
    lines += [
        "",
        "## صدمة كل الوقوف معاً",
        "",
        f"- 2026: صدمة **${a26['worstAllStopsShockUsd']}** · MaxDD تحتها "
        f"**{a26['maxDrawdownAllStopsTogetherPct']}%** (متزامن {a26['worstAllStopsConcurrent']})",
        f"- 2025: صدمة **${a25['worstAllStopsShockUsd']}** · MaxDD تحتها "
        f"**{a25['maxDrawdownAllStopsTogetherPct']}%** (متزامن {a25['worstAllStopsConcurrent']})",
        "",
        "## خلاصة",
        "",
        f"- **2026:** $3,000 → **${results['2026']['compound_risk']['endEquity']:,.0f}** "
        f"(نمو **{results['2026']['compound_risk']['growthPct']}%**)",
        f"- **2025 كامل:** $3,000 → **${results['2025_full']['compound_risk']['endEquity']:,.0f}** "
        f"(نمو **{results['2025_full']['compound_risk']['growthPct']}%**)",
        f"- **2025 بلا ديسمبر:** $3,000 → **${results['2025_exDec']['compound_risk']['endEquity']:,.0f}** "
        f"(نمو **{results['2025_exDec']['compound_risk']['growthPct']}%**)",
        "",
    ]
    path = OUT / "bt_s01_growth_2025_2026.md"
    path.write_text("\n".join(lines) + "\n")
    print(f"Saved {path}", flush=True)
    for key in ("2026", "2025_full", "2025_exDec"):
        r = results[key]["compound_risk"]
        print(
            f"{key}: N={r['trades']} WR={r['winRate']} PF={r['profitFactor']} "
            f"end=${r['endEquity']} growth={r['growthPct']}% DD={r['maxDD_pct']}% conc={r['maxConcurrent']}",
            flush=True,
        )
    return 0


if __name__ == "__main__":
    raise SystemExit(main())

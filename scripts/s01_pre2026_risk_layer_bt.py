#!/usr/bin/env python3
"""
Re-test S01 2025 signals with risk overlay vs baseline.
- Exclude December 2025 (partial/noisy month in prior report)
- Costs: 14 bps and 28 bps
- Does not regenerate signals (no leakage / no retune)
"""

from __future__ import annotations

import json
import sys
from datetime import datetime, timezone
from pathlib import Path

REPO = Path(__file__).resolve().parents[1]
sys.path.insert(0, str(REPO / "scripts"))

from s01_risk_overlay import (  # noqa: E402
    DEFAULT_RISK,
    compound_replay_with_risk,
    fixed_replay_with_risk,
    month_key,
)

FILLS = REPO / "artifacts" / "backtests" / "year_compound_reports" / "bt_pre2026_s01_locked_fills.jsonl"
CFG = REPO / "artifacts" / "strategies" / "01_double_top_bottom" / "config.json"
OUT = REPO / "artifacts" / "backtests" / "year_compound_reports"
CAPITAL = 3000.0
RISK_FRAC = 0.2
NOTIONAL = 300.0
EXCLUDE_MONTHS = {"2025-12"}


def load_probes():
    rows = []
    with FILLS.open() as f:
        for line in f:
            if not line.strip():
                continue
            p = json.loads(line)
            if month_key(int(p["t_exit"])) in EXCLUDE_MONTHS:
                continue
            rows.append(p)
    return rows


def pack(meta: dict) -> dict:
    s = meta["summary"]
    return {
        "trades": s["trades"],
        "winRate": s["winRate"],
        "profitFactor": s["profitFactor"],
        "pnlUsd": meta["pnlTotal"],
        "endEquity": meta["endEquity"],
        "maxDrawdownUsd": meta["maxDrawdownUsd"],
        "maxDrawdownPct": meta["maxDrawdownPct"],
        "maxConcurrentOpens": meta["maxConcurrentOpens"],
        "skipped": meta.get("skipped") or {},
        "signalsIn": meta.get("signalsIn"),
        "fillsOut": meta.get("fillsOut"),
    }


def main() -> int:
    cfg = json.loads(CFG.read_text())
    risk = cfg.get("riskManagement") or DEFAULT_RISK
    probes = load_probes()
    print(f"Probes excl Dec2025: {len(probes)}", flush=True)

    report = {
        "generatedAt": datetime.now(timezone.utc).isoformat().replace("+00:00", "Z"),
        "window": "2025-01..2025-11",
        "excludedMonths": sorted(EXCLUDE_MONTHS),
        "signalSource": str(FILLS),
        "noSignalRetune": True,
        "riskManagement": risk,
        "costsRoundTripBps": [14, 28],
        "scenarios": {},
    }

    for bps in (14, 28):
        _, base_c = compound_replay_with_risk(
            probes, CAPITAL, RISK_FRAC, rt_bps=bps, risk_cfg=risk, apply_risk=False
        )
        _, risk_c = compound_replay_with_risk(
            probes, CAPITAL, RISK_FRAC, rt_bps=bps, risk_cfg=risk, apply_risk=True
        )
        _, base_f = fixed_replay_with_risk(
            probes, CAPITAL, NOTIONAL, rt_bps=bps, risk_cfg=risk, apply_risk=False
        )
        _, risk_f = fixed_replay_with_risk(
            probes, CAPITAL, NOTIONAL, rt_bps=bps, risk_cfg=risk, apply_risk=True
        )
        report["scenarios"][str(bps)] = {
            "compound20_baseline": pack(base_c),
            "compound20_riskLayer": pack(risk_c),
            "fixed300_baseline": pack(base_f),
            "fixed300_riskLayer": pack(risk_f),
            "compoundPnlDelta": round(risk_c["pnlTotal"] - base_c["pnlTotal"], 2),
            "fixedPnlDelta": round(risk_f["pnlTotal"] - base_f["pnlTotal"], 2),
            "compoundConcurrent": {
                "baseline": base_c["maxConcurrentOpens"],
                "riskLayer": risk_c["maxConcurrentOpens"],
            },
        }
        print(
            f"@{bps}bps compound base PnL={base_c['pnlTotal']} conc={base_c['maxConcurrentOpens']} | "
            f"risk PnL={risk_c['pnlTotal']} conc={risk_c['maxConcurrentOpens']} skip={risk_c.get('skipped')}",
            flush=True,
        )

    (OUT / "bt_pre2026_s01_risk_layer.json").write_text(json.dumps(report, indent=2))

    lines = [
        "# S01 — طبقة مخاطر على 2025 (بدون ديسمبر) · 14/28 bps",
        "",
        f"توليد: {report['generatedAt']}",
        "النافذة: **2025-01 → 2025-11** (استبعاد ديسمبر) · إشارات مقفولة بلا إعادة ضبط",
        "",
        "## قواعد الطبقة",
        "",
        f"- تعرض إجمالي ≤ **{risk['maxGrossExposureFrac']*100:.0f}%** حقوق",
        f"- متزامن أقصى **{risk['maxConcurrentOpens']}**",
        f"- وقف أولًا عند تعارض الشمعة: **{risk['ambiguousBarPolicy']}**",
        f"- إيقاف: {risk['pause']['afterConsecutiveLosses']} خسائر متتالية → "
        f"{risk['pause']['pauseHoursAfterLossStreak']}س · "
        f"DD≥{risk['pause']['maxDrawdownPausePct']}% حتى DD<{risk['pause']['resumeWhenDrawdownPctBelow']}%",
        "- تكاليف المواصفة: **14 bps** RT (واختبار 28)",
        "",
        "## مركّب 20%",
        "",
        "| RT bps | وضع | صفقات | WR% | PF | PnL $ | End $ | MaxDD% | متزامن |",
        "|---:|---|---:|---:|---:|---:|---:|---:|---:|",
    ]
    for bps in (14, 28):
        sc = report["scenarios"][str(bps)]
        for tag, key in (("baseline", "compound20_baseline"), ("risk", "compound20_riskLayer")):
            r = sc[key]
            lines.append(
                f"| {bps} | {tag} | {r['trades']} | {r['winRate']} | {r['profitFactor']} | "
                f"{r['pnlUsd']} | {r['endEquity']} | {r['maxDrawdownPct']} | {r['maxConcurrentOpens']} |"
            )
    lines += [
        "",
        "## ثابت $300",
        "",
        "| RT bps | وضع | صفقات | WR% | PF | PnL $ | MaxDD% | متزامن |",
        "|---:|---|---:|---:|---:|---:|---:|---:|",
    ]
    for bps in (14, 28):
        sc = report["scenarios"][str(bps)]
        for tag, key in (("baseline", "fixed300_baseline"), ("risk", "fixed300_riskLayer")):
            r = sc[key]
            lines.append(
                f"| {bps} | {tag} | {r['trades']} | {r['winRate']} | {r['profitFactor']} | "
                f"{r['pnlUsd']} | {r['maxDrawdownPct']} | {r['maxConcurrentOpens']} |"
            )

    sc14 = report["scenarios"]["14"]
    sc28 = report["scenarios"]["28"]
    lines += [
        "",
        "## أثر الطبقة",
        "",
        f"- @14 bps مركّب ΔPnL: **${sc14['compoundPnlDelta']}** · "
        f"متزامن {sc14['compoundConcurrent']['baseline']}→{sc14['compoundConcurrent']['riskLayer']}",
        f"- @28 bps مركّب ΔPnL: **${sc28['compoundPnlDelta']}**",
        f"- تخطّيات @14 risk: `{sc14['compound20_riskLayer']['skipped']}`",
        f"- تخطّيات @28 risk: `{sc28['compound20_riskLayer']['skipped']}`",
        "",
        "## خلاصة",
        "",
        "الطبقة تقطع التعرض المتزامن ولا تعيد ضبط VOL/AGPro/Daily/D3A. "
        "إن بقي WR>50 وPF>1 مع انخفاض معتدل في PnL → الحافة محفوظة تشغيليًا.",
        "",
    ]
    path = OUT / "bt_pre2026_s01_risk_layer.md"
    path.write_text("\n".join(lines) + "\n")
    print(f"Saved {path}", flush=True)
    return 0


if __name__ == "__main__":
    raise SystemExit(main())

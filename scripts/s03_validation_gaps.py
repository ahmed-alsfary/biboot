#!/usr/bin/env python3
"""
S03 validation gap fixes (critique response):
  - Stronger gates: PF @28bps, expectancy after cost (not WR alone)
  - Exposure caps 100% vs 300% (S01 ops default is 300%, not 100%)
  - All-stops + stop-fill slippage 0.5% / 1.0% of notional on SL exits & stress shock
  - Document OOS>IS / WF caveats in report
Does NOT retune Q_cool18 params.
"""

from __future__ import annotations

import json
import sys
from datetime import datetime, timezone
from pathlib import Path
from typing import Dict, List

REPO = Path(__file__).resolve().parents[1]
sys.path.insert(0, str(REPO / "scripts"))

from dtb_h1_year_bt import compound_replay, month_key, summarize_fills  # noqa: E402
from oos_s01_s02_report import filter_probes_by_exit_month, split_months  # noqa: E402
from s01_fixed_mtm_stress import all_stops_stress, risk_per_usd  # noqa: E402
from s01_risk_overlay import fixed_replay_with_risk  # noqa: E402
from year_compound_s01_s02_report import fixed_replay, sharpe_from_returns  # noqa: E402

FILLS_2026 = REPO / "artifacts" / "backtests" / "mean_rev_rsi_div" / "bt_365d_Q_cool18_fills.jsonl"
FILLS_PRE = REPO / "artifacts" / "backtests" / "mean_rev_rsi_div" / "bt_pre2026_s03_Q_cool18_fills.jsonl"
OUT = REPO / "artifacts" / "backtests" / "mean_rev_rsi_div"

CAPITAL = 3000.0
NOTIONAL = 300.0
RT14 = 14 / 10000.0
RT28 = 28 / 10000.0


def load_probes(path: Path) -> List[dict]:
    rows = []
    with path.open() as fh:
        for line in fh:
            if not line.strip():
                continue
            f = json.loads(line)
            if "pnl_per_usd_raw" in f:
                raw = float(f["pnl_per_usd_raw"])
            else:
                n = float(f.get("notional") or 0) or 1.0
                raw = float(f["pnl_usd"]) / n
            rows.append({**f, "pnl_per_usd_raw": raw, "pnl_per_usd": raw})
    return rows


def with_rt(probes: List[dict], rt: float) -> List[dict]:
    return [{**p, "pnl_per_usd": float(p["pnl_per_usd_raw"]) - rt} for p in probes]


def with_stop_slip(probes: List[dict], slip_pct: float) -> List[dict]:
    """Worsen SL fills by slip_pct of notional (models gap/slip through stop)."""
    out = []
    for p in probes:
        raw = float(p["pnl_per_usd_raw"])
        if str(p.get("outcome") or "") == "SL":
            raw = raw - slip_pct
        out.append({**p, "pnl_per_usd_raw": raw, "pnl_per_usd": raw, "stopSlipPct": slip_pct})
    return out


def stats_block(probes: List[dict], rt: float = 0.0) -> dict:
    p = with_rt(probes, rt) if rt else probes
    if not p:
        return {
            "trades": 0,
            "winRate": 0.0,
            "profitFactor": 0.0,
            "expectancyUsd": 0.0,
            "avgPnlPerUsd": 0.0,
            "endEquity": CAPITAL,
            "pnlUsd": 0.0,
            "maxDrawdownUsd": 0.0,
        }
    fills, meta = fixed_replay(p, CAPITAL, NOTIONAL)
    s = meta["summary"]
    n = max(s["trades"], 1)
    avg_per = sum(float(x["pnl_per_usd"]) for x in p) / len(p)
    return {
        "trades": s["trades"],
        "winRate": s["winRate"],
        "profitFactor": s["profitFactor"],
        "expectancyUsd": round(meta["pnlTotal"] / n, 4),
        "avgPnlPerUsd": round(avg_per, 6),
        "endEquity": meta["endEquity"],
        "pnlUsd": meta["pnlTotal"],
        "maxDrawdownUsd": meta["maxDrawdownUsd"],
        "sharpe": sharpe_from_returns([float(f["pnl_usd"]) / NOTIONAL for f in fills]),
    }


def compound_block(probes: List[dict], rt: float = 0.0) -> dict:
    p = with_rt(probes, rt) if rt else [{**x, "pnl_per_usd": x["pnl_per_usd_raw"]} for x in probes]
    if not p:
        return {"trades": 0, "winRate": 0.0, "profitFactor": 0.0, "endEquity": CAPITAL, "pnlUsd": 0.0}
    fills, meta = compound_replay([{**x} for x in p], CAPITAL, 0.1)
    s = summarize_fills(fills, CAPITAL)
    n = max(s["trades"], 1)
    return {
        "trades": s["trades"],
        "winRate": s["winRate"],
        "profitFactor": s["profitFactor"],
        "expectancyUsd": round(sum(float(f["pnl_usd"]) for f in fills) / n, 4),
        "endEquity": round(sum(float(f["pnl_usd"]) for f in fills) + CAPITAL, 2),
        "pnlUsd": round(sum(float(f["pnl_usd"]) for f in fills), 2),
        "maxDrawdownUsd": meta["maxDrawdownUsd"],
    }


def all_stops_with_slip(fills: List[dict], capital: float, slip_pct: float) -> dict:
    """All-stops shock uses risk_per_usd + slip_pct on every open (gap/slip crisis)."""
    # annotate inflated risk via synthetic pnl_r=1 and raw=risk+slip
    inflated = []
    for f in fills:
        base_risk = risk_per_usd(f)
        # encode into fields risk_per_usd reads: raw/r
        inflated.append(
            {
                **f,
                "pnl_per_usd_raw": base_risk + slip_pct,
                "pnl_r": 1.0,
            }
        )
    base = all_stops_stress(fills, capital)
    crisis = all_stops_stress(inflated, capital)
    return {
        "slipPct": slip_pct,
        "baseline": base,
        "withStopSlipShock": {
            "maxDrawdownAllStopsTogetherUsd": crisis["maxDrawdownAllStopsTogetherUsd"],
            "maxDrawdownAllStopsTogetherPct": crisis["maxDrawdownAllStopsTogetherPct"],
            "worstAllStopsShockUsd": crisis["worstAllStopsShockUsd"],
            "worstAllStopsConcurrent": crisis["worstAllStopsConcurrent"],
        },
        "note": "Shock per open = stop distance + slip_pct*notional; models gap through stop.",
    }


def main() -> int:
    probes = load_probes(FILLS_2026)
    pre = load_probes(FILLS_PRE) if FILLS_PRE.exists() else []
    months = sorted({month_key(int(p["t_exit"])) for p in probes})
    train_m, test_m = split_months(months, 8, 4)
    is_p = filter_probes_by_exit_month(probes, train_m)
    oos_p = filter_probes_by_exit_month(probes, test_m)

    # --- Stronger metrics ---
    year_rt14 = stats_block(probes, RT14)
    year_rt28 = stats_block(probes, RT28)
    year_c14 = compound_block(probes, RT14)
    year_c28 = compound_block(probes, RT28)
    oos_rt14 = stats_block(oos_p, RT14)
    oos_rt28 = stats_block(oos_p, RT28)
    oos_c14 = compound_block(oos_p, RT14)
    oos_c28 = compound_block(oos_p, RT28)
    is_c14 = compound_block(is_p, RT14)
    pre_rt14 = stats_block(pre, RT14) if pre else {}
    pre_rt28 = stats_block(pre, RT28) if pre else {}
    pre_c14 = compound_block(pre, RT14) if pre else {}
    pre_c28 = compound_block(pre, RT28) if pre else {}

    # stop-slip on realized SL fills + RT14
    slip05 = stats_block(with_stop_slip(probes, 0.005), RT14)
    slip10 = stats_block(with_stop_slip(probes, 0.01), RT14)
    slip05_c = compound_block(with_stop_slip(probes, 0.005), RT14)
    slip10_c = compound_block(with_stop_slip(probes, 0.01), RT14)
    pre_slip05 = stats_block(with_stop_slip(pre, 0.005), RT14) if pre else {}
    pre_slip10 = stats_block(with_stop_slip(pre, 0.01), RT14) if pre else {}

    # --- Exposure caps (fixed $300 @14bps, pause off for pure exposure effect) ---
    risk_pause_off = {
        "pause": {
            "afterConsecutiveLosses": 999,
            "pauseHoursAfterLossStreak": 0,
            "maxDrawdownPausePct": 99.0,
            "resumeWhenDrawdownPctBelow": 98.0,
        }
    }
    uncapped = fixed_replay_with_risk(
        probes, CAPITAL, NOTIONAL, rt_bps=14.0,
        risk_cfg={**risk_pause_off, "maxGrossExposureFrac": 99.0, "maxConcurrentOpens": 99},
        apply_risk=True,
    )
    exp100 = fixed_replay_with_risk(
        probes, CAPITAL, NOTIONAL, rt_bps=14.0,
        risk_cfg={**risk_pause_off, "maxGrossExposureFrac": 1.0, "maxConcurrentOpens": 99},
        apply_risk=True,
    )
    exp300 = fixed_replay_with_risk(
        probes, CAPITAL, NOTIONAL, rt_bps=14.0,
        risk_cfg={**risk_pause_off, "maxGrossExposureFrac": 3.0, "maxConcurrentOpens": 15},
        apply_risk=True,
    )

    # all-stops on uncapped fixed fills
    fills_unc, _ = fixed_replay(with_rt(probes, RT14), CAPITAL, NOTIONAL)
    for f in fills_unc:
        f["pnl_per_usd_raw"] = float(f.get("pnl_per_usd_raw") or (f["pnl_usd"] / NOTIONAL + RT14))
    stress0 = all_stops_with_slip(fills_unc, CAPITAL, 0.0)
    stress05 = all_stops_with_slip(fills_unc, CAPITAL, 0.005)
    stress10 = all_stops_with_slip(fills_unc, CAPITAL, 0.01)

    # Stronger gates
    checks = {
        "year_pf_gt_1.2_rt28_fixed": year_rt28["profitFactor"] > 1.2,
        "year_expectancy_gt_0_rt28_fixed": year_rt28["expectancyUsd"] > 0,
        "year_avgPnlPerUsd_gt_0_rt28": year_rt28["avgPnlPerUsd"] > 0,
        "oos_pf_gt_1.2_rt28_compound": oos_c28["profitFactor"] > 1.2,
        "oos_expectancy_gt_0_rt28_compound": oos_c28["expectancyUsd"] > 0,
        "pre2026_pf_gt_1.2_rt28_fixed": bool(pre) and pre_rt28.get("profitFactor", 0) > 1.2,
        "pre2026_expectancy_gt_0_rt28_fixed": bool(pre) and pre_rt28.get("expectancyUsd", 0) > 0,
        "year_slip05_expectancy_gt_0_rt14": slip05["expectancyUsd"] > 0,
        "year_slip10_expectancy_gt_0_rt14": slip10["expectancyUsd"] > 0,
        "year_slip10_pf_gt_1_rt14": slip10["profitFactor"] > 1.0,
        "exp100_pnl_gt_0_rt14": exp100[1]["summary"]["pnlUsd"] > 0,
    }
    n_pass = sum(1 for v in checks.values() if v)
    # Critical path: edge after 28bps costs + pre2026 expectancy + survive 0.5% stop gap
    critical_ok = all(
        [
            checks["year_pf_gt_1.2_rt28_fixed"],
            checks["year_expectancy_gt_0_rt28_fixed"],
            checks["oos_expectancy_gt_0_rt28_compound"],
            checks["pre2026_expectancy_gt_0_rt28_fixed"],
            checks["year_slip05_expectancy_gt_0_rt14"],
        ]
    )
    # 1% stop gap is a stress red flag for mean-reversion correlation; do not full-PASS if it fails
    crisis_ok = checks["year_slip10_expectancy_gt_0_rt14"] and checks["year_slip10_pf_gt_1_rt14"]
    pre_pf_ok = checks["pre2026_pf_gt_1.2_rt28_fixed"]
    if critical_ok and crisis_ok and pre_pf_ok and n_pass >= 10:
        verdict = "PASS_STRICT_GATES"
    elif critical_ok:
        verdict = "CONDITIONAL_STRICT_EDGE_OK_CRISIS_FRAGILE"
    else:
        verdict = "FAIL_STRICT_GATES"

    unc_s, unc_m = uncapped
    e1_s, e1_m = exp100
    e3_s, e3_m = exp300

    report = {
        "generatedAt": datetime.now(timezone.utc).isoformat().replace("+00:00", "Z"),
        "tag": "Q_cool18",
        "critiqueResponse": True,
        "verdict": verdict,
        "checksPassed": f"{n_pass}/{len(checks)}",
        "checks": checks,
        "caveats": {
            "wrGateWeak": "Replaced/augmented with PF@28bps + expectancy after cost.",
            "walkForward": "Stability-only with frozen params; not independent discovery evidence.",
            "oosBetterThanIs": (
                f"OOS compound PF@14={oos_c14['profitFactor']} vs IS PF@14={is_c14['profitFactor']}. "
                "Likely Sep–Dec 2026 regime-favorable; pre-2026 holdout mitigates but does not erase selection on 2026."
            ),
            "selectionWindow": "All tune/quality/final grids used ~2026 candle cache only; 2025 was validation-only.",
            "s01ExposureNote": "S01 ops layer is maxGrossExposureFrac=3.0 (300%), not 100%. Tested both 100% and 300% for S03.",
            "meanRevCorrelation": "MR fades stretch; crypto dump can hit many SLs together — modeled via stop slip + all-stops shock.",
        },
        "strongMetrics": {
            "year_fixed_rt14": year_rt14,
            "year_fixed_rt28": year_rt28,
            "year_compound_rt14": year_c14,
            "year_compound_rt28": year_c28,
            "oos_fixed_rt14": oos_rt14,
            "oos_fixed_rt28": oos_rt28,
            "oos_compound_rt14": oos_c14,
            "oos_compound_rt28": oos_c28,
            "is_compound_rt14": is_c14,
            "pre2026_fixed_rt14": pre_rt14,
            "pre2026_fixed_rt28": pre_rt28,
            "pre2026_compound_rt14": pre_c14,
            "pre2026_compound_rt28": pre_c28,
        },
        "stopSlippage": {
            "year_fixed_rt14_slip0.5pct": slip05,
            "year_fixed_rt14_slip1.0pct": slip10,
            "year_compound_rt14_slip0.5pct": slip05_c,
            "year_compound_rt14_slip1.0pct": slip10_c,
            "pre2026_fixed_rt14_slip0.5pct": pre_slip05,
            "pre2026_fixed_rt14_slip1.0pct": pre_slip10,
        },
        "exposure": {
            "uncapped_like": {
                "pnlUsd": unc_m["summary"]["pnlUsd"],
                "winRate": unc_m["summary"]["winRate"],
                "profitFactor": unc_m["summary"]["profitFactor"],
                "trades": unc_m["summary"]["trades"],
                "maxConcurrent": unc_m.get("maxConcurrentOpens"),
                "skipped": unc_m.get("skipped"),
            },
            "cap100pct": {
                "pnlUsd": e1_m["summary"]["pnlUsd"],
                "winRate": e1_m["summary"]["winRate"],
                "profitFactor": e1_m["summary"]["profitFactor"],
                "trades": e1_m["summary"]["trades"],
                "maxConcurrent": e1_m.get("maxConcurrentOpens"),
                "skipped": e1_m.get("skipped"),
                "note": "maxGrossExposureFrac=1.0 → ~10×$300 max ≈ $3000 (100% of capital)",
            },
            "cap300pct_conc15_likeS01ops": {
                "pnlUsd": e3_m["summary"]["pnlUsd"],
                "winRate": e3_m["summary"]["winRate"],
                "profitFactor": e3_m["summary"]["profitFactor"],
                "trades": e3_m["summary"]["trades"],
                "maxConcurrent": e3_m.get("maxConcurrentOpens"),
                "skipped": e3_m.get("skipped"),
            },
            "stressNominalAt13opens": {
                "notionalEach": NOTIONAL,
                "gross": 13 * NOTIONAL,
                "pctOfCapital": round(13 * NOTIONAL / CAPITAL * 100, 1),
            },
        },
        "allStopsCrisis": {
            "slip0": stress0,
            "slip0_5pct": stress05,
            "slip1_0pct": stress10,
        },
    }

    OUT.mkdir(parents=True, exist_ok=True)
    (OUT / "bt_s03_Q_cool18_validation_gaps.json").write_text(json.dumps(report, indent=2))

    def r(label: str, b: dict) -> str:
        if not b:
            return f"| {label} | — | — | — | — | — |"
        return (
            f"| {label} | {b.get('trades','')} | {b.get('winRate','')} | {b.get('profitFactor','')} | "
            f"{b.get('expectancyUsd','')} | {b.get('pnlUsd','')} |"
        )

    lines = [
        "# S03 — رد على ثغرات الفحص (بدون إعادة ضبط)",
        "",
        f"توليد: {report['generatedAt']}",
        f"**الحكم الصارم: {verdict}** · {n_pass}/{len(checks)}",
        "",
        "## 1) بوابات أقوى من WR>50%",
        "",
        "| فحص | نتيجة |",
        "|---|---|",
    ]
    for k, v in checks.items():
        lines.append(f"| `{'PASS' if v else 'FAIL'}` | {k} |")

    lines += [
        "",
        "### مقاييس بعد التكلفة (ثابت $300 ما لم يُذكر)",
        "",
        "| Block | N | WR% | PF | Expectancy $/صفقة | PnL $ |",
        "|---|---:|---:|---:|---:|---:|",
        r("سنة @14bps", year_rt14),
        r("سنة @28bps", year_rt28),
        r("OOS @14bps", oos_rt14),
        r("OOS @28bps", oos_rt28),
        r("Pre2026 @14bps", pre_rt14),
        r("Pre2026 @28bps", pre_rt28),
        r("سنة مركّب @28bps", year_c28),
        r("OOS مركّب @28bps", oos_c28),
        "",
        f"- متوسط العائد بعد تكلفة 28bps (سنة ثابت): **{year_rt28['avgPnlPerUsd']}** لكل $1 حجم",
        f"- OOS مركّب PF@14 **{oos_c14['profitFactor']}** vs IS **{is_c14['profitFactor']}** — نمط OOS>IS؛ راجع التحفظات.",
        "",
        "## 2) تحفظات المنهج",
        "",
        f"- Walk-forward: {report['caveats']['walkForward']}",
        f"- OOS>IS: {report['caveats']['oosBetterThanIs']}",
        f"- نافذة الاختيار: {report['caveats']['selectionWindow']}",
        f"- تعرّض S01: {report['caveats']['s01ExposureNote']}",
        f"- ارتباط MR: {report['caveats']['meanRevCorrelation']}",
        "",
        "## 3) سقف التعرّض (ثابت $300 @14bps)",
        "",
        f"13 صفقة × $300 = **${13*NOTIONAL}** ≈ **{report['exposure']['stressNominalAt13opens']['pctOfCapital']}%** من رأس المال — فوق 100%.",
        "",
        "| إعداد | صفقات | WR% | PF | PnL $ | Max concurrent | Skipped exposure |",
        "|---|---:|---:|---:|---:|---:|---:|",
        f"| بلا سقف فعلي | {report['exposure']['uncapped_like']['trades']} | {report['exposure']['uncapped_like']['winRate']} | "
        f"{report['exposure']['uncapped_like']['profitFactor']} | {report['exposure']['uncapped_like']['pnlUsd']} | "
        f"{report['exposure']['uncapped_like']['maxConcurrent']} | {report['exposure']['uncapped_like']['skipped']} |",
        f"| **تعرّض 100%** | {report['exposure']['cap100pct']['trades']} | {report['exposure']['cap100pct']['winRate']} | "
        f"{report['exposure']['cap100pct']['profitFactor']} | {report['exposure']['cap100pct']['pnlUsd']} | "
        f"{report['exposure']['cap100pct']['maxConcurrent']} | {report['exposure']['cap100pct']['skipped']} |",
        f"| تعرّض 300%+conc15 (مثل S01 ops) | {report['exposure']['cap300pct_conc15_likeS01ops']['trades']} | "
        f"{report['exposure']['cap300pct_conc15_likeS01ops']['winRate']} | "
        f"{report['exposure']['cap300pct_conc15_likeS01ops']['profitFactor']} | "
        f"{report['exposure']['cap300pct_conc15_likeS01ops']['pnlUsd']} | "
        f"{report['exposure']['cap300pct_conc15_likeS01ops']['maxConcurrent']} | "
        f"{report['exposure']['cap300pct_conc15_likeS01ops']['skipped']} |",
        "",
        "**S03 لم يكن عليه سقف تعرّض في أدلة Q_cool18 الأصلية.** يُوصى بفرض سقف (100% محافظ أو 300% مثل S01) قبل paper.",
        "",
        "## 4) وقف + انزلاق أزمة (0.5% / 1% من الحجم على مخارج SL)",
        "",
        "| سيناريو | N | WR% | PF | Expectancy $ | PnL $ |",
        "|---|---:|---:|---:|---:|---:|",
        r("سنة SL+0.5% @14bps", slip05),
        r("سنة SL+1.0% @14bps", slip10),
        r("سنة مركّب SL+1.0%", slip10_c),
        r("Pre2026 SL+0.5%", pre_slip05),
        r("Pre2026 SL+1.0%", pre_slip10),
        "",
        "### All-stops shock مع فجوة",
        "",
        f"- بدون فجوة: صدمة **${stress0['withStopSlipShock']['worstAllStopsShockUsd']}** · DD **${stress0['withStopSlipShock']['maxDrawdownAllStopsTogetherUsd']}**",
        f"- +0.5% فجوة/انزلاق على كل مفتوح: صدمة **${stress05['withStopSlipShock']['worstAllStopsShockUsd']}** · DD **${stress05['withStopSlipShock']['maxDrawdownAllStopsTogetherUsd']}**",
        f"- +1.0% فجوة/انزلاق: صدمة **${stress10['withStopSlipShock']['worstAllStopsShockUsd']}** · DD **${stress10['withStopSlipShock']['maxDrawdownAllStopsTogetherUsd']}**",
        "",
        "## 5) توصية محدّثة",
        "",
    ]
    if verdict == "PASS_STRICT_GATES":
        lines.append(
            "البوابات الصارمة تمرّ. أبقِ soft-lock، **وأضف سقف تعرّض** قبل paper، واعتبر انزلاق الوقف جزءًا من مواصفة المخاطر."
        )
    elif verdict.startswith("CONDITIONAL"):
        lines.append(
            "الحافة بعد 28bps و0.5% فجوة تمرّ، لكن **+1% انزلاق وقف يقلب التوقع سالبًا** "
            "(و/أو pre2026 PF@28 < 1.2). أبقِ soft-lock بدون SELECTED؛ افرض سقف تعرّض؛ لا تعتمد على all-stops بدون فجوة."
        )
    else:
        lines.append("فشلت بوابات PF/expectancy عند 28bps أو انزلاق الوقف — لا ترقية حالة.")
    lines += ["", "انظر أيضًا: `s03_param_lock_provenance.md`", ""]

    path = OUT / "bt_s03_Q_cool18_validation_gaps.md"
    path.write_text("\n".join(lines) + "\n")
    print(f"VERDICT {verdict} {n_pass}/{len(checks)}", flush=True)
    print(
        f"year@28 PF={year_rt28['profitFactor']} E=${year_rt28['expectancyUsd']} "
        f"slip1 E=${slip10['expectancyUsd']} shock1=${stress10['withStopSlipShock']['worstAllStopsShockUsd']}",
        flush=True,
    )
    print(f"Saved {path}", flush=True)
    return 0


if __name__ == "__main__":
    raise SystemExit(main())

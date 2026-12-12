#!/usr/bin/env python3
"""
S03 Q_cool18 validation suite (no retune):
  1) OOS 8m / 4m on 2026 year fills
  2) Walk-forward 6/2 step2 (frozen params)
  3) Cost sensitivity 0 / 14 / 28 bps RT
  4) All-stops-together stress (fixed $300)
  5) Pre-2026 holdout BT (2025 window) — validation only
"""

from __future__ import annotations

import json
import math
import sys
from datetime import datetime, timezone
from pathlib import Path
from typing import Dict, List, Optional, Tuple

REPO = Path(__file__).resolve().parents[1]
sys.path.insert(0, str(REPO / "scripts"))

import double_top_bottom_4h_bt as dtb4  # noqa: E402
from double_top_bottom_4h_bt import (  # noqa: E402
    agg_1d,
    agg_1h,
    compute_rsi,
    find_swings,
    load_universe,
)
from dtb_h1_year_bt import compound_replay, month_key, summarize_fills  # noqa: E402
from dtb_manage_bakeoff import wilder_atr  # noqa: E402
from mean_rev_rsi_div_bt import collect_entries, simulate_entries  # noqa: E402
from oos_s01_s02_report import filter_probes_by_exit_month, split_months  # noqa: E402
from s01_fixed_mtm_stress import all_stops_stress  # noqa: E402
from walkforward_s01_s02_report import rolling_windows  # noqa: E402
from year_compound_s01_s02_report import enrich_months, fixed_replay, sharpe_from_returns  # noqa: E402

FILLS = REPO / "artifacts" / "backtests" / "mean_rev_rsi_div" / "bt_365d_Q_cool18_fills.jsonl"
CFG = REPO / "artifacts" / "strategies" / "03_mean_reversion_rsi_div" / "config.json"
OUT = REPO / "artifacts" / "backtests" / "mean_rev_rsi_div"
PRE2026_5M = REPO / "artifacts" / "backtests" / "candles_pre2026" / "5m"

CAPITAL = 3000.0
RISK_FRAC = 0.1
NOTIONAL = 300.0
RT14 = 14 / 10000.0
RT28 = 28 / 10000.0

Q_PARAMS = dict(
    mean_period=50,
    z_entry=1.5,
    require_rsi_div=True,
    rsi_long_max=35.0,
    rsi_short_min=65.0,
    mode="D3A-08-08",
    stop_atr_mult=1.0,
    cool_bars=18,
    take_mode="mean",
    take_rr=1.5,
    daily_filter="off",
    min_rr=1.0,
    div_lookback=48,
)


def load_probes_from_fills() -> List[dict]:
    """Recover per-usd returns from compound fills (pnl/notional). Costs NOT yet applied."""
    rows: List[dict] = []
    with FILLS.open() as fh:
        for line in fh:
            if not line.strip():
                continue
            f = json.loads(line)
            n = float(f.get("notional") or 0) or 1.0
            raw = float(f["pnl_usd"]) / n
            rows.append({**f, "pnl_per_usd_raw": raw, "pnl_per_usd": raw})
    return rows


def with_rt(probes: List[dict], rt: float) -> List[dict]:
    out = []
    for p in probes:
        raw = float(p["pnl_per_usd_raw"])
        out.append({**p, "pnl_per_usd": raw - rt})
    return out


def pack_stats(probes: List[dict], *, risk_frac: float = RISK_FRAC) -> dict:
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
        return {"compound": empty, "fixed": empty, "months": []}
    c_fills, c_meta = compound_replay([{**p} for p in probes], CAPITAL, risk_frac)
    c_sum = summarize_fills(c_fills, CAPITAL)
    f_fills, f_meta = fixed_replay(probes, CAPITAL, NOTIONAL)
    f_sum = f_meta["summary"]
    months = enrich_months(c_fills, CAPITAL)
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
            "maxDrawdownUsd": c_meta["maxDrawdownUsd"],
            "maxDrawdownPct": c_meta["maxDrawdownPct"],
            "maxConcurrentOpens": c_meta.get("maxConcurrentOpens"),
        },
        "fixed": {
            "trades": f_sum["trades"],
            "winRate": f_sum["winRate"],
            "profitFactor": f_sum["profitFactor"],
            "sharpe": sharpe_from_returns([float(f["pnl_usd"]) / NOTIONAL for f in f_fills]),
            "endEquity": f_meta["endEquity"],
            "pnlUsd": f_meta["pnlTotal"],
            "maxDrawdownUsd": f_meta["maxDrawdownUsd"],
            "maxDrawdownPct": f_meta["maxDrawdownPct"],
        },
        "months": months,
    }


def gate_wr(block: dict, min_wr: float = 50.0) -> bool:
    return float(block["compound"]["winRate"]) > min_wr and float(block["compound"]["trades"]) >= 80


def preload_dir(candle_dir: Path, symbols: List[str]) -> Dict[str, dict]:
    cache: Dict[str, dict] = {}
    for si, sym in enumerate(symbols):
        path = candle_dir / f"{sym}.json"
        if not path.exists():
            continue
        bars_5m = json.loads(path.read_text()).get("bars") or []
        if len(bars_5m) < 500:
            continue
        bars_1h = agg_1h(bars_5m)
        if len(bars_1h) < 120:
            continue
        closes = [float(b["c"]) for b in bars_1h]
        highs, lows = find_swings(bars_1h)
        cache[sym] = {
            "bars_5m": bars_5m,
            "bars_1h": bars_1h,
            "bars_1d": agg_1d(bars_5m),
            "closes": closes,
            "rsi14": compute_rsi(closes, 14),
            "atr14": wilder_atr(bars_1h, 14),
            "highs": highs,
            "lows": lows,
        }
        if (si + 1) % 25 == 0:
            print(f"  preload_pre2026 {si+1}/{len(symbols)} kept={len(cache)}", flush=True)
    print(f"preload_pre2026 done · symbols={len(cache)}", flush=True)
    return cache


def run_bt_window(
    cache: Dict[str, dict],
    *,
    start_ms: int,
    end_ms: int,
    tag: str,
) -> Tuple[List[dict], dict]:
    cfg = json.loads(CFG.read_text()) if CFG.exists() else {}
    gate = (cfg.get("entry") or {}).get("coinGate") or {}
    all_fills: List[dict] = []
    for sym, pack in cache.items():
        sma_cache: Dict[int, Tuple[List[Optional[float]], List[Optional[float]]]] = {}
        entries = collect_entries(
            sym,
            pack,
            start_ms=start_ms,
            end_ms=end_ms,
            mean_period=Q_PARAMS["mean_period"],
            z_entry=Q_PARAMS["z_entry"],
            rsi_long_max=Q_PARAMS["rsi_long_max"],
            rsi_short_min=Q_PARAMS["rsi_short_min"],
            require_rsi_div=Q_PARAMS["require_rsi_div"],
            div_lookback=Q_PARAMS["div_lookback"],
            stop_atr_mult=Q_PARAMS["stop_atr_mult"],
            max_stop_pct=0.035,
            min_rr=Q_PARAMS["min_rr"],
            cool_bars=Q_PARAMS["cool_bars"],
            take_mode=Q_PARAMS["take_mode"],
            take_rr=Q_PARAMS["take_rr"],
            daily_filter=Q_PARAMS["daily_filter"],
            coin_gate=True,
            min_quote_vol_24h=float(gate.get("minQuoteVol24h", 5_000_000)),
            min_age_days=float(gate.get("minAgeDays", 30)),
            require_quality_coin=bool(gate.get("requireQualityCoin", True)),
            sma_cache=sma_cache,
        )
        if not entries:
            continue
        all_fills.extend(
            simulate_entries(pack, entries, mode=Q_PARAMS["mode"], notional=NOTIONAL)
        )
    all_fills.sort(key=lambda x: (x["t_exit"], x["t_entry"], x["symbol"]))
    probes = []
    for f in all_fills:
        n = float(f.get("notional") or NOTIONAL) or 1.0
        raw = float(f["pnl_usd"]) / n
        probes.append({**f, "pnl_per_usd_raw": raw, "pnl_per_usd": raw})
    stats0 = pack_stats(probes)
    stats14 = pack_stats(with_rt(probes, RT14))
    return probes, {
        "tag": tag,
        "startMs": start_ms,
        "endMs": end_ms,
        "symbolsWithTrades": len({f["symbol"] for f in all_fills}),
        "rt0bps": stats0,
        "rt14bps": stats14,
    }


def main() -> int:
    print("===== S03 validation · Q_cool18 frozen =====", flush=True)
    probes0 = load_probes_from_fills()
    months = sorted({month_key(int(p["t_exit"])) for p in probes0})
    print(f"year fills={len(probes0)} months={months}", flush=True)

    # --- 1) OOS 8/4 ---
    train_m, test_m = split_months(months, 8, 4)
    is_p = filter_probes_by_exit_month(probes0, train_m)
    oos_p = filter_probes_by_exit_month(probes0, test_m)
    oos = {
        "split": {"trainMonths": train_m, "testMonths": test_m},
        "note": "Params selected on full-year quality grid; OOS is chronological holdout not true blind.",
        "inSample_rt0": pack_stats(is_p),
        "outOfSample_rt0": pack_stats(oos_p),
        "inSample_rt14": pack_stats(with_rt(is_p, RT14)),
        "outOfSample_rt14": pack_stats(with_rt(oos_p, RT14)),
        "inSample_rt28": pack_stats(with_rt(is_p, RT28)),
        "outOfSample_rt28": pack_stats(with_rt(oos_p, RT28)),
    }
    print(
        f"OOS rt0 WR={oos['outOfSample_rt0']['compound']['winRate']} "
        f"PF={oos['outOfSample_rt0']['compound']['profitFactor']} "
        f"n={oos['outOfSample_rt0']['compound']['trades']}",
        flush=True,
    )

    # --- 2) Walk-forward ---
    windows = rolling_windows(months, 6, 2, 2)
    wf_folds = []
    for wi, w in enumerate(windows, 1):
        test_p = filter_probes_by_exit_month(probes0, w["test"])
        block0 = pack_stats(test_p)
        block14 = pack_stats(with_rt(test_p, RT14))
        fold = {
            "fold": wi,
            "train": w["train"],
            "test": w["test"],
            "rt0bps": block0,
            "rt14bps": block14,
            "passWr50_rt0": gate_wr(block0),
            "passWr50_rt14": gate_wr(block14),
        }
        wf_folds.append(fold)
        print(
            f"WF{wi} test={'-'.join(w['test'])} n={block0['compound']['trades']} "
            f"WR={block0['compound']['winRate']} PF={block0['compound']['profitFactor']} "
            f"pass={fold['passWr50_rt0']}",
            flush=True,
        )
    wf_pass = sum(1 for f in wf_folds if f["passWr50_rt0"])
    wf_pass14 = sum(1 for f in wf_folds if f["passWr50_rt14"])

    # --- 3) Full-year cost sensitivity ---
    cost = {
        "rt0bps": pack_stats(probes0),
        "rt14bps": pack_stats(with_rt(probes0, RT14)),
        "rt28bps": pack_stats(with_rt(probes0, RT28)),
    }
    print(
        f"Year cost 0/14/28 WR={cost['rt0bps']['compound']['winRate']}/"
        f"{cost['rt14bps']['compound']['winRate']}/{cost['rt28bps']['compound']['winRate']}",
        flush=True,
    )

    # --- 4) All-stops stress on fixed $300 @14bps ---
    fixed14, _ = fixed_replay(with_rt(probes0, RT14), CAPITAL, NOTIONAL)
    # annotate risk for stress helper
    for f in fixed14:
        raw = float(f.get("pnl_per_usd_raw") or (f["pnl_usd"] / NOTIONAL + RT14))
        f["pnl_per_usd_raw"] = raw
    stress = all_stops_stress(fixed14, CAPITAL)
    print(
        f"Stress fixed@14bps closedDD=${stress['maxDrawdownClosedUsd']} "
        f"allStops=${stress['maxDrawdownAllStopsTogetherUsd']} "
        f"worstShock=${stress['worstAllStopsShockUsd']} nOpen={stress['worstAllStopsConcurrent']}",
        flush=True,
    )

    # --- 5) Pre-2026 holdout ---
    print("===== Pre-2026 holdout BT =====", flush=True)
    symbols = load_universe(all_cache=False)
    # Prefer intersection with pre2026 cache
    pre_syms = [s for s in symbols if (PRE2026_5M / f"{s}.json").exists()]
    cache_pre = preload_dir(PRE2026_5M, pre_syms)
    # 2025-01-01 → 2025-11-30 (exclude Dec partial / overlap policy like S01)
    start_ms = int(datetime(2025, 1, 1, tzinfo=timezone.utc).timestamp() * 1000)
    end_ms = int(datetime(2025, 11, 30, 23, 59, tzinfo=timezone.utc).timestamp() * 1000)
    pre_probes, pre_block = run_bt_window(cache_pre, start_ms=start_ms, end_ms=end_ms, tag="pre2026_2025_JanNov")
    print(
        f"Pre2026 rt0 n={pre_block['rt0bps']['compound']['trades']} "
        f"WR={pre_block['rt0bps']['compound']['winRate']} "
        f"PF={pre_block['rt0bps']['compound']['profitFactor']} "
        f"cmp=${pre_block['rt0bps']['compound']['endEquity']}",
        flush=True,
    )
    print(
        f"Pre2026 rt14 n={pre_block['rt14bps']['compound']['trades']} "
        f"WR={pre_block['rt14bps']['compound']['winRate']} "
        f"PF={pre_block['rt14bps']['compound']['profitFactor']} "
        f"cmp=${pre_block['rt14bps']['compound']['endEquity']}",
        flush=True,
    )

    # Verdict
    oos14 = oos["outOfSample_rt14"]["compound"]
    pre14 = pre_block["rt14bps"]["compound"]
    checks = {
        "oos_wr_gt_50_rt14": oos14["winRate"] > 50 and oos14["trades"] >= 80,
        "oos_pf_gt_1_rt14": oos14["profitFactor"] > 1.0,
        "wf_majority_pass_rt0": wf_pass >= math.ceil(len(wf_folds) * 0.6) if wf_folds else False,
        "wf_majority_pass_rt14": wf_pass14 >= math.ceil(len(wf_folds) * 0.6) if wf_folds else False,
        "year_wr_gt_50_rt14": cost["rt14bps"]["compound"]["winRate"] > 50,
        "pre2026_wr_gt_50_rt14": pre14["winRate"] > 50 and pre14["trades"] >= 80,
        "pre2026_pf_gt_1_rt14": pre14["profitFactor"] > 1.0,
    }
    n_pass = sum(1 for v in checks.values() if v)
    if n_pass >= 6 and checks["pre2026_wr_gt_50_rt14"] and checks["oos_wr_gt_50_rt14"]:
        verdict = "PASS_CANDIDATE_READY_FOR_SOFT_LOCK"
    elif n_pass >= 4:
        verdict = "CONDITIONAL_KEEP_CANDIDATE"
    else:
        verdict = "FAIL_NEEDS_REWORK"

    report = {
        "strategy": "strategy_03_mean_rev_rsi_div",
        "tag": "Q_cool18",
        "params": Q_PARAMS,
        "generatedAt": datetime.now(timezone.utc).isoformat().replace("+00:00", "Z"),
        "capital": CAPITAL,
        "riskFrac": RISK_FRAC,
        "fixedNotional": NOTIONAL,
        "oos_8_4": oos,
        "walkforward_6_2_step2": {
            "folds": wf_folds,
            "passCount_rt0": wf_pass,
            "passCount_rt14": wf_pass14,
            "foldCount": len(wf_folds),
        },
        "yearCostSensitivity": cost,
        "allStopsStress_fixed300_rt14": stress,
        "pre2026_holdout": pre_block,
        "checks": checks,
        "checksPassed": n_pass,
        "checksTotal": len(checks),
        "verdict": verdict,
    }
    OUT.mkdir(parents=True, exist_ok=True)
    (OUT / "bt_s03_Q_cool18_validation.json").write_text(json.dumps(report, indent=2))
    # save pre fills lightly
    with (OUT / "bt_pre2026_s03_Q_cool18_fills.jsonl").open("w") as fh:
        for p in pre_probes:
            row = {k: v for k, v in p.items()}
            fh.write(json.dumps(row) + "\n")

    def row(label: str, c: dict) -> str:
        return (
            f"| {label} | {c['trades']} | {c['winRate']} | {c['profitFactor']} | "
            f"{c['endEquity']} | {c['pnlUsd']} | {c['maxDrawdownUsd']} |"
        )

    lines = [
        "# S03 Q_cool18 — حزمة تحقق (بدون إعادة ضبط)",
        "",
        f"توليد: {report['generatedAt']}",
        f"**الحكم: {verdict}** · فحوصات ناجحة **{n_pass}/{len(checks)}**",
        "",
        "معلمات مجمّدة: SMA50 · Z1.5 · RSI35/65 · ATR1 · cool18 · D3A-08-08 · risk 10%",
        "",
        "## الفحوصات",
        "",
    ]
    for k, v in checks.items():
        lines.append(f"- `{'PASS' if v else 'FAIL'}` {k}")
    lines += [
        "",
        "## OOS 8/4 (أشهر 2026)",
        "",
        f"IS: {', '.join(train_m)} · OOS: {', '.join(test_m)}",
        "",
        "| Block | N | WR% | PF | End $ | PnL $ | MaxDD $ |",
        "|---|---:|---:|---:|---:|---:|---:|",
        row("IS rt0 compound", oos["inSample_rt0"]["compound"]),
        row("OOS rt0 compound", oos["outOfSample_rt0"]["compound"]),
        row("IS rt14 compound", oos["inSample_rt14"]["compound"]),
        row("OOS rt14 compound", oos["outOfSample_rt14"]["compound"]),
        row("OOS rt28 compound", oos["outOfSample_rt28"]["compound"]),
        "",
        "## Walk-forward 6/2 step2 (OOS طيات)",
        "",
        f"نجاح WR>50: rt0 **{wf_pass}/{len(wf_folds)}** · rt14 **{wf_pass14}/{len(wf_folds)}**",
        "",
        "| Fold | Test | N | WR% | PF | End $ | Pass rt0 | Pass rt14 |",
        "|---:|---|---:|---:|---:|---:|:---:|:---:|",
    ]
    for f in wf_folds:
        c = f["rt0bps"]["compound"]
        c14 = f["rt14bps"]["compound"]
        lines.append(
            f"| {f['fold']} | {'–'.join(f['test'])} | {c['trades']} | {c['winRate']} | {c['profitFactor']} | "
            f"{c['endEquity']} | {'Y' if f['passWr50_rt0'] else 'N'} | {'Y' if f['passWr50_rt14'] else 'N'} |"
        )
    lines += [
        "",
        "## حساسية التكلفة (سنة كاملة مركّب 10%)",
        "",
        "| RT | N | WR% | PF | End $ | MaxDD $ |",
        "|---|---:|---:|---:|---:|---:|",
        f"| 0 bps | {cost['rt0bps']['compound']['trades']} | {cost['rt0bps']['compound']['winRate']} | "
        f"{cost['rt0bps']['compound']['profitFactor']} | {cost['rt0bps']['compound']['endEquity']} | "
        f"{cost['rt0bps']['compound']['maxDrawdownUsd']} |",
        f"| 14 bps | {cost['rt14bps']['compound']['trades']} | {cost['rt14bps']['compound']['winRate']} | "
        f"{cost['rt14bps']['compound']['profitFactor']} | {cost['rt14bps']['compound']['endEquity']} | "
        f"{cost['rt14bps']['compound']['maxDrawdownUsd']} |",
        f"| 28 bps | {cost['rt28bps']['compound']['trades']} | {cost['rt28bps']['compound']['winRate']} | "
        f"{cost['rt28bps']['compound']['profitFactor']} | {cost['rt28bps']['compound']['endEquity']} | "
        f"{cost['rt28bps']['compound']['maxDrawdownUsd']} |",
        "",
        "## ضغط all-stops (ثابت $300 @14bps)",
        "",
        f"- Closed MaxDD: **${stress['maxDrawdownClosedUsd']}** ({stress['maxDrawdownClosedPct']}%)",
        f"- All-stops-together MaxDD: **${stress['maxDrawdownAllStopsTogetherUsd']}** ({stress['maxDrawdownAllStopsTogetherPct']}%)",
        f"- أسوأ صدمة متزامنة: **${stress['worstAllStopsShockUsd']}** على {stress['worstAllStopsConcurrent']} صفقات مفتوحة",
        "",
        "## Pre-2026 holdout (2025-01 → 2025-11) — تحقق فقط",
        "",
        "| RT | N | WR% | PF | End $ | PnL $ | MaxDD $ |",
        "|---|---:|---:|---:|---:|---:|---:|",
        row("rt0 compound", pre_block["rt0bps"]["compound"]),
        row("rt14 compound", pre_block["rt14bps"]["compound"]),
        "",
        "## توصية",
        "",
    ]
    if verdict.startswith("PASS"):
        lines.append("جاهزة لـ **soft-lock** (تجميد معلمات) مع طبقة مخاطر + paper — بدون `SELECTED` كامل حتى استقرار الورقي.")
    elif verdict.startswith("CONDITIONAL"):
        lines.append("تبقى **CANDIDATE**. راجع الطيات/الـ holdout الفاشلة قبل أي قفل.")
    else:
        lines.append("لا تُقفل. أعد فحص الإشارة أو القيود قبل التقدّم.")
    lines.append("")

    path = OUT / "bt_s03_Q_cool18_validation.md"
    path.write_text("\n".join(lines) + "\n")
    print(f"VERDICT {verdict} ({n_pass}/{len(checks)})", flush=True)
    print(f"Saved {path}", flush=True)
    return 0


if __name__ == "__main__":
    raise SystemExit(main())

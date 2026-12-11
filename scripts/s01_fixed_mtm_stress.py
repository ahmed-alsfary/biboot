#!/usr/bin/env python3
"""
S01 fixed-size evidence: closed MaxDD vs intrabar MTM MaxDD vs all-stops-together.

Uses frozen risk-layer thresholds (no retune). Window: 2025-01..2025-11.
Primary sizing: fixed $300.
"""

from __future__ import annotations

import json
import sys
from collections import defaultdict
from datetime import datetime, timezone
from pathlib import Path
from typing import Dict, List, Optional, Tuple

REPO = Path(__file__).resolve().parents[1]
sys.path.insert(0, str(REPO / "scripts"))

import double_top_bottom_4h_bt as dtb4  # noqa: E402
from double_top_bottom_4h_bt import agg_1h  # noqa: E402
from s01_risk_overlay import DEFAULT_RISK, fixed_replay_with_risk, month_key  # noqa: E402

FILLS = REPO / "artifacts" / "backtests" / "year_compound_reports" / "bt_pre2026_s01_locked_fills.jsonl"
CFG = REPO / "artifacts" / "strategies" / "01_double_top_bottom" / "config.json"
CANDLE = REPO / "artifacts" / "backtests" / "candles_pre2026" / "5m"
OUT = REPO / "artifacts" / "backtests" / "year_compound_reports"
EXCLUDE = {"2025-12"}
CAPITAL = 3000.0
NOTIONAL = 300.0
RT_BPS = 14.0


def load_probes() -> List[dict]:
    rows = []
    with FILLS.open() as f:
        for line in f:
            if not line.strip():
                continue
            p = json.loads(line)
            if month_key(int(p["t_exit"])) in EXCLUDE:
                continue
            rows.append(p)
    return rows


def risk_per_usd(p: dict) -> float:
    raw = abs(float(p.get("pnl_per_usd_raw", 0)))
    r = abs(float(p.get("pnl_r") or 0))
    if r > 1e-9:
        return raw / r
    return 0.02  # fallback ~2% of notional


def all_stops_stress(fills: List[dict], capital: float) -> dict:
    """
    Walk open set chronologically; at every open/close, shock = sum(stop losses if all hit now).
    MaxDD from peak equity after applying that instantaneous shock (cash equity unchanged until closes).
    """
    events: List[Tuple[int, str, dict]] = []
    for f in fills:
        events.append((int(f["t_entry"]), "open", f))
        events.append((int(f["t_exit"]), "close", f))
    events.sort(key=lambda x: (x[0], 0 if x[1] == "close" else 1, x[2].get("symbol", "")))

    equity = capital
    peak = capital
    max_dd_closed = 0.0
    max_dd_all_stops = 0.0
    worst_shock = 0.0
    worst_n = 0
    open_set: Dict[str, dict] = {}

    def shock() -> float:
        return sum(float(t["notional"]) * risk_per_usd(t) for t in open_set.values())

    def key(f: dict) -> str:
        return f"{f['symbol']}|{f['t_entry']}|{f.get('tf')}"

    for t, kind, f in events:
        if kind == "close":
            k = key(f)
            open_set.pop(k, None)
            equity += float(f["pnl_usd"])
            peak = max(peak, equity)
            max_dd_closed = max(max_dd_closed, peak - equity)
        else:
            open_set[key(f)] = f

        sh = shock()
        if sh > worst_shock:
            worst_shock = sh
            worst_n = len(open_set)
        # MTM worst if every stop hit now (equity drops by shock, then recover concept for DD vs peak)
        eq_stress = equity - sh
        max_dd_all_stops = max(max_dd_all_stops, peak - eq_stress)

    return {
        "maxDrawdownClosedUsd": round(max_dd_closed, 2),
        "maxDrawdownClosedPct": round(max_dd_closed / peak * 100, 2) if peak else 0.0,
        "maxDrawdownAllStopsTogetherUsd": round(max_dd_all_stops, 2),
        "maxDrawdownAllStopsTogetherPct": round(max_dd_all_stops / peak * 100, 2) if peak else 0.0,
        "worstAllStopsShockUsd": round(worst_shock, 2),
        "worstAllStopsConcurrent": worst_n,
        "endEquity": round(equity, 2),
        "peakEquity": round(peak, 2),
    }


def mtm_intrabar_maxdd(fills: List[dict], capital: float) -> dict:
    """
    Mark-to-market MaxDD using H1 bar adverse extremes while positions are open.
    For each open long: mark at bar low; short: bar high. Portfolio MTM = cash + sum unrealized.
    """
    dtb4.CACHE = CANDLE
    # recover approx entry = close at/before t_entry on H1
    h1_cache: Dict[str, List[dict]] = {}
    entry_px: Dict[str, float] = {}

    def h1(sym: str) -> List[dict]:
        if sym not in h1_cache:
            b5 = dtb4.load_5m(sym)
            h1_cache[sym] = agg_1h(b5) if b5 else []
        return h1_cache[sym]

    def find_entry(sym: str, t_entry: int) -> Optional[float]:
        bars = h1(sym)
        px = None
        for b in bars:
            if int(b["t"]) <= t_entry:
                px = float(b["c"])
            else:
                break
        return px

    # Build per-trade adverse mark series (t, unrealized_usd)
    series: List[Tuple[int, str, float]] = []  # t, op(+add/-clear trade mark), value
    # We'll maintain marks dict trade_key -> unrealized
    trade_marks: Dict[str, List[Tuple[int, float]]] = {}

    for f in fills:
        sym = f["symbol"]
        k = f"{sym}|{f['t_entry']}|{f.get('tf')}"
        te, tx = int(f["t_entry"]), int(f["t_exit"])
        ep = find_entry(sym, te)
        if not ep or ep <= 0:
            continue
        entry_px[k] = ep
        side = f["side"]
        notional = float(f["notional"])
        qty = notional / ep
        marks: List[Tuple[int, float]] = []
        for b in h1(sym):
            t = int(b["t"])
            if t <= te:
                continue
            if t > tx:
                break
            if side == "long":
                px = float(b["l"])  # adverse extreme inside bar
                unreal = (px - ep) * qty
            else:
                px = float(b["h"])
                unreal = (ep - px) * qty
            marks.append((t, unreal))
        trade_marks[k] = marks
        # also realize at exit using actual pnl (cash path handled separately)

    # Sweep: (t, prio, kind_code, trade_k, mark_u_or_none, fill_or_none)
    # kind_code: 0=close, 1=open, 2=mark
    events: List[Tuple[int, int, int, str, Optional[float], Optional[dict]]] = []
    for f in fills:
        k = f"{f['symbol']}|{f['t_entry']}|{f.get('tf')}"
        events.append((int(f["t_exit"]), 0, 0, k, None, f))
        events.append((int(f["t_entry"]), 1, 1, k, None, None))
        for t, u in trade_marks.get(k, []):
            events.append((t, 2, 2, k, u, None))
    events.sort(key=lambda e: (e[0], e[1], e[3]))

    cash = capital
    peak = capital
    max_dd = 0.0
    open_u: Dict[str, float] = {}
    worst_eq = capital

    for _t, _prio, kind, key, mark_u, fill in events:
        if kind == 0 and fill is not None:
            open_u.pop(key, None)
            cash += float(fill["pnl_usd"])
        elif kind == 1:
            open_u[key] = 0.0
        elif kind == 2 and key in open_u and mark_u is not None:
            open_u[key] = mark_u

        eq = cash + sum(open_u.values())
        peak = max(peak, cash, eq)
        dd = peak - eq
        if dd > max_dd:
            max_dd = dd
            worst_eq = eq

    return {
        "maxDrawdownMtmIntrabarUsd": round(max_dd, 2),
        "maxDrawdownMtmIntrabarPct": round(max_dd / peak * 100, 2) if peak else 0.0,
        "worstEquityMtm": round(worst_eq, 2),
        "peakEquityMtm": round(peak, 2),
        "tradesWithMarks": len(trade_marks),
        "method": "H1_bar_adverse_extreme_per_open_leg",
    }


def main() -> int:
    cfg = json.loads(CFG.read_text())
    risk = cfg.get("riskManagement") or DEFAULT_RISK
    probes = load_probes()
    print(f"probes={len(probes)} fixed=${NOTIONAL} riskLayer frozen", flush=True)

    fills_base, meta_base = fixed_replay_with_risk(
        probes, CAPITAL, NOTIONAL, rt_bps=RT_BPS, risk_cfg=risk, apply_risk=False
    )
    fills_risk, meta_risk = fixed_replay_with_risk(
        probes, CAPITAL, NOTIONAL, rt_bps=RT_BPS, risk_cfg=risk, apply_risk=True
    )

    stress_base = all_stops_stress(fills_base, CAPITAL)
    stress_risk = all_stops_stress(fills_risk, CAPITAL)
    print("MTM intrabar (risk layer fills)…", flush=True)
    mtm_risk = mtm_intrabar_maxdd(fills_risk, CAPITAL)
    print("MTM intrabar (baseline fills)…", flush=True)
    mtm_base = mtm_intrabar_maxdd(fills_base, CAPITAL)

    report = {
        "generatedAt": datetime.now(timezone.utc).isoformat().replace("+00:00", "Z"),
        "window": "2025-01..2025-11",
        "sizing": "fixed_300",
        "rtBps": RT_BPS,
        "riskLayerFrozen": True,
        "noThresholdTuneOn2025": True,
        "baseline": {
            "summary": meta_base["summary"],
            "maxConcurrent": meta_base["maxConcurrentOpens"],
            "closedDD": {
                "usd": meta_base["maxDrawdownUsd"],
                "pct": meta_base["maxDrawdownPct"],
            },
            "allStopsTogether": stress_base,
            "mtmIntrabar": mtm_base,
        },
        "riskLayer": {
            "summary": meta_risk["summary"],
            "maxConcurrent": meta_risk["maxConcurrentOpens"],
            "skipped": meta_risk["skipped"],
            "closedDD": {
                "usd": meta_risk["maxDrawdownUsd"],
                "pct": meta_risk["maxDrawdownPct"],
            },
            "allStopsTogether": stress_risk,
            "mtmIntrabar": mtm_risk,
        },
    }
    (OUT / "bt_pre2026_s01_fixed_mtm_stress.json").write_text(json.dumps(report, indent=2))

    b, r = report["baseline"], report["riskLayer"]
    lines = [
        "# S01 — حجم ثابت · MaxDD لحظي · كل الوقوف معاً",
        "",
        f"توليد: {report['generatedAt']}",
        "نافذة التحقق: **2025-01→11** · **لا ضبط** لعتبات الطبقة على هذه النافذة",
        f"حجم: ثابت **${NOTIONAL:.0f}** · تكاليف **{RT_BPS:.0f} bps** RT",
        "",
        "## ملخص",
        "",
        "| وضع | صفقات | WR% | PF | PnL $ | DD مغلق% | DD MTM لحظة% | DD كلّ الوقف% | متزامن |",
        "|---|---:|---:|---:|---:|---:|---:|---:|---:|",
        (
            f"| baseline | {b['summary']['trades']} | {b['summary']['winRate']} | {b['summary']['profitFactor']} | "
            f"{b['summary']['pnlUsd']} | {b['closedDD']['pct']} | {b['mtmIntrabar']['maxDrawdownMtmIntrabarPct']} | "
            f"{b['allStopsTogether']['maxDrawdownAllStopsTogetherPct']} | {b['maxConcurrent']} |"
        ),
        (
            f"| riskLayer | {r['summary']['trades']} | {r['summary']['winRate']} | {r['summary']['profitFactor']} | "
            f"{r['summary']['pnlUsd']} | {r['closedDD']['pct']} | {r['mtmIntrabar']['maxDrawdownMtmIntrabarPct']} | "
            f"{r['allStopsTogether']['maxDrawdownAllStopsTogetherPct']} | {r['maxConcurrent']} |"
        ),
        "",
        "## كل الوقوف معاً (طبقة المخاطر)",
        "",
        f"- أسوأ صدمة فورية: **${r['allStopsTogether']['worstAllStopsShockUsd']}** "
        f"عند متزامن {r['allStopsTogether']['worstAllStopsConcurrent']}",
        f"- MaxDD تحت الصدمة: **${r['allStopsTogether']['maxDrawdownAllStopsTogetherUsd']}** "
        f"({r['allStopsTogether']['maxDrawdownAllStopsTogetherPct']}%)",
        "",
        "## MTM داخل الشمعة (H1 extreme)",
        "",
        f"- طريقة: {r['mtmIntrabar']['method']}",
        f"- MaxDD MTM: **${r['mtmIntrabar']['maxDrawdownMtmIntrabarUsd']}** "
        f"({r['mtmIntrabar']['maxDrawdownMtmIntrabarPct']}%)",
        "",
        "## ملاحظة منهجية",
        "",
        "عتبات الطبقة مجمّدة مسبقاً؛ أرقام 2025 للتحقق فقط وليست لإعادة ضبط.",
        "",
    ]
    path = OUT / "bt_pre2026_s01_fixed_mtm_stress.md"
    path.write_text("\n".join(lines) + "\n")
    print(f"Saved {path}", flush=True)
    return 0


if __name__ == "__main__":
    raise SystemExit(main())

#!/usr/bin/env python3
"""
Strategy 01 risk-management overlay (does NOT touch signal logic).

Applies on top of already-generated probes:
  - max gross exposure (default 100% equity)
  - max concurrent opens
  - pause after consecutive losses / drawdown
  - costs applied to pnl_per_usd from raw

ambiguousBarPolicy stop_first is enforced inside simulate_mode (D3A) —
documented here for the ops layer; no re-sim needed for that rule.
"""

from __future__ import annotations

from collections import Counter, defaultdict
from datetime import datetime, timezone
from typing import Any, Dict, List, Optional, Tuple

DEFAULT_RISK = {
    "maxGrossExposureFrac": 3.0,
    "maxConcurrentOpens": 15,
    "ambiguousBarPolicy": "stop_first",
    "pause": {
        "afterConsecutiveLosses": 4,
        "pauseHoursAfterLossStreak": 24,
        "maxDrawdownPausePct": 20.0,
        "resumeWhenDrawdownPctBelow": 10.0,
    },
}


def month_key(ms: int) -> str:
    return datetime.fromtimestamp(ms / 1000, tz=timezone.utc).strftime("%Y-%m")


def apply_rt(raw: float, rt: float) -> float:
    return raw - rt


def summarize_fills(fills: List[dict], capital: float) -> dict:
    n = len(fills)
    wins = sum(1 for f in fills if f["pnl_usd"] > 0)
    losses = sum(1 for f in fills if f["pnl_usd"] < 0)
    gp = sum(f["pnl_usd"] for f in fills if f["pnl_usd"] > 0)
    gl = abs(sum(f["pnl_usd"] for f in fills if f["pnl_usd"] < 0))
    pnl = sum(f["pnl_usd"] for f in fills)
    pf = gp / gl if gl > 1e-9 else (999.0 if gp > 0 else 0.0)
    return {
        "trades": n,
        "wins": wins,
        "losses": losses,
        "winRate": round(wins / n * 100, 2) if n else 0.0,
        "profitFactor": round(pf, 3),
        "pnlUsd": round(pnl, 2),
        "endEquity": round(capital + pnl, 2),
        "avgR": round(sum(f.get("pnl_r", 0) for f in fills) / n, 3) if n else 0.0,
        "outcomes": dict(Counter(f.get("outcome", "?") for f in fills)),
    }


def compound_replay_with_risk(
    probes: List[dict],
    capital: float,
    risk_frac: float,
    *,
    rt_bps: float = 14.0,
    risk_cfg: Optional[Dict[str, Any]] = None,
    apply_risk: bool = True,
) -> Tuple[List[dict], dict]:
    """
    Compound sizing with optional risk overlay.
    Probes must include pnl_per_usd_raw (pre-cost).
    """
    cfg = {**DEFAULT_RISK, **(risk_cfg or {})}
    pause_cfg = {**DEFAULT_RISK["pause"], **(cfg.get("pause") or {})}
    rt = rt_bps / 10000.0

    max_exp = float(cfg["maxGrossExposureFrac"])
    max_conc = int(cfg["maxConcurrentOpens"])
    loss_streak_n = int(pause_cfg["afterConsecutiveLosses"])
    pause_ms = int(pause_cfg["pauseHoursAfterLossStreak"]) * 3600 * 1000
    dd_pause = float(pause_cfg["maxDrawdownPausePct"])
    dd_resume = float(pause_cfg["resumeWhenDrawdownPctBelow"])

    equity = capital
    peak_eq = equity
    max_dd = 0.0
    open_trades: List[dict] = []
    fills: List[dict] = []
    max_concurrent = 0
    consec_losses = 0
    pause_until_ms = 0
    dd_paused = False
    skipped = Counter()

    def gross_open() -> float:
        return sum(float(t["notional"]) for t in open_trades)

    def dd_pct() -> float:
        if peak_eq <= 0:
            return 0.0
        return (peak_eq - equity) / peak_eq * 100.0

    def close_due(before_ms: int) -> None:
        nonlocal equity, peak_eq, max_dd, consec_losses, pause_until_ms, dd_paused
        due = sorted(
            [t for t in open_trades if t["t_exit"] <= before_ms],
            key=lambda x: (x["t_exit"], x["t_entry"], x["symbol"]),
        )
        open_trades[:] = [t for t in open_trades if t["t_exit"] > before_ms]
        for t in due:
            equity += t["pnl_usd"]
            if equity > peak_eq:
                peak_eq = equity
            max_dd = max(max_dd, peak_eq - equity)
            fills.append(t)
            ddp = dd_pct()
            if apply_risk:
                if ddp >= dd_pause:
                    dd_paused = True
                elif dd_paused and ddp < dd_resume:
                    dd_paused = False
            if t["pnl_usd"] < 0:
                consec_losses += 1
                if apply_risk and consec_losses >= loss_streak_n:
                    pause_until_ms = max(pause_until_ms, int(t["t_exit"]) + pause_ms)
                    skipped["pauseArmedLossStreak"] += 1
            else:
                consec_losses = 0

    for p in sorted(probes, key=lambda x: (x["t_entry"], x["t_exit"], x["symbol"])):
        close_due(int(p["t_entry"]))
        raw = float(p.get("pnl_per_usd_raw", p.get("pnl_per_usd", 0)))
        per = apply_rt(raw, rt)
        notional = max(10.0, equity * risk_frac)

        if apply_risk:
            if int(p["t_entry"]) < pause_until_ms:
                skipped["pausedLossStreak"] += 1
                continue
            if dd_paused or dd_pct() >= dd_pause:
                if dd_pct() >= dd_pause:
                    dd_paused = True
                skipped["pausedDrawdown"] += 1
                continue
            if len(open_trades) >= max_conc:
                skipped["maxConcurrent"] += 1
                continue
            if gross_open() + notional > equity * max_exp + 1e-9:
                skipped["maxExposure"] += 1
                continue

        trade = {
            **{k: p[k] for k in p if not str(k).startswith("pnl_per_usd")},
            "pnl_per_usd_raw": raw,
            "pnl_per_usd": per,
            "notional": round(notional, 4),
            "pnl_usd": per * notional,
            "equity_at_entry": round(equity, 4),
            "rtBps": rt_bps,
        }
        open_trades.append(trade)
        max_concurrent = max(max_concurrent, len(open_trades))

    if open_trades:
        close_due(max(int(t["t_exit"]) for t in open_trades))

    fills.sort(key=lambda x: (x["t_exit"], x["t_entry"], x["symbol"]))
    by_m: Dict[str, List[dict]] = defaultdict(list)
    for f in fills:
        by_m[month_key(int(f["t_exit"]))].append(f)

    months = []
    eq = capital
    month_start: Dict[str, float] = {}
    for f in fills:
        mk = month_key(int(f["t_exit"]))
        if mk not in month_start:
            month_start[mk] = eq
        eq += f["pnl_usd"]
    for mk in sorted(by_m):
        rows = by_m[mk]
        m_pnl = sum(f["pnl_usd"] for f in rows)
        wins = sum(1 for f in rows if f["pnl_usd"] > 0)
        months.append(
            {
                "month": mk,
                "trades": len(rows),
                "winRate": round(wins / len(rows) * 100, 1) if rows else 0.0,
                "pnlUsd": round(m_pnl, 2),
                "startEquity": round(month_start[mk], 2),
                "endEquity": round(month_start[mk] + m_pnl, 2),
            }
        )

    summary = summarize_fills(fills, capital)
    meta = {
        "endEquity": round(equity, 2),
        "pnlTotal": round(equity - capital, 2),
        "maxDrawdownUsd": round(max_dd, 2),
        "maxDrawdownPct": round(max_dd / peak_eq * 100, 2) if peak_eq else 0.0,
        "maxConcurrentOpens": max_concurrent,
        "months": months,
        "summary": summary,
        "skipped": dict(skipped),
        "signalsIn": len(probes),
        "fillsOut": len(fills),
        "riskApplied": apply_risk,
        "riskCfg": cfg if apply_risk else None,
        "rtBps": rt_bps,
        "ambiguousBarPolicy": "stop_first",
        "note": "stop_first already in D3A simulate_mode; overlay does not re-sim bars",
    }
    return fills, meta


def fixed_replay_with_risk(
    probes: List[dict],
    capital: float,
    notional: float,
    *,
    rt_bps: float = 14.0,
    risk_cfg: Optional[Dict[str, Any]] = None,
    apply_risk: bool = True,
) -> Tuple[List[dict], dict]:
    """Fixed ticket size with same risk gates (exposure uses notional)."""
    cfg = {**DEFAULT_RISK, **(risk_cfg or {})}
    pause_cfg = {**DEFAULT_RISK["pause"], **(cfg.get("pause") or {})}
    rt = rt_bps / 10000.0
    max_exp = float(cfg["maxGrossExposureFrac"])
    max_conc = int(cfg["maxConcurrentOpens"])
    loss_streak_n = int(pause_cfg["afterConsecutiveLosses"])
    pause_ms = int(pause_cfg["pauseHoursAfterLossStreak"]) * 3600 * 1000
    dd_pause = float(pause_cfg["maxDrawdownPausePct"])

    equity = capital
    peak_eq = equity
    max_dd = 0.0
    open_trades: List[dict] = []
    fills: List[dict] = []
    max_concurrent = 0
    consec_losses = 0
    pause_until_ms = 0
    dd_paused = False
    skipped = Counter()
    dd_resume = float(pause_cfg["resumeWhenDrawdownPctBelow"])

    def gross_open() -> float:
        return sum(float(t["notional"]) for t in open_trades)

    def dd_pct() -> float:
        return (peak_eq - equity) / peak_eq * 100.0 if peak_eq else 0.0

    def close_due(before_ms: int) -> None:
        nonlocal equity, peak_eq, max_dd, consec_losses, pause_until_ms, dd_paused
        due = sorted(
            [t for t in open_trades if t["t_exit"] <= before_ms],
            key=lambda x: (x["t_exit"], x["t_entry"], x["symbol"]),
        )
        open_trades[:] = [t for t in open_trades if t["t_exit"] > before_ms]
        for t in due:
            equity += t["pnl_usd"]
            peak_eq = max(peak_eq, equity)
            max_dd = max(max_dd, peak_eq - equity)
            fills.append(t)
            ddp = dd_pct()
            if apply_risk:
                if ddp >= dd_pause:
                    dd_paused = True
                elif dd_paused and ddp < dd_resume:
                    dd_paused = False
            if t["pnl_usd"] < 0:
                consec_losses += 1
                if apply_risk and consec_losses >= loss_streak_n:
                    pause_until_ms = max(pause_until_ms, int(t["t_exit"]) + pause_ms)
            else:
                consec_losses = 0

    for p in sorted(probes, key=lambda x: (x["t_entry"], x["t_exit"], x["symbol"])):
        close_due(int(p["t_entry"]))
        raw = float(p.get("pnl_per_usd_raw", p.get("pnl_per_usd", 0)))
        per = apply_rt(raw, rt)

        if apply_risk:
            if int(p["t_entry"]) < pause_until_ms:
                skipped["pausedLossStreak"] += 1
                continue
            if dd_paused or dd_pct() >= dd_pause:
                if dd_pct() >= dd_pause:
                    dd_paused = True
                skipped["pausedDrawdown"] += 1
                continue
            if len(open_trades) >= max_conc:
                skipped["maxConcurrent"] += 1
                continue
            if gross_open() + notional > equity * max_exp + 1e-9:
                skipped["maxExposure"] += 1
                continue

        trade = {
            **{k: p[k] for k in p if not str(k).startswith("pnl_per_usd")},
            "pnl_per_usd_raw": raw,
            "pnl_per_usd": per,
            "notional": notional,
            "pnl_usd": per * notional,
            "equity_at_entry": round(equity, 4),
            "rtBps": rt_bps,
        }
        open_trades.append(trade)
        max_concurrent = max(max_concurrent, len(open_trades))

    if open_trades:
        close_due(max(int(t["t_exit"]) for t in open_trades))

    fills.sort(key=lambda x: (x["t_exit"], x["t_entry"], x["symbol"]))
    summary = summarize_fills(fills, capital)
    meta = {
        "endEquity": round(equity, 2),
        "pnlTotal": round(equity - capital, 2),
        "maxDrawdownUsd": round(max_dd, 2),
        "maxDrawdownPct": round(max_dd / peak_eq * 100, 2) if peak_eq else 0.0,
        "maxConcurrentOpens": max_concurrent,
        "summary": summary,
        "skipped": dict(skipped),
        "signalsIn": len(probes),
        "fillsOut": len(fills),
        "riskApplied": apply_risk,
        "rtBps": rt_bps,
    }
    return fills, meta

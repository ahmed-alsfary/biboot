#!/usr/bin/env python3
"""
S01 locked stack on pre-2026 candles (bear/sideways regime test).

Params frozen from artifacts/strategies/01_double_top_bottom/config.json
(lockedAt 2026-12-10). No retuning on this window.

Candle dir: artifacts/backtests/candles_pre2026/5m
Analysis: exits in 2025-01 .. 2025-12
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
from double_top_bottom_4h_bt import (  # noqa: E402
    agg_1d,
    agg_1h,
    agg_4h,
    daily_trend_at,
    detect_double_bottom,
    detect_double_top,
    find_swings,
    resolve_quality_entry,
)
from dtb_agpro_quality_bt import agpro_quality_score  # noqa: E402
from dtb_coin_quality import evaluate_coin_at_entry  # noqa: E402
from dtb_h1_year_bt import (  # noqa: E402
    MAX_AFTER_I2,
    MAX_SEP,
    MIN_SEP,
    RETEST_BARS,
    SWING_LOOKBACK,
    compound_replay,
    summarize_fills,
)
from dtb_h4h1_ha_merge_bt import merge_h4_priority, tf_breakdown  # noqa: E402
from dtb_manage_bakeoff import simulate_mode, wilder_atr  # noqa: E402
from year_compound_s01_s02_report import fixed_replay, sharpe_from_returns  # noqa: E402

CANDLE_DIR = REPO / "artifacts" / "backtests" / "candles_pre2026" / "5m"
OUT = REPO / "artifacts" / "backtests" / "year_compound_reports"
OUT.mkdir(parents=True, exist_ok=True)
UNIVERSE = REPO / "artifacts" / "backtests" / "universe_symbols_cached.json"

# Locked S01
VOL_MIN = 1.3
AGPRO_MIN = 60.0
MODE = "D3A-10-09"
TOL = 0.018
SL_BUFFER = 0.003
TP_MULT = 2.5
RR_FALLBACK = 2.5
MIN_RR = 1.2
CAPITAL = 3000.0
RISK_FRAC = 0.20
NOTIONAL = 300.0
BASE_RT = 14 / 10000.0

ANALYSIS_START = int(datetime(2025, 1, 1, tzinfo=timezone.utc).timestamp() * 1000)
ANALYSIS_END = int(datetime(2025, 12, 31, 23, 59, 59, tzinfo=timezone.utc).timestamp() * 1000)

# Point load_5m at pre-2026 cache
dtb4.CACHE = CANDLE_DIR


def load_symbols() -> List[str]:
    raw = json.loads(UNIVERSE.read_text())
    syms = list(raw.get("symbols") or []) if isinstance(raw, dict) else list(raw)
    # Prefer symbols that actually have pre-2026 files
    return [s for s in syms if (CANDLE_DIR / f"{s}.json").exists()]


def month_key(ms: int) -> str:
    return datetime.fromtimestamp(ms / 1000, tz=timezone.utc).strftime("%Y-%m")


def vol_ratio_at(bars: List[dict], i: int) -> float:
    vol = float(bars[i].get("v") or 0)
    vol_avg = sum(float(bars[k].get("v") or 0) for k in range(max(0, i - 20), i)) / max(
        1, min(20, i)
    )
    return vol / vol_avg if vol_avg > 0 else 1.0


def simulate_entry(
    bars: List[dict],
    atr: List[float],
    side: str,
    entry_i: int,
    entry: float,
    stop: float,
    take: float,
    *,
    tf: str,
    symbol: str,
    agpro: float,
    vol_ratio: float,
    trend: str,
) -> Optional[dict]:
    mf = simulate_mode(MODE, bars, entry_i, side, entry, stop, take, atr=atr, notional=1.0)
    if not mf:
        return None
    # keep only exits inside 2025
    if not (ANALYSIS_START <= mf.t_exit <= ANALYSIS_END):
        return None
    return {
        "symbol": symbol,
        "side": side,
        "tf": tf,
        "t_entry": mf.t_entry,
        "t_exit": mf.t_exit,
        "outcome": mf.outcome,
        "pnl_per_usd_raw": mf.pnl_usd,
        "pnl_per_usd": mf.pnl_usd - BASE_RT,
        "pnl_r": mf.pnl_r,
        "bars_held": mf.bars_held,
        "agpro": agpro,
        "vol_ratio": round(vol_ratio, 3),
        "daily_trend": trend,
    }


def scan_tf(
    symbol: str,
    bars_5m: List[dict],
    bars: List[dict],
    bars_1d: List[dict],
    *,
    tf: str,
    min_sep: int,
    max_sep: int,
    max_after_i2: int,
    swing_lookback: int,
    retest_bars: int,
    scan_start: int,
    min_bars: int,
) -> List[dict]:
    if len(bars) < min_bars:
        return []
    atr = wilder_atr(bars)
    highs, lows = find_swings(bars)
    used = set()
    cool_until = -1
    out: List[dict] = []

    for i in range(scan_start, len(bars) - 2):
        t = int(bars[i]["t"])
        if t < ANALYSIS_START or t > ANALYSIS_END:
            continue
        if i < cool_until:
            continue
        det_kw = dict(
            tol=TOL,
            min_sep=min_sep,
            max_sep=max_sep,
            max_after_i2=max_after_i2,
            swing_lookback=swing_lookback,
        )
        sig = detect_double_bottom(bars, i, lows, **det_kw) or detect_double_top(
            bars, i, highs, **det_kw
        )
        if not sig:
            continue
        key = (sig["pattern"], sig["i1"], sig["i2"])
        if key in used:
            continue

        resolved = resolve_quality_entry(bars, sig, retest_bars=retest_bars, retest_only=True)
        if not resolved:
            continue
        entry_i, entry, entry_mode = resolved
        if int(bars[entry_i]["t"]) > ANALYSIS_END:
            continue

        gate = evaluate_coin_at_entry(
            symbol,
            bars_5m,
            int(bars[entry_i]["t"]),
            min_quote_vol_24h=5_000_000.0,
            min_age_days=30.0,
            require_quality_coin=True,
        )
        if not gate.ok:
            continue

        vr = vol_ratio_at(bars, entry_i)
        if vr < VOL_MIN:
            continue
        agpro, _ = agpro_quality_score(bars, atr, sig)
        if agpro < AGPRO_MIN:
            continue
        trend = daily_trend_at(bars_1d, int(bars[entry_i]["t"]), sma_period=20)
        if sig["side"] == "long" and trend != "up":
            continue
        if sig["side"] == "short" and trend != "down":
            continue

        neck = float(sig["neck"])
        height = float(sig["height"])
        side = sig["side"]
        if side == "long":
            stop = float(sig["trough"]) * (1 - SL_BUFFER)
            if entry_mode == "retest":
                stop = min(stop, float(bars[entry_i]["l"]) * (1 - SL_BUFFER))
            take = neck + height * TP_MULT
            if take <= entry:
                take = entry + RR_FALLBACK * (entry - stop)
        else:
            stop = float(sig["peak"]) * (1 + SL_BUFFER)
            if entry_mode == "retest":
                stop = max(stop, float(bars[entry_i]["h"]) * (1 + SL_BUFFER))
            take = neck - height * TP_MULT
            if take >= entry:
                take = entry - RR_FALLBACK * (stop - entry)

        risk = abs(entry - stop)
        if risk <= 0 or risk / entry > 0.08:
            if side == "long":
                stop = entry * (1 - 0.035)
                take = max(take, entry + RR_FALLBACK * (entry - stop))
            else:
                stop = entry * (1 + 0.035)
                take = min(take, entry - RR_FALLBACK * (stop - entry))
            risk = abs(entry - stop)
        reward = abs(take - entry)
        if risk <= 0 or reward / risk < MIN_RR:
            continue
        if abs(entry - neck) / max(height, 1e-12) > 0.45:
            continue

        probe = simulate_entry(
            bars,
            atr,
            side,
            entry_i,
            entry,
            stop,
            take,
            tf=tf,
            symbol=symbol,
            agpro=agpro,
            vol_ratio=vr,
            trend=trend,
        )
        if probe:
            out.append(probe)
            used.add(key)
            cool_until = entry_i + (6 if tf == "1h" else 2)
    return out


def main() -> int:
    if not CANDLE_DIR.exists():
        print(f"MISSING candle dir {CANDLE_DIR} — run download_pre2026_candles.py first", flush=True)
        return 2

    syms = load_symbols()
    print(f"S01 pre-2026 · symbols={len(syms)} · cache={CANDLE_DIR}", flush=True)

    h4_all: List[dict] = []
    h1_all: List[dict] = []
    for n, sym in enumerate(syms, 1):
        b5 = dtb4.load_5m(sym)
        if len(b5) < 5000:
            continue
        b4 = agg_4h(b5)
        b1 = agg_1h(b5)
        d1 = agg_1d(b5)
        h4 = scan_tf(
            sym,
            b5,
            b4,
            d1,
            tf="4h",
            min_sep=3,
            max_sep=48,
            max_after_i2=24,
            swing_lookback=12,
            retest_bars=10,
            scan_start=15,
            min_bars=40,
        )
        h1 = scan_tf(
            sym,
            b5,
            b1,
            d1,
            tf="1h",
            min_sep=MIN_SEP,
            max_sep=MAX_SEP,
            max_after_i2=MAX_AFTER_I2,
            swing_lookback=SWING_LOOKBACK,
            retest_bars=RETEST_BARS,
            scan_start=60,
            min_bars=160,
        )
        h4_all.extend(h4)
        h1_all.extend(h1)
        if n % 5 == 0 or n == len(syms):
            print(
                f"… {n}/{len(syms)} {sym} · H4={len(h4_all)} H1={len(h1_all)}",
                flush=True,
            )

    merged, merge_meta = merge_h4_priority(h4_all, h1_all)
    print(f"Merged {merge_meta}", flush=True)

    # Fixed $300
    fixed_fills, fixed_meta = fixed_replay(merged, CAPITAL, NOTIONAL)
    fixed_sum = fixed_meta["summary"]
    fixed_months = fixed_meta["months"]
    # Compound 20% — compound_replay expects pnl_per_usd
    compound_fills, compound_meta = compound_replay(merged, CAPITAL, RISK_FRAC)

    # BTC regime sketch for narrative
    btc = dtb4.load_5m("BTCUSDT")
    btc_reg = {}
    if btc:
        by_m: Dict[str, list] = defaultdict(list)
        for b in btc:
            mk = month_key(int(b["t"]))
            if mk.startswith("2025"):
                by_m[mk].append(float(b["c"]))
        for mk in sorted(by_m):
            xs = by_m[mk]
            btc_reg[mk] = {
                "open": xs[0],
                "close": xs[-1],
                "retPct": round((xs[-1] / xs[0] - 1) * 100, 2) if xs[0] else 0,
            }

    report = {
        "generatedAt": datetime.now(timezone.utc).isoformat().replace("+00:00", "Z"),
        "regime": "pre_2026_calendar_2025",
        "candleDir": str(CANDLE_DIR),
        "paramsLockedAt": "2026-12-10",
        "paramsSource": "artifacts/strategies/01_double_top_bottom/config.json",
        "noRetuneOnThisWindow": True,
        "filters": {"volMin": VOL_MIN, "agproMin": AGPRO_MIN, "dailyTrend": "WITH", "exit": MODE},
        "merge": merge_meta,
        "symbolsScanned": len(syms),
        "fixed300": {
            **{k: fixed_sum[k] for k in ("trades", "winRate", "profitFactor", "pnlUsd", "endEquity", "maxDrawdownUsd", "maxDrawdownPct")},
            "sharpe": sharpe_from_returns([float(f["pnl_usd"]) / NOTIONAL for f in fixed_fills]),
            "byTf": tf_breakdown(fixed_fills),
            "months": fixed_months,
        },
        "compound20": {
            "trades": len(compound_fills),
            "winRate": summarize_fills(compound_fills, CAPITAL)["winRate"],
            "pnlUsd": compound_meta["pnlTotal"],
            "endEquity": compound_meta["endEquity"],
            "maxDrawdownUsd": compound_meta["maxDrawdownUsd"],
            "maxDrawdownPct": compound_meta["maxDrawdownPct"],
            "maxConcurrentOpens": compound_meta["maxConcurrentOpens"],
            "months": compound_meta["months"],
        },
        "btcMonthlyRetPct": btc_reg,
        "passWrGate": fixed_sum["winRate"] > 50,
    }

    fills_path = OUT / "bt_pre2026_s01_locked_fills.jsonl"
    with fills_path.open("w") as f:
        for p in merged:
            f.write(json.dumps(p) + "\n")
    (OUT / "bt_pre2026_s01_locked.json").write_text(json.dumps(report, indent=2))

    fx = report["fixed300"]
    cx = report["compound20"]
    lines = [
        "# S01 — نظام ما قبل 2026 (سنة 2025 · هابط/جانبي)",
        "",
        f"توليد: {report['generatedAt']}",
        "المعلمات: **مقفولة 2026-12-10** · بدون إعادة ضبط على هذه النافذة",
        f"الكون: {len(syms)} رمزًا · VOL≥1.3 · AGPro≥60 · Daily WITH · D3A-10-09 · H4 ثم H1",
        f"دمج: H4={merge_meta['h4Kept']} · H1 مضاف={merge_meta['h1Added']} · تداخل متجاوز={merge_meta['h1SkippedOverlap']}",
        "",
        "## بوابة WR",
        "",
        f"- صفقات: **{fx['trades']}** · WR: **{fx['winRate']}%** · بوابة >50%: **{'PASS' if report['passWrGate'] else 'FAIL'}**",
        f"- PF: **{fx['profitFactor']}** · PnL ثابت $300: **${fx['pnlUsd']}** · MaxDD%: {fx['maxDrawdownPct']}",
        f"- مركّب 20%: End **${cx['endEquity']}** · PnL **${cx['pnlUsd']}** · MaxDD ${cx['maxDrawdownUsd']}",
        "",
        "## حسب الإطار",
        "",
        "| TF | صفقات | WR% | PnL $ |",
        "|---|---:|---:|---:|",
    ]
    for tf, row in sorted((fx.get("byTf") or {}).items()):
        lines.append(f"| {tf} | {row['trades']} | {row['winRate']} | {row['pnlUsd']} |")

    lines += [
        "",
        "## شهري (ثابت $300)",
        "",
        "| الشهر | N | WR% | PnL | BTC% |",
        "|---|---:|---:|---:|---:|",
    ]
    for m in fx["months"]:
        btc_r = (btc_reg.get(m["month"]) or {}).get("retPct", "")
        lines.append(
            f"| {m['month']} | {m['trades']} | {m['winRate']} | {m['pnlUsd']} | {btc_r} |"
        )

    lines += [
        "",
        "## خلاصة",
        "",
        "اختبار نظام خارج سنة القفل (2026). أي تدهور هنا = حساسية للسوق الهابط/الجانبي وليس تسرب معلمات إلى 2025.",
        "",
    ]
    md = OUT / "bt_pre2026_s01_locked.md"
    md.write_text("\n".join(lines) + "\n")
    print(f"Saved {md}", flush=True)
    print(
        f"FIXED WR={fx['winRate']} PF={fx['profitFactor']} PnL=${fx['pnlUsd']} · "
        f"COMPOUND end=${cx['endEquity']}",
        flush=True,
    )
    return 0


if __name__ == "__main__":
    raise SystemExit(main())

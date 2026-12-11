#!/usr/bin/env python3
"""
Swing Double-Top / Double-Bottom on 4h (aggregated from 5m Vision cache).

Universe: artifacts/backtests/universe_symbols_cached.json (75 coins)
Window: last N days of available cache (default 30)

Long  — Double Bottom: two similar lows + neckline break up
Short — Double Top:    two similar highs + neckline break down

Optional RSI divergence (--rsi-div):
  DT — price higher/equal high + RSI lower high (weak buying)
  DB — price lower/equal low  + RSI higher low (weak selling)

Not scalping: no TIME stop — hold until TP/SL (OPEN mtm if data ends).
After +1.2R favorable move, stop moves to entry (breakeven).
Default: retest-only entry, TP = 1× pattern height (classic measured move),
pre-entry coin gate (trailing liquidity + quality/real coin + not junk).
No PnL blacklist. SL beyond troughs/peaks.
"""

from __future__ import annotations

import argparse
import json
from dataclasses import asdict, dataclass
from datetime import datetime, timezone
from pathlib import Path
import sys
from typing import Any, Dict, List, Optional, Tuple

REPO = Path(__file__).resolve().parents[1]
sys.path.insert(0, str(Path(__file__).resolve().parent))
from dtb_coin_quality import evaluate_coin_at_entry  # noqa: E402
CACHE = REPO / "artifacts" / "backtests" / "candles" / "5m"
UNIVERSE = REPO / "artifacts" / "backtests" / "universe_symbols_cached.json"
OUT_DIR = REPO / "artifacts" / "backtests" / "double_tb_4h"


@dataclass
class Fill:
    symbol: str
    side: str
    pattern: str
    t_entry: int
    t_exit: int
    entry: float
    stop: float
    take: float
    exit: float
    outcome: str
    pnl_usd: float
    pnl_r: float
    bars_held: int


CHRONIC_PATH = OUT_DIR / "chronic_losers.json"
BLACKLIST_PATH = OUT_DIR / "symbol_blacklist.json"


def load_universe(all_cache: bool = False) -> List[str]:
    if all_cache:
        syms = sorted({p.stem.upper() for p in CACHE.glob("*.json") if p.stat().st_size > 1000})
        return syms
    data = json.loads(UNIVERSE.read_text())
    return [s.upper() for s in data.get("symbols") or []]


def load_blacklist(path: Optional[Path] = None) -> set:
    """Chronic losers / manually blocked symbols."""
    p = path or BLACKLIST_PATH
    syms: set = set()
    for candidate in (p, CHRONIC_PATH):
        if not candidate.exists():
            continue
        data = json.loads(candidate.read_text())
        if isinstance(data, list):
            for row in data:
                if isinstance(row, str):
                    syms.add(row.upper())
                elif isinstance(row, dict) and row.get("symbol"):
                    syms.add(str(row["symbol"]).upper())
        elif isinstance(data, dict):
            for s in data.get("symbols") or []:
                syms.add(str(s).upper())
    return syms


def avg_quote_volume(bars_5m: List[dict], last_n: int = 4000) -> float:
    """Approx USDT volume/bar from close × base volume."""
    if not bars_5m:
        return 0.0
    chunk = bars_5m[-last_n:] if len(bars_5m) > last_n else bars_5m
    return sum(float(b["c"]) * float(b.get("v") or 0) for b in chunk) / max(len(chunk), 1)


def load_5m(symbol: str) -> List[dict]:
    path = CACHE / f"{symbol}.json"
    if not path.exists():
        return []
    return json.loads(path.read_text()).get("bars") or []


def agg_ohlcv(bars_5m: List[dict], hours: int, min_bars: int) -> List[dict]:
    """Aggregate 5m bars into N-hour candles aligned to UTC boundaries."""
    bucket_ms = hours * 3600 * 1000
    buckets: Dict[int, List[dict]] = {}
    for b in bars_5m:
        t = int(b["t"])
        key = t - (t % bucket_ms)
        buckets.setdefault(key, []).append(b)
    out = []
    for key in sorted(buckets):
        chunk = buckets[key]
        if len(chunk) < min_bars:
            continue
        out.append(
            {
                "t": key,
                "o": float(chunk[0]["o"]),
                "h": max(float(x["h"]) for x in chunk),
                "l": min(float(x["l"]) for x in chunk),
                "c": float(chunk[-1]["c"]),
                "v": sum(float(x.get("v") or 0) for x in chunk),
            }
        )
    return out


def agg_4h(bars_5m: List[dict]) -> List[dict]:
    """48 × 5m → 1 × 4h (aligned to UTC 4h boundaries)."""
    return agg_ohlcv(bars_5m, hours=4, min_bars=20)


def agg_1h(bars_5m: List[dict]) -> List[dict]:
    """12 × 5m → 1 × 1h (aligned to UTC hour boundaries)."""
    return agg_ohlcv(bars_5m, hours=1, min_bars=8)


def agg_1d(bars_5m: List[dict]) -> List[dict]:
    """288 × 5m → 1 × 1d (UTC day boundaries)."""
    return agg_ohlcv(bars_5m, hours=24, min_bars=200)


def daily_trend_at(
    bars_1d: List[dict],
    entry_ms: int,
    *,
    sma_period: int = 20,
) -> str:
    """
    Causal daily trend at entry: uses last fully closed daily bar before entry.
    up   = close > SMA(sma_period)
    down = close < SMA(sma_period)
    flat = equal / insufficient history
    """
    closed = [b for b in bars_1d if int(b["t"]) + 24 * 3600 * 1000 <= entry_ms]
    if len(closed) < sma_period:
        return "flat"
    window = closed[-sma_period:]
    sma = sum(float(b["c"]) for b in window) / sma_period
    c = float(closed[-1]["c"])
    if c > sma * 1.0001:
        return "up"
    if c < sma * 0.9999:
        return "down"
    return "flat"


def find_swings(bars: List[dict], left: int = 2, right: int = 2) -> Tuple[List[Tuple[int, float]], List[Tuple[int, float]]]:
    """Swing highs / lows with L/R confirmation bars."""
    highs, lows = [], []
    n = len(bars)
    for i in range(left, n - right):
        h = bars[i]["h"]
        l = bars[i]["l"]
        if all(h >= bars[i - j]["h"] for j in range(1, left + 1)) and all(
            h > bars[i + j]["h"] for j in range(1, right + 1)
        ):
            highs.append((i, h))
        if all(l <= bars[i - j]["l"] for j in range(1, left + 1)) and all(
            l < bars[i + j]["l"] for j in range(1, right + 1)
        ):
            lows.append((i, l))
    return highs, lows


def compute_rsi(closes: List[float], period: int = 14) -> List[Optional[float]]:
    """Wilder RSI on closes. Returns None until enough bars."""
    n = len(closes)
    out: List[Optional[float]] = [None] * n
    if n <= period:
        return out
    gains = 0.0
    losses = 0.0
    for i in range(1, period + 1):
        d = closes[i] - closes[i - 1]
        if d >= 0:
            gains += d
        else:
            losses -= d
    avg_gain = gains / period
    avg_loss = losses / period
    if avg_loss == 0:
        out[period] = 100.0
    else:
        rs = avg_gain / avg_loss
        out[period] = 100.0 - (100.0 / (1.0 + rs))
    for i in range(period + 1, n):
        d = closes[i] - closes[i - 1]
        gain = d if d > 0 else 0.0
        loss = -d if d < 0 else 0.0
        avg_gain = (avg_gain * (period - 1) + gain) / period
        avg_loss = (avg_loss * (period - 1) + loss) / period
        if avg_loss == 0:
            out[i] = 100.0
        else:
            rs = avg_gain / avg_loss
            out[i] = 100.0 - (100.0 / (1.0 + rs))
    return out


def bullish_rsi_divergence(
    rsi: List[Optional[float]], i1: int, i2: int, l1: float, l2: float
) -> bool:
    """Double Bottom: price lower (or equal) low + RSI higher low → weak selling."""
    r1, r2 = rsi[i1], rsi[i2]
    if r1 is None or r2 is None:
        return False
    return l2 <= l1 and r2 > r1


def bearish_rsi_divergence(
    rsi: List[Optional[float]], i1: int, i2: int, h1: float, h2: float
) -> bool:
    """Double Top: price higher (or equal) high + RSI lower high → weak buying."""
    r1, r2 = rsi[i1], rsi[i2]
    if r1 is None or r2 is None:
        return False
    return h2 >= h1 and r2 < r1


def detect_double_bottom(
    bars: List[dict],
    i: int,
    lows: List[Tuple[int, float]],
    *,
    tol: float = 0.02,
    min_sep: int = 3,
    max_sep: int = 48,
    max_after_i2: int = 24,
    swing_lookback: int = 12,
    min_height_pct: float = 0.5,
    rsi: Optional[List[Optional[float]]] = None,
    require_rsi_div: bool = False,
) -> Optional[dict]:
    """At bar i, check if price just broke neckline of a double bottom formed earlier."""
    prior = [x for x in lows if x[0] < i - 1]
    if len(prior) < 2:
        return None
    look_a = max(swing_lookback, 12)
    look_b = max(10, swing_lookback - 2)
    for a in range(len(prior) - 1, max(0, len(prior) - look_a), -1):
        i2, l2 = prior[a]
        for b in range(a - 1, max(-1, a - look_b), -1):
            i1, l1 = prior[b]
            sep = i2 - i1
            if sep < min_sep or sep > max_sep:
                continue
            mid = (l1 + l2) / 2
            if mid <= 0:
                continue
            if abs(l1 - l2) / mid > tol:
                continue
            neck = max(bars[j]["h"] for j in range(i1, i2 + 1))
            trough = min(l1, l2)
            height = neck - trough
            if height / max(neck, 1e-12) * 100 < min_height_pct:
                continue
            if require_rsi_div:
                # Bullish div: 2nd trough ≤ 1st + RSI higher low
                if rsi is None or not bullish_rsi_divergence(rsi, i1, i2, l1, l2):
                    continue
            else:
                # Quality DB: 2nd low not meaningfully lower than 1st (spring OK within tol)
                if l2 < l1 * (1 - tol * 0.75):
                    continue
            if bars[i - 1]["c"] >= neck:
                continue
            if bars[i]["c"] <= neck:
                continue
            if i - i2 > max_after_i2:
                continue
            out = {
                "pattern": "double_bottom",
                "side": "long",
                "i1": i1,
                "i2": i2,
                "l1": l1,
                "l2": l2,
                "neck": neck,
                "trough": trough,
                "height": height,
                "break_i": i,
                "rsiDiv": bool(require_rsi_div),
            }
            if rsi is not None and rsi[i1] is not None and rsi[i2] is not None:
                out["rsi1"] = round(float(rsi[i1]), 2)
                out["rsi2"] = round(float(rsi[i2]), 2)
            return out
    return None


def detect_double_top(
    bars: List[dict],
    i: int,
    highs: List[Tuple[int, float]],
    *,
    tol: float = 0.02,
    min_sep: int = 3,
    max_sep: int = 48,
    max_after_i2: int = 24,
    swing_lookback: int = 12,
    min_height_pct: float = 0.5,
    rsi: Optional[List[Optional[float]]] = None,
    require_rsi_div: bool = False,
) -> Optional[dict]:
    prior = [x for x in highs if x[0] < i - 1]
    if len(prior) < 2:
        return None
    look_a = max(swing_lookback, 12)
    look_b = max(10, swing_lookback - 2)
    for a in range(len(prior) - 1, max(0, len(prior) - look_a), -1):
        i2, h2 = prior[a]
        for b in range(a - 1, max(-1, a - look_b), -1):
            i1, h1 = prior[b]
            sep = i2 - i1
            if sep < min_sep or sep > max_sep:
                continue
            mid = (h1 + h2) / 2
            if mid <= 0:
                continue
            if abs(h1 - h2) / mid > tol:
                continue
            neck = min(bars[j]["l"] for j in range(i1, i2 + 1))
            peak = max(h1, h2)
            height = peak - neck
            if height / max(neck, 1e-12) * 100 < min_height_pct:
                continue
            if require_rsi_div:
                # Bearish div: 2nd peak ≥ 1st + RSI lower high
                if rsi is None or not bearish_rsi_divergence(rsi, i1, i2, h1, h2):
                    continue
            else:
                # Quality DT: 2nd peak not meaningfully higher than 1st
                if h2 > h1 * (1 + tol * 0.75):
                    continue
            if bars[i - 1]["c"] <= neck:
                continue
            if bars[i]["c"] >= neck:
                continue
            if i - i2 > max_after_i2:
                continue
            out = {
                "pattern": "double_top",
                "side": "short",
                "i1": i1,
                "i2": i2,
                "h1": h1,
                "h2": h2,
                "neck": neck,
                "peak": peak,
                "height": height,
                "break_i": i,
                "rsiDiv": bool(require_rsi_div),
            }
            if rsi is not None and rsi[i1] is not None and rsi[i2] is not None:
                out["rsi1"] = round(float(rsi[i1]), 2)
                out["rsi2"] = round(float(rsi[i2]), 2)
            return out
    return None


def simulate(
    bars: List[dict],
    i: int,
    side: str,
    entry: float,
    stop: float,
    take: float,
    notional: float,
    max_hold: int = 0,
    breakeven_at_r: float = 1.5,
    scale_out_at_tp1: bool = False,
    tp2_mult: float = 2.0,
    scale_frac: float = 0.5,
    take2: Optional[float] = None,
) -> Optional[Fill]:
    """Hold until TP/SL. After +breakeven_at_r × risk, move stop to entry (BE).

    If scale_out_at_tp1: close `scale_frac` at TP1 (`take`), runner to TP2.
    TP2 = `take2` if provided, else entry ± tp2_mult × (TP1 − entry).

    max_hold=0 means no time stop (open until data ends → OPEN).
    """
    qty = notional / entry
    risk0 = abs(entry - stop)
    if risk0 <= 0:
        return None
    stop0 = stop
    cur_stop = stop
    be_armed = False
    tp1 = take
    if take2 is not None:
        tp2 = float(take2)
    elif side == "long":
        tp2 = entry + tp2_mult * (tp1 - entry)
    else:
        tp2 = entry - tp2_mult * (entry - tp1)
    hit_tp1 = False
    pnl = 0.0
    qty_left = qty
    outcome = "OPEN"
    exit_px = entry
    t_exit = i
    end = len(bars) if max_hold <= 0 else min(len(bars), i + 1 + max_hold)

    def add_pnl(px: float, q: float) -> None:
        nonlocal pnl
        if side == "long":
            pnl += (px - entry) * q
        else:
            pnl += (entry - px) * q

    for j in range(i + 1, end):
        h, l, c = bars[j]["h"], bars[j]["l"], bars[j]["c"]
        if side == "long":
            if l <= cur_stop:
                tag = "BE" if be_armed and abs(cur_stop - entry) < 1e-12 else "SL"
                add_pnl(cur_stop, qty_left)
                outcome = f"TP1_{tag}" if hit_tp1 else tag
                exit_px, t_exit = cur_stop, j
                qty_left = 0.0
                break
            if not hit_tp1 and h >= tp1:
                # Scale out at TP1
                if scale_out_at_tp1 and scale_frac > 0:
                    q1 = qty * scale_frac
                    add_pnl(tp1, q1)
                    qty_left = qty - q1
                    hit_tp1 = True
                    # Lock runner at entry after TP1
                    cur_stop = entry
                    be_armed = True
                    # Same bar reaches TP2?
                    if qty_left > 0 and h >= tp2:
                        add_pnl(tp2, qty_left)
                        outcome, exit_px, t_exit = "TP1_TP2", tp2, j
                        qty_left = 0.0
                        break
                else:
                    add_pnl(tp1, qty_left)
                    outcome, exit_px, t_exit = "TP", tp1, j
                    qty_left = 0.0
                    break
            elif hit_tp1 and h >= tp2:
                add_pnl(tp2, qty_left)
                outcome, exit_px, t_exit = "TP1_TP2", tp2, j
                qty_left = 0.0
                break
            if breakeven_at_r > 0 and not be_armed and h >= entry + risk0 * breakeven_at_r:
                cur_stop = entry
                be_armed = True
        else:
            if h >= cur_stop:
                tag = "BE" if be_armed and abs(cur_stop - entry) < 1e-12 else "SL"
                add_pnl(cur_stop, qty_left)
                outcome = f"TP1_{tag}" if hit_tp1 else tag
                exit_px, t_exit = cur_stop, j
                qty_left = 0.0
                break
            if not hit_tp1 and l <= tp1:
                if scale_out_at_tp1 and scale_frac > 0:
                    q1 = qty * scale_frac
                    add_pnl(tp1, q1)
                    qty_left = qty - q1
                    hit_tp1 = True
                    cur_stop = entry
                    be_armed = True
                    if qty_left > 0 and l <= tp2:
                        add_pnl(tp2, qty_left)
                        outcome, exit_px, t_exit = "TP1_TP2", tp2, j
                        qty_left = 0.0
                        break
                else:
                    add_pnl(tp1, qty_left)
                    outcome, exit_px, t_exit = "TP", tp1, j
                    qty_left = 0.0
                    break
            elif hit_tp1 and l <= tp2:
                add_pnl(tp2, qty_left)
                outcome, exit_px, t_exit = "TP1_TP2", tp2, j
                qty_left = 0.0
                break
            if breakeven_at_r > 0 and not be_armed and l <= entry - risk0 * breakeven_at_r:
                cur_stop = entry
                be_armed = True
        exit_px, t_exit = c, j

    if qty_left > 1e-12:
        add_pnl(exit_px, qty_left)
        if hit_tp1:
            outcome = "TP1_OPEN"
        qty_left = 0.0

    return Fill(
        symbol="",
        side=side,
        pattern="",
        t_entry=int(bars[i]["t"]),
        t_exit=int(bars[t_exit]["t"]),
        entry=entry,
        stop=stop0,
        take=tp1,
        exit=exit_px,
        outcome=outcome,
        pnl_usd=pnl,
        pnl_r=pnl / (risk0 * qty) if risk0 * qty else 0,
        bars_held=t_exit - i,
    )


def avg_volume(bars: List[dict], i: int, look: int = 20) -> float:
    a = max(0, i - look)
    chunk = bars[a:i]
    if not chunk:
        return 0.0
    return sum(float(b.get("v") or 0) for b in chunk) / len(chunk)


def resolve_quality_entry(
    bars: List[dict],
    sig: dict,
    *,
    retest_bars: int = 10,
    max_chase_frac: float = 0.12,
    vol_mult: float = 1.10,
    prefer_retest: bool = True,
    retest_only: bool = True,
) -> Optional[Tuple[int, float, str]]:
    """
    Quality entry after neckline break:
      1) Breakout bar volume + directional close
      2) Prefer / require neckline retest (retest_only blocks chase breakout)
      3) If not retest_only: immediate breakout only if extension tiny
    """
    i = int(sig["break_i"])
    neck = float(sig["neck"])
    height = float(sig["height"])
    side = sig["side"]
    br = bars[i]
    vol_avg = avg_volume(bars, i)
    if vol_avg > 0 and float(br.get("v") or 0) < vol_mult * vol_avg:
        return None

    close = float(br["c"])

    def try_retest_long() -> Optional[Tuple[int, float, str]]:
        for j in range(i + 1, min(len(bars) - 1, i + 1 + retest_bars)):
            b = bars[j]
            if float(b["c"]) < neck - 0.35 * height:
                return None
            touched = float(b["l"]) <= neck * 1.003 and float(b["h"]) >= neck * 0.997
            if not touched:
                continue
            if float(b["c"]) > neck:
                rng = max(1e-12, float(b["h"]) - float(b["l"]))
                if (float(b["c"]) - float(b["l"])) / rng < 0.5:
                    continue
                entry = max(neck * 1.0005, min(float(b["c"]), neck + 0.12 * height))
                return j, entry, "retest"
        return None

    def try_retest_short() -> Optional[Tuple[int, float, str]]:
        for j in range(i + 1, min(len(bars) - 1, i + 1 + retest_bars)):
            b = bars[j]
            if float(b["c"]) > neck + 0.35 * height:
                return None
            touched = float(b["h"]) >= neck * 0.997 and float(b["l"]) <= neck * 1.003
            if not touched:
                continue
            if float(b["c"]) < neck:
                rng = max(1e-12, float(b["h"]) - float(b["l"]))
                if (float(b["h"]) - float(b["c"])) / rng < 0.5:
                    continue
                entry = min(neck * 0.9995, max(float(b["c"]), neck - 0.12 * height))
                return j, entry, "retest"
        return None

    if side == "long":
        extension = close - neck
        rng = max(1e-12, float(br["h"]) - float(br["l"]))
        if (close - float(br["l"])) / rng < 0.55:
            return None
        # Always require retest when retest_only (fixes breakout chase)
        if retest_only or (prefer_retest and extension > max_chase_frac * height):
            return try_retest_long()
        if extension <= max_chase_frac * height:
            return i, close, "breakout"
        return try_retest_long()

    extension = neck - close
    rng = max(1e-12, float(br["h"]) - float(br["l"]))
    if (float(br["h"]) - close) / rng < 0.55:
        return None
    if retest_only or (prefer_retest and extension > max_chase_frac * height):
        return try_retest_short()
    if extension <= max_chase_frac * height:
        return i, close, "breakout"
    return try_retest_short()


def run_symbol(
    symbol: str,
    bars_4h: List[dict],
    *,
    start_ms: int,
    end_ms: int,
    notional: float,
    tol: float,
    max_hold: int,
    sl_buffer: float,
    quality_entry: bool = True,
    tp_mult: float = 2.0,
    rr_fallback: float = 2.5,
    require_rsi_div: bool = False,
    rsi_period: int = 14,
    breakeven_at_r: float = 1.2,
    scale_out_at_tp1: bool = False,
    tp2_mult: float = 2.0,
    scale_frac: float = 0.5,
    tp2_height_mult: float = 3.5,
    retest_only: bool = True,
    min_rr: float = 1.2,
    bars_5m: Optional[List[dict]] = None,
    coin_gate: bool = True,
    min_quote_vol_24h: float = 5_000_000.0,
    min_age_days: float = 30.0,
    require_quality_coin: bool = True,
) -> List[Fill]:
    if len(bars_4h) < 40:
        return []
    highs, lows = find_swings(bars_4h)
    closes = [float(b["c"]) for b in bars_4h]
    rsi = compute_rsi(closes, period=rsi_period) if require_rsi_div else None
    fills: List[Fill] = []
    cool_until = -1
    used_patterns: set = set()
    for i in range(15, len(bars_4h) - 2):
        t = int(bars_4h[i]["t"])
        if t < start_ms or t > end_ms:
            continue
        if i < cool_until:
            continue
        sig = detect_double_bottom(
            bars_4h,
            i,
            lows,
            tol=tol,
            rsi=rsi,
            require_rsi_div=require_rsi_div,
        ) or detect_double_top(
            bars_4h,
            i,
            highs,
            tol=tol,
            rsi=rsi,
            require_rsi_div=require_rsi_div,
        )
        if not sig:
            continue
        key = (sig["pattern"], sig["i1"], sig["i2"])
        if key in used_patterns:
            continue

        entry_i = i
        entry = float(bars_4h[i]["c"])
        entry_mode = "breakout"
        if quality_entry:
            resolved = resolve_quality_entry(
                bars_4h, sig, retest_only=retest_only
            )
            if not resolved:
                continue
            entry_i, entry, entry_mode = resolved
            # entry must still fall inside the test window
            if int(bars_4h[entry_i]["t"]) > end_ms:
                continue

        # Pre-entry coin gate: liquidity + real/quality coin (causal, per trade)
        if coin_gate and bars_5m is not None:
            entry_ms = int(bars_4h[entry_i]["t"])
            gate = evaluate_coin_at_entry(
                symbol,
                bars_5m,
                entry_ms,
                min_quote_vol_24h=min_quote_vol_24h,
                min_age_days=min_age_days,
                require_quality_coin=require_quality_coin,
            )
            if not gate.ok:
                continue

        neck = float(sig["neck"])
        height = float(sig["height"])
        take2: Optional[float] = None
        if sig["side"] == "long":
            stop = float(sig["trough"]) * (1 - sl_buffer)
            # Prefer stop just under retest low if tighter and still under neck
            if quality_entry and entry_mode == "retest":
                retest_low = float(bars_4h[entry_i]["l"])
                stop = min(stop, retest_low * (1 - sl_buffer))
            take = neck + height * tp_mult
            if scale_out_at_tp1:
                take2 = neck + height * tp2_height_mult
            if take <= entry:
                take = entry + rr_fallback * (entry - stop)
                if take2 is not None and take2 <= take:
                    take2 = entry + (tp2_height_mult / max(tp_mult, 1e-9)) * (take - entry)
            if take <= entry or stop >= entry:
                continue
        else:
            stop = float(sig["peak"]) * (1 + sl_buffer)
            if quality_entry and entry_mode == "retest":
                retest_high = float(bars_4h[entry_i]["h"])
                stop = max(stop, retest_high * (1 + sl_buffer))
            take = neck - height * tp_mult
            if scale_out_at_tp1:
                take2 = neck - height * tp2_height_mult
            if take >= entry:
                take = entry - rr_fallback * (stop - entry)
                if take2 is not None and take2 >= take:
                    take2 = entry - (tp2_height_mult / max(tp_mult, 1e-9)) * (entry - take)
            if take >= entry or stop <= entry:
                continue

        risk = abs(entry - stop)
        reward = abs(take - entry)
        # Cap absurdly wide stops
        if risk / entry > 0.05:
            if sig["side"] == "long":
                stop = entry * (1 - 0.035)
                take = max(take, entry + rr_fallback * (entry - stop))
            else:
                stop = entry * (1 + 0.035)
                take = min(take, entry - rr_fallback * (stop - entry))
            risk = abs(entry - stop)
            reward = abs(take - entry)
        need_rr = min_rr if quality_entry else min(1.0, min_rr)
        if risk <= 0 or reward / risk < need_rr:
            continue

        # Reject entries still too far from neck after quality filters (late chase)
        if quality_entry:
            dist = abs(entry - neck) / max(height, 1e-12)
            if dist > 0.45:
                continue

        fill = simulate(
            bars_4h,
            entry_i,
            sig["side"],
            entry,
            stop,
            take,
            notional,
            max_hold,
            breakeven_at_r=breakeven_at_r,
            scale_out_at_tp1=scale_out_at_tp1,
            tp2_mult=tp2_mult,
            scale_frac=scale_frac,
            take2=take2,
        )
        if not fill:
            continue
        fill.symbol = symbol
        tag = f"{sig['pattern']}:{entry_mode}"
        if sig.get("rsiDiv"):
            tag += ":rsi_div"
        fill.pattern = tag
        fills.append(fill)
        used_patterns.add(key)
        cool_until = entry_i + fill.bars_held + 2
    return fills


def summarize(fills: List[Fill], capital: float) -> Dict[str, Any]:
    n = len(fills)
    wins = sum(1 for f in fills if f.pnl_usd > 0)
    losses = sum(1 for f in fills if f.pnl_usd < 0)
    gp = sum(f.pnl_usd for f in fills if f.pnl_usd > 0)
    gl = abs(sum(f.pnl_usd for f in fills if f.pnl_usd < 0))
    pnl = sum(f.pnl_usd for f in fills)
    pf = gp / gl if gl > 1e-9 else (999.0 if gp > 0 else 0.0)
    return {
        "trades": n,
        "wins": wins,
        "losses": losses,
        "winRate": (wins / n * 100) if n else 0.0,
        "profitFactor": round(pf, 3),
        "pnlUsd": round(pnl, 4),
        "endEquity": round(capital + pnl, 4),
        "avgR": round(sum(f.pnl_r for f in fills) / n, 3) if n else 0.0,
        "avgHoldBars": round(sum(f.bars_held for f in fills) / n, 2) if n else 0.0,
        "tp": sum(1 for f in fills if f.outcome in ("TP", "TP1_TP2")),
        "tp1Only": sum(1 for f in fills if f.outcome.startswith("TP1_") and f.outcome != "TP1_TP2"),
        "tp1Tp2": sum(1 for f in fills if f.outcome == "TP1_TP2"),
        "sl": sum(1 for f in fills if f.outcome in ("SL", "TP1_SL")),
        "be": sum(1 for f in fills if f.outcome in ("BE", "TP1_BE")),
        "timeExits": 0,
        "openAtEnd": sum(1 for f in fills if f.outcome in ("OPEN", "TP1_OPEN")),
        "longs": sum(1 for f in fills if f.side == "long"),
        "shorts": sum(1 for f in fills if f.side == "short"),
        "doubleBottom": sum(1 for f in fills if f.pattern.startswith("double_bottom")),
        "doubleTop": sum(1 for f in fills if f.pattern.startswith("double_top")),
        "retestEntries": sum(1 for f in fills if ":retest" in f.pattern),
        "breakoutEntries": sum(1 for f in fills if ":breakout" in f.pattern),
        "rsiDivEntries": sum(1 for f in fills if ":rsi_div" in f.pattern),
    }


def main() -> int:
    ap = argparse.ArgumentParser()
    ap.add_argument("--days", type=int, default=365)
    ap.add_argument("--capital", type=float, default=3000.0)
    ap.add_argument("--risk-frac", type=float, default=0.10)
    ap.add_argument("--tol", type=float, default=0.018, help="Max relative diff between the two swings")
    ap.add_argument(
        "--max-hold",
        type=int,
        default=0,
        help="Max 4h bars to hold (0 = no TIME stop, stay open until TP/SL)",
    )
    ap.add_argument("--sl-buffer", type=float, default=0.003, help="Extra stop buffer beyond trough/peak")
    ap.add_argument(
        "--legacy-entry",
        action="store_true",
        help="Use old chase-breakout entry (no retest/volume filters)",
    )
    ap.add_argument(
        "--tp-mult",
        type=float,
        default=2.5,
        help="Take-profit = tp-mult × pattern height from neckline (default 2.5)",
    )
    ap.add_argument(
        "--rr-fallback",
        type=float,
        default=2.5,
        help="Min R multiple if measured TP already passed",
    )
    ap.add_argument(
        "--retest-only",
        dest="retest_only",
        action="store_true",
        default=True,
        help="Require neckline retest (block breakout chase). Default ON",
    )
    ap.add_argument(
        "--allow-breakout",
        dest="retest_only",
        action="store_false",
        help="Allow immediate breakout entries (chase)",
    )
    ap.add_argument(
        "--blacklist",
        type=str,
        default=str(BLACKLIST_PATH),
        help="JSON of blocked symbols (default empty; avoid same-window PnL bias)",
    )
    ap.add_argument(
        "--use-blacklist",
        dest="use_blacklist",
        action="store_true",
        default=False,
        help="Apply blacklist file (OFF by default to avoid in-sample bias)",
    )
    ap.add_argument(
        "--no-blacklist",
        dest="use_blacklist",
        action="store_false",
        help="Do not exclude blacklisted symbols (default)",
    )
    ap.add_argument(
        "--liq-percentile",
        type=float,
        default=0.0,
        help="Optional universe pre-drop by avg quote-vol percentile (0=off; prefer per-trade gate)",
    )
    ap.add_argument(
        "--min-rr",
        type=float,
        default=1.2,
        help="Min reward/risk at entry after quality filters",
    )
    ap.add_argument(
        "--coin-gate",
        dest="coin_gate",
        action="store_true",
        default=True,
        help="Per-trade pre-entry liquidity + quality/real-coin check (default ON)",
    )
    ap.add_argument(
        "--no-coin-gate",
        dest="coin_gate",
        action="store_false",
        help="Disable per-trade coin quality gate",
    )
    ap.add_argument(
        "--min-quote-vol-24h",
        type=float,
        default=5_000_000.0,
        help="Min trailing 24h quote volume in USDT before entry",
    )
    ap.add_argument(
        "--min-age-days",
        type=float,
        default=30.0,
        help="Min listing history days in cache before entry",
    )
    ap.add_argument(
        "--require-quality-coin",
        dest="require_quality_coin",
        action="store_true",
        default=True,
        help="Require curated quality/real base asset (majors/L1/L2/blue chips)",
    )
    ap.add_argument(
        "--any-coin",
        dest="require_quality_coin",
        action="store_false",
        help="Allow any non-junk symbol if liquidity/age pass",
    )
    ap.add_argument(
        "--all-cache",
        action="store_true",
        help="Use every symbol present in artifacts/backtests/candles/5m",
    )
    ap.add_argument(
        "--rsi-div",
        dest="rsi_div",
        action="store_true",
        default=False,
        help="Require RSI divergence at the two swings (default OFF)",
    )
    ap.add_argument(
        "--no-rsi-div",
        dest="rsi_div",
        action="store_false",
        help="Disable RSI divergence filter (default)",
    )
    ap.add_argument("--rsi-period", type=int, default=14, help="RSI period (Wilder)")
    ap.add_argument(
        "--be-at-r",
        type=float,
        default=1.5,
        help="Move stop to entry after +R profit (0 = disable). Default 1.5R",
    )
    ap.add_argument(
        "--scale-out",
        dest="scale_out",
        action="store_true",
        default=True,
        help="Close scale-frac at TP1 (tp-mult), runner to TP2 (tp2-height-mult). Default ON",
    )
    ap.add_argument(
        "--no-scale-out",
        dest="scale_out",
        action="store_false",
        help="Disable partial TP / runner",
    )
    ap.add_argument(
        "--tp2-mult",
        type=float,
        default=1.4,
        help="Fallback: TP2 distance from entry = tp2-mult × (TP1-entry) if height TP2 unused",
    )
    ap.add_argument(
        "--tp2-height-mult",
        type=float,
        default=3.5,
        help="Runner TP = neck ± tp2-height-mult × pattern height (default 3.5)",
    )
    ap.add_argument(
        "--scale-frac",
        type=float,
        default=0.5,
        help="Fraction closed at TP1 when --scale-out (default 0.5)",
    )
    ap.add_argument("--quiet", action="store_true", help="Only print aggregate + top/worst")
    args = ap.parse_args()
    if args.tp_mult <= 0:
        raise SystemExit("--tp-mult must be > 0")
    if args.max_hold != 0:
        print(f"[config] forcing max-hold 0 (no TIME stop)", flush=True)
        args.max_hold = 0
    quality_entry = not args.legacy_entry

    symbols = load_universe(all_cache=args.all_cache)
    blacklist: set = set()
    if args.use_blacklist:
        blacklist = load_blacklist(Path(args.blacklist))
        if blacklist:
            before = len(symbols)
            symbols = [s for s in symbols if s not in blacklist]
            print(
                f"[filter] blacklist removed {before - len(symbols)} symbols "
                f"({len(blacklist)} listed) — ensure list is from a PRIOR window only"
            )
        else:
            print("[filter] blacklist enabled but empty")
    else:
        print("[filter] blacklist OFF (no same-window PnL exclusions)")

    notional = max(10.0, args.capital * args.risk_frac)

    # Determine end from BTC cache
    btc = load_5m("BTCUSDT")
    if not btc:
        raise SystemExit("BTCUSDT cache missing")
    end_ms = int(btc[-1]["t"])
    start_ms = end_ms - args.days * 24 * 3600 * 1000
    # need lookback before window for pattern formation
    warmup_ms = start_ms - 45 * 24 * 3600 * 1000

    # Liquidity floor: drop weakest quote-volume names
    liq_cut = 0.0
    if args.liq_percentile and args.liq_percentile > 0:
        vols: List[Tuple[str, float]] = []
        for sym in symbols:
            bars5 = load_5m(sym)
            if not bars5:
                continue
            vols.append((sym, avg_quote_volume(bars5)))
        if vols:
            ranked = sorted(v for _, v in vols)
            idx = int(len(ranked) * (args.liq_percentile / 100.0))
            idx = min(max(idx, 0), len(ranked) - 1)
            liq_cut = ranked[idx]
            keep = {s for s, v in vols if v >= liq_cut}
            before = len(symbols)
            symbols = [s for s in symbols if s in keep]
            print(
                f"[filter] liquidity p{args.liq_percentile:g} cut=${liq_cut:.2f}/5m-bar · "
                f"removed {before - len(symbols)} thin symbols"
            )

    print(
        f"=== Double Top/Bottom 4h SWING · {len(symbols)} coins · "
        f"{args.days}d · notional ${notional:.0f} · "
        f"entry={'QUALITY' if quality_entry else 'LEGACY'} · "
        f"retestOnly={'ON' if args.retest_only else 'OFF'} · "
        f"TP×{args.tp_mult:g} · "
        f"coinGate={'ON' if args.coin_gate else 'OFF'}"
        f"(vol24h≥${args.min_quote_vol_24h/1e6:.0f}M,age≥{args.min_age_days:g}d,"
        f"quality={'Y' if args.require_quality_coin else 'N'}) · "
        f"rsiDiv={'ON' if args.rsi_div else 'OFF'}(p={args.rsi_period}) · "
        f"BE@{args.be_at_r:g}R · "
        f"scaleOut={'ON' if args.scale_out else 'OFF'}"
        f"{f'(½@{args.tp_mult:g}x → runner@{args.tp2_height_mult:g}x)' if args.scale_out else ''} ==="
    )
    print(
        f"window UTC {datetime.fromtimestamp(start_ms/1000, tz=timezone.utc).date()} → "
        f"{datetime.fromtimestamp(end_ms/1000, tz=timezone.utc).date()}"
    )

    all_fills: List[Fill] = []
    per_sym: List[Dict[str, Any]] = []
    skipped = 0

    for sym in symbols:
        bars5 = load_5m(sym)
        if not bars5:
            skipped += 1
            continue
        bars5 = [b for b in bars5 if int(b["t"]) >= warmup_ms]
        bars4 = agg_4h(bars5)
        fills = run_symbol(
            sym,
            bars4,
            start_ms=start_ms,
            end_ms=end_ms,
            notional=notional,
            tol=args.tol,
            max_hold=args.max_hold,
            sl_buffer=args.sl_buffer,
            quality_entry=quality_entry,
            tp_mult=args.tp_mult,
            rr_fallback=args.rr_fallback,
            require_rsi_div=args.rsi_div,
            rsi_period=args.rsi_period,
            breakeven_at_r=args.be_at_r,
            scale_out_at_tp1=args.scale_out,
            tp2_mult=args.tp2_mult,
            scale_frac=args.scale_frac,
            tp2_height_mult=args.tp2_height_mult,
            retest_only=args.retest_only,
            min_rr=args.min_rr,
            bars_5m=bars5,
            coin_gate=args.coin_gate,
            min_quote_vol_24h=args.min_quote_vol_24h,
            min_age_days=args.min_age_days,
            require_quality_coin=args.require_quality_coin,
        )
        all_fills.extend(fills)
        s = summarize(fills, args.capital)
        s["symbol"] = sym
        per_sym.append(s)
        if fills and not args.quiet:
            print(
                f"{sym:<16} n={s['trades']:>3} WR={s['winRate']:5.1f}% "
                f"PF={s['profitFactor']:5.2f} PnL={s['pnlUsd']:+7.2f} "
                f"hold={s['avgHoldBars']:.1f}×4h",
                flush=True,
            )
        if len(per_sym) % 50 == 0:
            print(f"… scanned {len(per_sym)}/{len(symbols)}", flush=True)

    agg = summarize(all_fills, args.capital)
    OUT_DIR.mkdir(parents=True, exist_ok=True)
    # Max DD on chronological ticket equity
    fills_chrono = sorted(all_fills, key=lambda f: (f.t_exit, f.t_entry, f.symbol))
    eq = float(args.capital)
    peak = eq
    max_dd = 0.0
    max_dd_pct = 0.0
    dd_peak = eq
    dd_trough = eq
    for f in fills_chrono:
        eq += float(f.pnl_usd)
        if eq > peak:
            peak = eq
        dd = peak - eq
        if dd > max_dd:
            max_dd = dd
            dd_peak = peak
            dd_trough = eq
            max_dd_pct = (dd / peak * 100.0) if peak else 0.0
    agg["maxDrawdownUsd"] = round(max_dd, 4)
    agg["maxDrawdownPct"] = round(max_dd_pct, 2)
    agg["ddPeakEquity"] = round(dd_peak, 4)
    agg["ddTroughEquity"] = round(dd_trough, 4)

    out = {
        "strategy": "double_top_bottom_4h_swing",
        "entryMode": "quality" if quality_entry else "legacy",
        "retestOnly": bool(args.retest_only),
        "coinGate": bool(args.coin_gate),
        "minQuoteVol24h": float(args.min_quote_vol_24h),
        "minAgeDays": float(args.min_age_days),
        "requireQualityCoin": bool(args.require_quality_coin),
        "rsiDivergence": bool(args.rsi_div),
        "rsiPeriod": int(args.rsi_period),
        "breakevenAtR": float(args.be_at_r),
        "scaleOutAtTp1": bool(args.scale_out),
        "tp2Mult": float(args.tp2_mult),
        "tp2HeightMult": float(args.tp2_height_mult),
        "scaleFrac": float(args.scale_frac),
        "blacklistSize": len(blacklist),
        "liqPercentile": float(args.liq_percentile),
        "liqCutQuoteVol": round(liq_cut, 4),
        "minRr": float(args.min_rr),
        "days": args.days,
        "capital": args.capital,
        "riskFrac": args.risk_frac,
        "notional": notional,
        "tol": args.tol,
        "tpMult": args.tp_mult,
        "rrFallback": args.rr_fallback,
        "maxHoldBars4h": args.max_hold,
        "windowStartUtc": datetime.fromtimestamp(start_ms / 1000, tz=timezone.utc).isoformat(),
        "windowEndUtc": datetime.fromtimestamp(end_ms / 1000, tz=timezone.utc).isoformat(),
        "symbols": len(symbols),
        "skipped": skipped,
        "aggregate": agg,
        "perSymbol": sorted(per_sym, key=lambda x: x["pnlUsd"], reverse=True),
        "configLocked": "artifacts/backtests/double_tb_4h/config_locked_x2.json",
        "fillsCount": len(all_fills),
    }
    tag = "quality" if quality_entry else "legacy"
    if args.retest_only:
        tag += "_retest"
    if args.rsi_div:
        tag += "_rsidiv"
    if args.be_at_r and args.be_at_r > 0:
        tag += f"_be{str(args.be_at_r).replace('.', '')}"
    if args.scale_out:
        tag += (
            f"_scale{str(args.scale_frac).replace('.', '')}"
            f"_h{str(args.tp2_height_mult).replace('.', '')}"
        )
    tag += f"_tp{str(args.tp_mult).replace('.', '')}"
    scope = "allcache" if args.all_cache else "universe75"
    path = OUT_DIR / f"bt_{args.days}d_{scope}_{tag}.json"
    fills_path = OUT_DIR / f"bt_{args.days}d_{scope}_{tag}_fills.jsonl"
    with fills_path.open("w") as fh:
        for f in all_fills:
            fh.write(json.dumps(asdict(f), ensure_ascii=False) + "\n")
    out["fillsPath"] = str(fills_path)
    # embed fills only for smaller runs
    if len(all_fills) <= 3000:
        out["fills"] = [asdict(f) for f in all_fills]
    path.write_text(json.dumps(out, indent=2))

    print("\n===== AGGREGATE =====")
    print(
        f"trades={agg['trades']}  W={agg['wins']} L={agg['losses']}  "
        f"WR={agg['winRate']:.1f}%  PF={agg['profitFactor']:.2f}  "
        f"PnL={agg['pnlUsd']:+.2f}  end=${agg['endEquity']:.2f}"
    )
    print(
        f"TP={agg['tp']} TP1only={agg.get('tp1Only', 0)} TP1+TP2={agg.get('tp1Tp2', 0)} "
        f"SL={agg['sl']} BE={agg.get('be', 0)} OPEN={agg.get('openAtEnd', 0)}  "
        f"DB={agg['doubleBottom']} DT={agg['doubleTop']}  "
        f"retest={agg.get('retestEntries', 0)} breakout={agg.get('breakoutEntries', 0)}  "
        f"rsiDiv={agg.get('rsiDivEntries', 0)}  "
        f"long={agg['longs']} short={agg['shorts']}  "
        f"avgHold={agg['avgHoldBars']:.1f} bars4h (~{agg['avgHoldBars']*4:.0f}h)"
    )
    print(
        f"maxDD=${agg.get('maxDrawdownUsd', 0):.2f} "
        f"({agg.get('maxDrawdownPct', 0):.2f}% peak "
        f"${agg.get('ddPeakEquity', 0):.2f} → ${agg.get('ddTroughEquity', 0):.2f})"
    )
    alias = OUT_DIR / f"bt_{args.days}d.json"
    alias.write_text(json.dumps(out, indent=2))
    ranked = sorted([s for s in per_sym if s["trades"] > 0], key=lambda x: x["pnlUsd"], reverse=True)
    print("\nTop 10:")
    for s in ranked[:10]:
        print(
            f"  {s['symbol']:<16} n={s['trades']:>4} WR={s['winRate']:5.1f}% "
            f"PF={s['profitFactor']:5.2f} PnL={s['pnlUsd']:+8.2f}"
        )
    print("Worst 10:")
    for s in ranked[-10:]:
        print(
            f"  {s['symbol']:<16} n={s['trades']:>4} WR={s['winRate']:5.1f}% "
            f"PF={s['profitFactor']:5.2f} PnL={s['pnlUsd']:+8.2f}"
        )
    print(f"Saved {path}")
    print(f"Fills {fills_path}")
    print(f"Alias {alias}")
    return 0


if __name__ == "__main__":
    raise SystemExit(main())

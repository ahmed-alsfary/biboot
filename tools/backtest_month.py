#!/usr/bin/env python3
"""
Month backtest for Futures Radar pump/dump rules.
Capital $1000, leverage 3x, risk 0.5%/trade.
Uses Binance USDT-M public endpoints (no keys).
"""

from __future__ import annotations

import argparse
import asyncio
import bisect
import gzip
import json
import math
from dataclasses import dataclass, asdict
from datetime import datetime, timezone, timedelta
from pathlib import Path
from typing import Any

import aiohttp

BASE = "https://fapi.binance.com"
DATA = "https://fapi.binance.com"

# Account / risk (from strategy spec)
START_EQUITY = 1000.0
LEVERAGE = 3.0
RISK_PCT = 0.005  # 0.5%
MAX_OPEN = 3
DAILY_LOSS_LIMIT_PCT = 0.02
FEE_RATE = 0.0004  # taker approx
SLIPPAGE = 0.0002
STOP_PCT = 0.015  # 1.5% stop distance fallback
TIME_STOP_MINUTES = 15
COOLDOWN_MINUTES = 15
MIN_SCORE = 65
INTERVAL_MS = {"1m": 60_000, "5m": 5 * 60_000, "15m": 15 * 60_000}

EXCLUDE = {"BTCUSDT", "ETHUSDT", "BNBUSDT", "SOLUSDT", "XRPUSDT", "DOGEUSDT"}


@dataclass
class Trade:
    symbol: str
    side: str
    entry_time: str
    exit_time: str
    entry: float
    exit: float
    qty: float
    notional: float
    margin: float
    pnl: float
    pnl_r: float
    reason: str
    score: int


def sma(vals: list[float], period: int) -> float:
    if not vals or period <= 0:
        return 0.0
    window = vals[-period:]
    return sum(window) / len(window)


async def get_json(
    session: aiohttp.ClientSession,
    url: str,
    params: dict | None = None,
    retries: int = 8,
    allow_empty_statuses: set[int] | None = None,
) -> Any:
    allow_empty = allow_empty_statuses or set()
    for i in range(retries):
        try:
            async with session.get(url, params=params, timeout=aiohttp.ClientTimeout(total=45)) as resp:
                if resp.status in (418, 429):
                    await asyncio.sleep(8.0 * (i + 1) + (15 if resp.status == 418 else 0))
                    continue
                if resp.status in allow_empty:
                    return []
                resp.raise_for_status()
                return await resp.json()
        except Exception:
            if i == retries - 1:
                return None
            await asyncio.sleep(1.5 * (i + 1))
    return None


async def fetch_symbols(session: aiohttp.ClientSession, limit: int) -> list[str]:
    info = await get_json(session, f"{BASE}/fapi/v1/exchangeInfo")
    tickers = await get_json(session, f"{BASE}/fapi/v1/ticker/24hr")
    vol = {t["symbol"]: float(t["quoteVolume"]) for t in tickers}
    symbols = [
        s["symbol"]
        for s in info["symbols"]
        if s.get("contractType") == "PERPETUAL"
        and s.get("quoteAsset") == "USDT"
        and s.get("status") == "TRADING"
        and s["symbol"] not in EXCLUDE
    ]
    symbols.sort(key=lambda s: vol.get(s, 0.0), reverse=True)
    # Prefer mid/small: skip ultra-mega by taking after rank band if available
    mid = [s for s in symbols if 1_000_000 <= vol.get(s, 0) <= 800_000_000]
    chosen = mid[:limit] if mid else symbols[:limit]
    if "BTCUSDT" not in chosen:
        pass  # BTC fetched separately for filter
    return chosen


async def fetch_klines(
    session: aiohttp.ClientSession,
    symbol: str,
    interval: str,
    start_ms: int,
    end_ms: int,
) -> list[dict]:
    out: list[dict] = []
    cursor = start_ms
    while cursor < end_ms:
        raw = await get_json(
            session,
            f"{BASE}/fapi/v1/klines",
            {
                "symbol": symbol,
                "interval": interval,
                "startTime": cursor,
                "endTime": end_ms,
                "limit": 1500,
            },
        )
        if not raw:
            break
        for row in raw:
            out.append(
                {
                    "open_time": int(row[0]),
                    "open": float(row[1]),
                    "high": float(row[2]),
                    "low": float(row[3]),
                    "close": float(row[4]),
                    "volume": float(row[5]),
                    "close_time": int(row[6]),
                    "quote": float(row[7]),
                    "trades": int(row[8]),
                    "tb_quote": float(row[10]),
                }
            )
        last = int(raw[-1][0])
        step = {"1m": 60_000, "5m": 5 * 60_000, "15m": 15 * 60_000}.get(interval, 60_000)
        nxt = last + step
        if nxt <= cursor:
            break
        cursor = nxt
        if len(raw) < 1500:
            break
        await asyncio.sleep(0.15)
    # unique by open_time
    by_t = {c["open_time"]: c for c in out}
    return [by_t[k] for k in sorted(by_t)]


async def fetch_oi_hist(session: aiohttp.ClientSession, symbol: str, start_ms: int, end_ms: int) -> dict[int, float]:
    """15m OI history for ~30 days (fewer pages than 5m, same retention)."""
    mapping: dict[int, float] = {}
    period_ms = 15 * 60_000
    min_start = end_ms - 29 * 24 * 60 * 60 * 1000
    cursor = max(start_ms, min_start)
    while cursor < end_ms:
        chunk_end = min(cursor + period_ms * 480, end_ms)
        raw = await get_json(
            session,
            f"{DATA}/futures/data/openInterestHist",
            {
                "symbol": symbol,
                "period": "15m",
                "startTime": cursor,
                "endTime": chunk_end,
                "limit": 500,
            },
            allow_empty_statuses={400, 404},
        )
        if not raw:
            nxt = chunk_end + period_ms
            if nxt <= cursor:
                break
            cursor = nxt
            await asyncio.sleep(0.15)
            continue
        for row in raw:
            ts = int(row["timestamp"])
            mapping[ts] = float(row["sumOpenInterest"])
        last = int(raw[-1]["timestamp"])
        nxt = last + period_ms
        if nxt <= cursor:
            break
        cursor = nxt
        if len(raw) < 500 and chunk_end >= end_ms:
            break
        await asyncio.sleep(0.12)
    return mapping


def oi_change_pct(
    oi_map: dict[int, float],
    ts: int,
    lookback_ms: int = 15 * 60_000,
    keys: list[int] | None = None,
) -> float:
    if not oi_map:
        return 0.0
    keys = keys if keys is not None else sorted(oi_map)
    i = bisect.bisect_right(keys, ts) - 1
    j = bisect.bisect_right(keys, ts - lookback_ms) - 1
    if i < 0 or j < 0:
        return 0.0
    cur = oi_map[keys[i]]
    old = oi_map[keys[j]]
    if old <= 0:
        return 0.0
    return (cur - old) / old * 100.0


def score_long(vr1: float, vr5: float, tbr: float, oi: float, px: float, tcr: float, funding: float, btc: float) -> int:
    # Approximate scoring from C# engine thresholds
    vol = 0
    if vr1 >= 3 and vr5 >= 2:
        vol = int(round(25 * min(1.0, (vr1 / 8 + vr5 / 5) / 2)))
    taker = 0
    if tbr >= 60:
        taker = int(round(20 * min(1.0, max(0.0, (tbr - 50) / 40))))
    oi_s = 0
    if oi >= 1:
        oi_s = int(round(20 * min(1.0, max(0.4, oi / 4))))
    price = 0
    if 0.1 <= px <= 2.0:
        price = int(round(15 * (0.55 + (1 - abs(px) / 2) * 0.25)))
    mkt = 0
    if btc > -1.5 and abs(funding) < 0.001 and tcr >= 2:
        mkt = 10
    elif btc > -1.5 and tcr >= 2:
        mkt = 7
    liq = 8
    return vol + taker + oi_s + price + mkt + liq


def score_short(vr1: float, vr5: float, tbr: float, oi: float, px: float, tcr: float, funding: float, btc: float) -> int:
    vol = 0
    if vr1 >= 3 and vr5 >= 2:
        vol = int(round(25 * min(1.0, (vr1 / 8 + vr5 / 5) / 2)))
    taker = 0
    if tbr <= 40:
        taker = int(round(20 * min(1.0, max(0.0, (50 - tbr) / 40))))
    if oi >= 1:
        oi_s = int(round(20 * min(1.0, max(0.5, oi / 4))))
    elif oi < 0:
        oi_s = int(round(20 * 0.35))
    else:
        oi_s = int(round(20 * 0.45))
    price = 0
    if -2.0 <= px <= -0.1:
        price = int(round(15 * (0.55 + (1 - abs(px) / 2) * 0.25)))
    mkt = 0
    if btc < 1.5 and tcr >= 2:
        mkt = 10 if funding >= 0.0005 else 7
    liq = 8
    return vol + taker + oi_s + price + mkt + liq


def detect_signal(c: dict, hist: list[dict], oi_pct: float, btc_pct: float, funding: float = 0.0) -> dict | None:
    if len(hist) < 25:
        return None
    quotes = [x["quote"] for x in hist]
    trades = [float(x["trades"]) for x in hist]
    last = hist[-1]
    prev_quotes = quotes[:-1]
    vr1 = last["quote"] / sma(prev_quotes, 20) if sma(prev_quotes, 20) > 0 else 0
    # 5-bar window vs average 5-bar
    if len(quotes) < 10:
        return None
    window = sum(quotes[-5:])
    rolling = []
    base = quotes[:-5]
    for i in range(0, max(0, len(base) - 4)):
        rolling.append(sum(base[i : i + 5]))
    vr5 = window / sma(rolling, min(20, len(rolling))) if rolling and sma(rolling, min(20, len(rolling))) > 0 else 0
    tbr = (last["tb_quote"] / last["quote"] * 100) if last["quote"] > 0 else 50
    px = (last["close"] - last["open"]) / last["open"] * 100 if last["open"] > 0 else 0
    tcr = last["trades"] / sma(trades[:-1], 20) if sma(trades[:-1], 20) > 0 else 0

    long_ok = (
        vr1 >= 3
        and vr5 >= 2
        and tbr >= 60
        and 0.1 <= px <= 2.0
        and oi_pct >= 1.0
        and tcr >= 2
        and abs(funding) < 0.001
        and btc_pct > -1.5
    )
    short_ok = (
        vr1 >= 3
        and vr5 >= 2
        and tbr <= 40
        and -2.0 <= px <= -0.1
        and tcr >= 2
        and btc_pct < 1.5
    )

    if long_ok:
        sc = score_long(vr1, vr5, tbr, oi_pct, px, tcr, funding, btc_pct)
        if sc >= MIN_SCORE:
            return {"side": "LONG", "score": sc, "kind": "EarlyPump", "vr1": vr1, "tbr": tbr, "px": px, "oi": oi_pct}
    if short_ok:
        sc = score_short(vr1, vr5, tbr, oi_pct, px, tcr, funding, btc_pct)
        if sc >= MIN_SCORE:
            return {"side": "SHORT", "score": sc, "kind": "EarlyDump", "vr1": vr1, "tbr": tbr, "px": px, "oi": oi_pct}
    return None


@dataclass
class OpenPos:
    symbol: str
    side: str
    entry: float
    stop: float
    qty: float
    notional: float
    margin: float
    risk_amount: float
    entry_idx: int
    entry_time: int
    score: int
    kind: str
    remaining_qty: float
    realized: float = 0.0


def simulate_symbol(
    symbol: str,
    candles: list[dict],
    oi_map: dict[int, float],
    btc_by_t: dict[int, float],
    cooldown_bars: int,
) -> list[dict]:
    """Generate raw signals with entry at next bar open."""
    signals = []
    last_sig_i = -10_000
    oi_keys = sorted(oi_map) if oi_map else []
    for i in range(25, len(candles) - 2):
        hist = candles[i - 24 : i + 1]
        c = candles[i]
        if i - last_sig_i < cooldown_bars:
            continue
        oi_pct = oi_change_pct(oi_map, c["open_time"], keys=oi_keys)
        btc_pct = btc_by_t.get(c["open_time"], 0.0)
        sig = detect_signal(c, hist, oi_pct, btc_pct)
        if not sig:
            continue
        entry_bar = candles[i + 1]
        signals.append(
            {
                "symbol": symbol,
                "side": sig["side"],
                "score": sig["score"],
                "kind": sig["kind"],
                "signal_idx": i,
                "entry_idx": i + 1,
                "entry_time": entry_bar["open_time"],
                "entry": entry_bar["open"] * (1 + SLIPPAGE if sig["side"] == "LONG" else 1 - SLIPPAGE),
            }
        )
        last_sig_i = i
    return signals


def run_portfolio(
    all_signals: list[dict],
    candles_by_sym: dict[str, list[dict]],
    time_stop_bars: int,
) -> dict:
    equity = START_EQUITY
    peak = equity
    max_dd = 0.0
    curve = []
    trades: list[Trade] = []
    open_pos: list[OpenPos] = []
    day_start_equity = equity
    current_day = None

    # index candles
    indexed = {s: {c["open_time"]: (i, c) for i, c in enumerate(cs)} for s, cs in candles_by_sym.items()}
    timeline = sorted({c["open_time"] for cs in candles_by_sym.values() for c in cs})

    sig_q = sorted(all_signals, key=lambda x: (x["entry_time"], -x["score"]))
    sig_i = 0

    for t in timeline:
        day = datetime.fromtimestamp(t / 1000, tz=timezone.utc).date()
        if current_day is None:
            current_day = day
            day_start_equity = equity
        elif day != current_day:
            current_day = day
            day_start_equity = equity

        # manage opens
        still_open = []
        for pos in open_pos:
            if pos.symbol not in indexed or t not in indexed[pos.symbol]:
                still_open.append(pos)
                continue
            idx, bar = indexed[pos.symbol][t]
            exit_now = None
            exit_px = None
            reason = ""

            # stop / targets using bar path
            if pos.side == "LONG":
                if bar["low"] <= pos.stop:
                    exit_now, exit_px, reason = True, pos.stop * (1 - SLIPPAGE), "SL"
                else:
                    r = abs(pos.entry - pos.stop)
                    tp1, tp2, tp3 = pos.entry + r, pos.entry + 2 * r, pos.entry + 3 * r
                    # simplify: full exit at 2R or time stop
                    if bar["high"] >= tp2:
                        exit_now, exit_px, reason = True, tp2 * (1 - SLIPPAGE), "TP2"
                    elif idx - pos.entry_idx >= time_stop_bars:
                        exit_now, exit_px, reason = True, bar["close"] * (1 - SLIPPAGE), "TIME"
            else:
                if bar["high"] >= pos.stop:
                    exit_now, exit_px, reason = True, pos.stop * (1 + SLIPPAGE), "SL"
                else:
                    r = abs(pos.entry - pos.stop)
                    tp2 = pos.entry - 2 * r
                    if bar["low"] <= tp2:
                        exit_now, exit_px, reason = True, tp2 * (1 + SLIPPAGE), "TP2"
                    elif idx - pos.entry_idx >= time_stop_bars:
                        exit_now, exit_px, reason = True, bar["close"] * (1 + SLIPPAGE), "TIME"

            if exit_now:
                if pos.side == "LONG":
                    raw = (exit_px - pos.entry) * pos.qty
                else:
                    raw = (pos.entry - exit_px) * pos.qty
                fees = (pos.entry + exit_px) * pos.qty * FEE_RATE
                pnl = raw - fees
                equity += pnl
                peak = max(peak, equity)
                dd = (peak - equity) / peak if peak > 0 else 0
                max_dd = max(max_dd, dd)
                risk = abs(pos.entry - pos.stop) * pos.qty
                trades.append(
                    Trade(
                        symbol=pos.symbol,
                        side=pos.side,
                        entry_time=datetime.fromtimestamp(pos.entry_time / 1000, tz=timezone.utc).isoformat(),
                        exit_time=datetime.fromtimestamp(t / 1000, tz=timezone.utc).isoformat(),
                        entry=pos.entry,
                        exit=exit_px,
                        qty=pos.qty,
                        notional=pos.notional,
                        margin=pos.margin,
                        pnl=pnl,
                        pnl_r=(pnl / risk) if risk > 0 else 0.0,
                        reason=reason,
                        score=pos.score,
                    )
                )
            else:
                still_open.append(pos)
        open_pos = still_open

        # open new signals at this timestamp
        daily_loss = (day_start_equity - equity) / day_start_equity if day_start_equity > 0 else 0
        while sig_i < len(sig_q) and sig_q[sig_i]["entry_time"] <= t:
            s = sig_q[sig_i]
            sig_i += 1
            if s["entry_time"] != t:
                continue
            if len(open_pos) >= MAX_OPEN:
                continue
            if daily_loss >= DAILY_LOSS_LIMIT_PCT:
                continue
            if any(p.symbol == s["symbol"] for p in open_pos):
                continue

            entry = s["entry"]
            if s["side"] == "LONG":
                stop = entry * (1 - STOP_PCT)
            else:
                stop = entry * (1 + STOP_PCT)
            stop_dist = abs(entry - stop) / entry
            if stop_dist <= 0:
                continue
            risk_amount = equity * RISK_PCT
            notional = risk_amount / stop_dist
            # leverage cap
            max_notional = equity * LEVERAGE * 0.95
            notional = min(notional, max_notional)
            margin = notional / LEVERAGE
            if margin > equity * 0.9 or notional <= 0:
                continue
            qty = notional / entry
            open_pos.append(
                OpenPos(
                    symbol=s["symbol"],
                    side=s["side"],
                    entry=entry,
                    stop=stop,
                    qty=qty,
                    notional=notional,
                    margin=margin,
                    risk_amount=risk_amount,
                    entry_idx=s["entry_idx"],
                    entry_time=s["entry_time"],
                    score=s["score"],
                    kind=s["kind"],
                    remaining_qty=qty,
                )
            )

        curve.append({"t": t, "equity": equity})

    # force close remaining at last price
    for pos in open_pos:
        cs = candles_by_sym.get(pos.symbol) or []
        if not cs:
            continue
        bar = cs[-1]
        exit_px = bar["close"]
        if pos.side == "LONG":
            raw = (exit_px - pos.entry) * pos.qty
        else:
            raw = (pos.entry - exit_px) * pos.qty
        fees = (pos.entry + exit_px) * pos.qty * FEE_RATE
        pnl = raw - fees
        equity += pnl
        risk = abs(pos.entry - pos.stop) * pos.qty
        trades.append(
            Trade(
                symbol=pos.symbol,
                side=pos.side,
                entry_time=datetime.fromtimestamp(pos.entry_time / 1000, tz=timezone.utc).isoformat(),
                exit_time=datetime.fromtimestamp(bar["open_time"] / 1000, tz=timezone.utc).isoformat(),
                entry=pos.entry,
                exit=exit_px,
                qty=pos.qty,
                notional=pos.notional,
                margin=pos.margin,
                pnl=pnl,
                pnl_r=(pnl / risk) if risk > 0 else 0.0,
                reason="EOD",
                score=pos.score,
            )
        )

    wins = [t for t in trades if t.pnl > 0]
    losses = [t for t in trades if t.pnl <= 0]
    gross_win = sum(t.pnl for t in wins)
    gross_loss = abs(sum(t.pnl for t in losses))
    return {
        "start_equity": START_EQUITY,
        "end_equity": equity,
        "growth_pct": (equity / START_EQUITY - 1) * 100,
        "max_drawdown_pct": max_dd * 100,
        "trades": len(trades),
        "wins": len(wins),
        "losses": len(losses),
        "win_rate_pct": (len(wins) / len(trades) * 100) if trades else 0,
        "profit_factor": (gross_win / gross_loss) if gross_loss > 0 else math.inf if gross_win > 0 else 0,
        "avg_r": (sum(t.pnl_r for t in trades) / len(trades)) if trades else 0,
        "avg_pnl": (sum(t.pnl for t in trades) / len(trades)) if trades else 0,
        "long_trades": sum(1 for t in trades if t.side == "LONG"),
        "short_trades": sum(1 for t in trades if t.side == "SHORT"),
        "leverage": LEVERAGE,
        "risk_pct": RISK_PCT * 100,
        "trade_list": [asdict(t) for t in trades],
    }


async def main() -> None:
    parser = argparse.ArgumentParser()
    parser.add_argument("--symbols", type=int, default=25, help="Number of mid-cap symbols")
    parser.add_argument("--days", type=int, default=30)
    parser.add_argument("--interval", default="5m", choices=sorted(INTERVAL_MS), help="Bar interval")
    args = parser.parse_args()

    bar_ms = INTERVAL_MS[args.interval]
    time_stop_bars = max(1, TIME_STOP_MINUTES * 60_000 // bar_ms)
    cooldown_bars = max(1, COOLDOWN_MINUTES * 60_000 // bar_ms)

    end = datetime.now(tz=timezone.utc).replace(second=0, microsecond=0)
    start = end - timedelta(days=args.days)
    start_ms = int(start.timestamp() * 1000)
    end_ms = int(end.timestamp() * 1000)

    connector = aiohttp.TCPConnector(limit=4)
    async with aiohttp.ClientSession(connector=connector) as session:
        print("Fetching symbol universe…", flush=True)
        symbols = await fetch_symbols(session, args.symbols)
        print(f"Symbols ({len(symbols)}): {', '.join(symbols[:12])}…", flush=True)

        print(f"Fetching BTC {args.interval} for market filter…", flush=True)
        btc_candles = await fetch_klines(session, "BTCUSDT", args.interval, start_ms, end_ms)
        btc_by_t = {
            c["open_time"]: ((c["close"] - c["open"]) / c["open"] * 100 if c["open"] else 0.0) for c in btc_candles
        }

        candles_by_sym: dict[str, list[dict]] = {}
        oi_by_sym: dict[str, dict[int, float]] = {}
        all_signals: list[dict] = []

        cache_dir = Path(__file__).resolve().parents[1] / "artifacts" / "backtests" / "cache"
        cache_dir.mkdir(parents=True, exist_ok=True)
        stamp = f"{args.days}d_{args.interval}_{end.strftime('%Y%m%d')}"

        def read_cache(path: Path) -> dict | None:
            gz = path.with_suffix(path.suffix + ".gz") if path.suffix == ".json" else path.with_suffix(".json.gz")
            # prefer path.json.gz next to path.json
            gz_path = Path(str(path) + ".gz")
            if gz_path.exists():
                with gzip.open(gz_path, "rt", encoding="utf-8") as f:
                    return json.load(f)
            if path.exists():
                return json.loads(path.read_text(encoding="utf-8"))
            return None

        def write_cache(path: Path, payload: dict) -> None:
            gz_path = Path(str(path) + ".gz")
            with gzip.open(gz_path, "wt", encoding="utf-8") as f:
                json.dump(payload, f)

        for sym in symbols:
            cache_path = cache_dir / f"{sym}_{stamp}.json"
            cached = read_cache(cache_path)
            if cached:
                candles = cached["candles"]
                oi = {int(k): float(v) for k, v in cached["oi"].items()}
                print(f"  cache hit {sym}: candles={len(candles)} oi={len(oi)}", flush=True)
            else:
                print(f"  loading {sym}…", flush=True)
                await asyncio.sleep(0.25)
                candles = await fetch_klines(session, sym, args.interval, start_ms, end_ms)
                if not candles:
                    print(f"  skip {sym}: no klines", flush=True)
                    continue
                await asyncio.sleep(0.2)
                oi = await fetch_oi_hist(session, sym, start_ms, end_ms)
                write_cache(cache_path, {"candles": candles, "oi": {str(k): v for k, v in oi.items()}})
            candles_by_sym[sym] = candles
            oi_by_sym[sym] = oi
            sigs = simulate_symbol(sym, candles, oi, btc_by_t, cooldown_bars)
            all_signals.extend(sigs)
            print(f"  {sym}: candles={len(candles)} oi={len(oi)} signals={len(sigs)}", flush=True)

    print(f"\nTotal raw signals: {len(all_signals)}", flush=True)
    result = run_portfolio(all_signals, candles_by_sym, time_stop_bars)
    result["period_start"] = start.isoformat()
    result["period_end"] = end.isoformat()
    result["symbols_tested"] = symbols
    result["assumptions"] = {
        "capital_usdt": START_EQUITY,
        "leverage": LEVERAGE,
        "risk_per_trade_pct": RISK_PCT * 100,
        "max_open_positions": MAX_OPEN,
        "daily_loss_limit_pct": DAILY_LOSS_LIMIT_PCT * 100,
        "fee_rate": FEE_RATE,
        "slippage": SLIPPAGE,
        "stop_pct": STOP_PCT * 100,
        "interval": args.interval,
        "time_stop_minutes": TIME_STOP_MINUTES,
        "time_stop_bars": time_stop_bars,
        "min_score": MIN_SCORE,
        "exit_rule": "TP2 (2R) or SL 1.5% or time-stop 15m",
        "note": f"Historical simulation on closed {args.interval} bars; OI from Binance openInterestHist 15m. Approximate vs live 1m radar. Not live performance.",
    }

    out_dir = Path(__file__).resolve().parents[1] / "artifacts" / "backtests"
    out_dir.mkdir(parents=True, exist_ok=True)
    out_path = out_dir / f"backtest_{end.strftime('%Y%m%d')}_{args.symbols}sym_{args.interval}.json"
    with out_path.open("w", encoding="utf-8") as f:
        json.dump(result, f, indent=2)

    summary = {k: v for k, v in result.items() if k != "trade_list"}
    print("\n=== BACKTEST SUMMARY ===", flush=True)
    print(json.dumps(summary, indent=2), flush=True)
    print(f"\nSaved: {out_path}", flush=True)


if __name__ == "__main__":
    asyncio.run(main())

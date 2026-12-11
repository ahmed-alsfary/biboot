#!/usr/bin/env python3
"""
Instant wall-scalp backtest on Bookmap pending liquidity (EDENUSDT).

Idea:
  - Large pending Bid  → place a SMALL long  (same side, smaller notional)
  - Large pending Ask  → place a SMALL short (same side, smaller notional)
  - Tiny scalp SL / TP

Usage:
  python3 scripts/wall_scalp_backtest.py --symbol EDENUSDT --date 2026-12-09
  python3 scripts/wall_scalp_backtest.py --symbol EDENUSDT --date 2026-12-01
"""

from __future__ import annotations

import argparse
import json
import math
from dataclasses import asdict, dataclass
from pathlib import Path
from typing import Any, Dict, List, Optional, Tuple

REPO = Path(__file__).resolve().parents[1]


@dataclass
class Trade:
    side: str
    entry: float
    stop: float
    take: float
    qty: float
    notional: float
    wall_amount: float
    wall_price: float
    t_entry: int
    t_exit: int
    exit_price: float
    outcome: str
    pnl_usd: float
    pnl_r: float
    entry_time: str
    exit_time: str


def heat_to_amount(heat: float, max_amount: float) -> float:
    h = float(heat or 0)
    mx = float(max_amount or 0)
    if h <= 0 or mx <= 0:
        return 0.0
    if h >= 0.999999:
        return mx
    return (1.0 + mx) ** min(1.0, h) - 1.0


def load_heatmap(symbol: str, day: str) -> Dict[str, Any]:
    path = REPO / "artifacts" / "tardis" / symbol.upper() / f"heatmap_{day}.json"
    if not path.exists():
        raise FileNotFoundError(path)
    return json.loads(path.read_text())


def run_backtest(
    hm: Dict[str, Any],
    *,
    capital: float = 1000.0,
    risk_frac: float = 0.02,
    wall_ratio: float = 0.30,
    near_pct: float = 0.70,
    tp_pct: float = 0.40,
    sl_pct: float = 0.12,
    cooldown_buckets: int = 1,
    max_trades: int = 800,
) -> Dict[str, Any]:
    """
    tp_pct / sl_pct are in percent of price (0.08 = 0.08%).
    near_pct: wall must be within this % of mid to trigger.
    risk_frac: fraction of capital used as notional per trade.
    """
    n_times = int(hm["nTimes"])
    n_prices = int(hm["nPrices"])
    pmin = float(hm["priceMin"])
    step = float(hm["priceStep"])
    bid_max = float(hm.get("bidMaxAmount") or 1)
    ask_max = float(hm.get("askMaxAmount") or 1)
    mid = hm["mid"]
    bid_heat = hm["bidHeat"]
    ask_heat = hm["askHeat"]
    times = hm.get("times") or [str(i) for i in range(n_times)]

    notional = max(5.0, capital * risk_frac)
    trades: List[Trade] = []
    equity = capital
    cool_until = -1

    def price_at(row: int) -> float:
        return pmin + row * step

    def mid_row(t: int) -> int:
        m = mid[t] or 0
        if not m:
            return n_prices // 2
        return max(0, min(n_prices - 1, int(round((m - pmin) / (step or 1e-12)))))

    i = 0
    while i < n_times - 2 and len(trades) < max_trades:
        if i < cool_until:
            i += 1
            continue
        m = mid[i] or 0
        if m <= 0:
            i += 1
            continue

        mr = mid_row(i)
        # local max for strength in a short lookback
        local_max = 1.0
        look = max(0, i - 2)
        for t in range(look, i + 1):
            for p in range(n_prices):
                idx = t * n_prices + p
                local_max = max(
                    local_max,
                    heat_to_amount(bid_heat[idx], bid_max),
                    heat_to_amount(ask_heat[idx], ask_max),
                )

        best_bid: Optional[Tuple[float, float, float]] = None  # (strength, amount, price)
        best_ask: Optional[Tuple[float, float, float]] = None

        for p in range(n_prices):
            idx = i * n_prices + p
            px = price_at(p)
            if p < mr:
                amt = heat_to_amount(bid_heat[idx], bid_max)
                if amt <= 0:
                    continue
                strength = amt / local_max
                dist_pct = abs(m - px) / m * 100
                if strength >= wall_ratio and dist_pct <= near_pct:
                    if best_bid is None or strength > best_bid[0]:
                        best_bid = (strength, amt, px)
            elif p > mr:
                amt = heat_to_amount(ask_heat[idx], ask_max)
                if amt <= 0:
                    continue
                strength = amt / local_max
                dist_pct = abs(px - m) / m * 100
                if strength >= wall_ratio and dist_pct <= near_pct:
                    if best_ask is None or strength > best_ask[0]:
                        best_ask = (strength, amt, px)

        signal: Optional[str] = None
        wall_amt = 0.0
        wall_px = 0.0
        # Prefer the closer / stronger side; if both, pick higher strength
        if best_bid and best_ask:
            signal = "long" if best_bid[0] >= best_ask[0] else "short"
            wall_amt = best_bid[1] if signal == "long" else best_ask[1]
            wall_px = best_bid[2] if signal == "long" else best_ask[2]
        elif best_bid:
            signal, wall_amt, wall_px = "long", best_bid[1], best_bid[2]
        elif best_ask:
            signal, wall_amt, wall_px = "short", best_ask[1], best_ask[2]
        else:
            i += 1
            continue

        entry = m
        qty = notional / entry
        if signal == "long":
            stop = entry * (1 - sl_pct / 100)
            take = entry * (1 + tp_pct / 100)
        else:
            stop = entry * (1 + sl_pct / 100)
            take = entry * (1 - tp_pct / 100)

        # Walk mid forward until SL/TP or end
        outcome = "TIME"
        exit_price = entry
        t_exit = i
        for j in range(i + 1, n_times):
            px = mid[j] or 0
            if px <= 0:
                continue
            if signal == "long":
                if px <= stop:
                    outcome, exit_price, t_exit = "SL", stop, j
                    break
                if px >= take:
                    outcome, exit_price, t_exit = "TP", take, j
                    break
            else:
                if px >= stop:
                    outcome, exit_price, t_exit = "SL", stop, j
                    break
                if px <= take:
                    outcome, exit_price, t_exit = "TP", take, j
                    break
            exit_price = px
            t_exit = j
        else:
            outcome = "TIME"

        if signal == "long":
            pnl = (exit_price - entry) * qty
            risk = (entry - stop) * qty
        else:
            pnl = (entry - exit_price) * qty
            risk = (stop - entry) * qty
        pnl_r = pnl / risk if risk > 1e-12 else 0.0
        equity += pnl

        trades.append(
            Trade(
                side=signal,
                entry=entry,
                stop=stop,
                take=take,
                qty=qty,
                notional=notional,
                wall_amount=wall_amt,
                wall_price=wall_px,
                t_entry=i,
                t_exit=t_exit,
                exit_price=exit_price,
                outcome=outcome,
                pnl_usd=pnl,
                pnl_r=pnl_r,
                entry_time=times[i] if i < len(times) else str(i),
                exit_time=times[t_exit] if t_exit < len(times) else str(t_exit),
            )
        )
        cool_until = t_exit + cooldown_buckets
        i = t_exit + 1

    wins = sum(1 for t in trades if t.pnl_usd > 0)
    losses = sum(1 for t in trades if t.pnl_usd <= 0)
    gp = sum(t.pnl_usd for t in trades if t.pnl_usd > 0)
    gl = abs(sum(t.pnl_usd for t in trades if t.pnl_usd < 0))
    pf = (gp / gl) if gl > 1e-9 else (999.0 if gp > 0 else 0.0)
    tp_n = sum(1 for t in trades if t.outcome == "TP")
    sl_n = sum(1 for t in trades if t.outcome == "SL")

    return {
        "symbol": hm.get("symbol"),
        "date": hm.get("date"),
        "source": hm.get("source"),
        "capital": capital,
        "notionalPerTrade": notional,
        "riskFrac": risk_frac,
        "tpPct": tp_pct,
        "slPct": sl_pct,
        "wallRatio": wall_ratio,
        "nearPct": near_pct,
        "trades": len(trades),
        "wins": wins,
        "losses": losses,
        "winRate": (wins / len(trades) * 100) if trades else 0,
        "tp": tp_n,
        "sl": sl_n,
        "timeExits": sum(1 for t in trades if t.outcome == "TIME"),
        "pnlUsd": sum(t.pnl_usd for t in trades),
        "endEquity": equity,
        "profitFactor": pf,
        "avgR": (sum(t.pnl_r for t in trades) / len(trades)) if trades else 0,
        "tradeList": [asdict(t) for t in trades[:80]],
    }


def main() -> int:
    ap = argparse.ArgumentParser()
    ap.add_argument("--symbol", default="EDENUSDT")
    ap.add_argument("--date", default="2026-12-09")
    ap.add_argument("--capital", type=float, default=1000)
    ap.add_argument("--risk-frac", type=float, default=0.02, help="notional = capital * risk")
    ap.add_argument("--tp", type=float, default=0.40, help="take profit % of price")
    ap.add_argument("--sl", type=float, default=0.12, help="stop loss % of price")
    ap.add_argument("--wall-ratio", type=float, default=0.30)
    ap.add_argument("--near-pct", type=float, default=0.70)
    ap.add_argument("--cooldown", type=int, default=1)
    ap.add_argument("--max-trades", type=int, default=800)
    args = ap.parse_args()

    hm = load_heatmap(args.symbol, args.date)
    result = run_backtest(
        hm,
        capital=args.capital,
        risk_frac=args.risk_frac,
        tp_pct=args.tp,
        sl_pct=args.sl,
        wall_ratio=args.wall_ratio,
        near_pct=args.near_pct,
        cooldown_buckets=args.cooldown,
        max_trades=args.max_trades,
    )

    out_dir = REPO / "artifacts" / "backtests" / "wall_scalp"
    out_dir.mkdir(parents=True, exist_ok=True)
    out = out_dir / f"{args.symbol}_{args.date}.json"
    out.write_text(json.dumps(result, indent=2))

    print(f"=== Wall Scalp BT · {result['symbol']} {result['date']} ===")
    print(f"Capital ${result['capital']:.0f} · notional/trade ${result['notionalPerTrade']:.2f}")
    print(f"Scalp TP {result['tpPct']}% / SL {result['slPct']}%")
    print(
        f"Trades {result['trades']} · WR {result['winRate']:.1f}% · "
        f"TP {result['tp']} / SL {result['sl']} / TIME {result['timeExits']}"
    )
    print(
        f"PnL ${result['pnlUsd']:.2f} · End equity ${result['endEquity']:.2f} · "
        f"PF {result['profitFactor']:.2f} · AvgR {result['avgR']:.2f}"
    )
    print(f"Saved {out}")
    return 0


if __name__ == "__main__":
    raise SystemExit(main())

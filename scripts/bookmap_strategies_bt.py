#!/usr/bin/env python3
"""
Backtest 6 Bookmap-style strategies on one day of heatmap data.

Strategies:
  1) bounce     — wall holds, fade into it (classic hold)
  2) pull       — wall vanishes as price approaches → trade breakout
  3) absorption — large aggressive trades hit wall, mid does not break → reverse
  4) stop_run   — sweep beyond recent extreme then defend → reverse
  5) sweep      — consecutive levels cleared by aggression → continue
  6) magnet     — enter toward the nearest large opposite wall (liquidity magnet)

Usage:
  python3 scripts/bookmap_strategies_bt.py --symbol EDENUSDT --date 2026-12-01
"""

from __future__ import annotations

import argparse
import json
from dataclasses import asdict, dataclass
from pathlib import Path
from typing import Any, Callable, Dict, List, Optional, Tuple

REPO = Path(__file__).resolve().parents[1]


@dataclass
class Fill:
    strategy: str
    side: str
    entry: float
    stop: float
    take: float
    t_entry: int
    t_exit: int
    exit_price: float
    outcome: str
    pnl_usd: float
    pnl_r: float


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


class Book:
    def __init__(self, hm: Dict[str, Any]):
        self.hm = hm
        self.n_times = int(hm["nTimes"])
        self.n_prices = int(hm["nPrices"])
        self.pmin = float(hm["priceMin"])
        self.step = float(hm["priceStep"] or 1e-9)
        self.bid_max = float(hm.get("bidMaxAmount") or 1)
        self.ask_max = float(hm.get("askMaxAmount") or 1)
        self.mid = hm["mid"]
        self.bid_heat = hm["bidHeat"]
        self.ask_heat = hm["askHeat"]
        self.times = hm.get("times") or []
        self.trades_by_t: Dict[int, List[dict]] = {}
        for tr in hm.get("trades") or []:
            self.trades_by_t.setdefault(int(tr["t"]), []).append(tr)

        # Precompute absolute amounts per cell (lazy column cache)
        self._col_cache: Dict[int, Tuple[List[float], List[float], float]] = {}

    def price_at(self, row: int) -> float:
        return self.pmin + row * self.step

    def mid_row(self, t: int) -> int:
        m = self.mid[t] or 0
        if not m:
            return self.n_prices // 2
        return max(0, min(self.n_prices - 1, int(round((m - self.pmin) / self.step))))

    def column(self, t: int) -> Tuple[List[float], List[float], float]:
        if t in self._col_cache:
            return self._col_cache[t]
        bids = [0.0] * self.n_prices
        asks = [0.0] * self.n_prices
        local = 1.0
        mr = self.mid_row(t)
        for p in range(self.n_prices):
            i = t * self.n_prices + p
            if p < mr:
                a = heat_to_amount(self.bid_heat[i], self.bid_max)
                bids[p] = a
                local = max(local, a)
            elif p > mr:
                a = heat_to_amount(self.ask_heat[i], self.ask_max)
                asks[p] = a
                local = max(local, a)
        self._col_cache[t] = (bids, asks, local)
        return self._col_cache[t]

    def strongest_near(
        self, t: int, side: str, near_pct: float, wall_ratio: float
    ) -> Optional[Tuple[float, float, float]]:
        """Return (strength, amount, price) for strongest wall near mid on side."""
        m = self.mid[t] or 0
        if m <= 0:
            return None
        bids, asks, local = self.column(t)
        best = None
        for p in range(self.n_prices):
            amt = bids[p] if side == "bid" else asks[p]
            if amt <= 0:
                continue
            px = self.price_at(p)
            dist = abs(px - m) / m * 100
            if dist > near_pct:
                continue
            st = amt / local
            if st < wall_ratio:
                continue
            if side == "bid" and px >= m:
                continue
            if side == "ask" and px <= m:
                continue
            if best is None or st > best[0]:
                best = (st, amt, px)
        return best

    def wall_at_price(self, t: int, side: str, px: float, tol_rows: int = 1) -> float:
        bids, asks, _ = self.column(t)
        row = int(round((px - self.pmin) / self.step))
        total = 0.0
        for r in range(max(0, row - tol_rows), min(self.n_prices, row + tol_rows + 1)):
            total += bids[r] if side == "bid" else asks[r]
        return total


def simulate_trade(
    book: Book,
    *,
    strategy: str,
    side: str,
    t_entry: int,
    entry: float,
    sl_pct: float,
    tp_pct: float,
    notional: float,
    max_hold: int = 120,
    take_price: Optional[float] = None,
    breakeven_at_r: float = 0.0,
    initial_stop: Optional[float] = None,
) -> Optional[Fill]:
    if entry <= 0:
        return None
    qty = notional / entry
    if side == "long":
        stop = initial_stop if initial_stop is not None else entry * (1 - sl_pct / 100)
        take = take_price if take_price is not None else entry * (1 + tp_pct / 100)
        if take <= entry:
            return None
        risk_px = entry - stop
    else:
        stop = initial_stop if initial_stop is not None else entry * (1 + sl_pct / 100)
        take = take_price if take_price is not None else entry * (1 - tp_pct / 100)
        if take >= entry:
            return None
        risk_px = stop - entry
    if risk_px <= 0:
        return None
    stop0 = stop

    outcome = "TIME"
    exit_price = entry
    t_exit = t_entry
    end = min(book.n_times - 1, t_entry + max_hold)
    for j in range(t_entry + 1, end + 1):
        px = book.mid[j] or 0
        if px <= 0:
            continue
        # Move stop to breakeven after favorable R
        if breakeven_at_r > 0 and stop == stop0:
            if side == "long" and px >= entry + risk_px * breakeven_at_r:
                stop = entry
            elif side == "short" and px <= entry - risk_px * breakeven_at_r:
                stop = entry
        if side == "long":
            if px <= stop:
                outcome, exit_price, t_exit = ("BE" if stop == entry else "SL"), stop, j
                break
            if px >= take:
                outcome, exit_price, t_exit = "TP", take, j
                break
        else:
            if px >= stop:
                outcome, exit_price, t_exit = ("BE" if stop == entry else "SL"), stop, j
                break
            if px <= take:
                outcome, exit_price, t_exit = "TP", take, j
                break
        exit_price = px
        t_exit = j

    if side == "long":
        pnl = (exit_price - entry) * qty
        risk = risk_px * qty
    else:
        pnl = (entry - exit_price) * qty
        risk = risk_px * qty
    pnl_r = pnl / risk if risk > 1e-12 else 0.0
    return Fill(
        strategy=strategy,
        side=side,
        entry=entry,
        stop=stop0,
        take=take,
        t_entry=t_entry,
        t_exit=t_exit,
        exit_price=exit_price,
        outcome=outcome,
        pnl_usd=pnl,
        pnl_r=pnl_r,
    )


def summarize(name: str, fills: List[Fill], capital: float, notional: float, tp: float, sl: float) -> Dict[str, Any]:
    wins = sum(1 for f in fills if f.pnl_usd > 0)
    gp = sum(f.pnl_usd for f in fills if f.pnl_usd > 0)
    gl = abs(sum(f.pnl_usd for f in fills if f.pnl_usd < 0))
    pf = (gp / gl) if gl > 1e-9 else (999.0 if gp > 0 else 0.0)
    pnl = sum(f.pnl_usd for f in fills)
    return {
        "strategy": name,
        "trades": len(fills),
        "wins": wins,
        "winRate": (wins / len(fills) * 100) if fills else 0.0,
        "tp": sum(1 for f in fills if f.outcome == "TP"),
        "sl": sum(1 for f in fills if f.outcome == "SL"),
        "be": sum(1 for f in fills if f.outcome == "BE"),
        "timeExits": sum(1 for f in fills if f.outcome == "TIME"),
        "pnlUsd": pnl,
        "endEquity": capital + pnl,
        "profitFactor": pf,
        "avgR": (sum(f.pnl_r for f in fills) / len(fills)) if fills else 0.0,
        "tpPct": tp,
        "slPct": sl,
        "notional": notional,
        "pass": len(fills) >= 50 and pf > 1.3,
    }


def run_strategy(
    book: Book,
    name: str,
    signal_fn: Callable[[int], Optional[Tuple]],
    *,
    capital: float,
    risk_frac: float,
    tp_pct: float,
    sl_pct: float,
    cooldown: int,
    max_trades: int,
    include_fills: bool = False,
    max_hold: int = 120,
    breakeven_at_r: float = 0.0,
) -> Dict[str, Any]:
    notional = max(5.0, capital * risk_frac)
    fills: List[Fill] = []
    cool_until = -1
    i = 5
    while i < book.n_times - 3 and len(fills) < max_trades:
        if i < cool_until:
            i += 1
            continue
        sig = signal_fn(i)
        if not sig:
            i += 1
            continue
        # (side, entry) or (side, entry, take_price)
        side, entry = sig[0], sig[1]
        take_price = sig[2] if len(sig) >= 3 else None
        fill = simulate_trade(
            book,
            strategy=name,
            side=side,
            t_entry=i,
            entry=entry,
            sl_pct=sl_pct,
            tp_pct=tp_pct,
            notional=notional,
            take_price=take_price,
            max_hold=max_hold,
            breakeven_at_r=breakeven_at_r,
        )
        if not fill:
            i += 1
            continue
        fills.append(fill)
        cool_until = fill.t_exit + cooldown
        i = fill.t_exit + 1
    summary = summarize(name, fills, capital, notional, tp_pct, sl_pct)
    if include_fills:
        times = book.times or []

        def ts_at(idx: int) -> Optional[str]:
            if 0 <= idx < len(times):
                return str(times[idx])
            return None

        summary["fills"] = [
            {
                **asdict(f),
                "result": "win" if f.pnl_usd > 0 else ("loss" if f.pnl_usd < 0 else "flat"),
                "entryTime": ts_at(f.t_entry),
                "exitTime": ts_at(f.t_exit),
            }
            for f in fills
        ]
    return summary


# ---------- Strategy signal builders ----------

def make_bounce(book: Book, wall_ratio: float = 0.40, near_pct: float = 0.35):
    """1) Wall holds near mid → trade bounce (long bid / short ask)."""

    def signal(t: int) -> Optional[Tuple[str, float]]:
        m = book.mid[t] or 0
        if m <= 0:
            return None
        bid = book.strongest_near(t, "bid", near_pct, wall_ratio)
        ask = book.strongest_near(t, "ask", near_pct, wall_ratio)
        # Prefer side whose wall is closer
        cands = []
        if bid:
            cands.append(("long", m, abs(m - bid[2]) / m, bid[0]))
        if ask:
            cands.append(("short", m, abs(ask[2] - m) / m, ask[0]))
        if not cands:
            return None
        cands.sort(key=lambda x: (x[2], -x[3]))
        side, entry, _, _ = cands[0]
        # Confirm hold: wall still present vs 2 buckets ago and mid not through wall
        if side == "long" and bid:
            prev = book.wall_at_price(t - 2, "bid", bid[2])
            now = book.wall_at_price(t, "bid", bid[2])
            if now < prev * 0.5:
                return None
            if m < bid[2]:
                return None
            return ("long", m)
        if side == "short" and ask:
            prev = book.wall_at_price(t - 2, "ask", ask[2])
            now = book.wall_at_price(t, "ask", ask[2])
            if now < prev * 0.5:
                return None
            if m > ask[2]:
                return None
            return ("short", m)
        return None

    return signal


def make_pull(book: Book, wall_ratio: float = 0.45, near_pct: float = 0.50):
    """2) Large wall disappears as price approaches → breakout continuation."""

    def signal(t: int) -> Optional[Tuple[str, float]]:
        m = book.mid[t] or 0
        m_prev = book.mid[t - 3] or 0
        if m <= 0 or m_prev <= 0:
            return None
        # Look for ask wall that was strong 3–6 buckets ago near then-mid, now gone, price above
        for lag in (3, 4, 5, 6):
            tt = t - lag
            if tt < 0:
                continue
            ask = book.strongest_near(tt, "ask", near_pct, wall_ratio)
            if ask:
                now = book.wall_at_price(t, "ask", ask[2])
                if now < ask[1] * 0.25 and m > ask[2] and m > m_prev:
                    return ("long", m)
            bid = book.strongest_near(tt, "bid", near_pct, wall_ratio)
            if bid:
                now = book.wall_at_price(t, "bid", bid[2])
                if now < bid[1] * 0.25 and m < bid[2] and m < m_prev:
                    return ("short", m)
        return None

    return signal


def make_absorption(book: Book, wall_ratio: float = 0.40, near_pct: float = 0.40):
    """3) Aggressive flow hits wall; mid does not break → reverse with wall."""

    def signal(t: int) -> Optional[Tuple[str, float]]:
        m = book.mid[t] or 0
        if m <= 0:
            return None
        # Aggregate recent aggressive trades
        buy_amt = 0.0
        sell_amt = 0.0
        for tt in range(max(0, t - 2), t + 1):
            for tr in book.trades_by_t.get(tt, []):
                if tr["side"] == "buy":
                    buy_amt += float(tr["amount"])
                else:
                    sell_amt += float(tr["amount"])
        bid = book.strongest_near(t, "bid", near_pct, wall_ratio)
        ask = book.strongest_near(t, "ask", near_pct, wall_ratio)
        # Sells into bid wall, price still above wall → long absorption
        if bid and sell_amt > buy_amt * 1.2 and sell_amt > 0:
            if m >= bid[2] and book.mid[max(0, t - 2)] >= bid[2]:
                # wall still there
                if book.wall_at_price(t, "bid", bid[2]) >= bid[1] * 0.6:
                    return ("long", m)
        # Buys into ask wall, price still below wall → short absorption
        if ask and buy_amt > sell_amt * 1.2 and buy_amt > 0:
            if m <= ask[2] and book.mid[max(0, t - 2)] <= ask[2]:
                if book.wall_at_price(t, "ask", ask[2]) >= ask[1] * 0.6:
                    return ("short", m)
        return None

    return signal


def make_stop_run(book: Book, look: int = 40, wall_ratio: float = 0.35):
    """4) Sweep beyond recent extreme then reclaim + wall defend → reverse."""

    def signal(t: int) -> Optional[Tuple[str, float]]:
        if t < look + 2:
            return None
        m = book.mid[t] or 0
        if m <= 0:
            return None
        window = [book.mid[j] for j in range(t - look, t - 2) if book.mid[j]]
        if len(window) < 10:
            return None
        hi = max(window)
        lo = min(window)
        m1 = book.mid[t - 1] or m
        m2 = book.mid[t - 2] or m
        # Stop run down then reclaim
        if m2 < lo and m > lo and m > m1:
            bid = book.strongest_near(t, "bid", 0.6, wall_ratio)
            if bid:
                return ("long", m)
        # Stop run up then reclaim
        if m2 > hi and m < hi and m < m1:
            ask = book.strongest_near(t, "ask", 0.6, wall_ratio)
            if ask:
                return ("short", m)
        return None

    return signal


def make_sweep(book: Book, wall_ratio: float = 0.35):
    """5) Aggression clears stacked walls in one direction → continue."""

    def signal(t: int) -> Optional[Tuple[str, float]]:
        m = book.mid[t] or 0
        m0 = book.mid[t - 4] or 0
        if m <= 0 or m0 <= 0:
            return None
        move_pct = (m - m0) / m0 * 100
        buy_amt = sell_amt = 0.0
        for tt in range(t - 4, t + 1):
            for tr in book.trades_by_t.get(tt, []):
                if tr["side"] == "buy":
                    buy_amt += float(tr["amount"])
                else:
                    sell_amt += float(tr["amount"])
        # Up sweep: price up fast, buys dominate, ask walls thinned vs earlier
        if move_pct >= 0.15 and buy_amt > sell_amt * 1.3:
            ask_then = book.strongest_near(t - 4, "ask", 0.8, wall_ratio)
            if ask_then:
                now = book.wall_at_price(t, "ask", ask_then[2])
                if now < ask_then[1] * 0.4 and m > ask_then[2]:
                    return ("long", m)
            elif buy_amt > 0:
                return ("long", m)
        if move_pct <= -0.15 and sell_amt > buy_amt * 1.3:
            bid_then = book.strongest_near(t - 4, "bid", 0.8, wall_ratio)
            if bid_then:
                now = book.wall_at_price(t, "bid", bid_then[2])
                if now < bid_then[1] * 0.4 and m < bid_then[2]:
                    return ("short", m)
            elif sell_amt > 0:
                return ("short", m)
        return None

    return signal


def make_magnet(
    book: Book,
    wall_ratio: float = 0.50,
    near_pct: float = 1.2,
    *,
    min_dist: float = 0.12,
    max_opp: float = 1.0,
    min_asym: float = 0.0,
    min_persist: float = 0.0,
    magnet_tp_frac: Optional[float] = None,
    min_rr: float = 0.0,
    sl_pct: float = 0.12,
    max_path_block: float = 1.0,
    require_drift: bool = False,
    drift_min_pct: float = 0.02,
    require_flow: bool = False,
    flow_ratio: float = 1.15,
    min_wall_usd: float = 0.0,
):
    """6) Enter toward nearest large opposite wall (liquidity magnet).

    Selective knobs (raise WR / cut noise):
      max_opp       — reject if opposite wall strength >= this
      min_asym      — require magnet_strength - opp_strength
      min_persist   — wall must still be ≥ this fraction of size vs t-3
      magnet_tp_frac— if set, TP = magnet_distance * frac (true magnet exit)
      min_rr        — require reward/risk >= this when using magnet TP
      max_path_block— reject if intervening book ≥ this strength
      require_drift — mid must already move toward the magnet
      require_flow  — recent aggressor flow must align with side
      min_wall_usd  — absolute resting notional at magnet
    """

    def path_block(side: str, m: float, wpx: float, bids: List[float], asks: List[float], local: float) -> float:
        lo, hi = sorted([m, wpx])
        block = 0.0
        for p in range(book.n_prices):
            px = book.price_at(p)
            if px <= lo or px >= hi:
                continue
            a = asks[p] if side == "long" else bids[p]
            block = max(block, a / local if local > 0 else 0.0)
        return block

    def flow_ok(side: str, t: int) -> bool:
        buy = sell = 0.0
        for tt in range(max(0, t - 3), t + 1):
            for tr in book.trades_by_t.get(tt, []):
                if tr.get("side") == "buy":
                    buy += float(tr.get("amount") or 0)
                else:
                    sell += float(tr.get("amount") or 0)
        if side == "long":
            return buy > sell * flow_ratio
        return sell > buy * flow_ratio

    def signal(t: int) -> Optional[Tuple]:
        m = book.mid[t] or 0
        if m <= 0:
            return None
        bids, asks, local = book.column(t)
        best_ask = None
        best_bid = None
        for p in range(book.n_prices):
            px = book.price_at(p)
            dist = abs(px - m) / m * 100
            if dist < min_dist or dist > near_pct:
                continue
            if asks[p] / local >= wall_ratio and px > m:
                st = asks[p] / local
                if best_ask is None or st > best_ask[0]:
                    best_ask = (st, asks[p], px, dist)
            if bids[p] / local >= wall_ratio and px < m:
                st = bids[p] / local
                if best_bid is None or st > best_bid[0]:
                    best_bid = (st, bids[p], px, dist)

        scored: List[Tuple] = []
        for side, wall in (("long", best_ask), ("short", best_bid)):
            if not wall:
                continue
            st, amt, wpx, dist = wall
            opp = best_bid if side == "long" else best_ask
            opp_st = opp[0] if opp else 0.0
            if opp_st > max_opp:
                continue
            asym = st - opp_st
            if asym < min_asym:
                continue
            if min_persist > 0:
                prev = book.wall_at_price(t - 3, "ask" if side == "long" else "bid", wpx)
                if amt <= 0 or prev / amt < min_persist:
                    continue
            if min_wall_usd > 0 and amt * wpx < min_wall_usd:
                continue
            block = path_block(side, m, wpx, bids, asks, local)
            if block > max_path_block:
                continue
            if require_drift:
                m0 = book.mid[t - 4] or m
                if m0 <= 0:
                    continue
                drift = (m - m0) / m0 * 100
                if side == "long" and drift < drift_min_pct:
                    continue
                if side == "short" and drift > -drift_min_pct:
                    continue
            if require_flow and not flow_ok(side, t):
                continue
            # Prefer stronger asymmetry, clear path, then nearer magnet
            scored.append((asym, -block, -dist, side, m, wall))
        if not scored:
            return None
        scored.sort(reverse=True)
        _, _, _, side, entry, wall = scored[0]
        st, amt, wpx, dist = wall

        if magnet_tp_frac is None:
            return (side, entry)

        # Take profit toward the magnet wall (not a blind fixed %)
        if side == "long":
            take = min(entry * (1 + dist * magnet_tp_frac / 100), wpx * 0.9995)
            stop = entry * (1 - sl_pct / 100)
        else:
            take = max(entry * (1 - dist * magnet_tp_frac / 100), wpx * 1.0005)
            stop = entry * (1 + sl_pct / 100)
        risk = abs(entry - stop)
        reward = abs(take - entry)
        if risk <= 0 or reward <= 0 or reward < risk * min_rr:
            return None
        return (side, entry, take)

    return signal


def main() -> int:
    ap = argparse.ArgumentParser()
    ap.add_argument("--symbol", default="EDENUSDT")
    ap.add_argument("--date", default="2026-12-01")
    ap.add_argument("--capital", type=float, default=1000)
    ap.add_argument("--risk-frac", type=float, default=0.05)
    ap.add_argument("--tp", type=float, default=0.40)
    ap.add_argument("--sl", type=float, default=0.12)
    ap.add_argument("--cooldown", type=int, default=2)
    ap.add_argument("--max-trades", type=int, default=500)
    ap.add_argument(
        "--quality",
        action="store_true",
        help="Fewer trades, stricter walls/cooldown for higher WR/PF",
    )
    ap.add_argument(
        "--selective",
        action="store_true",
        help="Magnet-only: high-probability filters (asym book, persist, TP@magnet)",
    )
    args = ap.parse_args()

    hm = load_heatmap(args.symbol, args.date)
    book = Book(hm)
    if args.selective:
        # Magnet Q vs Selective — per-strategy cooldown
        selective_makers = [
            (
                "6_magnet_Q",
                make_magnet(book, wall_ratio=0.75, near_pct=0.70),
                10,
                120,
                0.0,
            ),
            (
                "6_magnet_S",
                make_magnet(
                    book,
                    wall_ratio=0.85,
                    near_pct=0.55,
                    min_dist=0.20,
                    max_opp=0.50,
                    min_asym=0.40,
                    min_persist=0.60,
                    magnet_tp_frac=0.65,
                    min_rr=1.8,
                    sl_pct=args.sl,
                ),
                18,
                120,
                0.0,
            ),
            (
                "6_magnet_S2",
                make_magnet(
                    book,
                    wall_ratio=0.80,
                    near_pct=0.55,
                    min_dist=0.22,
                    max_opp=0.45,
                    min_asym=0.45,
                    min_persist=0.65,
                    magnet_tp_frac=0.60,
                    min_rr=2.0,
                    sl_pct=args.sl,
                ),
                22,
                120,
                0.0,
            ),
            # S3 = S2 + breakeven @ 0.8R — cuts losers that reverse after partial fill
            (
                "6_magnet_S3",
                make_magnet(
                    book,
                    wall_ratio=0.80,
                    near_pct=0.55,
                    min_dist=0.22,
                    max_opp=0.45,
                    min_asym=0.45,
                    min_persist=0.65,
                    magnet_tp_frac=0.60,
                    min_rr=2.0,
                    sl_pct=args.sl,
                ),
                22,
                120,
                0.8,
            ),
        ]
        results = []
        for name, fn, cd, hold, be in selective_makers:
            results.append(
                run_strategy(
                    book,
                    name,
                    fn,
                    capital=args.capital,
                    risk_frac=args.risk_frac,
                    tp_pct=args.tp,
                    sl_pct=args.sl,
                    cooldown=cd,
                    max_trades=args.max_trades,
                    include_fills=True,
                    max_hold=hold,
                    breakeven_at_r=be,
                )
            )
        out = {
            "symbol": args.symbol.upper(),
            "date": args.date,
            "capital": args.capital,
            "tpPct": args.tp,
            "slPct": args.sl,
            "riskFrac": args.risk_frac,
            "mode": "selective_magnet",
            "source": hm.get("source"),
            "strategies": results,
        }
        out_dir = REPO / "artifacts" / "backtests" / "bookmap_strategies"
        out_dir.mkdir(parents=True, exist_ok=True)
        path = out_dir / f"{args.symbol.upper()}_{args.date}_magnet_S.json"
        path.write_text(json.dumps(out, indent=2))
        print(f"=== Magnet Selective · {args.symbol} {args.date} ===")
        print(f"{'strategy':<16} {'n':>5} {'WR%':>7} {'PF':>7} {'PnL$':>8} {'AvgR':>7} {'end$':>9}")
        for r in results:
            print(
                f"{r['strategy']:<16} {r['trades']:>5} {r['winRate']:>6.1f}% "
                f"{r['profitFactor']:>7.2f} {r['pnlUsd']:>8.2f} {r['avgR']:>7.2f} "
                f"{r['endEquity']:>9.2f}"
            )
        print(f"Saved {path}")
        return 0
    elif args.quality:
        # Stricter entries: stronger walls, closer to mid, longer cooldown
        args.cooldown = max(args.cooldown, 10)
        makers = [
            ("1_bounce_Q", make_bounce(book, wall_ratio=0.75, near_pct=0.15)),
            ("2_pull_Q", make_pull(book, wall_ratio=0.60, near_pct=0.35)),
            ("3_absorption_Q", make_absorption(book, wall_ratio=0.55, near_pct=0.25)),
            ("4_stop_run_Q", make_stop_run(book, look=60, wall_ratio=0.50)),
            ("5_sweep_Q", make_sweep(book, wall_ratio=0.60)),
            ("6_magnet_Q", make_magnet(book, wall_ratio=0.75, near_pct=0.70)),
            (
                "6_magnet_S",
                make_magnet(
                    book,
                    wall_ratio=0.85,
                    near_pct=0.55,
                    min_dist=0.20,
                    max_opp=0.50,
                    min_asym=0.40,
                    min_persist=0.60,
                    magnet_tp_frac=0.65,
                    min_rr=1.8,
                    sl_pct=args.sl,
                ),
            ),
        ]
    else:
        makers = [
            ("1_bounce", make_bounce(book)),
            ("2_pull", make_pull(book)),
            ("3_absorption", make_absorption(book)),
            ("4_stop_run", make_stop_run(book)),
            ("5_sweep", make_sweep(book)),
            ("6_magnet", make_magnet(book)),
        ]

    common = dict(
        capital=args.capital,
        risk_frac=args.risk_frac,
        tp_pct=args.tp,
        sl_pct=args.sl,
        cooldown=args.cooldown,
        max_trades=args.max_trades,
    )

    results = [run_strategy(book, name, fn, **common) for name, fn in makers]

    out = {
        "symbol": args.symbol.upper(),
        "date": args.date,
        "capital": args.capital,
        "tpPct": args.tp,
        "slPct": args.sl,
        "riskFrac": args.risk_frac,
        "source": hm.get("source"),
        "strategies": results,
    }
    out_dir = REPO / "artifacts" / "backtests" / "bookmap_strategies"
    out_dir.mkdir(parents=True, exist_ok=True)
    path = out_dir / f"{args.symbol.upper()}_{args.date}.json"
    path.write_text(json.dumps(out, indent=2))

    print(f"=== Bookmap 6 Strategies · {args.symbol} {args.date} ===")
    print(f"TP {args.tp}% / SL {args.sl}% · notional ${args.capital * args.risk_frac:.0f} · R≈{args.tp/args.sl:.2f}")
    print(f"{'strategy':<16} {'n':>5} {'WR%':>7} {'TP/SL':>9} {'PF':>7} {'PnL$':>8} {'AvgR':>7} {'PASS':>5}")
    for r in results:
        tpsl = f"{r['tp']}/{r['sl']}"
        print(
            f"{r['strategy']:<16} {r['trades']:>5} {r['winRate']:>6.1f}% {tpsl:>9} "
            f"{r['profitFactor']:>7.2f} {r['pnlUsd']:>8.2f} {r['avgR']:>7.2f} "
            f"{'YES' if r['pass'] else 'no':>5}"
        )
    best = max(results, key=lambda x: (x["pass"], x["profitFactor"], x["pnlUsd"]))
    print(f"Best: {best['strategy']} · PF {best['profitFactor']:.2f} · PnL ${best['pnlUsd']:.2f}")
    print(f"Saved {path}")
    return 0


if __name__ == "__main__":
    raise SystemExit(main())

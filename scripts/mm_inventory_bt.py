#!/usr/bin/env python3
"""
Simple inventory-aware Market Making backtest on 5m OHLCV (no L2).

Model (candle approximation of maker fills):
  - Each bar post bid = mid*(1 - half_spread_skewed), ask = mid*(1 + half_spread_skewed)
  - Buy fill if low <= bid; sell fill if high >= ask (same bar both allowed)
  - Inventory skew: raise asks / lower bids when long, opposite when short
  - Hard inventory cap; optional end-of-window flatten at mid
  - Maker fee rebate (negative fee) optional

Usage:
  python3 scripts/mm_inventory_bt.py --symbols BTCUSDT,ETHUSDT,SOLUSDT --days 90
  python3 scripts/mm_inventory_bt.py --symbols BTCUSDT --days 365 --half-spread-bps 4
"""

from __future__ import annotations

import argparse
import json
import sys
from dataclasses import asdict, dataclass
from datetime import datetime, timezone
from pathlib import Path
from typing import Dict, List, Optional, Tuple

REPO = Path(__file__).resolve().parents[1]
sys.path.insert(0, str(REPO / "scripts"))
from double_top_bottom_4h_bt import load_5m  # noqa: E402

OUT = REPO / "artifacts" / "backtests" / "market_making"
STRAT = REPO / "artifacts" / "strategies" / "02_market_making"


@dataclass
class MmFill:
    t: int
    side: str  # buy / sell
    price: float
    qty: float
    inv_after: float
    cash_after: float


def atr_series(bars: List[dict], period: int = 14) -> List[float]:
    n = len(bars)
    if n == 0:
        return []
    trs = []
    for i, b in enumerate(bars):
        h, l = float(b["h"]), float(b["l"])
        if i == 0:
            trs.append(h - l)
        else:
            pc = float(bars[i - 1]["c"])
            trs.append(max(h - l, abs(h - pc), abs(l - pc)))
    atr = [0.0] * n
    for i in range(n):
        if i + 1 < period:
            atr[i] = sum(trs[: i + 1]) / (i + 1)
        elif i + 1 == period:
            atr[i] = sum(trs[:period]) / period
        else:
            atr[i] = (atr[i - 1] * (period - 1) + trs[i]) / period
    return atr


def run_mm(
    bars: List[dict],
    *,
    capital: float,
    half_spread_bps: float,
    skew_bps_per_inv: float,
    max_inv_usd: float,
    order_usd: float,
    maker_fee_bps: float,
    vol_widen_atr: float,
    flatten_end: bool,
) -> Dict:
    cash = capital
    inv_qty = 0.0  # base asset
    fills: List[MmFill] = []
    equity_curve = []
    peak_eq = capital
    max_dd = 0.0
    atr = atr_series(bars)

    for i, b in enumerate(bars):
        mid = float(b["c"])
        h, l = float(b["h"]), float(b["l"])
        if mid <= 0:
            continue
        inv_usd = inv_qty * mid
        # inventory skew: positive inv → favor selling (lower ask / raise bid less)
        skew = (inv_usd / max(max_inv_usd, 1.0)) * skew_bps_per_inv
        # volatility widen
        atr_pct = (atr[i] / mid * 10000.0) if atr[i] > 0 else 0.0  # bps of price
        widen = vol_widen_atr * atr_pct
        half = max(0.5, half_spread_bps + widen)
        bid = mid * (1.0 - (half - skew) / 10000.0)
        ask = mid * (1.0 + (half + skew) / 10000.0)
        if bid >= ask:
            bid, ask = mid * 0.9999, mid * 1.0001

        fee = maker_fee_bps / 10000.0
        # Within-bar: process buy then sell (optimistic); size clipped by inventory caps
        if l <= bid and inv_usd < max_inv_usd * 0.98:
            qty = order_usd / bid
            room = max(0.0, (max_inv_usd / mid) - inv_qty)
            qty = min(qty, room)
            if qty > 0:
                cash -= qty * bid * (1.0 + fee)
                inv_qty += qty
                fills.append(MmFill(int(b["t"]), "buy", bid, qty, inv_qty, cash))
                inv_usd = inv_qty * mid

        if h >= ask and inv_usd > -max_inv_usd * 0.98:
            qty = order_usd / ask
            room = max(0.0, inv_qty + (max_inv_usd / mid))  # how much we can sell before -cap
            qty = min(qty, room)
            if qty > 0:
                cash += qty * ask * (1.0 - fee)
                inv_qty -= qty
                fills.append(MmFill(int(b["t"]), "sell", ask, qty, inv_qty, cash))

        eq = cash + inv_qty * mid
        peak_eq = max(peak_eq, eq)
        max_dd = max(max_dd, peak_eq - eq)
        if i % 12 == 0:
            equity_curve.append(
                {"t": int(b["t"]), "equity": round(eq, 2), "invUsd": round(inv_qty * mid, 2)}
            )

    # flatten
    last = bars[-1]
    mid = float(last["c"])
    if flatten_end and abs(inv_qty) > 1e-12:
        side = "sell" if inv_qty > 0 else "buy"
        px = mid
        qty = abs(inv_qty)
        fee = maker_fee_bps / 10000.0
        if inv_qty > 0:
            cash += qty * px * (1.0 - fee)
            inv_qty = 0.0
        else:
            cash -= qty * px * (1.0 + fee)
            inv_qty = 0.0
        fills.append(MmFill(int(last["t"]), side + "_flat", px, qty, 0.0, cash))

    end_eq = cash + inv_qty * mid
    buys = [f for f in fills if f.side == "buy"]
    sells = [f for f in fills if f.side.startswith("sell")]
    return {
        "trades": len(fills),
        "buys": len(buys),
        "sells": len(sells),
        "endEquity": round(end_eq, 2),
        "pnlUsd": round(end_eq - capital, 2),
        "maxDrawdownUsd": round(max_dd, 2),
        "maxDrawdownPct": round(max_dd / peak_eq * 100, 2) if peak_eq else 0,
        "finalInvQty": round(inv_qty, 6),
        "finalCash": round(cash, 2),
        "avgTradeUsd": round(order_usd, 2),
        "fillsSample": [asdict(f) for f in fills[:5] + fills[-3:]],
        "equityPoints": len(equity_curve),
    }


def main() -> int:
    ap = argparse.ArgumentParser()
    ap.add_argument("--symbols", default="BTCUSDT,ETHUSDT,SOLUSDT,BNBUSDT,ADAUSDT")
    ap.add_argument("--days", type=int, default=90)
    ap.add_argument("--capital", type=float, default=3000.0)
    ap.add_argument("--half-spread-bps", type=float, default=5.0, help="Half-spread in bps")
    ap.add_argument("--skew-bps", type=float, default=8.0, help="Skew bps at full inventory")
    ap.add_argument("--max-inv-usd", type=float, default=900.0, help="Max |inventory| in USD")
    ap.add_argument("--order-usd", type=float, default=150.0, help="Quote size USD")
    ap.add_argument("--maker-fee-bps", type=float, default=-1.0, help="Maker fee bps (neg=rebate)")
    ap.add_argument("--vol-widen", type=float, default=0.15, help="Multiply ATR-bps into spread")
    ap.add_argument("--no-flatten", action="store_true")
    args = ap.parse_args()

    symbols = [s.strip().upper() for s in args.symbols.split(",") if s.strip()]
    OUT.mkdir(parents=True, exist_ok=True)
    STRAT.mkdir(parents=True, exist_ok=True)

    results = []
    print(
        f"=== Market Making (inventory) · {args.days}d · capital ${args.capital:.0f} · "
        f"halfSpread {args.half_spread_bps}bps · order ${args.order_usd:.0f} · "
        f"maxInv ${args.max_inv_usd:.0f} ===",
        flush=True,
    )
    print(
        f"{'Symbol':<12} {'Fills':>7} {'PnL$':>9} {'End$':>9} {'DD$':>8} {'DD%':>6} {'B/S':>9}",
        flush=True,
    )

    for sym in symbols:
        bars = load_5m(sym)
        if not bars:
            print(f"{sym:<12} SKIP no cache", flush=True)
            continue
        end_ms = int(bars[-1]["t"])
        start_ms = end_ms - args.days * 24 * 3600 * 1000
        window = [b for b in bars if int(b["t"]) >= start_ms]
        if len(window) < 500:
            print(f"{sym:<12} SKIP short history n={len(window)}", flush=True)
            continue
        r = run_mm(
            window,
            capital=args.capital,
            half_spread_bps=args.half_spread_bps,
            skew_bps_per_inv=args.skew_bps,
            max_inv_usd=args.max_inv_usd,
            order_usd=args.order_usd,
            maker_fee_bps=args.maker_fee_bps,
            vol_widen_atr=args.vol_widen,
            flatten_end=not args.no_flatten,
        )
        r["symbol"] = sym
        r["days"] = args.days
        r["bars"] = len(window)
        results.append(r)
        print(
            f"{sym:<12} {r['trades']:>7} {r['pnlUsd']:>+9.2f} {r['endEquity']:>9.2f} "
            f"{r['maxDrawdownUsd']:>8.2f} {r['maxDrawdownPct']:>5.1f}% "
            f"{r['buys']}/{r['sells']}",
            flush=True,
        )

    if not results:
        raise SystemExit("no results")

    avg_pnl = sum(r["pnlUsd"] for r in results) / len(results)
    payload = {
        "label": "Market Making v0 — inventory skew on 5m OHLCV",
        "disclaimer": "Candle fill model approximates makers; real MM needs L2 + queue/latency. Optimistic if adverse selection ignored beyond bar OHLC.",
        "params": {
            "capital": args.capital,
            "days": args.days,
            "halfSpreadBps": args.half_spread_bps,
            "skewBpsAtFullInv": args.skew_bps,
            "maxInvUsd": args.max_inv_usd,
            "orderUsd": args.order_usd,
            "makerFeeBps": args.maker_fee_bps,
            "volWiden": args.vol_widen,
            "flattenEnd": not args.no_flatten,
        },
        "results": results,
        "avgPnlUsd": round(avg_pnl, 2),
        "updatedAt": datetime.now(timezone.utc).isoformat(),
    }
    tag = f"mm_inv_{args.days}d_hs{args.half_spread_bps:g}"
    path = OUT / f"{tag}.json"
    path.write_text(json.dumps(payload, indent=2))

    cfg = {
        "id": "strategy_02_mm_v0",
        "nameAr": "الاستراتيجية الثانية — Market Making (تجريبي)",
        "nameEn": "Strategy 2 — Market Making v0",
        "status": "EXPERIMENTAL",
        "model": "inventory_skew_ohlcv_5m",
        "params": payload["params"],
        "firstRun": {
            "days": args.days,
            "symbols": [r["symbol"] for r in results],
            "avgPnlUsd": payload["avgPnlUsd"],
            "artifact": str(path.relative_to(REPO)),
        },
        "notes": "First probe only. Next: L2/bookmap quotes, adverse selection, multi-level grid, funding.",
    }
    (STRAT / "config.json").write_text(json.dumps(cfg, indent=2, ensure_ascii=False))
    (STRAT / "README.md").write_text(
        "\n".join(
            [
                "# الاستراتيجية الثانية — Market Making (تجريبي)",
                "",
                "نموذج أولي على شموع 5m: عروض حول الوسط + انحراف حسب المخزون + حد مخزون.",
                "",
                f"أول تشغيل ({args.days} يوم): متوسط PnL **{avg_pnl:+.2f}** على {len(results)} رموز.",
                "",
                "⚠️ تقريب — ليس دفتر أوامر حقيقي. للتطوير: Bookmap/L2.",
                "",
                f"التفاصيل: `{path.relative_to(REPO)}`",
            ]
        )
        + "\n"
    )

    print(f"\nAvg PnL: {avg_pnl:+.2f}")
    print(f"Saved {path}")
    print(f"Saved {STRAT / 'config.json'}")
    return 0


if __name__ == "__main__":
    raise SystemExit(main())

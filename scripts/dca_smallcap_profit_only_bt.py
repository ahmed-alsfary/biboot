#!/usr/bin/env python3
"""
S05 variant — Small-cap DCA, sell ONLY when in profit (else hold, even a full year).

Rules:
  - Universe excludes majors (BTC/ETH/SOL/BNB/XRP/…)
  - Periodic buys (weekly default) split across eligible small caps
  - Per-coin bag: sell all only if price >= avgCost * (1 + minProfitPct)
  - Never sell at a loss; end-of-window losers stay as MTM holdings

Usage:
  python3 scripts/dca_smallcap_profit_only_bt.py --days 365 --capital 3000
"""

from __future__ import annotations

import argparse
import json
import sys
from datetime import datetime, timezone
from pathlib import Path
from typing import Dict, List, Optional, Tuple

REPO = Path(__file__).resolve().parents[1]
sys.path.insert(0, str(REPO / "scripts"))

from double_top_bottom_4h_bt import agg_1d, load_universe  # noqa: E402
import double_top_bottom_4h_bt as dtb4  # noqa: E402
from dtb_coin_quality import evaluate_coin_at_entry  # noqa: E402

OUT = REPO / "artifacts" / "backtests" / "dca_spot"
OUT.mkdir(parents=True, exist_ok=True)
CFG = REPO / "artifacts" / "strategies" / "05_dca_spot" / "config.json"

MAJORS = {
    "BTCUSDT",
    "ETHUSDT",
    "SOLUSDT",
    "BNBUSDT",
    "XRPUSDT",
    "DOGEUSDT",
    "ADAUSDT",
    "AVAXUSDT",
    "DOTUSDT",
    "LINKUSDT",
    "LTCUSDT",
    "BCHUSDT",
    "TRXUSDT",
    "TONUSDT",
    "SUIUSDT",
    "NEARUSDT",
    "UNIUSDT",
    "ATOMUSDT",
    "ETCUSDT",
    "PAXGUSDT",  # not an alt speculation target
}

FEE_BPS = 10.0


def load_5m(symbol: str, candle_dir: Optional[Path]) -> List[dict]:
    path = (candle_dir or dtb4.CACHE) / f"{symbol}.json"
    if not path.exists():
        return []
    return json.loads(path.read_text()).get("bars") or []


def rolling_sma(closes: List[float], period: int) -> List[Optional[float]]:
    out: List[Optional[float]] = [None] * len(closes)
    for i in range(period - 1, len(closes)):
        out[i] = sum(closes[i - period + 1 : i + 1]) / period
    return out


def main() -> int:
    ap = argparse.ArgumentParser()
    ap.add_argument("--days", type=int, default=365)
    ap.add_argument("--capital", type=float, default=3000.0)
    ap.add_argument("--interval-days", type=int, default=7)
    ap.add_argument("--fee-bps", type=float, default=FEE_BPS)
    ap.add_argument("--min-profit-pct", type=float, default=0.02, help="Sell only if >= +2% above avg cost")
    ap.add_argument("--sma-period", type=int, default=50)
    ap.add_argument("--dip-mult", type=float, default=2.0, help="Extra size when below SMA (1=off)")
    ap.add_argument("--max-symbols", type=int, default=40, help="Cap basket size")
    ap.add_argument("--candle-dir", default="")
    ap.add_argument("--start", default="")
    ap.add_argument("--end", default="")
    ap.add_argument("--tag", default="smallcap_profit_only")
    ap.add_argument("--no-coin-gate", action="store_true")
    args = ap.parse_args()

    candle_dir = Path(args.candle_dir) if args.candle_dir else None
    fee = args.fee_bps / 10000.0
    if args.start and args.end:
        start_ms = int(datetime.fromisoformat(args.start).replace(tzinfo=timezone.utc).timestamp() * 1000)
        end_ms = int(datetime.fromisoformat(args.end).replace(tzinfo=timezone.utc).timestamp() * 1000) + 86_400_000 - 1
    else:
        end_ms = int(datetime.now(timezone.utc).timestamp() * 1000)
        start_ms = end_ms - args.days * 86_400_000

    all_syms = [s for s in load_universe(all_cache=False) if s not in MAJORS]
    packs: Dict[str, dict] = {}
    for sym in all_syms:
        bars5 = load_5m(sym, candle_dir)
        if len(bars5) < 500:
            continue
        d1 = agg_1d(bars5)
        if len(d1) < 60:
            continue
        closes = [float(b["c"]) for b in d1]
        packs[sym] = {
            "bars_5m": bars5,
            "bars_1d": d1,
            "closes": closes,
            "sma": rolling_sma(closes, args.sma_period),
            "by_t": {int(b["t"]): i for i, b in enumerate(d1)},
        }
        if len(packs) >= args.max_symbols:
            break

    symbols = sorted(packs.keys())
    print(f"smallcap universe={len(symbols)} tag={args.tag}", flush=True)
    if len(symbols) < 5:
        raise SystemExit("not enough smallcap candles")

    # Build shared calendar from union of daily timestamps in window
    all_ts = sorted(
        {
            int(b["t"])
            for pack in packs.values()
            for b in pack["bars_1d"]
            if start_ms <= int(b["t"]) <= end_ms
        }
    )
    if len(all_ts) < 10:
        raise SystemExit("empty calendar")

    cash = float(args.capital)
    # per symbol: units, cost_usd (total spent net of fees on buys still held)
    bag: Dict[str, dict] = {s: {"units": 0.0, "cost": 0.0} for s in symbols}
    buys: List[dict] = []
    sells: List[dict] = []
    curve: List[dict] = []
    invested_gross = 0.0
    next_buy_t = all_ts[0]
    ticket = args.capital / max(1, len(all_ts) // max(args.interval_days, 1))

    def mtm_at(t: int) -> Tuple[float, float]:
        hold = 0.0
        cost = 0.0
        for sym, b in bag.items():
            if b["units"] <= 0:
                continue
            idx = packs[sym]["by_t"].get(t)
            if idx is None:
                # nearest previous
                bars = packs[sym]["bars_1d"]
                px = float(bars[0]["c"])
                for bb in bars:
                    if int(bb["t"]) <= t:
                        px = float(bb["c"])
                    else:
                        break
            else:
                px = float(packs[sym]["bars_1d"][idx]["c"])
            hold += b["units"] * px
            cost += b["cost"]
        return hold, cost

    for t in all_ts:
        # --- sells first: profit-only ---
        for sym in symbols:
            b = bag[sym]
            if b["units"] <= 0:
                continue
            idx = packs[sym]["by_t"].get(t)
            if idx is None:
                continue
            px = float(packs[sym]["bars_1d"][idx]["c"])
            avg = b["cost"] / b["units"] if b["units"] else 0.0
            if avg <= 0:
                continue
            if px >= avg * (1.0 + args.min_profit_pct):
                gross = b["units"] * px
                net = gross * (1 - fee)
                pnl = net - b["cost"]
                sells.append(
                    {
                        "t": t,
                        "symbol": sym,
                        "price": px,
                        "avgCost": round(avg, 8),
                        "units": round(b["units"], 10),
                        "proceeds": round(net, 4),
                        "cost": round(b["cost"], 4),
                        "pnlUsd": round(pnl, 4),
                        "retPct": round((net / b["cost"] - 1) * 100, 2) if b["cost"] else 0.0,
                    }
                )
                cash += net
                b["units"] = 0.0
                b["cost"] = 0.0

        # --- scheduled buy ---
        if t >= next_buy_t and cash > 1:
            # eligible symbols with bar today + optional coin gate
            eligible = []
            for sym in symbols:
                idx = packs[sym]["by_t"].get(t)
                if idx is None:
                    continue
                if not args.no_coin_gate:
                    gate = evaluate_coin_at_entry(
                        sym,
                        packs[sym]["bars_5m"],
                        t,
                        min_quote_vol_24h=2_000_000,
                        min_age_days=30,
                        require_quality_coin=True,
                    )
                    if not gate.ok:
                        continue
                eligible.append(sym)
            if eligible:
                # dip boost: weight 2x if below SMA
                weights = []
                for sym in eligible:
                    idx = packs[sym]["by_t"][t]
                    px = float(packs[sym]["bars_1d"][idx]["c"])
                    sma = packs[sym]["sma"][idx]
                    w = args.dip_mult if (sma is not None and px < float(sma) and args.dip_mult > 1) else 1.0
                    weights.append((sym, w, px, idx))
                wsum = sum(w for _, w, _, _ in weights) or 1.0
                budget = min(cash, ticket)
                spent_round = 0.0
                for sym, w, px, idx in weights:
                    spend = budget * (w / wsum)
                    if spend < 1.0:
                        continue
                    spend = min(spend, cash - spent_round)
                    if spend < 1.0:
                        continue
                    net = spend * (1 - fee)
                    got = net / px
                    bag[sym]["units"] += got
                    bag[sym]["cost"] += spend  # cost basis uses cash outlay
                    spent_round += spend
                    invested_gross += spend
                    buys.append(
                        {
                            "t": t,
                            "symbol": sym,
                            "price": px,
                            "spendUsd": round(spend, 4),
                            "units": round(got, 10),
                            "weight": w,
                        }
                    )
                cash -= spent_round
            next_buy_t = t + args.interval_days * 86_400_000

        hold_mtm, hold_cost = mtm_at(t)
        eq = cash + hold_mtm
        curve.append(
            {
                "t": t,
                "equity": round(eq, 2),
                "cash": round(cash, 2),
                "holdMtm": round(hold_mtm, 2),
                "holdCost": round(hold_cost, 2),
                "openSymbols": sum(1 for b in bag.values() if b["units"] > 0),
            }
        )

    # final
    last_t = all_ts[-1]
    hold_mtm, hold_cost = mtm_at(last_t)
    equity = cash + hold_mtm
    peak = curve[0]["equity"] if curve else equity
    max_dd = 0.0
    for c in curve:
        peak = max(peak, c["equity"])
        max_dd = max(max_dd, peak - c["equity"])

    realized_pnl = sum(s["pnlUsd"] for s in sells)
    open_bags = [
        {
            "symbol": sym,
            "units": round(b["units"], 8),
            "cost": round(b["cost"], 2),
            "avgCost": round(b["cost"] / b["units"], 8) if b["units"] else None,
            "mtm": round(
                b["units"]
                * float(
                    packs[sym]["bars_1d"][
                        packs[sym]["by_t"].get(last_t, len(packs[sym]["bars_1d"]) - 1)
                    ]["c"]
                ),
                2,
            )
            if b["units"]
            else 0.0,
            "unrealizedPct": None,
        }
        for sym, b in bag.items()
        if b["units"] > 0
    ]
    for ob in open_bags:
        if ob["cost"] > 0:
            ob["unrealizedPct"] = round((ob["mtm"] / ob["cost"] - 1) * 100, 2)

    # never force-sold losers
    forced_sell_loss = 0
    sell_wins = sum(1 for s in sells if s["pnlUsd"] > 0)
    sell_loss = sum(1 for s in sells if s["pnlUsd"] <= 0)

    result = {
        "strategy": "strategy_05_dca_smallcap_profit_only",
        "tag": args.tag,
        "rules": {
            "universe": "smallcap_exclude_majors",
            "majorsExcluded": sorted(MAJORS),
            "sellOnlyInProfit": True,
            "minProfitPct": args.min_profit_pct,
            "neverSellAtLoss": True,
            "intervalDays": args.interval_days,
            "dipMult": args.dip_mult,
            "feeBps": args.fee_bps,
        },
        "capital": args.capital,
        "symbolsInBasket": len(symbols),
        "symbols": symbols,
        "buys": len(buys),
        "sells": len(sells),
        "sellWins": sell_wins,
        "sellLosses": sell_loss,
        "forcedSellLosses": forced_sell_loss,
        "investedGross": round(invested_gross, 2),
        "realizedPnlUsd": round(realized_pnl, 2),
        "cash": round(cash, 2),
        "openHoldingsMtm": round(hold_mtm, 2),
        "openHoldingsCost": round(hold_cost, 2),
        "endEquityMtm": round(equity, 2),
        "returnOnCapitalPct": round((equity / args.capital - 1) * 100, 2),
        "maxDrawdownUsd": round(max_dd, 2),
        "maxDrawdownPct": round(max_dd / peak * 100, 2) if peak else 0.0,
        "openBags": sorted(open_bags, key=lambda x: x["mtm"], reverse=True),
        "sellsSample": sells[:10] + (sells[-10:] if len(sells) > 20 else []),
        "generatedAt": datetime.now(timezone.utc).isoformat().replace("+00:00", "Z"),
    }

    stem = f"bt_{args.tag}"
    (OUT / f"{stem}.json").write_text(json.dumps(result, indent=2))
    with (OUT / f"{stem}_buys.jsonl").open("w") as fh:
        for b in buys:
            fh.write(json.dumps(b) + "\n")
    with (OUT / f"{stem}_sells.jsonl").open("w") as fh:
        for s in sells:
            fh.write(json.dumps(s) + "\n")

    lines = [
        f"# S05 — DCA عملات صغيرة · بيع عند الربح فقط ({args.tag})",
        "",
        f"- كون: **{len(symbols)}** عملة صغيرة (بدون BTC/ETH/SOL/BNB/…)",
        f"- شراء كل **{args.interval_days}** يوم · مضاعف تحت SMA: **{args.dip_mult}×**",
        f"- بيع فقط إذا السعر ≥ متوسط التكلفة + **{args.min_profit_pct*100:.1f}%**",
        f"- **ممنوع البيع خسارة** — المتبقي يُحسب MTM حتى نهاية النافذة",
        "",
        "## النتيجة",
        "",
        f"| مقياس | قيمة |",
        f"|---|---:|",
        f"| رأس مال | ${args.capital} |",
        f"| مشتريات | {len(buys)} |",
        f"| مبيعات (كلها ربح؟) | {len(sells)} (wins={sell_wins} losses={sell_loss}) |",
        f"| PnL محقّق | ${result['realizedPnlUsd']} |",
        f"| نقد متبقّي | ${result['cash']} |",
        f"| حيازات مفتوحة (تكلفة) | ${result['openHoldingsCost']} |",
        f"| حيازات مفتوحة (MTM) | ${result['openHoldingsMtm']} |",
        f"| نهاية MTM | **${result['endEquityMtm']}** ({result['returnOnCapitalPct']}%) |",
        f"| MaxDD | ${result['maxDrawdownUsd']} ({result['maxDrawdownPct']}%) |",
        "",
        f"### حيازات ما زالت مفتوحة (لم تُبع لأنها ليست في ربح كافٍ): **{len(open_bags)}**",
        "",
    ]
    if open_bags:
        lines += [
            "| رمز | تكلفة | MTM | غير محقّق% |",
            "|---|---:|---:|---:|",
        ]
        for ob in open_bags[:25]:
            lines.append(
                f"| {ob['symbol']} | {ob['cost']} | {ob['mtm']} | {ob['unrealizedPct']} |"
            )
        if len(open_bags) > 25:
            lines.append(f"| … | ({len(open_bags)-25} more) | | |")

    lines += [
        "",
        "## حكم",
        "",
        "هذه طبقة تراكم لعملات صغيرة مع صبر على الخاسر. ليست بديل إشارات S01.",
        "الحالة تبقى **EXPERIMENTAL** حتى يثبت العائد عبر أكثر من نظام سوق.",
        "",
    ]
    md = OUT / f"{stem}.md"
    md.write_text("\n".join(lines) + "\n")

    # update config
    CFG.parent.mkdir(parents=True, exist_ok=True)
    cfg = json.loads(CFG.read_text()) if CFG.exists() else {"id": "strategy_05_dca_spot"}
    cfg.update(
        {
            "id": "strategy_05_dca_spot",
            "nameAr": "الاستراتيجية الخامسة — DCA عملات صغيرة (بيع عند الربح فقط)",
            "nameEn": "Strategy 5 — Small-cap DCA (sell only in profit)",
            "status": "EXPERIMENTAL",
            "locked": False,
            "primaryRules": {
                "universe": "smallcap_exclude_majors",
                "sellOnlyInProfit": True,
                "minProfitPct": args.min_profit_pct,
                "neverSellAtLoss": True,
                "holdLosersIndefinitelyWithinWindow": True,
                "intervalDays": args.interval_days,
                "dipMultBelowSma": args.dip_mult,
            },
            "updatedAt": datetime.now(timezone.utc).strftime("%Y-%m-%d"),
        }
    )
    cfg.setdefault("artifacts", {})["smallcapProfitOnly"] = f"artifacts/backtests/dca_spot/{stem}.md"
    cfg["latestSmallcapRun"] = {
        "tag": args.tag,
        "endEquityMtm": result["endEquityMtm"],
        "returnOnCapitalPct": result["returnOnCapitalPct"],
        "sells": len(sells),
        "sellLosses": sell_loss,
        "openBags": len(open_bags),
        "realizedPnlUsd": result["realizedPnlUsd"],
    }
    CFG.write_text(json.dumps(cfg, indent=2) + "\n")
    (CFG.parent / "README.md").write_text(
        "\n".join(
            [
                "# Strategy 05 — Small-cap DCA (بيع عند الربح فقط)",
                "",
                "**الحالة:** EXPERIMENTAL",
                "",
                "## القواعد",
                "- لا شراء عملات كبيرة (BTC/ETH/SOL/BNB/…)",
                "- شراء دوري على عملات صغيرة",
                "- **لا بيع إلا عند الربح** (فوق متوسط التكلفة + هامش)",
                "- الخاسر يُحتفظ به (حتى لو بقي سنة كاملة في النافذة)",
                "",
                "```bash",
                "python3 scripts/dca_smallcap_profit_only_bt.py --days 365 --capital 3000",
                "```",
                "",
            ]
        )
        + "\n"
    )

    print(
        f"DONE equity=${result['endEquityMtm']} ret={result['returnOnCapitalPct']}% "
        f"sells={len(sells)} sellLoss={sell_loss} open={len(open_bags)} realized=${result['realizedPnlUsd']}",
        flush=True,
    )
    print(f"Saved {md}", flush=True)
    return 0


if __name__ == "__main__":
    raise SystemExit(main())

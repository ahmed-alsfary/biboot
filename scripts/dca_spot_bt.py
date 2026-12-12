#!/usr/bin/env python3
"""
Strategy 05 — Spot DCA (Dollar Cost Averaging).

Not a signal/WR strategy: evaluates accumulation vs lump-sum buy&hold.
Variants: weekly / daily / dip-boosted (2× when below SMA).

Usage:
  python3 scripts/dca_spot_bt.py --days 365
"""

from __future__ import annotations

import argparse
import json
import math
import sys
from datetime import datetime, timezone
from pathlib import Path
from typing import Dict, List, Optional, Tuple

REPO = Path(__file__).resolve().parents[1]
sys.path.insert(0, str(REPO / "scripts"))

from double_top_bottom_4h_bt import agg_1d  # noqa: E402
import double_top_bottom_4h_bt as dtb4  # noqa: E402

OUT = REPO / "artifacts" / "backtests" / "dca_spot"
OUT.mkdir(parents=True, exist_ok=True)
CFG = REPO / "artifacts" / "strategies" / "05_dca_spot" / "config.json"

DEFAULT_SYMBOLS = ["BTCUSDT", "ETHUSDT", "SOLUSDT", "BNBUSDT"]
FEE_BPS = 10.0  # taker-ish spot proxy per buy (one-way); sell at end also charged


def load_5m_from(symbol: str, candle_dir: Optional[Path] = None) -> List[dict]:
    path = (candle_dir or dtb4.CACHE) / f"{symbol}.json"
    if not path.exists():
        return []
    return json.loads(path.read_text()).get("bars") or []


def rolling_sma(closes: List[float], period: int) -> List[Optional[float]]:
    out: List[Optional[float]] = [None] * len(closes)
    for i in range(period - 1, len(closes)):
        out[i] = sum(closes[i - period + 1 : i + 1]) / period
    return out


def equity_stats(curve: List[Tuple[int, float]], capital_deployed_series: List[float]) -> dict:
    if not curve:
        return {"endEquity": 0.0, "maxDrawdownUsd": 0.0, "maxDrawdownPct": 0.0}
    peak = curve[0][1]
    max_dd = 0.0
    max_dd_pct = 0.0
    for i, (_t, eq) in enumerate(curve):
        peak = max(peak, eq)
        dd = peak - eq
        max_dd = max(max_dd, dd)
        if peak > 0:
            max_dd_pct = max(max_dd_pct, dd / peak * 100)
    end = curve[-1][1]
    invested = capital_deployed_series[-1] if capital_deployed_series else 0.0
    return {
        "endEquity": round(end, 2),
        "invested": round(invested, 2),
        "pnlUsd": round(end - invested, 2),
        "returnOnInvestedPct": round((end / invested - 1) * 100, 2) if invested else 0.0,
        "maxDrawdownUsd": round(max_dd, 2),
        "maxDrawdownPct": round(max_dd_pct, 2),
    }


def run_dca(
    bars_1d: List[dict],
    *,
    capital: float,
    mode: str,
    interval_days: int,
    buy_usd: Optional[float],
    sma_period: int,
    dip_mult: float,
    fee_bps: float,
    start_ms: int,
    end_ms: int,
) -> dict:
    """
    modes:
      lump_sum — deploy all on first bar in window
      fixed — buy fixed USD every interval_days (until capital runs out)
      dip_boost — base buy; ×dip_mult when close < SMA
    """
    fee = fee_bps / 10000.0
    closes = [float(b["c"]) for b in bars_1d]
    sma = rolling_sma(closes, sma_period)

    # window indices
    idxs = [i for i, b in enumerate(bars_1d) if start_ms <= int(b["t"]) <= end_ms]
    if len(idxs) < 5:
        return {"error": "insufficient bars", "buys": 0}

    cash = capital
    units = 0.0
    buys: List[dict] = []
    curve: List[Tuple[int, float]] = []
    invested_series: List[float] = []
    invested = 0.0
    next_buy_i = idxs[0]

    # schedule amount
    n_slots = max(1, len(idxs) // max(interval_days, 1))
    ticket = buy_usd if buy_usd and buy_usd > 0 else capital / max(n_slots, 1)

    for i in idxs:
        t = int(bars_1d[i]["t"])
        px = float(bars_1d[i]["c"])
        # mark-to-market
        eq = cash + units * px
        curve.append((t, eq))
        invested_series.append(invested)

        do_buy = False
        mult = 1.0
        if mode == "lump_sum":
            if i == idxs[0] and cash > 1:
                do_buy = True
                spend = cash
            else:
                spend = 0.0
        else:
            if i >= next_buy_i and cash > 1:
                do_buy = True
                if mode == "dip_boost" and sma[i] is not None and px < float(sma[i]):
                    mult = dip_mult
                spend = min(cash, ticket * mult)
                next_buy_i = i + interval_days
            else:
                spend = 0.0

        if do_buy and spend > 1:
            # fee on notional
            net = spend * (1 - fee)
            got = net / px
            units += got
            cash -= spend
            invested += spend
            buys.append(
                {
                    "t": t,
                    "price": px,
                    "spendUsd": round(spend, 4),
                    "units": round(got, 10),
                    "mult": mult,
                    "belowSma": bool(sma[i] is not None and px < float(sma[i])),
                }
            )

    # final mark + optional liquidate for realized end (we keep MTM; also report if sold)
    last_i = idxs[-1]
    last_px = float(bars_1d[last_i]["c"])
    last_t = int(bars_1d[last_i]["t"])
    mtm = cash + units * last_px
    # sell all at end with fee (realized path)
    proceeds = units * last_px * (1 - fee)
    realized = cash + proceeds

    avg_buy = (sum(b["spendUsd"] for b in buys) / sum(b["units"] for b in buys)) if buys and sum(b["units"] for b in buys) else None
    st = equity_stats(curve + [(last_t, mtm)], invested_series + [invested])
    st_realized = {
        "endEquity": round(realized, 2),
        "invested": round(invested, 2),
        "pnlUsd": round(realized - invested, 2),
        "returnOnInvestedPct": round((realized / invested - 1) * 100, 2) if invested else 0.0,
    }
    return {
        "mode": mode,
        "intervalDays": interval_days,
        "ticketUsd": round(ticket, 2),
        "buys": len(buys),
        "units": round(units, 8),
        "avgBuyPrice": round(avg_buy, 4) if avg_buy else None,
        "lastPrice": last_px,
        "cashLeft": round(cash, 2),
        "mtm": st,
        "realizedSellEnd": st_realized,
        "buyLog": buys,
        "priceChangePct": round((last_px / float(bars_1d[idxs[0]]["c"]) - 1) * 100, 2),
    }


def month_buckets(buys: List[dict], mtm_curve_unused=None) -> List[dict]:
    by_m: Dict[str, List[dict]] = {}
    for b in buys:
        mk = datetime.fromtimestamp(b["t"] / 1000, tz=timezone.utc).strftime("%Y-%m")
        by_m.setdefault(mk, []).append(b)
    rows = []
    for m in sorted(by_m):
        xs = by_m[m]
        rows.append(
            {
                "month": m,
                "buys": len(xs),
                "spent": round(sum(x["spendUsd"] for x in xs), 2),
                "avgPrice": round(
                    sum(x["spendUsd"] for x in xs) / sum(x["units"] for x in xs), 4
                )
                if sum(x["units"] for x in xs)
                else None,
            }
        )
    return rows


def main() -> int:
    ap = argparse.ArgumentParser()
    ap.add_argument("--days", type=int, default=365)
    ap.add_argument("--capital", type=float, default=3000.0)
    ap.add_argument("--symbols", default=",".join(DEFAULT_SYMBOLS))
    ap.add_argument("--fee-bps", type=float, default=FEE_BPS)
    ap.add_argument(
        "--candle-dir",
        default="",
        help="Override 5m candle dir (e.g. artifacts/backtests/candles_pre2026/5m)",
    )
    ap.add_argument("--tag", default="")
    ap.add_argument("--start", default="", help="UTC date YYYY-MM-DD optional")
    ap.add_argument("--end", default="", help="UTC date YYYY-MM-DD optional")
    args = ap.parse_args()

    symbols = [s.strip().upper() for s in args.symbols.split(",") if s.strip()]
    candle_dir = Path(args.candle_dir) if args.candle_dir else None
    if args.start and args.end:
        start_ms = int(datetime.fromisoformat(args.start).replace(tzinfo=timezone.utc).timestamp() * 1000)
        end_ms = int(
            datetime.fromisoformat(args.end).replace(tzinfo=timezone.utc).timestamp() * 1000
            + 86_400_000
            - 1
        )
    else:
        end_ms = int(datetime.now(timezone.utc).timestamp() * 1000)
        start_ms = end_ms - args.days * 86_400_000
    run_tag = args.tag or f"{args.days}d"

    variants = [
        dict(tag="lump_sum", mode="lump_sum", interval_days=1, buy_usd=None, sma_period=50, dip_mult=1.0),
        dict(tag="daily", mode="fixed", interval_days=1, buy_usd=None, sma_period=50, dip_mult=1.0),
        dict(tag="weekly", mode="fixed", interval_days=7, buy_usd=None, sma_period=50, dip_mult=1.0),
        dict(tag="monthly", mode="fixed", interval_days=30, buy_usd=None, sma_period=50, dip_mult=1.0),
        dict(tag="weekly_dip2x", mode="dip_boost", interval_days=7, buy_usd=None, sma_period=50, dip_mult=2.0),
        dict(tag="daily_dip2x", mode="dip_boost", interval_days=1, buy_usd=None, sma_period=50, dip_mult=2.0),
    ]

    per_symbol = {}
    for sym in symbols:
        bars_5m = load_5m_from(sym, candle_dir)
        if not bars_5m:
            print(f"skip {sym}: no candles", flush=True)
            continue
        bars_1d = agg_1d(bars_5m)
        print(f"===== {sym} tag={run_tag} bars1d={len(bars_1d)} =====", flush=True)
        rows = []
        for v in variants:
            r = run_dca(
                bars_1d,
                capital=args.capital,
                mode=v["mode"],
                interval_days=v["interval_days"],
                buy_usd=v["buy_usd"],
                sma_period=v["sma_period"],
                dip_mult=v["dip_mult"],
                fee_bps=args.fee_bps,
                start_ms=start_ms,
                end_ms=end_ms,
            )
            if r.get("error"):
                print(f"  {v['tag']}: {r['error']}", flush=True)
                continue
            row = {
                "tag": v["tag"],
                **{k: r[k] for k in r if k != "buyLog"},
                "months": month_buckets(r["buyLog"]),
            }
            rows.append(row)
            m = r["mtm"]
            print(
                f"  [{v['tag']}] buys={r['buys']} invested=${m['invested']} "
                f"MTM=${m['endEquity']} ret={m['returnOnInvestedPct']}% "
                f"DD={m['maxDrawdownPct']}% avgBuy={r['avgBuyPrice']} last={r['lastPrice']}",
                flush=True,
            )
            # write per-variant detail
            (OUT / f"bt_{run_tag}_{sym}_{v['tag']}.json").write_text(
                json.dumps(
                    {
                        "symbol": sym,
                        **row,
                        "buyLog": r["buyLog"][-20:],
                        "generatedAt": datetime.now(timezone.utc).isoformat(),
                    },
                    indent=2,
                )
            )
        # rank by MTM return
        ranked = sorted(rows, key=lambda x: x["mtm"]["returnOnInvestedPct"], reverse=True)
        per_symbol[sym] = {
            "priceChangePct": rows[0]["priceChangePct"] if rows else None,
            "ranked": ranked,
            "best": ranked[0] if ranked else None,
            "vsLumpSum": None,
        }
        lump = next((x for x in rows if x["tag"] == "lump_sum"), None)
        best_dca = next((x for x in ranked if x["tag"] != "lump_sum"), None)
        if lump and best_dca:
            per_symbol[sym]["vsLumpSum"] = {
                "bestDcaTag": best_dca["tag"],
                "bestDcaRet": best_dca["mtm"]["returnOnInvestedPct"],
                "lumpRet": lump["mtm"]["returnOnInvestedPct"],
                "dcaEdgePctPts": round(
                    best_dca["mtm"]["returnOnInvestedPct"] - lump["mtm"]["returnOnInvestedPct"], 2
                ),
            }

    # equal-weight basket: average returns across symbols for each tag
    tags = [v["tag"] for v in variants]
    basket = []
    for tag in tags:
        rets = []
        dds = []
        for sym, pack in per_symbol.items():
            row = next((x for x in pack["ranked"] if x["tag"] == tag), None)
            if row:
                rets.append(row["mtm"]["returnOnInvestedPct"])
                dds.append(row["mtm"]["maxDrawdownPct"])
        if rets:
            basket.append(
                {
                    "tag": tag,
                    "avgReturnPct": round(sum(rets) / len(rets), 2),
                    "avgMaxDDPct": round(sum(dds) / len(dds), 2),
                    "symbols": len(rets),
                }
            )
    basket_ranked = sorted(basket, key=lambda x: x["avgReturnPct"], reverse=True)

    report = {
        "strategy": "strategy_05_dca_spot",
        "days": args.days,
        "capital": args.capital,
        "feeBpsPerSide": args.fee_bps,
        "symbols": symbols,
        "note": "DCA is accumulation — WR>50 gate does not apply; compare return vs lump_sum and MaxDD.",
        "perSymbol": {
            sym: {
                "priceChangePct": pack["priceChangePct"],
                "vsLumpSum": pack["vsLumpSum"],
                "ranked": [
                    {
                        "tag": r["tag"],
                        "buys": r["buys"],
                        "invested": r["mtm"]["invested"],
                        "mtmEnd": r["mtm"]["endEquity"],
                        "returnPct": r["mtm"]["returnOnInvestedPct"],
                        "maxDDPct": r["mtm"]["maxDrawdownPct"],
                        "avgBuy": r["avgBuyPrice"],
                        "realizedEnd": r["realizedSellEnd"]["endEquity"],
                        "realizedRetPct": r["realizedSellEnd"]["returnOnInvestedPct"],
                    }
                    for r in pack["ranked"]
                ],
            }
            for sym, pack in per_symbol.items()
        },
        "basketAvg": basket_ranked,
        "generatedAt": datetime.now(timezone.utc).isoformat().replace("+00:00", "Z"),
    }
    report["runTag"] = run_tag
    report["candleDir"] = str(candle_dir) if candle_dir else str(dtb4.CACHE)
    report["window"] = {"startMs": start_ms, "endMs": end_ms}
    (OUT / f"bt_{run_tag}_dca_summary.json").write_text(json.dumps(report, indent=2))

    lines = [
        f"# S05 — DCA Spot · {run_tag}",
        "",
        f"رأس مال **${args.capital}** · رسوم **{args.fee_bps} bps**/جهة · رموز: {', '.join(symbols)}",
        f"نافذة: `{args.start or 'now-days'}` → `{args.end or 'now'}` · candles: `{report['candleDir']}`",
        "",
        "> DCA تراكمي (ليس إشارات). المقارنة العادلة: **مقابل lump-sum** وليس WR.",
        "",
        "## سلة متوسط العائد (MTM)",
        "",
        "| الترتيب | Variant | متوسط عائد% | متوسط MaxDD% |",
        "|---:|---|---:|---:|",
    ]
    for i, b in enumerate(basket_ranked, 1):
        lines.append(f"| {i} | {b['tag']} | {b['avgReturnPct']} | {b['avgMaxDDPct']} |")

    for sym, pack in per_symbol.items():
        lines += [
            "",
            f"## {sym} (تغيّر السعر {pack['priceChangePct']}%)",
            "",
            "| Variant | مشتريات | مستثمر $ | نهاية MTM $ | عائد% | MaxDD% | متوسط شراء |",
            "|---|---:|---:|---:|---:|---:|---:|",
        ]
        for r in pack["ranked"]:
            m = r["mtm"]
            lines.append(
                f"| {r['tag']} | {r['buys']} | {m['invested']} | {m['endEquity']} | "
                f"{m['returnOnInvestedPct']} | {m['maxDrawdownPct']} | {r['avgBuyPrice']} |"
            )
        vs = pack.get("vsLumpSum")
        if vs:
            edge = vs["dcaEdgePctPts"]
            lines.append(
                f"\nأفضل DCA **{vs['bestDcaTag']}** ({vs['bestDcaRet']}%) مقابل lump-sum "
                f"({vs['lumpRet']}%) → فرق **{edge:+}** نقطة مئوية."
            )

    best_b = basket_ranked[0] if basket_ranked else None
    lines += [
        "",
        "## حكم أولي",
        "",
    ]
    if best_b:
        lines.append(
            f"أفضل متوسط سلة: **{best_b['tag']}** بعائد **{best_b['avgReturnPct']}%** "
            f"(MaxDD≈{best_b['avgMaxDDPct']}%). الحالة: **EXPERIMENTAL** — يحتاج فحص pre-2026 قبل أي ترقية."
        )
    lines.append("")
    path = OUT / f"bt_{run_tag}_dca_summary.md"
    path.write_text("\n".join(lines) + "\n")

    # write/update strategy config only for primary year run
    CFG.parent.mkdir(parents=True, exist_ok=True)
    if run_tag in ("365d", "year2026") or not args.tag:
        prev = json.loads(CFG.read_text()) if CFG.exists() else {}
        cfg = {
            "id": "strategy_05_dca_spot",
            "nameAr": "الاستراتيجية الخامسة — شراء دوري (DCA)",
            "nameEn": "Strategy 5 — Spot DCA",
            "locked": False,
            "status": "EXPERIMENTAL",
            "objective": "Accumulate spot via scheduled buys; compare to lump-sum buy&hold",
            "gateNote": "WR>50 does not apply — evaluate return vs lump_sum, MaxDD, and fee drag",
            "capital": args.capital,
            "feeBpsPerSide": args.fee_bps,
            "symbolsDefault": symbols,
            "variants": [v["tag"] for v in variants],
            "artifacts": {
                "summary": f"artifacts/backtests/dca_spot/bt_{run_tag}_dca_summary.md",
                "outDir": "artifacts/backtests/dca_spot",
            },
            "updatedAt": datetime.now(timezone.utc).strftime("%Y-%m-%d"),
            "basketBest": best_b,
            "yearEvidence_note": "See summary md; per-symbol ranked variants",
            "holdouts": prev.get("holdouts") or {},
        }
        CFG.write_text(json.dumps(cfg, indent=2) + "\n")
    elif CFG.exists():
        cfg = json.loads(CFG.read_text())
        cfg.setdefault("holdouts", {})[run_tag] = {
            "summary": f"artifacts/backtests/dca_spot/bt_{run_tag}_dca_summary.md",
            "basketBest": best_b,
        }
        cfg["updatedAt"] = datetime.now(timezone.utc).strftime("%Y-%m-%d")
        CFG.write_text(json.dumps(cfg, indent=2) + "\n")
    (CFG.parent / "README.md").write_text(
        "\n".join(
            [
                "# Strategy 05 — Spot DCA",
                "",
                "**الحالة:** EXPERIMENTAL",
                "",
                "شراء دوري بمبلغ ثابت (يومي/أسبوعي/شهري) أو مضاعفة الشراء تحت SMA50.",
                "المعيار: العائد وMaxDD مقابل **lump-sum**، وليس Win Rate.",
                "",
                "```bash",
                "python3 scripts/dca_spot_bt.py --days 365 --capital 3000",
                "```",
                "",
            ]
        )
        + "\n"
    )

    # update RULES table lightly
    rules = REPO / "artifacts" / "strategies" / "RULES.md"
    if rules.exists():
        txt = rules.read_text()
        if "05 DCA" not in txt and "strategy_05" not in txt:
            if "| 02 Market Making |" in txt:
                txt = txt.replace(
                    "| 02 Market Making | EXPERIMENTAL | نموذج مختلف (ليس WR إشارات) |",
                    "| 02 Market Making | EXPERIMENTAL | نموذج مختلف (ليس WR إشارات) |\n"
                    "| 05 Spot DCA | EXPERIMENTAL | تراكمي — يُقارن بـ lump-sum لا WR |",
                )
                # also fix S03 line if stale
                rules.write_text(txt)

    print(f"Saved {path}", flush=True)
    return 0


if __name__ == "__main__":
    raise SystemExit(main())

#!/usr/bin/env python3
"""
Year backtest: Double Top/Bottom on H1 (same logic as H4 BEST, wall-clock scaled).

Entry: quality retest-only + coin gate + TP×2.5 pattern
Manage: D3A-10-09 (arm@1.0R, trail 0.9×ATR14) — also reports baseline BE@1.2 for ref
Sizing: fixed $300 ticket + compound 10% of live equity

H1 bar-count scales (~×4 vs H4 wall-clock):
  min_sep 12, max_sep 192, max_after_i2 96, retest_bars 40

Usage:
  python3 scripts/dtb_h1_year_bt.py --all-cache --days 365
"""

from __future__ import annotations

import argparse
import json
import sys
from collections import Counter, defaultdict
from datetime import datetime, timezone
from pathlib import Path
from typing import Dict, List, Optional, Tuple

REPO = Path(__file__).resolve().parents[1]
sys.path.insert(0, str(REPO / "scripts"))

from double_top_bottom_4h_bt import (  # noqa: E402
    agg_1h,
    detect_double_bottom,
    detect_double_top,
    find_swings,
    load_5m,
    load_universe,
    resolve_quality_entry,
)
from dtb_coin_quality import evaluate_coin_at_entry  # noqa: E402
from dtb_manage_bakeoff import TRAIL_SPECS, simulate_mode, wilder_atr  # noqa: E402

OUT = REPO / "artifacts" / "backtests" / "double_tb_1h"
OUT.mkdir(parents=True, exist_ok=True)

# Wall-clock parity with H4 defaults (H4 bars × 4)
MIN_SEP = 12
MAX_SEP = 192
MAX_AFTER_I2 = 96
# Keep swing-pair search depth similar to H4 (count of recent swings, not hours)
SWING_LOOKBACK = 12
RETEST_BARS = 40
MIN_BARS = 160
SCAN_START = 60


def month_key(ms: int) -> str:
    return datetime.fromtimestamp(ms / 1000, tz=timezone.utc).strftime("%Y-%m")


def collect_entries(
    symbol: str,
    bars_1h: List[dict],
    bars_5m: List[dict],
    *,
    start_ms: int,
    end_ms: int,
    tol: float,
    sl_buffer: float,
    tp_mult: float,
    rr_fallback: float,
    min_rr: float,
    retest_only: bool,
    coin_gate: bool,
    min_quote_vol_24h: float,
    min_age_days: float,
    require_quality_coin: bool,
) -> List[dict]:
    if len(bars_1h) < MIN_BARS:
        return []
    highs, lows = find_swings(bars_1h)
    entries: List[dict] = []
    cool_until = -1
    used: set = set()

    for i in range(SCAN_START, len(bars_1h) - 2):
        t = int(bars_1h[i]["t"])
        if t < start_ms or t > end_ms:
            continue
        if i < cool_until:
            continue
        det_kw = dict(
            tol=tol,
            min_sep=MIN_SEP,
            max_sep=MAX_SEP,
            max_after_i2=MAX_AFTER_I2,
            swing_lookback=SWING_LOOKBACK,
        )
        sig = detect_double_bottom(bars_1h, i, lows, **det_kw) or detect_double_top(
            bars_1h, i, highs, **det_kw
        )
        if not sig:
            continue
        key = (sig["pattern"], sig["i1"], sig["i2"])
        if key in used:
            continue

        resolved = resolve_quality_entry(
            bars_1h, sig, retest_bars=RETEST_BARS, retest_only=retest_only
        )
        if not resolved:
            continue
        entry_i, entry, entry_mode = resolved
        if int(bars_1h[entry_i]["t"]) > end_ms:
            continue

        if coin_gate:
            gate = evaluate_coin_at_entry(
                symbol,
                bars_5m,
                int(bars_1h[entry_i]["t"]),
                min_quote_vol_24h=min_quote_vol_24h,
                min_age_days=min_age_days,
                require_quality_coin=require_quality_coin,
            )
            if not gate.ok:
                continue

        neck = float(sig["neck"])
        height = float(sig["height"])
        if sig["side"] == "long":
            stop = float(sig["trough"]) * (1 - sl_buffer)
            if entry_mode == "retest":
                stop = min(stop, float(bars_1h[entry_i]["l"]) * (1 - sl_buffer))
            take = neck + height * tp_mult
            if take <= entry:
                take = entry + rr_fallback * (entry - stop)
            if take <= entry or stop >= entry:
                continue
        else:
            stop = float(sig["peak"]) * (1 + sl_buffer)
            if entry_mode == "retest":
                stop = max(stop, float(bars_1h[entry_i]["h"]) * (1 + sl_buffer))
            take = neck - height * tp_mult
            if take >= entry:
                take = entry - rr_fallback * (stop - entry)
            if take >= entry or stop <= entry:
                continue

        risk = abs(entry - stop)
        reward = abs(take - entry)
        if risk / entry > 0.05:
            if sig["side"] == "long":
                stop = entry * (1 - 0.035)
                take = max(take, entry + rr_fallback * (entry - stop))
            else:
                stop = entry * (1 + 0.035)
                take = min(take, entry - rr_fallback * (stop - entry))
            risk = abs(entry - stop)
            reward = abs(take - entry)
        if risk <= 0 or reward / risk < min_rr:
            continue
        if abs(entry - neck) / max(height, 1e-12) > 0.45:
            continue

        entries.append(
            {
                "symbol": symbol,
                "side": sig["side"],
                "pattern": f"{sig['pattern']}:{entry_mode}",
                "t_entry": int(bars_1h[entry_i]["t"]),
                "entry_i": entry_i,
                "entry": entry,
                "stop": stop,
                "take": take,
            }
        )
        used.add(key)
        # provisional cool-down until we know hold; use 6h min (~6 bars) placeholder
        cool_until = entry_i + 6
    return entries


def summarize_fills(fills: List[dict], capital: float) -> dict:
    n = len(fills)
    wins = sum(1 for f in fills if f["pnl_usd"] > 0)
    losses = sum(1 for f in fills if f["pnl_usd"] < 0)
    gp = sum(f["pnl_usd"] for f in fills if f["pnl_usd"] > 0)
    gl = abs(sum(f["pnl_usd"] for f in fills if f["pnl_usd"] < 0))
    pnl = sum(f["pnl_usd"] for f in fills)
    pf = gp / gl if gl > 1e-9 else (999.0 if gp > 0 else 0.0)
    eq = capital
    peak = capital
    max_dd = 0.0
    for f in sorted(fills, key=lambda x: (x["t_exit"], x["t_entry"], x["symbol"])):
        eq += f["pnl_usd"]
        if eq > peak:
            peak = eq
        max_dd = max(max_dd, peak - eq)
    oc = Counter(f["outcome"] for f in fills)
    return {
        "trades": n,
        "wins": wins,
        "losses": losses,
        "flats": n - wins - losses,
        "winRate": round(wins / n * 100, 2) if n else 0,
        "profitFactor": round(pf, 3),
        "pnlUsd": round(pnl, 2),
        "endEquity": round(capital + pnl, 2),
        "avgR": round(sum(f["pnl_r"] for f in fills) / n, 3) if n else 0,
        "avgHoldBars": round(sum(f["bars_held"] for f in fills) / n, 2) if n else 0,
        "maxDrawdownUsd": round(max_dd, 2),
        "maxDrawdownPct": round(max_dd / peak * 100, 2) if peak else 0,
        "outcomes": dict(oc),
        "expectancyUsd": round(pnl / n, 3) if n else 0,
    }


def compound_replay(probes: List[dict], capital: float, risk_frac: float) -> Tuple[List[dict], dict]:
    equity = capital
    peak_eq = equity
    max_dd = 0.0
    open_trades: List[dict] = []
    fills: List[dict] = []
    max_concurrent = 0

    def close_due(before_ms: int) -> None:
        nonlocal equity, peak_eq, max_dd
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

    for p in sorted(probes, key=lambda x: (x["t_entry"], x["t_exit"], x["symbol"])):
        close_due(p["t_entry"])
        notional = max(10.0, equity * risk_frac)
        trade = {
            **{k: p[k] for k in p if k != "pnl_per_usd"},
            "notional": round(notional, 4),
            "pnl_usd": p["pnl_per_usd"] * notional,
            "equity_at_entry": round(equity, 4),
        }
        open_trades.append(trade)
        max_concurrent = max(max_concurrent, len(open_trades))
    if open_trades:
        close_due(max(t["t_exit"] for t in open_trades))

    fills.sort(key=lambda x: (x["t_exit"], x["t_entry"], x["symbol"]))
    by_m: Dict[str, List[dict]] = defaultdict(list)
    for f in fills:
        by_m[month_key(f["t_exit"])].append(f)
    months = []
    eq = capital
    month_start: Dict[str, float] = {}
    for f in fills:
        mk = month_key(f["t_exit"])
        if mk not in month_start:
            month_start[mk] = eq
        eq += f["pnl_usd"]
    for mk in sorted(by_m):
        rows = by_m[mk]
        m_pnl = sum(f["pnl_usd"] for f in rows)
        wins = sum(1 for f in rows if f["pnl_usd"] > 0)
        losses = sum(1 for f in rows if f["pnl_usd"] < 0)
        oc = Counter(f["outcome"] for f in rows)
        start_e = month_start[mk]
        months.append(
            {
                "month": mk,
                "trades": len(rows),
                "wins": wins,
                "losses": losses,
                "winRate": round(wins / len(rows) * 100, 1),
                "pnlUsd": round(m_pnl, 2),
                "avgNotional": round(sum(f["notional"] for f in rows) / len(rows), 2),
                "startEquity": round(start_e, 2),
                "endEquity": round(start_e + m_pnl, 2),
                "outcomes": dict(oc),
            }
        )
    meta = {
        "endEquity": round(equity, 2),
        "pnlTotal": round(equity - capital, 2),
        "maxDrawdownUsd": round(max_dd, 2),
        "maxDrawdownPct": round(max_dd / peak_eq * 100, 2) if peak_eq else 0,
        "maxConcurrentOpens": max_concurrent,
        "months": months,
    }
    return fills, meta


def main() -> int:
    ap = argparse.ArgumentParser()
    ap.add_argument("--days", type=int, default=365)
    ap.add_argument("--capital", type=float, default=3000.0)
    ap.add_argument("--risk-frac", type=float, default=0.10)
    ap.add_argument("--all-cache", action="store_true", default=True)
    ap.add_argument("--tol", type=float, default=0.018)
    ap.add_argument("--sl-buffer", type=float, default=0.003)
    ap.add_argument("--tp-mult", type=float, default=2.5)
    ap.add_argument("--rr-fallback", type=float, default=2.5)
    ap.add_argument("--min-rr", type=float, default=1.2)
    ap.add_argument("--manage", default="D3A-10-09")
    ap.add_argument("--min-quote-vol-24h", type=float, default=5_000_000.0)
    ap.add_argument("--min-age-days", type=float, default=30.0)
    args = ap.parse_args()
    mode = args.manage.strip().upper()
    if mode not in TRAIL_SPECS:
        raise SystemExit(f"unknown manage mode {mode}")

    symbols = load_universe(all_cache=True)
    btc = load_5m("BTCUSDT")
    if not btc:
        raise SystemExit("BTCUSDT cache missing")
    end_ms = int(btc[-1]["t"])
    start_ms = end_ms - args.days * 24 * 3600 * 1000
    warmup_ms = start_ms - 45 * 24 * 3600 * 1000
    notional = args.capital * args.risk_frac
    arm, atr_m = TRAIL_SPECS[mode]

    print(
        f"=== DT/DB H1 · {len(symbols)} coins · {args.days}d · "
        f"retest+gate · TP×{args.tp_mult:g} · manage {mode} "
        f"(arm@{arm}R · {atr_m}×ATR14) · ticket ${notional:.0f} ===",
        flush=True,
    )
    print(
        f"window UTC {datetime.fromtimestamp(start_ms/1000, tz=timezone.utc).date()} → "
        f"{datetime.fromtimestamp(end_ms/1000, tz=timezone.utc).date()}",
        flush=True,
    )
    print(
        f"H1 scale: min_sep={MIN_SEP} max_sep={MAX_SEP} "
        f"max_after_i2={MAX_AFTER_I2} retest_bars={RETEST_BARS} "
        f"swing_lookback={SWING_LOOKBACK}",
        flush=True,
    )

    cache1: Dict[str, List[dict]] = {}
    atr_cache: Dict[str, List[float]] = {}
    raw_entries: List[dict] = []
    skipped = 0

    for n_done, sym in enumerate(symbols, 1):
        bars5 = load_5m(sym)
        if not bars5:
            skipped += 1
            continue
        bars5 = [b for b in bars5 if int(b["t"]) >= warmup_ms]
        bars1 = agg_1h(bars5)
        cache1[sym] = bars1
        atr_cache[sym] = wilder_atr(bars1) if bars1 else []
        ents = collect_entries(
            sym,
            bars1,
            bars5,
            start_ms=start_ms,
            end_ms=end_ms,
            tol=args.tol,
            sl_buffer=args.sl_buffer,
            tp_mult=args.tp_mult,
            rr_fallback=args.rr_fallback,
            min_rr=args.min_rr,
            retest_only=True,
            coin_gate=True,
            min_quote_vol_24h=args.min_quote_vol_24h,
            min_age_days=args.min_age_days,
            require_quality_coin=True,
        )
        raw_entries.extend(ents)
        if n_done % 50 == 0:
            print(f"… scanned {n_done}/{len(symbols)} · entries so far {len(raw_entries)}", flush=True)

    print(f"Collected {len(raw_entries)} H1 entries · skipped symbols {skipped}")

    # Simulate manage with unit notional; one open trade per symbol at a time
    raw_entries.sort(key=lambda x: (x["t_entry"], x["symbol"]))
    busy_until: Dict[str, int] = {}
    probes: List[dict] = []
    for e in raw_entries:
        sym = e["symbol"]
        if e["t_entry"] < busy_until.get(sym, 0):
            continue
        bars = cache1.get(sym) or []
        if not bars:
            continue
        mf = simulate_mode(
            mode,
            bars,
            e["entry_i"],
            e["side"],
            e["entry"],
            e["stop"],
            e["take"],
            atr=atr_cache.get(sym),
            notional=1.0,
        )
        if not mf:
            continue
        probes.append(
            {
                "symbol": sym,
                "side": e["side"],
                "pattern": e["pattern"],
                "t_entry": mf.t_entry,
                "t_exit": mf.t_exit,
                "outcome": mf.outcome,
                "pnl_per_usd": mf.pnl_usd,
                "pnl_r": mf.pnl_r,
                "bars_held": mf.bars_held,
                "entry": e["entry"],
                "stop": e["stop"],
                "take": e["take"],
                "exit": mf.exit,
            }
        )
        busy_until[sym] = mf.t_exit
    print(f"After per-symbol non-overlap: {len(probes)} managed trades")

    # Fixed ticket
    fixed_fills = []
    for p in probes:
        fixed_fills.append(
            {
                **p,
                "notional": notional,
                "pnl_usd": p["pnl_per_usd"] * notional,
            }
        )
    fixed = summarize_fills(fixed_fills, args.capital)

    # Compound
    comp_fills, comp_meta = compound_replay(probes, args.capital, args.risk_frac)
    comp_sum = summarize_fills(comp_fills, args.capital)
    # override DD/end with event-based compound meta (accounts for sizing path)
    comp_sum["endEquity"] = comp_meta["endEquity"]
    comp_sum["pnlUsd"] = comp_meta["pnlTotal"]
    comp_sum["maxDrawdownUsd"] = comp_meta["maxDrawdownUsd"]
    comp_sum["maxDrawdownPct"] = comp_meta["maxDrawdownPct"]

    payload = {
        "strategy": "double_top_bottom_1h_swing",
        "timeframe": "1h",
        "manage": mode,
        "triggerR": arm,
        "atrMult": atr_m,
        "retestOnly": True,
        "coinGate": True,
        "tpMult": args.tp_mult,
        "days": args.days,
        "capital": args.capital,
        "riskFrac": args.risk_frac,
        "symbols": len(symbols),
        "skipped": skipped,
        "entries": len(raw_entries),
        "h1Scale": {
            "minSep": MIN_SEP,
            "maxSep": MAX_SEP,
            "maxAfterI2": MAX_AFTER_I2,
            "retestBars": RETEST_BARS,
        },
        "fixedTicket": fixed,
        "compound": {**comp_sum, "maxConcurrentOpens": comp_meta["maxConcurrentOpens"], "months": comp_meta["months"]},
        "compareH4_D3A1009": {
            "note": "H4 BEST entries + D3A-10-09 compound from prior run",
            "trades": 2302,
            "fixedPnl": 8367.61,
            "compoundEnd": 41920.03,
        },
        "updatedAt": datetime.now(timezone.utc).isoformat(),
    }

    tag = f"bt_{args.days}d_H1_{mode.replace('-', '')}"
    out_json = OUT / f"{tag}.json"
    out_md = OUT / f"{tag}_monthly.md"
    fills_path = OUT / f"{tag}_compound_fills.jsonl"
    out_json.write_text(json.dumps(payload, indent=2))
    with fills_path.open("w") as fh:
        for f in comp_fills:
            fh.write(
                json.dumps(
                    {
                        "symbol": f["symbol"],
                        "side": f["side"],
                        "t_entry": f["t_entry"],
                        "t_exit": f["t_exit"],
                        "outcome": f["outcome"],
                        "notional": f["notional"],
                        "pnl_usd": round(f["pnl_usd"], 4),
                        "pnl_r": round(f["pnl_r"], 4),
                        "bars_held": f["bars_held"],
                    }
                )
                + "\n"
            )

    md = [
        f"# DT/DB H1 · {mode} · مركّب 10% · نتائج شهرية",
        "",
        f"فريم **H1** · retest + coin-gate · TP×{args.tp_mult:g} · "
        f"Trailing @{arm}R · {atr_m}×ATR(14)",
        "",
        f"Start **${args.capital:,.0f}** → End **${comp_meta['endEquity']:,.2f}** · "
        f"PnL **{comp_meta['pnlTotal']:+,.2f}**",
        "",
        f"صفقات **{comp_sum['trades']}** · WR **{comp_sum['winRate']:.1f}%** · "
        f"PF **{comp_sum['profitFactor']:.2f}** · MaxDD **${comp_meta['maxDrawdownUsd']:,.2f}** · "
        f"تزامن **{comp_meta['maxConcurrentOpens']}**",
        "",
        f"تذكرة ثابتة ${notional:.0f}: PnL **{fixed['pnlUsd']:+,.2f}** → **${fixed['endEquity']:,.2f}** "
        f"(WR {fixed['winRate']:.1f}% · PF {fixed['profitFactor']:.2f} · DD ${fixed['maxDrawdownUsd']:,.2f})",
        "",
        "| الشهر | رأس بداية | صفقات | WR% | avgTicket | PnL | رأس نهاية |",
        "|---|---:|---:|---:|---:|---:|---:|",
    ]
    for m in comp_meta["months"]:
        md.append(
            f"| {m['month']} | ${m['startEquity']:,.2f} | {m['trades']} | {m['winRate']:.1f} | "
            f"${m['avgNotional']:,.0f} | {m['pnlUsd']:+,.2f} | ${m['endEquity']:,.2f} |"
        )
    md += [
        "",
        "مقارنة H4 (نفس الإدارة D3A-10-09 مركّب): صفقات 2302 · End ≈ $41,920",
        "",
        f"outcomes ثابت: {fixed['outcomes']}",
    ]
    out_md.write_text("\n".join(md) + "\n")

    print("\n===== H1 FIXED =====")
    print(
        f"Trades {fixed['trades']} WR {fixed['winRate']:.1f}% PF {fixed['profitFactor']:.2f} "
        f"PnL {fixed['pnlUsd']:+.2f} End ${fixed['endEquity']:.2f} DD ${fixed['maxDrawdownUsd']:.2f} "
        f"avgHold {fixed['avgHoldBars']:.1f}h"
    )
    print(f"outcomes: {fixed['outcomes']}")
    print("\n===== H1 COMPOUND =====")
    print(
        f"Start ${args.capital:.0f} → End ${comp_meta['endEquity']:.2f} · "
        f"PnL {comp_meta['pnlTotal']:+.2f} · DD ${comp_meta['maxDrawdownUsd']:.2f} · "
        f"concurrent {comp_meta['maxConcurrentOpens']}"
    )
    print(f"{'Month':<9} {'Start$':>10} {'N':>5} {'WR%':>6} {'PnL$':>10} {'End$':>10}")
    for m in comp_meta["months"]:
        print(
            f"{m['month']:<9} {m['startEquity']:>10.2f} {m['trades']:>5} "
            f"{m['winRate']:>6.1f} {m['pnlUsd']:>+10.2f} {m['endEquity']:>10.2f}"
        )
    print(f"\nSaved {out_json}")
    print(f"Saved {out_md}")
    print(f"Saved {fills_path}")
    return 0


if __name__ == "__main__":
    raise SystemExit(main())

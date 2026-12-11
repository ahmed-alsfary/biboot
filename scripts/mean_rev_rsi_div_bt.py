#!/usr/bin/env python3
"""
Strategy 03 — Mean Reversion + RSI Divergence (year BT + tune).

Usage:
  python3 scripts/mean_rev_rsi_div_bt.py --days 365 --z-entry 1.5
  python3 scripts/mean_rev_rsi_div_bt.py --days 365 --tune
"""

from __future__ import annotations

import argparse
import json
import math
import sys
from collections import Counter
from datetime import datetime, timezone
from pathlib import Path
from typing import Dict, List, Optional, Tuple

REPO = Path(__file__).resolve().parents[1]
sys.path.insert(0, str(REPO / "scripts"))

from double_top_bottom_4h_bt import (  # noqa: E402
    agg_1d,
    agg_1h,
    bearish_rsi_divergence,
    bullish_rsi_divergence,
    compute_rsi,
    daily_trend_at,
    find_swings,
    load_5m,
    load_universe,
)
from dtb_coin_quality import evaluate_coin_at_entry  # noqa: E402
from dtb_h1_year_bt import compound_replay, summarize_fills  # noqa: E402
from dtb_manage_bakeoff import simulate_mode, wilder_atr  # noqa: E402

OUT = REPO / "artifacts" / "backtests" / "mean_rev_rsi_div"
OUT.mkdir(parents=True, exist_ok=True)
CFG_PATH = REPO / "artifacts" / "strategies" / "03_mean_reversion_rsi_div" / "config.json"

MIN_BARS = 120
SCAN_START = 60


def rolling_sma_std(closes: List[float], period: int) -> Tuple[List[Optional[float]], List[Optional[float]]]:
    n = len(closes)
    sma: List[Optional[float]] = [None] * n
    std: List[Optional[float]] = [None] * n
    for i in range(period - 1, n):
        window = closes[i - period + 1 : i + 1]
        m = sum(window) / period
        var = sum((x - m) ** 2 for x in window) / period
        sma[i] = m
        std[i] = math.sqrt(var)
    return sma, std


def recent_swing_pair(
    swings: List[Tuple[int, float]], i: int, lookback: int
) -> Optional[Tuple[int, float, int, float]]:
    prior = [s for s in swings if s[0] <= i and (i - s[0]) <= lookback]
    if len(prior) < 2:
        return None
    i2, p2 = prior[-1]
    i1, p1 = prior[-2]
    if i2 == i1:
        return None
    return i1, p1, i2, p2


def preload(symbols: List[str]) -> Dict[str, dict]:
    cache: Dict[str, dict] = {}
    for si, sym in enumerate(symbols):
        bars_5m = load_5m(sym)
        if not bars_5m or len(bars_5m) < 500:
            continue
        bars_1h = agg_1h(bars_5m)
        if len(bars_1h) < MIN_BARS:
            continue
        closes = [float(b["c"]) for b in bars_1h]
        cache[sym] = {
            "bars_5m": bars_5m,
            "bars_1h": bars_1h,
            "bars_1d": agg_1d(bars_5m),
            "closes": closes,
            "rsi14": compute_rsi(closes, 14),
            "atr14": wilder_atr(bars_1h, 14),
            "highs": None,
            "lows": None,
        }
        h, l = find_swings(bars_1h)
        cache[sym]["highs"] = h
        cache[sym]["lows"] = l
        if (si + 1) % 25 == 0:
            print(f"  preload {si + 1}/{len(symbols)} · kept={len(cache)}", flush=True)
    print(f"preload done · symbols={len(cache)}", flush=True)
    return cache


def collect_entries(
    symbol: str,
    pack: dict,
    *,
    start_ms: int,
    end_ms: int,
    mean_period: int,
    z_entry: float,
    rsi_long_max: float,
    rsi_short_min: float,
    require_rsi_div: bool,
    div_lookback: int,
    stop_atr_mult: float,
    max_stop_pct: float,
    min_rr: float,
    cool_bars: int,
    take_mode: str,
    take_rr: float,
    daily_filter: str,
    coin_gate: bool,
    min_quote_vol_24h: float,
    min_age_days: float,
    require_quality_coin: bool,
    sma_cache: Dict[int, Tuple[List[Optional[float]], List[Optional[float]]]],
) -> List[dict]:
    bars_1h = pack["bars_1h"]
    bars_5m = pack["bars_5m"]
    bars_1d = pack["bars_1d"]
    closes = pack["closes"]
    rsi = pack["rsi14"]
    atr = pack["atr14"]
    highs, lows = pack["highs"], pack["lows"]

    if mean_period not in sma_cache:
        sma_cache[mean_period] = rolling_sma_std(closes, mean_period)
    sma, std = sma_cache[mean_period]

    entries: List[dict] = []
    cool_until = -1

    for i in range(max(SCAN_START, mean_period + 2), len(bars_1h) - 2):
        t = int(bars_1h[i]["t"])
        if t < start_ms or t > end_ms:
            continue
        if i < cool_until:
            continue
        m, s, r = sma[i], std[i], rsi[i]
        if m is None or s is None or s < 1e-12 or r is None:
            continue
        z = (closes[i] - m) / s
        side = None

        if z <= -z_entry and r <= rsi_long_max:
            side = "long"
            if require_rsi_div:
                pair = recent_swing_pair(lows, i, div_lookback)
                if not pair or not bullish_rsi_divergence(rsi, pair[0], pair[2], pair[1], pair[3]):
                    continue
        elif z >= z_entry and r >= rsi_short_min:
            side = "short"
            if require_rsi_div:
                pair = recent_swing_pair(highs, i, div_lookback)
                if not pair or not bearish_rsi_divergence(rsi, pair[0], pair[2], pair[1], pair[3]):
                    continue
        else:
            continue

        entry_i = i + 1
        if int(bars_1h[entry_i]["t"]) > end_ms:
            continue
        entry = float(bars_1h[entry_i]["o"])
        atr_e = atr[entry_i] if atr[entry_i] > 0 else atr[i]
        if atr_e <= 0:
            continue

        if daily_filter != "off":
            trend = daily_trend_at(bars_1d, int(bars_1h[entry_i]["t"]))
            if daily_filter == "against":
                # MR longs prefer down/flat daily; shorts prefer up/flat
                if side == "long" and trend == "up":
                    continue
                if side == "short" and trend == "down":
                    continue
            elif daily_filter == "with":
                if side == "long" and trend == "down":
                    continue
                if side == "short" and trend == "up":
                    continue

        stop_dist = min(stop_atr_mult * atr_e, entry * max_stop_pct)
        mean_tp = float(m)
        stretch = abs(entry - mean_tp)

        if side == "long":
            stop = entry - stop_dist
            if take_mode == "rr":
                take = entry + take_rr * (entry - stop)
            elif take_mode == "mean_ext":
                take = mean_tp + 0.5 * stretch
            else:  # mean
                take = mean_tp
            if take <= entry:
                take = entry + max(min_rr, 1.0) * (entry - stop)
        else:
            stop = entry + stop_dist
            if take_mode == "rr":
                take = entry - take_rr * (stop - entry)
            elif take_mode == "mean_ext":
                take = mean_tp - 0.5 * stretch
            else:
                take = mean_tp
            if take >= entry:
                take = entry - max(min_rr, 1.0) * (stop - entry)

        risk = abs(entry - stop)
        reward = abs(take - entry)
        if risk <= 0 or reward / risk < min_rr:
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

        entries.append(
            {
                "symbol": symbol,
                "side": side,
                "pattern": f"mr_z{z_entry:g}_rsi_div",
                "t_entry": int(bars_1h[entry_i]["t"]),
                "entry_i": entry_i,
                "entry": entry,
                "stop": stop,
                "take": take,
                "z": round(z, 3),
                "rsi": round(r, 2),
                "sma": round(m, 8),
            }
        )
        cool_until = entry_i + cool_bars

    return entries


def simulate_entries(pack: dict, entries: List[dict], *, mode: str, notional: float) -> List[dict]:
    bars_1h = pack["bars_1h"]
    atr = pack["atr14"]
    fills: List[dict] = []
    for e in entries:
        fill = simulate_mode(
            mode,
            bars_1h,
            int(e["entry_i"]),
            e["side"],
            float(e["entry"]),
            float(e["stop"]),
            float(e["take"]),
            atr=atr,
            notional=notional,
        )
        if not fill:
            continue
        fills.append(
            {
                "symbol": e["symbol"],
                "side": e["side"],
                "pattern": e["pattern"],
                "t_entry": fill.t_entry,
                "t_exit": fill.t_exit,
                "entry": fill.entry,
                "stop": fill.stop,
                "take": fill.take,
                "exit": fill.exit,
                "outcome": fill.outcome,
                "pnl_usd": fill.pnl_usd,
                "pnl_r": fill.pnl_r,
                "bars_held": fill.bars_held,
                "pnl_per_usd": fill.pnl_usd / notional if notional else 0.0,
                "z": e.get("z"),
                "rsi": e.get("rsi"),
                "mode": mode,
            }
        )
    return fills


def write_monthly_md(path: Path, meta: dict, title: str) -> None:
    lines = [f"# {title}", "", "| Month | Trades | WR% | PnL $ | End Eq |", "|---|---:|---:|---:|---:|"]
    for m in meta.get("months") or []:
        lines.append(
            f"| {m['month']} | {m['trades']} | {m['winRate']} | {m['pnlUsd']} | {m['endEquity']} |"
        )
    lines.append("")
    lines.append(
        f"**End** ${meta.get('endEquity')} · **MaxDD** ${meta.get('maxDrawdownUsd')} · "
        f"**Max open** {meta.get('maxConcurrentOpens')}"
    )
    path.write_text("\n".join(lines) + "\n")


def run_bt_on_cache(
    cache: Dict[str, dict],
    *,
    days: int,
    z_entry: float,
    mean_period: int,
    require_rsi_div: bool,
    rsi_long_max: float,
    rsi_short_min: float,
    mode: str,
    capital: float,
    risk_frac: float,
    notional: float,
    coin_gate: bool,
    stop_atr_mult: float,
    cool_bars: int,
    take_mode: str,
    take_rr: float,
    daily_filter: str,
    min_rr: float,
    div_lookback: int,
    tag: str,
    write: bool = True,
) -> dict:
    cfg = json.loads(CFG_PATH.read_text()) if CFG_PATH.exists() else {}
    gate = (cfg.get("entry") or {}).get("coinGate") or {}
    end_ms = int(datetime.now(timezone.utc).timestamp() * 1000)
    start_ms = end_ms - days * 86_400_000

    all_fills: List[dict] = []
    n_syms = 0
    for sym, pack in cache.items():
        sma_cache: Dict[int, Tuple[List[Optional[float]], List[Optional[float]]]] = {}
        entries = collect_entries(
            sym,
            pack,
            start_ms=start_ms,
            end_ms=end_ms,
            mean_period=mean_period,
            z_entry=z_entry,
            rsi_long_max=rsi_long_max,
            rsi_short_min=rsi_short_min,
            require_rsi_div=require_rsi_div,
            div_lookback=div_lookback,
            stop_atr_mult=stop_atr_mult,
            max_stop_pct=0.035,
            min_rr=min_rr,
            cool_bars=cool_bars,
            take_mode=take_mode,
            take_rr=take_rr,
            daily_filter=daily_filter,
            coin_gate=coin_gate,
            min_quote_vol_24h=float(gate.get("minQuoteVol24h", 5_000_000)),
            min_age_days=float(gate.get("minAgeDays", 30)),
            require_quality_coin=bool(gate.get("requireQualityCoin", True)),
            sma_cache=sma_cache,
        )
        if not entries:
            continue
        n_syms += 1
        all_fills.extend(simulate_entries(pack, entries, mode=mode, notional=notional))

    all_fills.sort(key=lambda x: (x["t_exit"], x["t_entry"], x["symbol"]))
    fixed = summarize_fills(all_fills, capital)
    compound_fills, compound_meta = compound_replay([{**f} for f in all_fills], capital, risk_frac)
    result = {
        "strategy": "strategy_03_mean_rev_rsi_div",
        "tag": tag,
        "days": days,
        "symbolsUniverse": len(cache),
        "symbolsWithTrades": n_syms,
        "params": {
            "timeframe": "1h",
            "meanPeriod": mean_period,
            "zEntry": z_entry,
            "requireRsiDiv": require_rsi_div,
            "rsiLongMax": rsi_long_max,
            "rsiShortMin": rsi_short_min,
            "exitMode": mode,
            "stopAtrMult": stop_atr_mult,
            "coolBars": cool_bars,
            "takeMode": take_mode,
            "takeRr": take_rr,
            "dailyFilter": daily_filter,
            "minRr": min_rr,
            "coinGate": coin_gate,
            "capital": capital,
            "riskFrac": risk_frac,
            "fixedNotional": notional,
        },
        "bySide": dict(Counter(f["side"] for f in all_fills)),
        "fixed300": fixed,
        "compound": {
            "endEquity": compound_meta["endEquity"],
            "pnlUsd": compound_meta["pnlTotal"],
            "maxDrawdownUsd": compound_meta["maxDrawdownUsd"],
            "maxDrawdownPct": compound_meta["maxDrawdownPct"],
            "maxConcurrentOpens": compound_meta["maxConcurrentOpens"],
            "winRate": summarize_fills(compound_fills, capital)["winRate"],
            "trades": len(compound_fills),
        },
        "months": compound_meta["months"],
        "generatedAt": datetime.now(timezone.utc).isoformat().replace("+00:00", "Z"),
    }
    if write:
        stem = f"bt_{days}d_{tag}"
        (OUT / f"{stem}.json").write_text(json.dumps(result, indent=2))
        with (OUT / f"{stem}_fills.jsonl").open("w") as fh:
            for f in compound_fills:
                fh.write(json.dumps(f) + "\n")
        write_monthly_md(OUT / f"{stem}_monthly.md", compound_meta, f"MR+RSI Div · {tag} · {days}d")
    print(
        f"[{tag}] n={fixed['trades']} WR={fixed['winRate']}% PF={fixed['profitFactor']} "
        f"fixed=${fixed['endEquity']} cmp=${compound_meta['endEquity']} DD=${compound_meta['maxDrawdownUsd']}",
        flush=True,
    )
    return result


def score(row: dict) -> float:
    """Prefer compound growth with WR/PF quality and penalize huge DD."""
    cmp_e = float(row["compoundEnd"])
    wr = float(row["winRate"])
    pf = float(row["profitFactor"])
    dd = float(row["maxDD"])
    n = float(row["trades"])
    if n < 80:
        return -1e9
    return (cmp_e - 3000) + 15 * (wr - 50) + 200 * (pf - 1) - 0.35 * dd


def main() -> int:
    ap = argparse.ArgumentParser()
    ap.add_argument("--days", type=int, default=365)
    ap.add_argument("--all-cache", action="store_true")
    ap.add_argument("--z-entry", type=float, default=1.5)
    ap.add_argument("--mean-period", type=int, default=20)
    ap.add_argument("--no-rsi-div", action="store_true")
    ap.add_argument("--rsi-long-max", type=float, default=35.0)
    ap.add_argument("--rsi-short-min", type=float, default=65.0)
    ap.add_argument("--mode", default="D3A-10-09")
    ap.add_argument("--capital", type=float, default=3000.0)
    ap.add_argument("--risk-frac", type=float, default=0.1)
    ap.add_argument("--notional", type=float, default=300.0)
    ap.add_argument("--no-coin-gate", action="store_true")
    ap.add_argument("--stop-atr", type=float, default=1.5)
    ap.add_argument("--cool", type=int, default=6)
    ap.add_argument("--take-mode", default="mean", choices=["mean", "mean_ext", "rr"])
    ap.add_argument("--take-rr", type=float, default=1.5)
    ap.add_argument("--daily", default="off", choices=["off", "against", "with"])
    ap.add_argument("--min-rr", type=float, default=1.0)
    ap.add_argument("--div-lookback", type=int, default=48)
    ap.add_argument("--tune", action="store_true")
    ap.add_argument("--tag", default="")
    args = ap.parse_args()

    symbols = load_universe(all_cache=args.all_cache)
    cache = preload(symbols)

    base = dict(
        days=args.days,
        capital=args.capital,
        risk_frac=args.risk_frac,
        notional=args.notional,
        coin_gate=not args.no_coin_gate,
        div_lookback=args.div_lookback,
    )

    if args.tune:
        # Start from best known: Z1.5 + DIVon
        candidates = []
        specs = []
        # RSI extremes
        for lo, hi in ((35, 65), (30, 70), (25, 75), (40, 60)):
            specs.append(("rsi", dict(z_entry=1.5, mean_period=20, require_rsi_div=True,
                                      rsi_long_max=lo, rsi_short_min=hi, mode="D3A-10-09",
                                      stop_atr_mult=1.5, cool_bars=6, take_mode="mean",
                                      take_rr=1.5, daily_filter="off", min_rr=1.0,
                                      tag=f"tune_RSI{lo}_{hi}")))
        # stops
        for sa in (1.0, 1.2, 1.5, 2.0, 2.5):
            specs.append(("stop", dict(z_entry=1.5, mean_period=20, require_rsi_div=True,
                                       rsi_long_max=35, rsi_short_min=65, mode="D3A-10-09",
                                       stop_atr_mult=sa, cool_bars=6, take_mode="mean",
                                       take_rr=1.5, daily_filter="off", min_rr=1.0,
                                       tag=f"tune_ATR{sa:g}")))
        # exits
        for mode in ("D3A-10-09", "D3A-10-07", "D3A-08-08", "A", "B"):
            specs.append(("exit", dict(z_entry=1.5, mean_period=20, require_rsi_div=True,
                                       rsi_long_max=35, rsi_short_min=65, mode=mode,
                                       stop_atr_mult=1.5, cool_bars=6, take_mode="mean",
                                       take_rr=1.5, daily_filter="off", min_rr=1.0,
                                       tag=f"tune_EXIT_{mode}")))
        # take modes
        for tm, tr in (("mean", 1.5), ("mean_ext", 1.5), ("rr", 1.2), ("rr", 1.5), ("rr", 2.0)):
            specs.append(("take", dict(z_entry=1.5, mean_period=20, require_rsi_div=True,
                                       rsi_long_max=35, rsi_short_min=65, mode="D3A-10-09",
                                       stop_atr_mult=1.5, cool_bars=6, take_mode=tm,
                                       take_rr=tr, daily_filter="off", min_rr=1.0,
                                       tag=f"tune_TAKE_{tm}{tr:g}")))
        # daily + mean period + cool
        for df in ("off", "against", "with"):
            specs.append(("daily", dict(z_entry=1.5, mean_period=20, require_rsi_div=True,
                                        rsi_long_max=35, rsi_short_min=65, mode="D3A-10-09",
                                        stop_atr_mult=1.5, cool_bars=6, take_mode="mean",
                                        take_rr=1.5, daily_filter=df, min_rr=1.0,
                                        tag=f"tune_DAY_{df}")))
        for mp in (20, 30, 50):
            specs.append(("mean", dict(z_entry=1.5, mean_period=mp, require_rsi_div=True,
                                       rsi_long_max=35, rsi_short_min=65, mode="D3A-10-09",
                                       stop_atr_mult=1.5, cool_bars=6, take_mode="mean",
                                       take_rr=1.5, daily_filter="off", min_rr=1.0,
                                       tag=f"tune_SMA{mp}")))
        for cool in (3, 6, 12, 24):
            specs.append(("cool", dict(z_entry=1.5, mean_period=20, require_rsi_div=True,
                                       rsi_long_max=35, rsi_short_min=65, mode="D3A-10-09",
                                       stop_atr_mult=1.5, cool_bars=cool, take_mode="mean",
                                       take_rr=1.5, daily_filter="off", min_rr=1.0,
                                       tag=f"tune_COOL{cool}")))
        # z variants with best-looking RSI (also 1.8)
        for z in (1.3, 1.5, 1.8):
            specs.append(("z", dict(z_entry=z, mean_period=20, require_rsi_div=True,
                                    rsi_long_max=30, rsi_short_min=70, mode="D3A-10-09",
                                    stop_atr_mult=1.5, cool_bars=6, take_mode="mean",
                                    take_rr=1.5, daily_filter="off", min_rr=1.0,
                                    tag=f"tune_Z{z:g}_RSI30")))

        seen = set()
        for _family, kw in specs:
            tag = kw["tag"]
            if tag in seen:
                continue
            seen.add(tag)
            print(f"===== {tag} =====", flush=True)
            r = run_bt_on_cache(cache, write=True, **base, **kw)
            candidates.append(
                {
                    "tag": tag,
                    "family": _family,
                    "trades": r["fixed300"]["trades"],
                    "winRate": r["fixed300"]["winRate"],
                    "profitFactor": r["fixed300"]["profitFactor"],
                    "fixedEnd": r["fixed300"]["endEquity"],
                    "compoundEnd": r["compound"]["endEquity"],
                    "maxDD": r["compound"]["maxDrawdownUsd"],
                    "params": r["params"],
                    "score": 0.0,
                }
            )
            candidates[-1]["score"] = score(candidates[-1])

        # Combine best knobs from top of each family into a few hybrids
        by_fam: Dict[str, list] = {}
        for c in candidates:
            by_fam.setdefault(c["family"], []).append(c)
        best_knobs = {}
        for fam, rows in by_fam.items():
            top = max(rows, key=lambda x: x["score"])
            best_knobs[fam] = top
            print(f"family best {fam}: {top['tag']} score={top['score']:.1f} cmp=${top['compoundEnd']}", flush=True)

        hybrids = []
        # hybrid 1: best RSI + best stop + best exit + best take + best daily
        p = dict(
            z_entry=1.5,
            mean_period=20,
            require_rsi_div=True,
            rsi_long_max=best_knobs.get("rsi", {}).get("params", {}).get("rsiLongMax", 35),
            rsi_short_min=best_knobs.get("rsi", {}).get("params", {}).get("rsiShortMin", 65),
            mode=best_knobs.get("exit", {}).get("params", {}).get("exitMode", "D3A-10-09"),
            stop_atr_mult=best_knobs.get("stop", {}).get("params", {}).get("stopAtrMult", 1.5),
            cool_bars=best_knobs.get("cool", {}).get("params", {}).get("coolBars", 6),
            take_mode=best_knobs.get("take", {}).get("params", {}).get("takeMode", "mean"),
            take_rr=best_knobs.get("take", {}).get("params", {}).get("takeRr", 1.5),
            daily_filter=best_knobs.get("daily", {}).get("params", {}).get("dailyFilter", "off"),
            min_rr=1.0,
            tag="tune_HYBRID1",
        )
        # fix mean from best mean family
        if "mean" in best_knobs:
            p["mean_period"] = best_knobs["mean"]["params"]["meanPeriod"]
        if "z" in best_knobs:
            p["z_entry"] = best_knobs["z"]["params"]["zEntry"]
            p["rsi_long_max"] = best_knobs["z"]["params"]["rsiLongMax"]
            p["rsi_short_min"] = best_knobs["z"]["params"]["rsiShortMin"]
        hybrids.append(p)
        # hybrid 2: quality focus — tighter RSI + wider stop + against daily + hard TP A
        hybrids.append(
            dict(
                z_entry=1.5,
                mean_period=20,
                require_rsi_div=True,
                rsi_long_max=30,
                rsi_short_min=70,
                mode="A",
                stop_atr_mult=2.0,
                cool_bars=12,
                take_mode="mean",
                take_rr=1.5,
                daily_filter="against",
                min_rr=1.0,
                tag="tune_HYBRID_QUALITY",
            )
        )
        # hybrid 3: more trades edge — z1.3 rsi35 + trail + mean_ext
        hybrids.append(
            dict(
                z_entry=1.3,
                mean_period=20,
                require_rsi_div=True,
                rsi_long_max=35,
                rsi_short_min=65,
                mode="D3A-10-09",
                stop_atr_mult=1.5,
                cool_bars=6,
                take_mode="mean_ext",
                take_rr=1.5,
                daily_filter="against",
                min_rr=1.0,
                tag="tune_HYBRID_EDGE",
            )
        )

        for kw in hybrids:
            print(f"===== {kw['tag']} =====", flush=True)
            r = run_bt_on_cache(cache, write=True, **base, **kw)
            candidates.append(
                {
                    "tag": kw["tag"],
                    "family": "hybrid",
                    "trades": r["fixed300"]["trades"],
                    "winRate": r["fixed300"]["winRate"],
                    "profitFactor": r["fixed300"]["profitFactor"],
                    "fixedEnd": r["fixed300"]["endEquity"],
                    "compoundEnd": r["compound"]["endEquity"],
                    "maxDD": r["compound"]["maxDrawdownUsd"],
                    "params": r["params"],
                    "score": 0.0,
                }
            )
            candidates[-1]["score"] = score(candidates[-1])

        candidates.sort(key=lambda x: x["score"], reverse=True)
        summary = {
            "baselineRef": "Z1.5_DIVon compound~$4536 WR53.4% PF1.21",
            "ranked": candidates[:15],
            "all": candidates,
            "generatedAt": datetime.now(timezone.utc).isoformat().replace("+00:00", "Z"),
        }
        (OUT / f"bt_{args.days}d_tune_summary.json").write_text(json.dumps(summary, indent=2))
        print("\n=== TOP 10 ===")
        for row in candidates[:10]:
            print(
                f"  {row['tag']}: n={row['trades']} WR={row['winRate']}% PF={row['profitFactor']} "
                f"cmp=${row['compoundEnd']} DD=${row['maxDD']} score={row['score']:.1f}"
            )
        best = candidates[0]
        # update strategy config with winner
        cfg = json.loads(CFG_PATH.read_text())
        p = best["params"]
        cfg["status"] = "CANDIDATE"
        cfg["updatedAt"] = datetime.now(timezone.utc).strftime("%Y-%m-%d")
        cfg["selectionReason"] = (
            f"Tune winner {best['tag']}: WR {best['winRate']}% PF {best['profitFactor']} "
            f"compound ${best['compoundEnd']} DD ${best['maxDD']}"
        )
        cfg["timeframe"] = "1h"
        cfg["riskFrac"] = p["riskFrac"]
        cfg["entry"] = {
            **(cfg.get("entry") or {}),
            "meanPeriod": p["meanPeriod"],
            "zEntry": p["zEntry"],
            "rsiPeriod": 14,
            "requireRsiDiv": p["requireRsiDiv"],
            "rsiExtremeLongMax": p["rsiLongMax"],
            "rsiExtremeShortMin": p["rsiShortMin"],
            "divLookbackBars": args.div_lookback,
            "atrPeriod": 14,
            "stopAtrMult": p["stopAtrMult"],
            "maxStopPct": 0.035,
            "minRr": p["minRr"],
            "coolBars": p["coolBars"],
            "takeMode": p["takeMode"],
            "takeRr": p["takeRr"],
            "dailyFilter": p["dailyFilter"],
        }
        cfg["exit"] = {
            "mode": p["exitMode"],
            "hardTp": p["takeMode"],
        }
        cfg["yearEvidence_fixed300"] = {
            "trades": best["trades"],
            "winRate": best["winRate"],
            "profitFactor": best["profitFactor"],
            "endEquity": best["fixedEnd"],
        }
        cfg["yearEvidence_compound10"] = {
            "trades": best["trades"],
            "winRate": best["winRate"],
            "endEquity": best["compoundEnd"],
            "maxDrawdownUsd": best["maxDD"],
        }
        cfg["artifacts"] = {
            "evidence": f"artifacts/backtests/mean_rev_rsi_div/bt_{args.days}d_{best['tag']}.json",
            "tuneSummary": f"artifacts/backtests/mean_rev_rsi_div/bt_{args.days}d_tune_summary.json",
            "outDir": "artifacts/backtests/mean_rev_rsi_div",
        }
        CFG_PATH.write_text(json.dumps(cfg, indent=2) + "\n")
        print(f"\nUpdated config → {best['tag']}")
        return 0

    tag = args.tag or f"Z{args.z_entry:g}_{'DIVon' if not args.no_rsi_div else 'DIVoff'}"
    run_bt_on_cache(
        cache,
        days=args.days,
        z_entry=args.z_entry,
        mean_period=args.mean_period,
        require_rsi_div=not args.no_rsi_div,
        rsi_long_max=args.rsi_long_max,
        rsi_short_min=args.rsi_short_min,
        mode=args.mode,
        capital=args.capital,
        risk_frac=args.risk_frac,
        notional=args.notional,
        coin_gate=not args.no_coin_gate,
        stop_atr_mult=args.stop_atr,
        cool_bars=args.cool,
        take_mode=args.take_mode,
        take_rr=args.take_rr,
        daily_filter=args.daily,
        min_rr=args.min_rr,
        div_lookback=args.div_lookback,
        tag=tag,
    )
    return 0


if __name__ == "__main__":
    raise SystemExit(main())

#!/usr/bin/env python3
"""
Indicator confluence bakeoff to maximize winning-entry accuracy (WR)
on BEST H4 entries + D3A-10-09 manage.

All filters are causal (use bars ≤ entry index / last closed daily).

Singles + AND-combinations of top filters.
Primary rank: winRate, then PF, then min trades ≥ 200 (tunable).

Usage:
  python3 scripts/dtb_indicator_accuracy_bt.py
"""

from __future__ import annotations

import itertools
import json
import sys
from collections import Counter
from datetime import datetime, timezone
from pathlib import Path
from typing import Callable, Dict, List, Optional, Tuple

REPO = Path(__file__).resolve().parents[1]
sys.path.insert(0, str(REPO / "scripts"))

from double_top_bottom_4h_bt import (  # noqa: E402
    agg_1d,
    agg_4h,
    compute_rsi,
    daily_trend_at,
    load_5m,
)
from dtb_agpro_quality_bt import agpro_quality_score, recover_sig  # noqa: E402
from dtb_manage_bakeoff import CAPITAL, find_idx, simulate_mode, wilder_atr  # noqa: E402

OUT = REPO / "artifacts" / "backtests" / "double_tb_4h"
BEST_FILLS = OUT / "bt_365d_BEST_fills.jsonl"
MODE = "D3A-10-09"
NOTIONAL = 300.0
MIN_TRADES_STRICT = 150  # for "best accuracy" shortlist
MIN_TRADES_COMBO = 100


def ema(vals: List[float], period: int) -> List[Optional[float]]:
    out: List[Optional[float]] = [None] * len(vals)
    if len(vals) < period:
        return out
    k = 2.0 / (period + 1)
    s = sum(vals[:period]) / period
    out[period - 1] = s
    for i in range(period, len(vals)):
        s = vals[i] * k + s * (1 - k)
        out[i] = s
    return out


def sma(vals: List[float], period: int) -> List[Optional[float]]:
    out: List[Optional[float]] = [None] * len(vals)
    if len(vals) < period:
        return out
    s = sum(vals[:period])
    out[period - 1] = s / period
    for i in range(period, len(vals)):
        s += vals[i] - vals[i - period]
        out[i] = s / period
    return out


def macd_hist(closes: List[float]) -> List[Optional[float]]:
    e12 = ema(closes, 12)
    e26 = ema(closes, 26)
    line: List[Optional[float]] = [None] * len(closes)
    for i in range(len(closes)):
        if e12[i] is None or e26[i] is None:
            continue
        line[i] = e12[i] - e26[i]
    # signal EMA9 of macd line — build dense series
    dense = [x if x is not None else 0.0 for x in line]
    first = next((i for i, x in enumerate(line) if x is not None), None)
    if first is None:
        return [None] * len(closes)
    sig = ema(dense[first:], 9)
    hist: List[Optional[float]] = [None] * len(closes)
    for j, s in enumerate(sig):
        i = first + j
        if s is None or line[i] is None:
            continue
        hist[i] = line[i] - s
    return hist


def stoch_k(bars: List[dict], period: int = 14) -> List[Optional[float]]:
    out: List[Optional[float]] = [None] * len(bars)
    for i in range(period - 1, len(bars)):
        window = bars[i - period + 1 : i + 1]
        hi = max(float(b["h"]) for b in window)
        lo = min(float(b["l"]) for b in window)
        c = float(bars[i]["c"])
        out[i] = 50.0 if hi <= lo else 100.0 * (c - lo) / (hi - lo)
    return out


def adx_di(bars: List[dict], period: int = 14) -> Tuple[List[Optional[float]], List[Optional[float]], List[Optional[float]]]:
    n = len(bars)
    plus_dm = [0.0] * n
    minus_dm = [0.0] * n
    tr = [0.0] * n
    for i in range(1, n):
        h, l = float(bars[i]["h"]), float(bars[i]["l"])
        ph, pl, pc = float(bars[i - 1]["h"]), float(bars[i - 1]["l"]), float(bars[i - 1]["c"])
        up = h - ph
        dn = pl - l
        plus_dm[i] = up if up > dn and up > 0 else 0.0
        minus_dm[i] = dn if dn > up and dn > 0 else 0.0
        tr[i] = max(h - l, abs(h - pc), abs(l - pc))

    def wilder_smooth(arr: List[float]) -> List[Optional[float]]:
        out: List[Optional[float]] = [None] * n
        if n <= period:
            return out
        s = sum(arr[1 : period + 1])
        out[period] = s
        for i in range(period + 1, n):
            s = s - s / period + arr[i]
            out[i] = s
        return out

    atr_s = wilder_smooth(tr)
    p_s = wilder_smooth(plus_dm)
    m_s = wilder_smooth(minus_dm)
    pdi: List[Optional[float]] = [None] * n
    mdi: List[Optional[float]] = [None] * n
    dx: List[Optional[float]] = [None] * n
    for i in range(n):
        if atr_s[i] is None or atr_s[i] <= 0 or p_s[i] is None or m_s[i] is None:
            continue
        pdi[i] = 100.0 * p_s[i] / atr_s[i]
        mdi[i] = 100.0 * m_s[i] / atr_s[i]
        den = pdi[i] + mdi[i]
        dx[i] = 0.0 if den <= 0 else 100.0 * abs(pdi[i] - mdi[i]) / den
    adx: List[Optional[float]] = [None] * n
    # Wilder of DX
    start = next((i for i, x in enumerate(dx) if x is not None), None)
    if start is not None and start + period < n:
        s = sum(dx[start : start + period])  # type: ignore
        adx[start + period - 1] = s / period
        for i in range(start + period, n):
            if dx[i] is None or adx[i - 1] is None:
                continue
            adx[i] = (adx[i - 1] * (period - 1) + dx[i]) / period
    return adx, pdi, mdi


def summarize(fills: List[dict]) -> dict:
    n = len(fills)
    wins = sum(1 for f in fills if f["pnl_usd"] > 0)
    losses = sum(1 for f in fills if f["pnl_usd"] < 0)
    gp = sum(f["pnl_usd"] for f in fills if f["pnl_usd"] > 0)
    gl = abs(sum(f["pnl_usd"] for f in fills if f["pnl_usd"] < 0))
    pnl = sum(f["pnl_usd"] for f in fills)
    pf = gp / gl if gl > 1e-9 else (999.0 if gp > 0 else 0.0)
    eq = CAPITAL
    peak = CAPITAL
    max_dd = 0.0
    for f in sorted(fills, key=lambda x: (x["t_exit"], x["t_entry"], x["symbol"])):
        eq += f["pnl_usd"]
        peak = max(peak, eq)
        max_dd = max(max_dd, peak - eq)
    # precision = win rate; also report win/loss expectancy
    return {
        "trades": n,
        "wins": wins,
        "losses": losses,
        "winRate": round(wins / n * 100, 2) if n else 0,
        "profitFactor": round(pf, 3),
        "pnlUsd": round(pnl, 2),
        "endEquity": round(CAPITAL + pnl, 2),
        "avgR": round(sum(f["pnl_r"] for f in fills) / n, 3) if n else 0,
        "maxDrawdownUsd": round(max_dd, 2),
        "expectancyUsd": round(pnl / n, 3) if n else 0,
    }


FilterFn = Callable[[dict], bool]


def main() -> int:
    raw = [json.loads(l) for l in BEST_FILLS.read_text().splitlines() if l.strip()]
    print(
        f"Indicator accuracy bakeoff · {len(raw)} BEST · {MODE} · ticket ${NOTIONAL:.0f}",
        flush=True,
    )

    cache4: Dict[str, List[dict]] = {}
    cache1d: Dict[str, List[dict]] = {}
    feat_cache: Dict[str, dict] = {}

    probes: List[dict] = []

    for r in raw:
        sym = r["symbol"]
        if sym not in cache4:
            b5 = load_5m(sym)
            bars = agg_4h(b5) if b5 else []
            cache4[sym] = bars
            cache1d[sym] = agg_1d(b5) if b5 else []
            if bars:
                closes = [float(b["c"]) for b in bars]
                atr = wilder_atr(bars)
                feat_cache[sym] = {
                    "atr": atr,
                    "rsi": compute_rsi(closes, 14),
                    "ema20": ema(closes, 20),
                    "ema50": ema(closes, 50),
                    "sma20": sma(closes, 20),
                    "macd_h": macd_hist(closes),
                    "stoch": stoch_k(bars, 14),
                    "adx": adx_di(bars, 14),
                }
            else:
                feat_cache[sym] = {}
        bars = cache4[sym]
        if not bars:
            continue
        i = find_idx(bars, int(r["t_entry"]))
        # use last closed bar features at entry (bar i is entry bar — use i-1 to be strict causal)
        j = max(0, i - 1)
        ft = feat_cache[sym]
        if not ft:
            continue

        atr = ft["atr"]
        rsi = ft["rsi"][j]
        e20 = ft["ema20"][j]
        e50 = ft["ema50"][j]
        s20 = ft["sma20"][j]
        mh = ft["macd_h"][j]
        st = ft["stoch"][j]
        adx, pdi, mdi = ft["adx"]
        adx_v = adx[j]
        pdi_v = pdi[j]
        mdi_v = mdi[j]
        c = float(bars[j]["c"])
        atr_j = atr[j] if j < len(atr) else None

        # volume break approx: entry bar or prior
        vol = float(bars[i].get("v") or 0)
        vol_avg = sum(float(bars[k].get("v") or 0) for k in range(max(0, i - 20), i)) / max(1, min(20, i))
        vol_ratio = vol / vol_avg if vol_avg > 0 else 1.0

        trend_d = daily_trend_at(cache1d[sym], int(r["t_entry"]), sma_period=20)

        sig = recover_sig(bars, i, r["side"])
        if sig:
            score, _ = agpro_quality_score(bars, atr, sig)
        else:
            score = -1.0

        mf = simulate_mode(
            MODE,
            bars,
            i,
            r["side"],
            float(r["entry"]),
            float(r["stop"]),
            float(r["take"]),
            atr=atr,
            notional=1.0,
        )
        if not mf:
            continue

        side = r["side"]
        probes.append(
            {
                "symbol": sym,
                "side": side,
                "t_entry": mf.t_entry,
                "t_exit": mf.t_exit,
                "outcome": mf.outcome,
                "pnl_per_usd": mf.pnl_usd,
                "pnl_r": mf.pnl_r,
                "rsi": rsi,
                "ema20": e20,
                "ema50": e50,
                "sma20": s20,
                "close": c,
                "macd_h": mh,
                "stoch": st,
                "adx": adx_v,
                "pdi": pdi_v,
                "mdi": mdi_v,
                "vol_ratio": vol_ratio,
                "atr": atr_j,
                "daily_trend": trend_d,
                "agpro": score,
                "entry": float(r["entry"]),
            }
        )

    print(f"Probes ready: {len(probes)}", flush=True)

    def ok_num(x) -> bool:
        return x is not None

    filters: Dict[str, FilterFn] = {
        "BASE": lambda p: True,
        # trend / structure
        "DAILY_WITH": lambda p: (p["side"] == "long" and p["daily_trend"] == "up")
        or (p["side"] == "short" and p["daily_trend"] == "down"),
        "EMA20_ALIGN": lambda p: ok_num(p["ema20"])
        and (
            (p["side"] == "long" and p["close"] > p["ema20"])
            or (p["side"] == "short" and p["close"] < p["ema20"])
        ),
        "EMA50_ALIGN": lambda p: ok_num(p["ema50"])
        and (
            (p["side"] == "long" and p["close"] > p["ema50"])
            or (p["side"] == "short" and p["close"] < p["ema50"])
        ),
        "EMA_STACK": lambda p: ok_num(p["ema20"])
        and ok_num(p["ema50"])
        and (
            (p["side"] == "long" and p["ema20"] > p["ema50"] and p["close"] > p["ema20"])
            or (p["side"] == "short" and p["ema20"] < p["ema50"] and p["close"] < p["ema20"])
        ),
        "SMA20_ALIGN": lambda p: ok_num(p["sma20"])
        and (
            (p["side"] == "long" and p["close"] > p["sma20"])
            or (p["side"] == "short" and p["close"] < p["sma20"])
        ),
        # momentum
        "RSI_REVERSAL": lambda p: ok_num(p["rsi"])
        and (
            (p["side"] == "long" and p["rsi"] <= 40)
            or (p["side"] == "short" and p["rsi"] >= 60)
        ),
        "RSI_MID_OK": lambda p: ok_num(p["rsi"])
        and (
            (p["side"] == "long" and 30 <= p["rsi"] <= 55)
            or (p["side"] == "short" and 45 <= p["rsi"] <= 70)
        ),
        "RSI_NOT_EXTREME": lambda p: ok_num(p["rsi"]) and 25 <= p["rsi"] <= 75,
        "MACD_ALIGN": lambda p: ok_num(p["macd_h"])
        and (
            (p["side"] == "long" and p["macd_h"] > 0)
            or (p["side"] == "short" and p["macd_h"] < 0)
        ),
        "STOCH_REVERSAL": lambda p: ok_num(p["stoch"])
        and (
            (p["side"] == "long" and p["stoch"] <= 30)
            or (p["side"] == "short" and p["stoch"] >= 70)
        ),
        "STOCH_MID": lambda p: ok_num(p["stoch"])
        and (
            (p["side"] == "long" and p["stoch"] <= 50)
            or (p["side"] == "short" and p["stoch"] >= 50)
        ),
        # strength / volume / quality
        "ADX_TREND": lambda p: ok_num(p["adx"]) and p["adx"] >= 20,
        "ADX_STRONG": lambda p: ok_num(p["adx"]) and p["adx"] >= 25,
        "DI_ALIGN": lambda p: ok_num(p["pdi"])
        and ok_num(p["mdi"])
        and (
            (p["side"] == "long" and p["pdi"] > p["mdi"])
            or (p["side"] == "short" and p["mdi"] > p["pdi"])
        ),
        "VOL_BREAK_1_2": lambda p: p["vol_ratio"] >= 1.2,
        "VOL_BREAK_1_5": lambda p: p["vol_ratio"] >= 1.5,
        "AGPRO_C": lambda p: p["agpro"] >= 55,
        "AGPRO_B": lambda p: p["agpro"] >= 70,
        "AGPRO_A": lambda p: p["agpro"] >= 85,
    }

    def eval_filter(name: str, fn: FilterFn) -> dict:
        sub = [p for p in probes if fn(p)]
        fills = [
            {
                "symbol": p["symbol"],
                "side": p["side"],
                "t_entry": p["t_entry"],
                "t_exit": p["t_exit"],
                "outcome": p["outcome"],
                "pnl_usd": p["pnl_per_usd"] * NOTIONAL,
                "pnl_r": p["pnl_r"],
            }
            for p in sub
        ]
        s = summarize(fills)
        s["name"] = name
        return s

    singles = [eval_filter(n, f) for n, f in filters.items()]
    singles.sort(key=lambda x: (x["winRate"], x["profitFactor"], x["pnlUsd"]), reverse=True)

    print("\n===== SINGLE FILTERS (rank by WR) =====", flush=True)
    print(
        f"{'Filter':<16} {'N':>5} {'WR%':>6} {'PF':>5} {'PnL$':>8} {'avgR':>6} {'DD$':>6}",
        flush=True,
    )
    for s in singles:
        print(
            f"{s['name']:<16} {s['trades']:>5} {s['winRate']:>6.1f} {s['profitFactor']:>5.2f} "
            f"{s['pnlUsd']:>+8.0f} {s['avgR']:>+6.2f} {s['maxDrawdownUsd']:>6.0f}",
            flush=True,
        )

    # Candidate pool for combos: top WR with enough trades and PF>=1.2, exclude BASE/AGPRO_A tiny
    candidates = [
        s["name"]
        for s in singles
        if s["name"] != "BASE"
        and s["trades"] >= MIN_TRADES_STRICT
        and s["profitFactor"] >= 1.2
        and s["winRate"] >= singles[0]["winRate"] - 8  # near top band; refined below
    ]
    # Prefer filters that beat BASE WR
    base_wr = next(s["winRate"] for s in singles if s["name"] == "BASE")
    beaters = [
        s["name"]
        for s in singles
        if s["name"] != "BASE"
        and s["trades"] >= MIN_TRADES_STRICT
        and s["winRate"] >= base_wr
        and s["profitFactor"] >= 1.3
    ]
    # Always include strong structural filters even if WR slightly below
    must = [
        n
        for n in (
            "DAILY_WITH",
            "EMA_STACK",
            "EMA20_ALIGN",
            "MACD_ALIGN",
            "DI_ALIGN",
            "RSI_REVERSAL",
            "STOCH_REVERSAL",
            "AGPRO_B",
            "AGPRO_C",
            "ADX_TREND",
            "VOL_BREAK_1_2",
        )
        if n in filters
    ]
    pool = sorted(set(beaters) | set(must))
    print(f"\nCombo pool ({len(pool)}): {pool}", flush=True)

    combo_results = []
    # pairs
    for a, b in itertools.combinations(pool, 2):
        fn = lambda p, a=a, b=b: filters[a](p) and filters[b](p)
        s = eval_filter(f"{a}+{b}", fn)
        if s["trades"] >= MIN_TRADES_COMBO:
            combo_results.append(s)
    # triples from top-WR singles in pool
    top_for_triple = [
        s["name"]
        for s in sorted(
            [x for x in singles if x["name"] in pool],
            key=lambda x: x["winRate"],
            reverse=True,
        )[:8]
    ]
    for a, b, c in itertools.combinations(top_for_triple, 3):
        fn = lambda p, a=a, b=b, c=c: filters[a](p) and filters[b](p) and filters[c](p)
        s = eval_filter(f"{a}+{b}+{c}", fn)
        if s["trades"] >= MIN_TRADES_COMBO:
            combo_results.append(s)

    combo_results.sort(key=lambda x: (x["winRate"], x["profitFactor"], x["pnlUsd"]), reverse=True)

    print("\n===== TOP COMBOS (WR, N≥100) =====", flush=True)
    print(
        f"{'Combo':<48} {'N':>5} {'WR%':>6} {'PF':>5} {'PnL$':>8} {'avgR':>6}",
        flush=True,
    )
    for s in combo_results[:25]:
        print(
            f"{s['name']:<48} {s['trades']:>5} {s['winRate']:>6.1f} {s['profitFactor']:>5.2f} "
            f"{s['pnlUsd']:>+8.0f} {s['avgR']:>+6.2f}",
            flush=True,
        )

    # Best accuracy with constraints
    def pick(rows: List[dict], min_n: int) -> Optional[dict]:
        ok = [r for r in rows if r["trades"] >= min_n and r["profitFactor"] >= 1.3]
        if not ok:
            return None
        return max(ok, key=lambda x: (x["winRate"], x["profitFactor"], x["pnlUsd"]))

    all_rows = singles + combo_results
    best_acc = pick(all_rows, MIN_TRADES_STRICT)
    best_acc_loose = pick(all_rows, MIN_TRADES_COMBO)
    # balanced: maximize WR * log(n) * PF among n>=200
    import math

    balanced = [
        r
        for r in all_rows
        if r["trades"] >= 200 and r["profitFactor"] >= 1.5 and r["name"] != "BASE"
    ]
    best_bal = (
        max(
            balanced,
            key=lambda x: x["winRate"] * math.log10(x["trades"]) * min(x["profitFactor"], 3.0),
        )
        if balanced
        else None
    )
    base = next(s for s in singles if s["name"] == "BASE")

    print("\n===== VERDICT =====", flush=True)
    print(
        f"BASE: WR {base['winRate']:.1f}% · n={base['trades']} · PF {base['profitFactor']:.2f} · "
        f"PnL {base['pnlUsd']:+.0f}",
        flush=True,
    )
    if best_acc:
        print(
            f"Best accuracy (n≥{MIN_TRADES_STRICT}): {best_acc['name']} · "
            f"WR {best_acc['winRate']:.1f}% · n={best_acc['trades']} · "
            f"PF {best_acc['profitFactor']:.2f} · PnL {best_acc['pnlUsd']:+.0f}",
            flush=True,
        )
    if best_acc_loose and (not best_acc or best_acc_loose["name"] != best_acc["name"]):
        print(
            f"Best accuracy (n≥{MIN_TRADES_COMBO}): {best_acc_loose['name']} · "
            f"WR {best_acc_loose['winRate']:.1f}% · n={best_acc_loose['trades']} · "
            f"PF {best_acc_loose['profitFactor']:.2f} · PnL {best_acc_loose['pnlUsd']:+.0f}",
            flush=True,
        )
    if best_bal:
        print(
            f"Best balanced: {best_bal['name']} · WR {best_bal['winRate']:.1f}% · "
            f"n={best_bal['trades']} · PF {best_bal['profitFactor']:.2f} · "
            f"PnL {best_bal['pnlUsd']:+.0f}",
            flush=True,
        )

    out = {
        "label": "Indicator confluence accuracy bakeoff",
        "manage": MODE,
        "notional": NOTIONAL,
        "base": base,
        "singles": singles,
        "topCombos": combo_results[:40],
        "verdict": {
            "bestAccuracy_n150": best_acc,
            "bestAccuracy_n100": best_acc_loose,
            "bestBalanced_n200": best_bal,
        },
        "updatedAt": datetime.now(timezone.utc).isoformat(),
    }
    path = OUT / "bt_365d_indicator_accuracy.json"
    path.write_text(json.dumps(out, indent=2))
    md = [
        "# Indicator confluence · maximize entry accuracy (WR)",
        "",
        f"Base D3A-10-09 fixed ${NOTIONAL:.0f}: WR **{base['winRate']:.1f}%** · n={base['trades']} · PF {base['profitFactor']:.2f}",
        "",
        "## Top singles",
        "",
        "| Filter | N | WR% | PF | PnL | avgR |",
        "|---|---:|---:|---:|---:|---:|",
    ]
    for s in singles[:15]:
        md.append(
            f"| {s['name']} | {s['trades']} | {s['winRate']:.1f} | {s['profitFactor']:.2f} | "
            f"{s['pnlUsd']:+,.0f} | {s['avgR']:+.2f} |"
        )
    md += ["", "## Top combos", "", "| Combo | N | WR% | PF | PnL |", "|---|---:|---:|---:|---:|"]
    for s in combo_results[:15]:
        md.append(
            f"| {s['name']} | {s['trades']} | {s['winRate']:.1f} | {s['profitFactor']:.2f} | "
            f"{s['pnlUsd']:+,.0f} |"
        )
    if best_acc:
        md += [
            "",
            f"**Best accuracy (n≥{MIN_TRADES_STRICT}):** `{best_acc['name']}` · "
            f"WR **{best_acc['winRate']:.1f}%** (Δ {best_acc['winRate']-base['winRate']:+.1f} vs base)",
        ]
    if best_bal:
        md += [
            f"**Best balanced:** `{best_bal['name']}` · WR **{best_bal['winRate']:.1f}%** · "
            f"n={best_bal['trades']} · PF {best_bal['profitFactor']:.2f}",
        ]
    md_path = OUT / "bt_365d_indicator_accuracy.md"
    md_path.write_text("\n".join(md) + "\n")
    print(f"\nSaved {path}")
    print(f"Saved {md_path}")
    return 0


if __name__ == "__main__":
    raise SystemExit(main())

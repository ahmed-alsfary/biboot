#!/usr/bin/env python3
"""
Strategy 1 scale-in backtest (H4+H1 · VOL≥1.3 · AGPro≥60 · Daily WITH).

Each signal opens up to 4 entries ("تحميل"):
  long  → buy dips toward stop at 0%, 25%, 50%, 75% of risk
  short → sell rips toward stop at 0%, 25%, 50%, 75% of risk
Tranche 0 fills at signal entry; 1–3 fill when price touches level.
Each filled tranche = 1/4 of riskFrac notional, managed D3A-10-09.

Usage:
  PYTHONUNBUFFERED=1 python3 scripts/dtb_scalein_h4h1_bt.py
"""

from __future__ import annotations

import json
import sys
from collections import Counter, defaultdict
from datetime import datetime, timezone
from pathlib import Path
from typing import Dict, List, Optional, Tuple

REPO = Path(__file__).resolve().parents[1]
sys.path.insert(0, str(REPO / "scripts"))

from double_top_bottom_4h_bt import (  # noqa: E402
    agg_1d,
    agg_1h,
    agg_4h,
    daily_trend_at,
    detect_double_bottom,
    detect_double_top,
    find_swings,
    load_5m,
    resolve_quality_entry,
)
from dtb_agpro_quality_bt import agpro_quality_score, recover_sig  # noqa: E402
from dtb_h1_year_bt import (  # noqa: E402
    MAX_AFTER_I2,
    MAX_SEP,
    MIN_SEP,
    RETEST_BARS,
    SWING_LOOKBACK,
    compound_replay,
    summarize_fills,
)
from dtb_manage_bakeoff import find_idx, simulate_mode, wilder_atr  # noqa: E402

OUT4 = REPO / "artifacts" / "backtests" / "double_tb_4h"
OUT1 = REPO / "artifacts" / "backtests" / "double_tb_1h"
OUT = REPO / "artifacts" / "backtests" / "double_tb_h4h1"
OUT.mkdir(parents=True, exist_ok=True)

BEST_H4 = OUT4 / "bt_365d_BEST_fills.jsonl"
H1_BASE = OUT1 / "bt_365d_H1_D3A1009_compound_fills.jsonl"

CAPITAL = 3000.0
RISK_FRAC = 0.20
MODE = "D3A-10-09"
VOL_MIN = 1.3
AGPRO_MIN = 60.0
N_TRANCHES = 4
# fractions of risk from entry toward stop (0 = signal entry)
SCALE_FRACS = (0.0, 0.25, 0.50, 0.75)
SL_BUFFER = 0.003
TP_MULT = 2.5
RR_FALLBACK = 2.5
TOL = 0.018


def month_key(ms: int) -> str:
    return datetime.fromtimestamp(ms / 1000, tz=timezone.utc).strftime("%Y-%m")


def build_h4_signals() -> Tuple[List[dict], Counter]:
    raw = [json.loads(l) for l in BEST_H4.read_text().splitlines() if l.strip()]
    cache4: Dict[str, List[dict]] = {}
    cache1d: Dict[str, List[dict]] = {}
    atr_cache: Dict[str, List[float]] = {}
    bars_cache: Dict[str, List[dict]] = {}
    out: List[dict] = []
    rej: Counter = Counter()

    for r in raw:
        sym = r["symbol"]
        if sym not in cache4:
            b5 = load_5m(sym)
            cache4[sym] = agg_4h(b5) if b5 else []
            cache1d[sym] = agg_1d(b5) if b5 else []
            atr_cache[sym] = wilder_atr(cache4[sym]) if cache4[sym] else []
            bars_cache[sym] = cache4[sym]
        bars = cache4[sym]
        if not bars:
            rej["no_bars"] += 1
            continue
        i = find_idx(bars, int(r["t_entry"]))
        vol = float(bars[i].get("v") or 0)
        vol_avg = sum(float(bars[k].get("v") or 0) for k in range(max(0, i - 20), i)) / max(
            1, min(20, i)
        )
        vol_ratio = vol / vol_avg if vol_avg > 0 else 1.0
        if vol_ratio < VOL_MIN:
            rej["vol"] += 1
            continue
        sig = recover_sig(bars, i, r["side"])
        if not sig:
            rej["no_sig"] += 1
            continue
        agpro, _ = agpro_quality_score(bars, atr_cache[sym], sig)
        if agpro < AGPRO_MIN:
            rej["agpro"] += 1
            continue
        trend = daily_trend_at(cache1d[sym], int(r["t_entry"]), sma_period=20)
        if r["side"] == "long" and trend != "up":
            rej["daily"] += 1
            continue
        if r["side"] == "short" and trend != "down":
            rej["daily"] += 1
            continue
        out.append(
            {
                "symbol": sym,
                "side": r["side"],
                "tf": "4h",
                "entry_i": i,
                "entry": float(r["entry"]),
                "stop": float(r["stop"]),
                "take": float(r["take"]),
                "t_signal": int(bars[i]["t"]),
                "agpro": agpro,
                "vol_ratio": round(vol_ratio, 3),
                "daily_trend": trend,
                "atr": atr_cache[sym],
                "bars": bars,
            }
        )
    return out, rej


def recover_h1(bars: List[dict], entry_i: int, side: str) -> Optional[dict]:
    highs, lows = find_swings(bars)
    det_kw = dict(
        tol=TOL,
        min_sep=MIN_SEP,
        max_sep=MAX_SEP,
        max_after_i2=MAX_AFTER_I2,
        swing_lookback=SWING_LOOKBACK,
    )
    for bi in range(entry_i, max(60, entry_i - 50), -1):
        sig = (
            detect_double_bottom(bars, bi, lows, **det_kw)
            if side == "long"
            else detect_double_top(bars, bi, highs, **det_kw)
        )
        if sig and sig["side"] == side and int(sig["break_i"]) <= entry_i:
            return sig
    return None


def build_h1_signals() -> Tuple[List[dict], Counter]:
    raw = [json.loads(l) for l in H1_BASE.read_text().splitlines() if l.strip()]
    seen = set()
    rows = []
    for r in raw:
        k = (r["symbol"], r["t_entry"], r["side"])
        if k in seen:
            continue
        seen.add(k)
        rows.append(r)

    cache1: Dict[str, List[dict]] = {}
    atr_c: Dict[str, List[float]] = {}
    d1: Dict[str, List[dict]] = {}
    out: List[dict] = []
    rej: Counter = Counter()

    for n, r in enumerate(rows, 1):
        sym = r["symbol"]
        if sym not in cache1:
            b5 = load_5m(sym)
            cache1[sym] = agg_1h(b5) if b5 else []
            atr_c[sym] = wilder_atr(cache1[sym]) if cache1[sym] else []
            d1[sym] = agg_1d(b5) if b5 else []
        bars = cache1[sym]
        if not bars:
            rej["no_bars"] += 1
            continue
        i = find_idx(bars, int(r["t_entry"]))
        vol = float(bars[i].get("v") or 0)
        vol_avg = sum(float(bars[k].get("v") or 0) for k in range(max(0, i - 20), i)) / max(
            1, min(20, i)
        )
        vol_ratio = vol / vol_avg if vol_avg > 0 else 1.0
        if vol_ratio < VOL_MIN:
            rej["vol"] += 1
            continue
        sig = recover_h1(bars, i, r["side"])
        if not sig:
            rej["no_sig"] += 1
            continue
        score, _ = agpro_quality_score(bars, atr_c[sym], sig)
        if score < AGPRO_MIN:
            rej["agpro"] += 1
            continue
        trend = daily_trend_at(d1[sym], int(r["t_entry"]), sma_period=20)
        if r["side"] == "long" and trend != "up":
            rej["daily"] += 1
            continue
        if r["side"] == "short" and trend != "down":
            rej["daily"] += 1
            continue
        resolved = resolve_quality_entry(bars, sig, retest_bars=RETEST_BARS, retest_only=True)
        if not resolved:
            rej["retest"] += 1
            continue
        entry_i, entry, entry_mode = resolved
        if abs(int(bars[entry_i]["t"]) - int(r["t_entry"])) > 2 * 3600 * 1000:
            entry_i = i
            entry = float(bars[i]["c"])
            entry_mode = "retest"
        neck = float(sig["neck"])
        height = float(sig["height"])
        if r["side"] == "long":
            stop = float(sig["trough"]) * (1 - SL_BUFFER)
            if entry_mode == "retest":
                stop = min(stop, float(bars[entry_i]["l"]) * (1 - SL_BUFFER))
            take = neck + height * TP_MULT
            if take <= entry:
                take = entry + RR_FALLBACK * (entry - stop)
        else:
            stop = float(sig["peak"]) * (1 + SL_BUFFER)
            if entry_mode == "retest":
                stop = max(stop, float(bars[entry_i]["h"]) * (1 + SL_BUFFER))
            take = neck - height * TP_MULT
            if take >= entry:
                take = entry - RR_FALLBACK * (stop - entry)
        risk = abs(entry - stop)
        if risk <= 0 or risk / entry > 0.08:
            if r["side"] == "long":
                stop = entry * (1 - 0.035)
                take = max(take, entry + RR_FALLBACK * (entry - stop))
            else:
                stop = entry * (1 + 0.035)
                take = min(take, entry - RR_FALLBACK * (stop - entry))
        out.append(
            {
                "symbol": sym,
                "side": r["side"],
                "tf": "1h",
                "entry_i": entry_i,
                "entry": float(entry),
                "stop": float(stop),
                "take": float(take),
                "t_signal": int(bars[entry_i]["t"]),
                "agpro": score,
                "vol_ratio": round(vol_ratio, 3),
                "daily_trend": trend,
                "atr": atr_c[sym],
                "bars": bars,
            }
        )
        if n % 2000 == 0:
            print(f"… H1 {n}/{len(rows)} keep {len(out)}", flush=True)
    return out, rej


def _single_exit_ms(sig: dict) -> int:
    """Busy-until time from a single-entry D3A sim (merge parity with prior dual TF)."""
    mf = simulate_mode(
        MODE,
        sig["bars"],
        sig["entry_i"],
        sig["side"],
        sig["entry"],
        sig["stop"],
        sig["take"],
        atr=sig["atr"],
        notional=1.0,
    )
    return int(mf.t_exit) if mf else int(sig["t_signal"])


def merge_h4_priority(h4: List[dict], h1: List[dict]) -> Tuple[List[dict], dict]:
    selected: List[dict] = []
    busy: Dict[str, int] = {}
    skip = 0
    for p in sorted(h4, key=lambda x: (x["t_signal"], x["symbol"])):
        if p["t_signal"] < busy.get(p["symbol"], 0):
            continue
        selected.append(p)
        busy[p["symbol"]] = _single_exit_ms(p)
    h4n = len(selected)
    for p in sorted(h1, key=lambda x: (x["t_signal"], x["symbol"])):
        if p["t_signal"] < busy.get(p["symbol"], 0):
            skip += 1
            continue
        selected.append(p)
        busy[p["symbol"]] = _single_exit_ms(p)
    selected.sort(key=lambda x: (x["t_signal"], x["symbol"]))
    return selected, {"h4Kept": h4n, "h1Added": len(selected) - h4n, "h1SkippedOverlap": skip}


def scale_levels(side: str, entry: float, stop: float) -> List[float]:
    risk = abs(entry - stop)
    levels = []
    for f in SCALE_FRACS:
        if side == "long":
            levels.append(entry - f * risk)  # lower = better
        else:
            levels.append(entry + f * risk)  # higher = better
    return levels


def simulate_scale_in(sig: dict) -> List[dict]:
    """Fill up to 4 tranches; each managed with D3A independently (notional=1)."""
    bars = sig["bars"]
    atr = sig["atr"]
    side = sig["side"]
    entry0 = float(sig["entry"])
    stop = float(sig["stop"])
    take = float(sig["take"])
    i0 = int(sig["entry_i"])
    levels = scale_levels(side, entry0, stop)
    filled_flags = [False] * N_TRANCHES
    fill_i = [-1] * N_TRANCHES
    fill_px = [0.0] * N_TRANCHES
    # tranche 0 immediate
    filled_flags[0] = True
    fill_i[0] = i0
    fill_px[0] = levels[0]

    # walk bars to fill remaining / cancel on stop or take before fill
    for j in range(i0, len(bars)):
        h, l = float(bars[j]["h"]), float(bars[j]["l"])
        # cancel unfilled if adverse stop hit first (price through original stop)
        if side == "long" and l <= stop:
            break
        if side == "short" and h >= stop:
            break
        # cancel unfilled if take already reached without needing more load
        if side == "long" and h >= take:
            break
        if side == "short" and l <= take:
            break
        for t in range(1, N_TRANCHES):
            if filled_flags[t]:
                continue
            lvl = levels[t]
            touched = (l <= lvl <= h) if True else False
            if side == "long":
                touched = l <= lvl
            else:
                touched = h >= lvl
            if touched:
                filled_flags[t] = True
                fill_i[t] = j
                fill_px[t] = lvl

        if all(filled_flags):
            break
        # safety horizon
        if j - i0 > 80:
            break

    probes: List[dict] = []
    for t in range(N_TRANCHES):
        if not filled_flags[t]:
            continue
        ei = fill_i[t]
        ep = fill_px[t]
        # stop must still be valid vs entry
        if side == "long" and stop >= ep:
            continue
        if side == "short" and stop <= ep:
            continue
        mf = simulate_mode(
            MODE,
            bars,
            ei,
            side,
            ep,
            stop,
            take,
            atr=atr,
            notional=1.0,
        )
        if not mf:
            continue
        probes.append(
            {
                "symbol": sig["symbol"],
                "side": side,
                "tf": sig["tf"],
                "tranche": t,
                "n_tranches_plan": N_TRANCHES,
                "t_entry": mf.t_entry,
                "t_exit": mf.t_exit,
                "outcome": mf.outcome,
                "pnl_per_usd": mf.pnl_usd,
                "pnl_r": mf.pnl_r,
                "bars_held": mf.bars_held,
                "agpro": sig["agpro"],
                "vol_ratio": sig["vol_ratio"],
                "daily_trend": sig["daily_trend"],
                "entry": ep,
                "stop": stop,
                "take": take,
                "signal_entry": entry0,
                "setup_id": f"{sig['symbol']}|{sig['tf']}|{sig['t_signal']}",
            }
        )
    return probes


def compound_scale(
    probes: List[dict], capital: float, risk_frac: float, n_tranches: int = N_TRANCHES
) -> Tuple[List[dict], dict]:
    """
    Size each tranche at (equity * risk_frac / n_tranches) using equity at the
    *setup signal* time (first tranche entry). Same budget split across fills.
    """
    # group by setup
    by_setup: Dict[str, List[dict]] = defaultdict(list)
    for p in probes:
        by_setup[p["setup_id"]].append(p)

    # order setups by first entry
    setup_order = sorted(
        by_setup.keys(),
        key=lambda sid: min(x["t_entry"] for x in by_setup[sid]),
    )

    equity = capital
    peak = equity
    max_dd = 0.0
    open_tr: List[dict] = []
    fills: List[dict] = []
    max_conc = 0
    # map setup -> notional_per_tranche locked at open
    setup_notionals: Dict[str, float] = {}

    def close_due(ts: int) -> None:
        nonlocal equity, peak, max_dd
        due = sorted(
            [t for t in open_tr if t["t_exit"] <= ts],
            key=lambda x: (x["t_exit"], x["t_entry"], x["symbol"], x.get("tranche", 0)),
        )
        open_tr[:] = [t for t in open_tr if t["t_exit"] > ts]
        for t in due:
            equity += t["pnl_usd"]
            peak = max(peak, equity)
            max_dd = max(max_dd, peak - equity)
            fills.append(t)

    # flatten: emit each tranche at its t_entry, but lock size on first tranche of setup
    flat = []
    for sid in setup_order:
        for p in sorted(by_setup[sid], key=lambda x: (x["t_entry"], x["tranche"])):
            flat.append(p)

    for p in flat:
        close_due(p["t_entry"])
        sid = p["setup_id"]
        if sid not in setup_notionals:
            setup_notionals[sid] = max(10.0, equity * risk_frac / n_tranches)
        notional = setup_notionals[sid]
        trade = {
            **{k: p[k] for k in p if k != "pnl_per_usd"},
            "notional": round(notional, 4),
            "pnl_usd": p["pnl_per_usd"] * notional,
            "equity_at_entry": round(equity, 4),
        }
        open_tr.append(trade)
        max_conc = max(max_conc, len(open_tr))
    if open_tr:
        close_due(max(t["t_exit"] for t in open_tr) + 1)

    fills.sort(key=lambda x: (x["t_exit"], x["t_entry"], x["symbol"], x.get("tranche", 0)))
    by_m: Dict[str, List[dict]] = defaultdict(list)
    for f in fills:
        by_m[month_key(f["t_exit"])].append(f)
    months = []
    eq = capital
    start_eq: Dict[str, float] = {}
    for f in fills:
        mk = month_key(f["t_exit"])
        if mk not in start_eq:
            start_eq[mk] = eq
        eq += f["pnl_usd"]
    for mk in sorted(by_m):
        rows = by_m[mk]
        m_pnl = sum(f["pnl_usd"] for f in rows)
        wins = sum(1 for f in rows if f["pnl_usd"] > 0)
        months.append(
            {
                "month": mk,
                "trades": len(rows),
                "setups": len({f["setup_id"] for f in rows}),
                "wins": wins,
                "losses": sum(1 for f in rows if f["pnl_usd"] < 0),
                "winRate": round(wins / len(rows) * 100, 1) if rows else 0,
                "pnlUsd": round(m_pnl, 2),
                "avgNotional": round(sum(f["notional"] for f in rows) / len(rows), 2),
                "startEquity": round(start_eq[mk], 2),
                "endEquity": round(start_eq[mk] + m_pnl, 2),
                "outcomes": dict(Counter(f["outcome"] for f in rows)),
            }
        )
    return fills, {
        "endEquity": round(equity, 2),
        "pnlTotal": round(equity - capital, 2),
        "maxDrawdownUsd": round(max_dd, 2),
        "maxConcurrentOpens": max_conc,
        "months": months,
        "setups": len(setup_notionals),
    }


def main() -> int:
    print(
        f"=== Scale-in ×{N_TRANCHES} · H4+H1 · VOL≥{VOL_MIN} AGPro≥{AGPRO_MIN} · "
        f"risk {RISK_FRAC*100:.0f}% split /{N_TRANCHES} · {MODE} ===",
        flush=True,
    )
    print("Building H4…", flush=True)
    h4, rej4 = build_h4_signals()
    print(f"H4 signals {len(h4)} rej {dict(rej4)}", flush=True)
    print("Building H1…", flush=True)
    h1, rej1 = build_h1_signals()
    print(f"H1 signals {len(h1)} rej {dict(rej1)}", flush=True)

    merged, meta = merge_h4_priority(h4, h1)
    print(f"Merged setups {meta}", flush=True)

    all_probes: List[dict] = []
    fill_hist = Counter()
    for n, sig in enumerate(merged, 1):
        legs = simulate_scale_in(sig)
        fill_hist[len(legs)] += 1
        all_probes.extend(legs)
        if n % 100 == 0:
            print(f"… scale-sim {n}/{len(merged)} legs={len(all_probes)}", flush=True)

    print(f"Legs filled: {len(all_probes)} · per-setup fill count {dict(sorted(fill_hist.items()))}", flush=True)

    # fixed: $300 total per setup → $75/tranche
    fixed_notional = 300.0 / N_TRANCHES
    fixed_fills = [
        {**p, "notional": fixed_notional, "pnl_usd": p["pnl_per_usd"] * fixed_notional}
        for p in all_probes
    ]
    fixed = summarize_fills(fixed_fills, CAPITAL)
    # patch avgHoldBars if missing bars_held on some
    comp_fills, comp = compound_scale(all_probes, CAPITAL, RISK_FRAC, N_TRANCHES)

    setups_n = len({p["setup_id"] for p in all_probes})
    avg_legs = len(all_probes) / setups_n if setups_n else 0
    months_pos = all(m["pnlUsd"] > 0 for m in comp["months"])

    payload = {
        "label": f"H4+H1 scale-in ×{N_TRANCHES} · VOL≥{VOL_MIN} AGPro≥{AGPRO_MIN} Daily WITH · {MODE}",
        "profile": "SCALEIN4_VOL13_AGPRO60_DAILY_risk20",
        "timeframes": ["4h", "1h"],
        "scaleIn": {
            "tranches": N_TRANCHES,
            "fracs": list(SCALE_FRACS),
            "note": "long loads lower / short loads higher toward stop; tranche0 at signal",
        },
        "filters": {"volMin": VOL_MIN, "agproMin": AGPRO_MIN, "dailyTrend": "WITH"},
        "manage": MODE,
        "capital": CAPITAL,
        "riskFrac": RISK_FRAC,
        "merge": meta,
        "rejected": {"h4": dict(rej4), "h1": dict(rej1)},
        "setups": setups_n,
        "legs": len(all_probes),
        "avgLegsPerSetup": round(avg_legs, 2),
        "fillCountHist": dict(sorted(fill_hist.items())),
        "fixed": fixed,
        "compound": {
            "endEquity": comp["endEquity"],
            "pnlTotal": comp["pnlTotal"],
            "maxDrawdownUsd": comp["maxDrawdownUsd"],
            "maxConcurrentOpens": comp["maxConcurrentOpens"],
            "months": comp["months"],
            "allMonthsPositive": months_pos,
            "setups": comp["setups"],
        },
        "compareSingleEntry_risk20": {
            "trades": 576,
            "winRate": 67.01,
            "compoundEnd": 28720.72,
            "maxDrawdownUsd": 2674.26,
        },
        "updatedAt": datetime.now(timezone.utc).isoformat(),
    }

    path = OUT / "bt_365d_SCALEIN4_H4H1.json"
    path.write_text(json.dumps(payload, indent=2))
    (OUT4 / "bt_365d_SCALEIN4_H4H1.json").write_text(json.dumps(payload, indent=2))

    md = [
        f"# Dual TF · Scale-in ×{N_TRANCHES} · H4+H1",
        "",
        f"VOL≥{VOL_MIN} · AGPro≥{AGPRO_MIN} · Daily WITH · {MODE} · risk {RISK_FRAC*100:.0f}% ÷ {N_TRANCHES}",
        f"Setups **{setups_n}** · Legs **{len(all_probes)}** · avg {avg_legs:.2f}/setup",
        f"Fill hist: {dict(sorted(fill_hist.items()))}",
        "",
        f"Fixed $300/setup: n=**{fixed['trades']}** · WR **{fixed['winRate']:.1f}%** · "
        f"PF **{fixed['profitFactor']:.2f}** · PnL **{fixed['pnlUsd']:+,.0f}** · DD ${fixed['maxDrawdownUsd']:,.0f}",
        "",
        f"Compound: End **${comp['endEquity']:,.2f}** · PnL **{comp['pnlTotal']:+,.2f}** · "
        f"DD ${comp['maxDrawdownUsd']:,.2f} · concurrent {comp['maxConcurrentOpens']}",
        "",
        "| الشهر | بداية | Legs | Setups | WR% | PnL | نهاية |",
        "|---|---:|---:|---:|---:|---:|---:|",
    ]
    for m in comp["months"]:
        md.append(
            f"| {m['month']} | ${m['startEquity']:,.0f} | {m['trades']} | {m['setups']} | "
            f"{m['winRate']:.1f} | {m['pnlUsd']:+,.0f} | ${m['endEquity']:,.0f} |"
        )
    md_path = OUT / "bt_365d_SCALEIN4_H4H1_monthly.md"
    md_path.write_text("\n".join(md) + "\n")
    (OUT4 / "bt_365d_SCALEIN4_H4H1_monthly.md").write_text("\n".join(md) + "\n")

    with (OUT / "bt_365d_SCALEIN4_H4H1_compound_fills.jsonl").open("w") as fh:
        for f in comp_fills:
            fh.write(json.dumps({k: f[k] for k in f if k != "bars"}, default=float) + "\n")

    # active evidence pointer
    (OUT / "bt_365d_HA_relax_H4H1.json").write_text(json.dumps(payload, indent=2))
    (OUT / "bt_365d_HA_relax_H4H1_monthly.md").write_text("\n".join(md) + "\n")

    print("\n===== FIXED =====", flush=True)
    print(
        f"legs={fixed['trades']} setups={setups_n} WR={fixed['winRate']:.1f}% "
        f"PF={fixed['profitFactor']:.2f} PnL={fixed['pnlUsd']:+.2f} DD=${fixed['maxDrawdownUsd']:.2f}",
        flush=True,
    )
    print("\n===== COMPOUND risk20 /4 =====", flush=True)
    print(
        f"End ${comp['endEquity']:,.2f} PnL {comp['pnlTotal']:+,.2f} "
        f"DD ${comp['maxDrawdownUsd']:,.2f} conc={comp['maxConcurrentOpens']} allPos={months_pos}",
        flush=True,
    )
    for m in comp["months"]:
        print(
            f"  {m['month']} legs={m['trades']:>3} setups={m['setups']:>3} "
            f"WR={m['winRate']:5.1f} PnL={m['pnlUsd']:+8.0f} "
            f"{m['startEquity']:.0f}->{m['endEquity']:.0f}",
            flush=True,
        )
    print("Saved", path, flush=True)
    return 0


if __name__ == "__main__":
    raise SystemExit(main())

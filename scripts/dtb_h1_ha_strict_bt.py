#!/usr/bin/env python3
"""
H1 year backtest with HA-strict entry stack:
  VOL break ≥ 1.5× · AGPro ≥ 70 (B+) · Daily trend WITH
  + retest-only + coin gate + TP×2.5
  Manage: D3A-10-09 · fixed $300 + compound 10%

Usage:
  PYTHONUNBUFFERED=1 python3 scripts/dtb_h1_ha_strict_bt.py
"""

from __future__ import annotations

import json
import sys
from collections import Counter, defaultdict
from datetime import datetime, timezone
from pathlib import Path
from typing import Dict, List, Tuple

REPO = Path(__file__).resolve().parents[1]
sys.path.insert(0, str(REPO / "scripts"))

from double_top_bottom_4h_bt import (  # noqa: E402
    agg_1d,
    agg_1h,
    daily_trend_at,
    detect_double_bottom,
    detect_double_top,
    find_swings,
    load_5m,
    load_universe,
    resolve_quality_entry,
)
from dtb_agpro_quality_bt import agpro_quality_score  # noqa: E402
from dtb_coin_quality import evaluate_coin_at_entry  # noqa: E402
from dtb_h1_year_bt import (  # noqa: E402
    MAX_AFTER_I2,
    MAX_SEP,
    MIN_BARS,
    MIN_SEP,
    RETEST_BARS,
    SCAN_START,
    SWING_LOOKBACK,
    compound_replay,
    month_key,
    summarize_fills,
)
from dtb_manage_bakeoff import simulate_mode, wilder_atr  # noqa: E402

OUT = REPO / "artifacts" / "backtests" / "double_tb_1h"
OUT.mkdir(parents=True, exist_ok=True)

CAPITAL = 3000.0
NOTIONAL = 300.0
RISK_FRAC = 0.10
MODE = "D3A-10-09"
VOL_MIN = 1.5
AGPRO_MIN = 70.0


def collect_ha_entries(
    symbol: str,
    bars_1h: List[dict],
    bars_5m: List[dict],
    atr: List[float],
    bars_1d: List[dict],
    *,
    start_ms: int,
    end_ms: int,
) -> Tuple[List[dict], Counter]:
    rej: Counter = Counter()
    if len(bars_1h) < MIN_BARS:
        return [], rej
    highs, lows = find_swings(bars_1h)
    out: List[dict] = []
    cool_until = -1
    used: set = set()
    det_kw = dict(
        tol=0.018,
        min_sep=MIN_SEP,
        max_sep=MAX_SEP,
        max_after_i2=MAX_AFTER_I2,
        swing_lookback=SWING_LOOKBACK,
    )

    for i in range(SCAN_START, len(bars_1h) - 2):
        t = int(bars_1h[i]["t"])
        if t < start_ms or t > end_ms or i < cool_until:
            continue
        sig = detect_double_bottom(bars_1h, i, lows, **det_kw) or detect_double_top(
            bars_1h, i, highs, **det_kw
        )
        if not sig:
            continue
        key = (sig["pattern"], sig["i1"], sig["i2"])
        if key in used:
            continue
        resolved = resolve_quality_entry(
            bars_1h, sig, retest_bars=RETEST_BARS, retest_only=True
        )
        if not resolved:
            continue
        entry_i, entry, entry_mode = resolved
        if int(bars_1h[entry_i]["t"]) > end_ms:
            continue

        gate = evaluate_coin_at_entry(
            symbol,
            bars_5m,
            int(bars_1h[entry_i]["t"]),
            min_quote_vol_24h=5_000_000.0,
            min_age_days=30.0,
            require_quality_coin=True,
        )
        if not gate.ok:
            rej["coin_gate"] += 1
            continue

        # HA: volume at entry bar vs prior 20
        vol = float(bars_1h[entry_i].get("v") or 0)
        vol_avg = sum(
            float(bars_1h[k].get("v") or 0) for k in range(max(0, entry_i - 20), entry_i)
        ) / max(1, min(20, entry_i))
        vol_ratio = vol / vol_avg if vol_avg > 0 else 1.0
        if vol_ratio < VOL_MIN:
            rej["vol"] += 1
            continue

        score, parts = agpro_quality_score(bars_1h, atr, sig)
        if score < AGPRO_MIN:
            rej["agpro"] += 1
            continue

        trend = daily_trend_at(bars_1d, int(bars_1h[entry_i]["t"]), sma_period=20)
        if sig["side"] == "long" and trend != "up":
            rej["daily"] += 1
            continue
        if sig["side"] == "short" and trend != "down":
            rej["daily"] += 1
            continue

        neck = float(sig["neck"])
        height = float(sig["height"])
        sl_buffer = 0.003
        tp_mult = 2.5
        rr_fallback = 2.5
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
        if risk <= 0 or reward / risk < 1.2:
            continue
        if abs(entry - neck) / max(height, 1e-12) > 0.45:
            continue

        out.append(
            {
                "symbol": symbol,
                "side": sig["side"],
                "pattern": f"{sig['pattern']}:{entry_mode}",
                "t_entry": int(bars_1h[entry_i]["t"]),
                "entry_i": entry_i,
                "entry": entry,
                "stop": stop,
                "take": take,
                "agpro": score,
                "vol_ratio": round(vol_ratio, 3),
                "daily_trend": trend,
                "parts": parts,
            }
        )
        used.add(key)
        cool_until = entry_i + 6
    return out, rej


def main() -> int:
    symbols = load_universe(all_cache=True)
    btc = load_5m("BTCUSDT")
    if not btc:
        raise SystemExit("BTCUSDT cache missing")
    end_ms = int(btc[-1]["t"])
    start_ms = end_ms - 365 * 24 * 3600 * 1000
    warmup_ms = start_ms - 45 * 24 * 3600 * 1000

    print(
        f"=== H1 HA-strict · VOL≥{VOL_MIN} + AGPro≥{AGPRO_MIN} + Daily WITH · "
        f"{MODE} · {len(symbols)} coins ===",
        flush=True,
    )
    print(
        f"window {datetime.fromtimestamp(start_ms/1000, tz=timezone.utc).date()} → "
        f"{datetime.fromtimestamp(end_ms/1000, tz=timezone.utc).date()}",
        flush=True,
    )

    cache1: Dict[str, List[dict]] = {}
    atr_cache: Dict[str, List[float]] = {}
    raw_entries: List[dict] = []
    rej_total: Counter = Counter()

    for n_done, sym in enumerate(symbols, 1):
        bars5 = load_5m(sym)
        if not bars5:
            continue
        bars5 = [b for b in bars5 if int(b["t"]) >= warmup_ms]
        bars1 = agg_1h(bars5)
        bars_d = agg_1d(bars5)
        atr = wilder_atr(bars1) if bars1 else []
        cache1[sym] = bars1
        atr_cache[sym] = atr
        ents, rej = collect_ha_entries(
            sym, bars1, bars5, atr, bars_d, start_ms=start_ms, end_ms=end_ms
        )
        raw_entries.extend(ents)
        rej_total.update(rej)
        if n_done % 50 == 0:
            print(
                f"… {n_done}/{len(symbols)} · HA entries {len(raw_entries)} · rej {dict(rej_total)}",
                flush=True,
            )

    print(f"Collected HA entries {len(raw_entries)} · rejected {dict(rej_total)}", flush=True)

    # non-overlap per symbol + manage
    raw_entries.sort(key=lambda x: (x["t_entry"], x["symbol"]))
    busy: Dict[str, int] = {}
    probes: List[dict] = []
    for e in raw_entries:
        sym = e["symbol"]
        if e["t_entry"] < busy.get(sym, 0):
            continue
        mf = simulate_mode(
            MODE,
            cache1[sym],
            e["entry_i"],
            e["side"],
            e["entry"],
            e["stop"],
            e["take"],
            atr=atr_cache[sym],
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
                "agpro": e["agpro"],
                "vol_ratio": e["vol_ratio"],
                "daily_trend": e["daily_trend"],
                "entry": e["entry"],
                "stop": e["stop"],
                "take": e["take"],
                "exit": mf.exit,
            }
        )
        busy[sym] = mf.t_exit

    print(f"After non-overlap: {len(probes)} trades", flush=True)

    fixed_fills = [
        {**p, "notional": NOTIONAL, "pnl_usd": p["pnl_per_usd"] * NOTIONAL} for p in probes
    ]
    fixed = summarize_fills(fixed_fills, CAPITAL)
    comp_fills, comp = compound_replay(probes, CAPITAL, RISK_FRAC)

    payload = {
        "label": "H1 HA-strict VOL≥1.5 + AGPro B+ + Daily WITH + D3A-10-09",
        "timeframe": "1h",
        "filters": {"volMin": VOL_MIN, "agproMin": AGPRO_MIN, "dailyTrend": "WITH"},
        "manage": MODE,
        "rejected": dict(rej_total),
        "fixed": fixed,
        "compound": {
            "endEquity": comp["endEquity"],
            "pnlTotal": comp["pnlTotal"],
            "maxDrawdownUsd": comp["maxDrawdownUsd"],
            "maxConcurrentOpens": comp["maxConcurrentOpens"],
            "months": comp["months"],
        },
        "compareH4_HA": {
            "trades": 164,
            "fixedWR": 78.7,
            "fixedPnl": 1612,
            "compoundEnd": 5096,
        },
        "compareH1_unfiltered": {
            "trades": 8951,
            "fixedWR": 57.8,
            "fixedPnl": 16163,
            "compoundEnd": 446674,
            "note": "unrealistic concurrency",
        },
        "updatedAt": datetime.now(timezone.utc).isoformat(),
    }
    path = OUT / "bt_365d_H1_HA_strict.json"
    path.write_text(json.dumps(payload, indent=2))
    md = [
        "# H1 · HA-strict (VOL≥1.5 + AGPro B+ + Daily WITH)",
        "",
        f"Manage **{MODE}** · Start ${CAPITAL:,.0f}",
        "",
        f"Fixed: n=**{fixed['trades']}** · WR **{fixed['winRate']:.1f}%** · "
        f"PF **{fixed['profitFactor']:.2f}** · PnL **{fixed['pnlUsd']:+,.0f}** · "
        f"DD ${fixed['maxDrawdownUsd']:,.0f}",
        "",
        f"Compound: End **${comp['endEquity']:,.2f}** · PnL **{comp['pnlTotal']:+,.2f}** · "
        f"DD ${comp['maxDrawdownUsd']:,.2f} · concurrent {comp['maxConcurrentOpens']}",
        "",
        "| الشهر | بداية | N | WR% | PnL | نهاية |",
        "|---|---:|---:|---:|---:|---:|",
    ]
    for m in comp["months"]:
        md.append(
            f"| {m['month']} | ${m['startEquity']:,.0f} | {m['trades']} | {m['winRate']:.1f} | "
            f"{m['pnlUsd']:+,.0f} | ${m['endEquity']:,.0f} |"
        )
    md += [
        "",
        f"H4 HA-strict مقارنة: n=164 · WR 78.7% · ثابت +$1.6k · مركّب ~$5.1k",
        f"outcomes: {fixed['outcomes']}",
    ]
    md_path = OUT / "bt_365d_H1_HA_strict_monthly.md"
    md_path.write_text("\n".join(md) + "\n")
    with (OUT / "bt_365d_H1_HA_strict_compound_fills.jsonl").open("w") as fh:
        for f in comp_fills:
            fh.write(json.dumps({k: f[k] for k in f if k != "parts"}, default=float) + "\n")

    print("\n===== H1 HA-STRICT FIXED =====", flush=True)
    print(
        f"n={fixed['trades']} WR={fixed['winRate']:.1f}% PF={fixed['profitFactor']:.2f} "
        f"PnL={fixed['pnlUsd']:+.2f} DD=${fixed['maxDrawdownUsd']:.2f} "
        f"avgHold={fixed['avgHoldBars']:.1f}h",
        flush=True,
    )
    print(f"outcomes: {fixed['outcomes']}", flush=True)
    print("\n===== H1 HA-STRICT COMPOUND =====", flush=True)
    print(
        f"End ${comp['endEquity']:,.2f} · PnL {comp['pnlTotal']:+,.2f} · "
        f"DD ${comp['maxDrawdownUsd']:,.2f} · concurrent {comp['maxConcurrentOpens']}",
        flush=True,
    )
    for m in comp["months"]:
        print(
            f"  {m['month']} n={m['trades']:>3} WR={m['winRate']:5.1f} "
            f"PnL={m['pnlUsd']:+8.0f} {m['startEquity']:.0f}->{m['endEquity']:.0f}",
            flush=True,
        )
    print(f"\nSaved {path}")
    print(f"Saved {md_path}")
    return 0


if __name__ == "__main__":
    raise SystemExit(main())

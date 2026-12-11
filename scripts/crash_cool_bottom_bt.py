#!/usr/bin/env python3
"""
Strategy 04 — After a sharp dump ends and cools, wait 48h, buy the bottom.
TP +20% · SL −10%.

Logic (H1 from 5m cache):
  1) From a rolling peak, price drops ≥ minDropPct to a trough.
  2) Bottom confirm: no new low for bottomConfirmBars (cooling).
  3) Wait coolWaitHours (default 48) after confirm bar.
  4) Enter long next open. TP=entry*1.20, SL=entry*0.90.

Usage:
  python3 scripts/crash_cool_bottom_bt.py --days 365
  python3 scripts/crash_cool_bottom_bt.py --days 365 --grid
"""

from __future__ import annotations

import argparse
import json
import sys
from collections import Counter
from datetime import datetime, timezone
from pathlib import Path
from typing import Dict, List, Optional, Tuple

REPO = Path(__file__).resolve().parents[1]
sys.path.insert(0, str(REPO / "scripts"))

from double_top_bottom_4h_bt import agg_1h, load_5m, load_universe  # noqa: E402
from dtb_coin_quality import evaluate_coin_at_entry  # noqa: E402
from dtb_h1_year_bt import compound_replay, summarize_fills  # noqa: E402

OUT = REPO / "artifacts" / "backtests" / "crash_cool_bottom"
OUT.mkdir(parents=True, exist_ok=True)
CFG_PATH = REPO / "artifacts" / "strategies" / "04_crash_cool_bottom" / "config.json"

MS_H = 3_600_000


def preload(symbols: List[str]) -> Dict[str, dict]:
    cache: Dict[str, dict] = {}
    for si, sym in enumerate(symbols):
        bars_5m = load_5m(sym)
        if not bars_5m or len(bars_5m) < 800:
            continue
        bars_1h = agg_1h(bars_5m)
        if len(bars_1h) < 200:
            continue
        cache[sym] = {"bars_5m": bars_5m, "bars_1h": bars_1h}
        if (si + 1) % 25 == 0:
            print(f"  preload {si + 1}/{len(symbols)} · kept={len(cache)}", flush=True)
    print(f"preload done · symbols={len(cache)}", flush=True)
    return cache


def simulate_long_pct(
    bars: List[dict],
    entry_i: int,
    entry: float,
    tp_pct: float,
    sl_pct: float,
    max_hold: int,
    notional: float,
) -> Optional[dict]:
    if entry_i >= len(bars) - 1 or entry <= 0:
        return None
    take = entry * (1.0 + tp_pct)
    stop = entry * (1.0 - sl_pct)
    qty = notional / entry
    end = min(len(bars) - 1, entry_i + max_hold)
    for j in range(entry_i + 1, end + 1):
        h, l, c = float(bars[j]["h"]), float(bars[j]["l"]), float(bars[j]["c"])
        # conservative: stop first if both touched
        if l <= stop:
            pnl = (stop - entry) * qty
            return _fill(bars, entry_i, j, entry, stop, take, stop, "SL", pnl, notional)
        if h >= take:
            pnl = (take - entry) * qty
            return _fill(bars, entry_i, j, entry, stop, take, take, "TP", pnl, notional)
        if j == end:
            pnl = (c - entry) * qty
            return _fill(bars, entry_i, j, entry, stop, take, c, "TIME", pnl, notional)
    return None


def _fill(bars, entry_i, exit_i, entry, stop, take, exit_px, outcome, pnl, notional):
    risk = entry - stop
    return {
        "t_entry": int(bars[entry_i]["t"]),
        "t_exit": int(bars[exit_i]["t"]),
        "entry": entry,
        "stop": stop,
        "take": take,
        "exit": exit_px,
        "outcome": outcome,
        "pnl_usd": pnl,
        "pnl_r": pnl / (risk * (notional / entry)) if risk > 0 else 0.0,
        "bars_held": exit_i - entry_i,
        "pnl_per_usd": pnl / notional if notional else 0.0,
    }


def find_crash_entries(
    symbol: str,
    bars_1h: List[dict],
    bars_5m: List[dict],
    *,
    start_ms: int,
    end_ms: int,
    min_drop_pct: float,
    lookback_bars: int,
    bottom_confirm_bars: int,
    cool_wait_hours: int,
    tp_pct: float,
    sl_pct: float,
    max_hold: int,
    coin_gate: bool,
    min_quote_vol_24h: float,
    min_age_days: float,
    require_quality_coin: bool,
    notional: float,
) -> List[dict]:
    """
    Scan for dump events:
      - peak = max high in lookback ending at i
      - trough low at i with drop >= min_drop_pct from that peak
      - confirm: next bottom_confirm_bars do not break i's low
      - wait cool_wait_hours from confirm end, then enter
    One trade per crash (cooldown until exit).
    """
    n = len(bars_1h)
    fills: List[dict] = []
    i = lookback_bars
    busy_until = -1

    while i < n - bottom_confirm_bars - cool_wait_hours - 2:
        if i < busy_until:
            i += 1
            continue
        t = int(bars_1h[i]["t"])
        if t < start_ms or t > end_ms:
            i += 1
            continue

        window = bars_1h[i - lookback_bars : i + 1]
        peak = max(float(b["h"]) for b in window)
        trough = float(bars_1h[i]["l"])
        if peak <= 0:
            i += 1
            continue
        drop = (peak - trough) / peak
        if drop < min_drop_pct:
            i += 1
            continue

        # trough should be the lowest in the dump window (near the end)
        # require low at i is within 2% of window min (true bottom area)
        wmin = min(float(b["l"]) for b in window)
        if trough > wmin * 1.02:
            i += 1
            continue

        # confirm cooling: no new low for confirm bars
        conf_end = i + bottom_confirm_bars
        if conf_end >= n:
            break
        broke = False
        for j in range(i + 1, conf_end + 1):
            if float(bars_1h[j]["l"]) < trough * 0.999:
                broke = True
                break
        if broke:
            i += 1
            continue

        # wait 48h after confirm
        wait_end_ms = int(bars_1h[conf_end]["t"]) + cool_wait_hours * MS_H
        entry_i = None
        for k in range(conf_end + 1, n - 1):
            if int(bars_1h[k]["t"]) >= wait_end_ms:
                entry_i = k
                break
        if entry_i is None or entry_i >= n - 1:
            break
        if int(bars_1h[entry_i]["t"]) > end_ms:
            i = conf_end + 1
            continue

        # still near bottom? optional sanity: entry not already > +15% from trough
        entry = float(bars_1h[entry_i]["o"])
        if entry > trough * 1.15:
            # bounced too hard before our entry — skip (missed bottom)
            i = conf_end + 1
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
                i = conf_end + 1
                continue

        fill = simulate_long_pct(
            bars_1h, entry_i, entry, tp_pct, sl_pct, max_hold, notional
        )
        if not fill:
            i = conf_end + 1
            continue

        fills.append(
            {
                "symbol": symbol,
                "side": "long",
                "pattern": f"crash_{min_drop_pct:.0%}_cool{cool_wait_hours}h",
                **fill,
                "peak": round(peak, 10),
                "trough": round(trough, 10),
                "dropPct": round(drop * 100, 2),
                "t_bottom": int(bars_1h[i]["t"]),
                "t_confirm": int(bars_1h[conf_end]["t"]),
            }
        )
        busy_until = entry_i + fill["bars_held"]
        i = max(busy_until + 1, conf_end + 1)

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


def run_bt(
    cache: Dict[str, dict],
    *,
    days: int,
    min_drop_pct: float,
    lookback_bars: int,
    bottom_confirm_bars: int,
    cool_wait_hours: int,
    tp_pct: float,
    sl_pct: float,
    max_hold: int,
    capital: float,
    risk_frac: float,
    notional: float,
    coin_gate: bool,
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
        fills = find_crash_entries(
            sym,
            pack["bars_1h"],
            pack["bars_5m"],
            start_ms=start_ms,
            end_ms=end_ms,
            min_drop_pct=min_drop_pct,
            lookback_bars=lookback_bars,
            bottom_confirm_bars=bottom_confirm_bars,
            cool_wait_hours=cool_wait_hours,
            tp_pct=tp_pct,
            sl_pct=sl_pct,
            max_hold=max_hold,
            coin_gate=coin_gate,
            min_quote_vol_24h=float(gate.get("minQuoteVol24h", 5_000_000)),
            min_age_days=float(gate.get("minAgeDays", 30)),
            require_quality_coin=bool(gate.get("requireQualityCoin", True)),
            notional=notional,
        )
        if fills:
            n_syms += 1
            all_fills.extend(fills)

    all_fills.sort(key=lambda x: (x["t_exit"], x["t_entry"], x["symbol"]))
    fixed = summarize_fills(all_fills, capital)
    compound_fills, compound_meta = compound_replay([{**f} for f in all_fills], capital, risk_frac)
    oc = Counter(f["outcome"] for f in all_fills)
    result = {
        "strategy": "strategy_04_crash_cool_bottom",
        "tag": tag,
        "days": days,
        "symbolsUniverse": len(cache),
        "symbolsWithTrades": n_syms,
        "params": {
            "minDropPct": min_drop_pct,
            "lookbackBars": lookback_bars,
            "bottomConfirmBars": bottom_confirm_bars,
            "coolWaitHours": cool_wait_hours,
            "takeProfitPct": tp_pct,
            "stopLossPct": sl_pct,
            "maxHoldBars": max_hold,
            "coinGate": coin_gate,
            "capital": capital,
            "riskFrac": risk_frac,
            "fixedNotional": notional,
        },
        "outcomes": dict(oc),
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
        write_monthly_md(OUT / f"{stem}_monthly.md", compound_meta, f"CrashCool · {tag} · {days}d")
    print(
        f"[{tag}] n={fixed['trades']} WR={fixed['winRate']}% PF={fixed['profitFactor']} "
        f"fixed=${fixed['endEquity']} cmp=${compound_meta['endEquity']} DD=${compound_meta['maxDrawdownUsd']} "
        f"oc={dict(oc)}",
        flush=True,
    )
    return result


def main() -> int:
    ap = argparse.ArgumentParser()
    ap.add_argument("--days", type=int, default=365)
    ap.add_argument("--all-cache", action="store_true")
    ap.add_argument("--min-drop", type=float, default=0.50, help="Min dump from peak, e.g. 0.5=50%")
    ap.add_argument("--lookback", type=int, default=720, help="H1 bars to search peak (~30d)")
    ap.add_argument("--confirm", type=int, default=24, help="H1 bars with no new low")
    ap.add_argument("--cool-h", type=int, default=48, help="Hours to wait after confirm")
    ap.add_argument("--tp", type=float, default=0.20)
    ap.add_argument("--sl", type=float, default=0.10)
    ap.add_argument("--max-hold", type=int, default=720)
    ap.add_argument("--capital", type=float, default=3000.0)
    ap.add_argument("--risk-frac", type=float, default=0.1)
    ap.add_argument("--notional", type=float, default=300.0)
    ap.add_argument("--no-coin-gate", action="store_true")
    ap.add_argument("--grid", action="store_true")
    ap.add_argument("--tag", default="")
    args = ap.parse_args()

    cache = preload(load_universe(all_cache=args.all_cache))
    base = dict(
        days=args.days,
        lookback_bars=args.lookback,
        bottom_confirm_bars=args.confirm,
        cool_wait_hours=args.cool_h,
        tp_pct=args.tp,
        sl_pct=args.sl,
        max_hold=args.max_hold,
        capital=args.capital,
        risk_frac=args.risk_frac,
        notional=args.notional,
        coin_gate=not args.no_coin_gate,
    )

    if args.grid:
        rows = []
        # User example ~100% dump is extreme; probe severe dumps + cool/confirm variants
        for drop in (0.30, 0.40, 0.50, 0.60, 0.70):
            for confirm in (12, 24, 48):
                for cool in (24, 48, 72):
                    tag = f"D{int(drop*100)}_C{confirm}_W{cool}"
                    print(f"===== {tag} =====", flush=True)
                    r = run_bt(
                        cache,
                        min_drop_pct=drop,
                        bottom_confirm_bars=confirm,
                        cool_wait_hours=cool,
                        tag=tag,
                        **{k: v for k, v in base.items() if k not in ("bottom_confirm_bars", "cool_wait_hours")},
                    )
                    rows.append(
                        {
                            "tag": tag,
                            "minDropPct": drop,
                            "confirm": confirm,
                            "coolH": cool,
                            "trades": r["fixed300"]["trades"],
                            "winRate": r["fixed300"]["winRate"],
                            "profitFactor": r["fixed300"]["profitFactor"],
                            "fixedEnd": r["fixed300"]["endEquity"],
                            "compoundEnd": r["compound"]["endEquity"],
                            "maxDD": r["compound"]["maxDrawdownUsd"],
                            "outcomes": r["outcomes"],
                        }
                    )
        rows.sort(key=lambda x: (x["compoundEnd"], x["profitFactor"]), reverse=True)
        (OUT / f"bt_{args.days}d_grid_summary.json").write_text(json.dumps({"ranked": rows}, indent=2))
        print("\n=== TOP 10 ===")
        for row in rows[:10]:
            print(
                f"  {row['tag']}: n={row['trades']} WR={row['winRate']}% PF={row['profitFactor']} "
                f"cmp=${row['compoundEnd']} DD=${row['maxDD']}"
            )
        if rows and rows[0]["trades"] > 0:
            best = rows[0]
            cfg = json.loads(CFG_PATH.read_text())
            cfg["status"] = "CANDIDATE"
            cfg["updatedAt"] = datetime.now(timezone.utc).strftime("%Y-%m-%d")
            cfg["selectionReason"] = (
                f"Grid winner {best['tag']}: WR {best['winRate']}% PF {best['profitFactor']} "
                f"compound ${best['compoundEnd']} DD ${best['maxDD']}"
            )
            cfg["entry"]["minDropPct"] = best["minDropPct"]
            cfg["entry"]["bottomConfirmBars"] = best["confirm"]
            cfg["entry"]["coolWaitHours"] = best["coolH"]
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
            cfg["artifacts"]["evidence"] = f"artifacts/backtests/crash_cool_bottom/bt_{args.days}d_{best['tag']}.json"
            cfg["artifacts"]["grid"] = f"artifacts/backtests/crash_cool_bottom/bt_{args.days}d_grid_summary.json"
            CFG_PATH.write_text(json.dumps(cfg, indent=2) + "\n")
            print("config ->", best["tag"])
        return 0

    tag = args.tag or f"D{int(args.min_drop*100)}_C{args.confirm}_W{args.cool_h}"
    run_bt(cache, min_drop_pct=args.min_drop, tag=tag, **base)
    return 0


if __name__ == "__main__":
    raise SystemExit(main())

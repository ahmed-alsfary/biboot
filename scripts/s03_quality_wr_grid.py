#!/usr/bin/env python3
"""S03 quality grid: raise WR/accuracy from best known quality baseline (cool12)."""

from __future__ import annotations

import json
import sys
from datetime import datetime, timezone
from pathlib import Path

REPO = Path(__file__).resolve().parents[1]
sys.path.insert(0, str(REPO / "scripts"))

from double_top_bottom_4h_bt import load_universe  # noqa: E402
from mean_rev_rsi_div_bt import preload, run_bt_on_cache  # noqa: E402

OUT = REPO / "artifacts" / "backtests" / "mean_rev_rsi_div"
OUT.mkdir(parents=True, exist_ok=True)

# Accuracy-first combos built on FINAL_SMA50_ATR1_D308_cool12
SPECS = [
    dict(tag="Q_base_cool12", z_entry=1.5, mean_period=50, rsi_long_max=35, rsi_short_min=65,
         mode="D3A-08-08", stop_atr_mult=1.0, cool_bars=12, take_mode="mean", take_rr=1.5,
         daily_filter="off", min_rr=1.0),
    dict(tag="Q_Z1.8", z_entry=1.8, mean_period=50, rsi_long_max=35, rsi_short_min=65,
         mode="D3A-08-08", stop_atr_mult=1.0, cool_bars=12, take_mode="mean", take_rr=1.5,
         daily_filter="off", min_rr=1.0),
    dict(tag="Q_Z2.0", z_entry=2.0, mean_period=50, rsi_long_max=35, rsi_short_min=65,
         mode="D3A-08-08", stop_atr_mult=1.0, cool_bars=12, take_mode="mean", take_rr=1.5,
         daily_filter="off", min_rr=1.0),
    dict(tag="Q_RSI30", z_entry=1.5, mean_period=50, rsi_long_max=30, rsi_short_min=70,
         mode="D3A-08-08", stop_atr_mult=1.0, cool_bars=12, take_mode="mean", take_rr=1.5,
         daily_filter="off", min_rr=1.0),
    dict(tag="Q_Z1.8_RSI30", z_entry=1.8, mean_period=50, rsi_long_max=30, rsi_short_min=70,
         mode="D3A-08-08", stop_atr_mult=1.0, cool_bars=12, take_mode="mean", take_rr=1.5,
         daily_filter="off", min_rr=1.0),
    dict(tag="Q_cool18", z_entry=1.5, mean_period=50, rsi_long_max=35, rsi_short_min=65,
         mode="D3A-08-08", stop_atr_mult=1.0, cool_bars=18, take_mode="mean", take_rr=1.5,
         daily_filter="off", min_rr=1.0),
    dict(tag="Q_cool24", z_entry=1.5, mean_period=50, rsi_long_max=35, rsi_short_min=65,
         mode="D3A-08-08", stop_atr_mult=1.0, cool_bars=24, take_mode="mean", take_rr=1.5,
         daily_filter="off", min_rr=1.0),
    dict(tag="Q_minRr1.2", z_entry=1.5, mean_period=50, rsi_long_max=35, rsi_short_min=65,
         mode="D3A-08-08", stop_atr_mult=1.0, cool_bars=12, take_mode="mean", take_rr=1.5,
         daily_filter="off", min_rr=1.2),
    dict(tag="Q_day_against", z_entry=1.5, mean_period=50, rsi_long_max=35, rsi_short_min=65,
         mode="D3A-08-08", stop_atr_mult=1.0, cool_bars=12, take_mode="mean", take_rr=1.5,
         daily_filter="against", min_rr=1.0),
    dict(tag="Q_Z1.8_cool18", z_entry=1.8, mean_period=50, rsi_long_max=35, rsi_short_min=65,
         mode="D3A-08-08", stop_atr_mult=1.0, cool_bars=18, take_mode="mean", take_rr=1.5,
         daily_filter="off", min_rr=1.0),
    dict(tag="Q_Z1.8_RSI30_cool18", z_entry=1.8, mean_period=50, rsi_long_max=30, rsi_short_min=70,
         mode="D3A-08-08", stop_atr_mult=1.0, cool_bars=18, take_mode="mean", take_rr=1.5,
         daily_filter="off", min_rr=1.2),
    dict(tag="Q_D3A1009", z_entry=1.5, mean_period=50, rsi_long_max=35, rsi_short_min=65,
         mode="D3A-10-09", stop_atr_mult=1.0, cool_bars=12, take_mode="mean", take_rr=1.5,
         daily_filter="off", min_rr=1.0),
    dict(tag="Q_strict_all", z_entry=2.0, mean_period=50, rsi_long_max=30, rsi_short_min=70,
         mode="D3A-08-08", stop_atr_mult=1.0, cool_bars=18, take_mode="mean", take_rr=1.5,
         daily_filter="against", min_rr=1.2),
]


def main() -> int:
    symbols = load_universe(all_cache=False)
    print(f"universe={len(symbols)} preload…", flush=True)
    cache = preload(symbols)
    rows = []
    for spec in SPECS:
        tag = spec["tag"]
        print(f"===== {tag} =====", flush=True)
        kw = {k: v for k, v in spec.items() if k != "tag"}
        r = run_bt_on_cache(
            cache,
            write=True,
            days=365,
            capital=3000.0,
            risk_frac=0.1,
            notional=300.0,
            coin_gate=True,
            require_rsi_div=True,
            div_lookback=48,
            tag=tag,
            **kw,
        )
        fx = r["fixed300"]
        cx = r["compound"]
        rows.append(
            {
                "tag": tag,
                "trades": fx["trades"],
                "winRate": fx["winRate"],
                "profitFactor": fx["profitFactor"],
                "fixedEnd": fx["endEquity"],
                "compoundEnd": cx["endEquity"],
                "maxDD": cx["maxDrawdownUsd"],
                "params": r["params"],
            }
        )
        print(
            f"  N={fx['trades']} WR={fx['winRate']} PF={fx['profitFactor']} "
            f"cmp=${cx['endEquity']} DD=${cx['maxDrawdownUsd']}",
            flush=True,
        )

    # Rank: prioritize WR, then PF, then lower DD, require WR>50 and PF>1.3 and trades>=200
    viable = [x for x in rows if x["winRate"] > 50 and x["profitFactor"] > 1.3 and x["trades"] >= 200]
    viable.sort(key=lambda x: (x["winRate"], x["profitFactor"], -x["maxDD"]), reverse=True)
    best = viable[0] if viable else max(rows, key=lambda x: x["winRate"])

    report = {
        "generatedAt": datetime.now(timezone.utc).isoformat().replace("+00:00", "Z"),
        "objective": "higher_WR_accuracy",
        "baselineGrowth": "FINAL_SMA50_ATR1_RSI40_D308 WR64.81",
        "baselineQuality": "FINAL_SMA50_ATR1_D308_cool12 WR65.79",
        "rankedByWr": sorted(rows, key=lambda x: (x["winRate"], x["profitFactor"]), reverse=True),
        "best": best,
    }
    (OUT / "bt_365d_quality_wr_grid.json").write_text(json.dumps(report, indent=2))

    lines = [
        "# S03 — شبكة دقة لرفع WR",
        "",
        f"توليد: {report['generatedAt']}",
        "",
        "| الترتيب | Tag | N | WR% | PF | Compound $ | MaxDD $ |",
        "|---:|---|---:|---:|---:|---:|---:|",
    ]
    for i, x in enumerate(report["rankedByWr"], 1):
        mark = " **" if x["tag"] == best["tag"] else ""
        lines.append(
            f"| {i} | {x['tag']}{mark} | {x['trades']} | {x['winRate']} | {x['profitFactor']} | "
            f"{x['compoundEnd']} | {x['maxDD']} |"
        )
    lines += [
        "",
        f"## الأفضل للدقة: **{best['tag']}**",
        "",
        f"- WR **{best['winRate']}%** · PF **{best['profitFactor']}** · N {best['trades']}",
        f"- Compound end **${best['compoundEnd']}** · MaxDD **${best['maxDD']}**",
        "",
        "```json",
        json.dumps(best["params"], indent=2),
        "```",
        "",
    ]
    path = OUT / "bt_365d_quality_wr_grid.md"
    path.write_text("\n".join(lines) + "\n")
    print(f"BEST {best['tag']} WR={best['winRate']} PF={best['profitFactor']}", flush=True)
    print(f"Saved {path}", flush=True)
    return 0


if __name__ == "__main__":
    raise SystemExit(main())

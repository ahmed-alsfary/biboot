#!/usr/bin/env python3
"""
AGPro-style Double Top/Bottom Quality Score integrated with BEST H4 + D3A-10-09.

Score 0–100 = 4 × 25pts (approx of AGPro methodology, not the proprietary script):
  1) Peak/Trough equality in ATR units
  2) Break-bar volume vs 20-bar average
  3) Time symmetry of the two legs
  4) Depth = pattern height / ATR

Grades: A≥85  B≥70  C≥55  D<55

Bakeoff filters: ALL | C+ (≥55) | B+ (≥70) | A (≥85)
Manage: D3A-10-09 · fixed $300 + compound 10%

Usage:
  python3 scripts/dtb_agpro_quality_bt.py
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
    agg_4h,
    detect_double_bottom,
    detect_double_top,
    find_swings,
    load_5m,
)
from dtb_manage_bakeoff import (  # noqa: E402
    CAPITAL,
    find_idx,
    simulate_mode,
    wilder_atr,
)

OUT = REPO / "artifacts" / "backtests" / "double_tb_4h"
BEST_FILLS = OUT / "bt_365d_BEST_fills.jsonl"
MODE = "D3A-10-09"
NOTIONAL = 300.0
RISK_FRAC = 0.10
ATR_LEN = 14
VOL_SMA = 20


def clamp(x: float, lo: float = 0.0, hi: float = 25.0) -> float:
    return max(lo, min(hi, x))


def grade_of(score: float) -> str:
    if score >= 85:
        return "A"
    if score >= 70:
        return "B"
    if score >= 55:
        return "C"
    return "D"


def avg_vol(bars: List[dict], i: int, n: int = VOL_SMA) -> float:
    a = max(0, i - n)
    chunk = bars[a:i]
    if not chunk:
        return 0.0
    return sum(float(b.get("v") or 0) for b in chunk) / len(chunk)


def agpro_quality_score(
    bars: List[dict],
    atr: List[float],
    sig: dict,
) -> Tuple[float, dict]:
    """Return (score 0-100, component breakdown)."""
    i1, i2 = int(sig["i1"]), int(sig["i2"])
    br = int(sig["break_i"])
    height = float(sig["height"])
    atr_br = atr[br] if br < len(atr) and atr[br] > 0 else height / 2.0
    atr_br = max(atr_br, 1e-12)

    # 1) Equality — closer peaks/troughs → higher
    if sig["side"] == "long":
        e1, e2 = float(sig["l1"]), float(sig["l2"])
    else:
        e1, e2 = float(sig["h1"]), float(sig["h2"])
    eq_atr = abs(e1 - e2) / atr_br
    # 0 ATR diff → 25; ≥1.25 ATR → 0
    eq_pts = clamp(25.0 * (1.0 - eq_atr / 1.25))

    # 2) Break volume
    v_br = float(bars[br].get("v") or 0)
    v_avg = avg_vol(bars, br)
    if v_avg <= 0:
        vol_pts = 12.5
        vol_ratio = 1.0
    else:
        vol_ratio = v_br / v_avg
        # <0.7 → 0; 1.0 → 12.5; ≥1.8 → 25
        if vol_ratio <= 0.7:
            vol_pts = 0.0
        elif vol_ratio >= 1.8:
            vol_pts = 25.0
        else:
            vol_pts = 25.0 * (vol_ratio - 0.7) / (1.8 - 0.7)

    # 3) Time symmetry — legs around neck extreme between pivots
    if sig["side"] == "long":
        # neck = highest high between troughs
        mid_i = max(range(i1, i2 + 1), key=lambda j: float(bars[j]["h"]))
    else:
        mid_i = min(range(i1, i2 + 1), key=lambda j: float(bars[j]["l"]))
    left = max(1, mid_i - i1)
    right = max(1, i2 - mid_i)
    sym = min(left, right) / max(left, right)
    sym_pts = clamp(25.0 * sym)

    # 4) Depth vs ATR — shallow patterns score lower
    depth_atr = height / atr_br
    # <0.8 ATR → 0; ≥3.0 → 25
    if depth_atr <= 0.8:
        depth_pts = 0.0
    elif depth_atr >= 3.0:
        depth_pts = 25.0
    else:
        depth_pts = 25.0 * (depth_atr - 0.8) / (3.0 - 0.8)

    score = eq_pts + vol_pts + sym_pts + depth_pts
    parts = {
        "equality": round(eq_pts, 2),
        "volume": round(vol_pts, 2),
        "symmetry": round(sym_pts, 2),
        "depth": round(depth_pts, 2),
        "eqAtr": round(eq_atr, 3),
        "volRatio": round(vol_ratio, 3),
        "symRatio": round(sym, 3),
        "depthAtr": round(depth_atr, 3),
    }
    return round(score, 2), parts


def recover_sig(
    bars: List[dict],
    entry_i: int,
    side: str,
    tol: float = 0.018,
) -> Optional[dict]:
    """Re-detect pattern whose retest/break sits near this BEST entry."""
    highs, lows = find_swings(bars)
    # search break bars near entry (retest can be up to ~10 bars after break)
    for bi in range(entry_i, max(14, entry_i - 14), -1):
        if side == "long":
            sig = detect_double_bottom(bars, bi, lows, tol=tol)
        else:
            sig = detect_double_top(bars, bi, highs, tol=tol)
        if not sig:
            continue
        if sig["side"] != side:
            continue
        # entry should be at/after break
        if int(sig["break_i"]) <= entry_i:
            return sig
    return None


def summarize(fills: List[dict], capital: float = CAPITAL) -> dict:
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
        peak = max(peak, eq)
        max_dd = max(max_dd, peak - eq)
    return {
        "trades": n,
        "wins": wins,
        "losses": losses,
        "winRate": round(wins / n * 100, 2) if n else 0,
        "profitFactor": round(pf, 3),
        "pnlUsd": round(pnl, 2),
        "endEquity": round(capital + pnl, 2),
        "avgR": round(sum(f["pnl_r"] for f in fills) / n, 3) if n else 0,
        "avgScore": round(sum(f.get("score", 0) for f in fills) / n, 2) if n else 0,
        "maxDrawdownUsd": round(max_dd, 2),
        "outcomes": dict(Counter(f["outcome"] for f in fills)),
        "grades": dict(Counter(f.get("grade", "?") for f in fills)),
        "expectancyUsd": round(pnl / n, 3) if n else 0,
    }


def compound(probes: List[dict]) -> Tuple[dict, List[dict]]:
    equity = CAPITAL
    peak = equity
    max_dd = 0.0
    open_tr: List[dict] = []
    fills: List[dict] = []
    max_conc = 0

    def close_due(ts: int) -> None:
        nonlocal equity, peak, max_dd
        due = sorted(
            [t for t in open_tr if t["t_exit"] <= ts],
            key=lambda x: (x["t_exit"], x["t_entry"], x["symbol"]),
        )
        open_tr[:] = [t for t in open_tr if t["t_exit"] > ts]
        for t in due:
            equity += t["pnl_usd"]
            peak = max(peak, equity)
            max_dd = max(max_dd, peak - equity)
            fills.append(t)

    for p in sorted(probes, key=lambda x: (x["t_entry"], x["t_exit"], x["symbol"])):
        close_due(p["t_entry"])
        notional = max(10.0, equity * RISK_FRAC)
        open_tr.append(
            {
                **{k: p[k] for k in ("symbol", "side", "t_entry", "t_exit", "outcome", "pnl_r", "score", "grade")},
                "notional": round(notional, 4),
                "pnl_usd": p["pnl_per_usd"] * notional,
            }
        )
        max_conc = max(max_conc, len(open_tr))
    if open_tr:
        close_due(max(t["t_exit"] for t in open_tr))
    fills.sort(key=lambda x: (x["t_exit"], x["t_entry"], x["symbol"]))

    by_m: Dict[str, List[dict]] = defaultdict(list)
    for f in fills:
        mk = datetime.fromtimestamp(f["t_exit"] / 1000, tz=timezone.utc).strftime("%Y-%m")
        by_m[mk].append(f)
    months = []
    eq = CAPITAL
    start_eq: Dict[str, float] = {}
    for f in fills:
        mk = datetime.fromtimestamp(f["t_exit"] / 1000, tz=timezone.utc).strftime("%Y-%m")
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
                "winRate": round(wins / len(rows) * 100, 1),
                "pnlUsd": round(m_pnl, 2),
                "avgScore": round(sum(f["score"] for f in rows) / len(rows), 1),
                "startEquity": round(start_eq[mk], 2),
                "endEquity": round(start_eq[mk] + m_pnl, 2),
            }
        )
    return {
        "endEquity": round(equity, 2),
        "pnlTotal": round(equity - CAPITAL, 2),
        "maxDrawdownUsd": round(max_dd, 2),
        "maxConcurrentOpens": max_conc,
        "months": months,
    }, fills


def main() -> int:
    if not BEST_FILLS.exists():
        raise SystemExit(f"missing {BEST_FILLS}")
    raw = [json.loads(l) for l in BEST_FILLS.read_text().splitlines() if l.strip()]
    print(
        f"AGPro-quality × BEST · {len(raw)} entries · manage {MODE} · "
        f"capital ${CAPITAL:.0f}",
        flush=True,
    )
    print(
        "Note: score is an AGPro-methodology approximation (4×25), not the paid script binary.",
        flush=True,
    )

    cache4: Dict[str, List[dict]] = {}
    atr_cache: Dict[str, List[float]] = {}
    probes: List[dict] = []
    no_sig = 0
    grade_counts: Counter = Counter()

    for r in raw:
        sym = r["symbol"]
        if sym not in cache4:
            b5 = load_5m(sym)
            cache4[sym] = agg_4h(b5) if b5 else []
            atr_cache[sym] = wilder_atr(cache4[sym], ATR_LEN) if cache4[sym] else []
        bars = cache4[sym]
        if not bars:
            continue
        i = find_idx(bars, int(r["t_entry"]))
        sig = recover_sig(bars, i, r["side"])
        if not sig:
            no_sig += 1
            # still trade but score as unknown mid — skip from quality filters via score=-1
            score, parts = -1.0, {}
            grade = "?"
        else:
            score, parts = agpro_quality_score(bars, atr_cache[sym], sig)
            grade = grade_of(score)
        grade_counts[grade] += 1

        mf = simulate_mode(
            MODE,
            bars,
            i,
            r["side"],
            float(r["entry"]),
            float(r["stop"]),
            float(r["take"]),
            atr=atr_cache.get(sym),
            notional=1.0,
        )
        if not mf:
            continue
        probes.append(
            {
                "symbol": sym,
                "side": r["side"],
                "t_entry": mf.t_entry,
                "t_exit": mf.t_exit,
                "outcome": mf.outcome,
                "pnl_per_usd": mf.pnl_usd,
                "pnl_r": mf.pnl_r,
                "score": score,
                "grade": grade,
                "parts": parts,
            }
        )

    scored = [p for p in probes if p["score"] >= 0]
    print(
        f"Probes {len(probes)} · scored {len(scored)} · no_sig {no_sig} · grades {dict(grade_counts)}",
        flush=True,
    )

    # Score distribution vs avgR
    print("\n===== BY GRADE (fixed $300, scored only) =====", flush=True)
    for g in ("A", "B", "C", "D"):
        gprob = [p for p in scored if p["grade"] == g]
        if not gprob:
            continue
        fills = [
            {**p, "pnl_usd": p["pnl_per_usd"] * NOTIONAL, "pnl_r": p["pnl_r"]} for p in gprob
        ]
        s = summarize(fills)
        print(
            f"  {g}: n={s['trades']:<5} WR={s['winRate']:.1f}% PF={s['profitFactor']:.2f} "
            f"PnL={s['pnlUsd']:+.0f} avgR={s['avgR']:+.3f} avgScore={s['avgScore']:.1f}",
            flush=True,
        )

    filters = [
        ("ALL", -1.0),
        ("C+", 55.0),
        ("B+", 70.0),
        ("A", 85.0),
    ]
    results = {}
    print("\n===== FILTER BAKEOFF =====", flush=True)
    for name, vmin in filters:
        if name == "ALL":
            subset = probes
        else:
            subset = [p for p in scored if p["score"] >= vmin]
        fixed = summarize(
            [{**p, "pnl_usd": p["pnl_per_usd"] * NOTIONAL} for p in subset]
        )
        comp_meta, _ = compound(subset)
        results[name] = {
            "minScore": vmin,
            "fixed": fixed,
            "compound": comp_meta,
        }
        print(
            f"{name:<4} n={fixed['trades']:<5} WR={fixed['winRate']:.1f}% "
            f"PF={fixed['profitFactor']:.2f} fixed={fixed['pnlUsd']:+.0f} "
            f"DD={fixed['maxDrawdownUsd']:.0f} · "
            f"comp End=${comp_meta['endEquity']:,.0f} PnL={comp_meta['pnlTotal']:+,.0f} "
            f"DD=${comp_meta['maxDrawdownUsd']:,.0f}",
            flush=True,
        )

    out = {
        "label": "AGPro-style quality × BEST × D3A-10-09",
        "disclaimer": "Approximation of AGPro 4-factor score; not the proprietary TradingView script.",
        "manage": MODE,
        "capital": CAPITAL,
        "gradeCounts": dict(grade_counts),
        "noSig": no_sig,
        "results": results,
        "byGradeFixed": {},
        "updatedAt": datetime.now(timezone.utc).isoformat(),
    }
    for g in ("A", "B", "C", "D"):
        gprob = [p for p in scored if p["grade"] == g]
        if gprob:
            out["byGradeFixed"][g] = summarize(
                [{**p, "pnl_usd": p["pnl_per_usd"] * NOTIONAL} for p in gprob]
            )

    path = OUT / "bt_365d_agpro_quality.json"
    path.write_text(json.dumps(out, indent=2))
    md = [
        "# AGPro-style Quality Score × BEST H4 + D3A-10-09",
        "",
        "Approximation: Equality + Break Volume + Symmetry + Depth (4×25). Not the paid AGPro binary.",
        "",
        "## By grade (fixed $300)",
        "",
        "| Grade | Trades | WR% | PF | PnL | avgR |",
        "|---|---:|---:|---:|---:|---:|",
    ]
    for g in ("A", "B", "C", "D"):
        if g in out["byGradeFixed"]:
            s = out["byGradeFixed"][g]
            md.append(
                f"| **{g}** | {s['trades']} | {s['winRate']:.1f} | {s['profitFactor']:.2f} | "
                f"{s['pnlUsd']:+,.0f} | {s['avgR']:+.3f} |"
            )
    md += [
        "",
        "## Min-score filters",
        "",
        "| Filter | Trades | WR% | PF | Fixed PnL | Fixed DD | Compound End | Compound PnL | Comp DD |",
        "|---|---:|---:|---:|---:|---:|---:|---:|---:|",
    ]
    for name, _ in filters:
        f = results[name]["fixed"]
        c = results[name]["compound"]
        md.append(
            f"| **{name}** | {f['trades']} | {f['winRate']:.1f} | {f['profitFactor']:.2f} | "
            f"{f['pnlUsd']:+,.0f} | {f['maxDrawdownUsd']:,.0f} | "
            f"${c['endEquity']:,.0f} | {c['pnlTotal']:+,.0f} | {c['maxDrawdownUsd']:,.0f} |"
        )
    md_path = OUT / "bt_365d_agpro_quality.md"
    md_path.write_text("\n".join(md) + "\n")
    print(f"\nSaved {path}")
    print(f"Saved {md_path}")
    return 0


if __name__ == "__main__":
    raise SystemExit(main())

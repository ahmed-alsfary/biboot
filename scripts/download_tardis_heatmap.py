#!/usr/bin/env python3
"""
Download free Tardis samples (1st of month) for multiple symbols and
build Bookmap heatmap + 5m candles under artifacts/tardis/<SYMBOL>/.

Usage:
  python3 scripts/download_tardis_heatmap.py --date 2026-12-01
  python3 scripts/download_tardis_heatmap.py --date 2026-12-01 --symbols BTCUSDT,ETHUSDT,SOLUSDT
"""

from __future__ import annotations

import argparse
import csv
import gzip
import json
import math
import subprocess
import urllib.request
from datetime import datetime, timezone
from pathlib import Path
from typing import Any, Dict, List, Optional, Tuple

REPO = Path(__file__).resolve().parents[1]
BASE = "https://datasets.tardis.dev/v1/binance-futures"
FAPI = "https://fapi.binance.com"

DEFAULT_SYMBOLS = [
    "BTCUSDT",
    "ETHUSDT",
    "SOLUSDT",
    "XRPUSDT",
    "DOGEUSDT",
    "BNBUSDT",
    "ADAUSDT",
    "LINKUSDT",
    "AVAXUSDT",
    "NEARUSDT",
]


def download(url: str, dest: Path) -> bool:
    dest.parent.mkdir(parents=True, exist_ok=True)
    if dest.exists() and dest.stat().st_size > 1000:
        print(f"  skip exists {dest.name} ({dest.stat().st_size} B)", flush=True)
        return True
    print(f"  GET {url}", flush=True)
    tmp = dest.with_suffix(dest.suffix + ".partial")
    try:
        # Tardis redirects to S3; curl -L is more reliable than urllib here.
        r = subprocess.run(
            [
                "curl",
                "-fsSL",
                "--max-time",
                "600",
                "-o",
                str(tmp),
                url,
            ],
            capture_output=True,
            text=True,
        )
        if r.returncode != 0:
            print(f"  FAIL curl rc={r.returncode} {r.stderr[-200:]}", flush=True)
            if tmp.exists():
                tmp.unlink()
            return False
        size = tmp.stat().st_size
        if size < 200:
            print(f"  empty/small ({size} B) — skip", flush=True)
            tmp.unlink(missing_ok=True)
            return False
        tmp.replace(dest)
        print(f"  saved {dest.name} ({size} B)", flush=True)
        return True
    except Exception as e:
        print(f"  FAIL {e}", flush=True)
        tmp.unlink(missing_ok=True)
        return False


def fetch_candles(symbol: str, day: str) -> List[dict]:
    start = int(datetime.strptime(day, "%Y-%m-%d").replace(tzinfo=timezone.utc).timestamp() * 1000)
    end = start + 24 * 3600 * 1000 - 1
    url = (
        f"{FAPI}/fapi/v1/klines?symbol={symbol}&interval=5m"
        f"&startTime={start}&endTime={end}&limit=1500"
    )
    with urllib.request.urlopen(url, timeout=60) as resp:
        raw = json.loads(resp.read().decode())
    return [
        {
            "t": int(k[0]),
            "o": float(k[1]),
            "h": float(k[2]),
            "l": float(k[3]),
            "c": float(k[4]),
            "v": float(k[5]),
        }
        for k in raw
    ]


def build_heatmap_from_snapshot(
    symbol: str,
    day: str,
    snap_path: Path,
    trades_path: Optional[Path],
    bucket_seconds: int = 30,
    n_prices: int = 76,
) -> Optional[Dict[str, Any]]:
    """Build heatmap JSON from Tardis book_snapshot_25 (+ trades)."""
    # Collect price extremes + per-bucket max sizes
    start_ms = int(datetime.strptime(day, "%Y-%m-%d").replace(tzinfo=timezone.utc).timestamp() * 1000)
    n_times = int(24 * 3600 / bucket_seconds) + 1  # 2881 for 30s

    # First pass: find price range (sample every N rows for speed on huge files)
    pmin, pmax = None, None
    rows_read = 0
    with gzip.open(snap_path, "rt") as f:
        reader = csv.DictReader(f)
        # discover bid/ask columns
        fields = reader.fieldnames or []
        bid_cols = []
        ask_cols = []
        for i in range(25):
            bp, ba = f"bids[{i}].price", f"bids[{i}].amount"
            ap, aa = f"asks[{i}].price", f"asks[{i}].amount"
            if bp in fields and ba in fields:
                bid_cols.append((bp, ba))
            if ap in fields and aa in fields:
                ask_cols.append((ap, aa))
        if not bid_cols or not ask_cols:
            print("  bad snapshot schema")
            return None

        # rough range scan
        for row in reader:
            rows_read += 1
            if rows_read % 50 != 1:
                continue
            for bp, _ in bid_cols[:5]:
                try:
                    px = float(row[bp])
                except (TypeError, ValueError):
                    continue
                if px <= 0:
                    continue
                pmin = px if pmin is None else min(pmin, px)
                pmax = px if pmax is None else max(pmax, px)
            for ap, _ in ask_cols[:5]:
                try:
                    px = float(row[ap])
                except (TypeError, ValueError):
                    continue
                if px <= 0:
                    continue
                pmin = px if pmin is None else min(pmin, px)
                pmax = px if pmax is None else max(pmax, px)

    if pmin is None or pmax is None or pmax <= pmin:
        print("  no price range")
        return None

    pad = (pmax - pmin) * 0.05
    pmin -= pad
    pmax += pad
    step = (pmax - pmin) / max(1, n_prices - 1)

    bid_amt = [[0.0] * n_prices for _ in range(n_times)]
    ask_amt = [[0.0] * n_prices for _ in range(n_times)]
    mid_sum = [0.0] * n_times
    mid_n = [0] * n_times

    def row_of(px: float) -> int:
        r = int(round((px - pmin) / step))
        return max(0, min(n_prices - 1, r))

    rows_read = 0
    with gzip.open(snap_path, "rt") as f:
        reader = csv.DictReader(f)
        for row in reader:
            rows_read += 1
            try:
                # Tardis timestamps are microseconds
                ts_us = int(float(row.get("timestamp") or row.get("local_timestamp") or 0))
                ts_ms = ts_us // 1000
            except ValueError:
                continue
            bi = int((ts_ms - start_ms) // (bucket_seconds * 1000))
            if bi < 0 or bi >= n_times:
                continue

            best_bid = best_ask = None
            for bp, ba in bid_cols:
                try:
                    px = float(row[bp])
                    qty = float(row[ba])
                except (TypeError, ValueError):
                    continue
                if px <= 0 or qty <= 0:
                    continue
                if best_bid is None:
                    best_bid = px
                r = row_of(px)
                if qty > bid_amt[bi][r]:
                    bid_amt[bi][r] = qty
            for ap, aa in ask_cols:
                try:
                    px = float(row[ap])
                    qty = float(row[aa])
                except (TypeError, ValueError):
                    continue
                if px <= 0 or qty <= 0:
                    continue
                if best_ask is None:
                    best_ask = px
                r = row_of(px)
                if qty > ask_amt[bi][r]:
                    ask_amt[bi][r] = qty
            if best_bid and best_ask:
                mid_sum[bi] += (best_bid + best_ask) / 2
                mid_n[bi] += 1

    mid = [0.0] * n_times
    for i in range(n_times):
        if mid_n[i]:
            mid[i] = mid_sum[i] / mid_n[i]
        elif i > 0 and mid[i - 1]:
            mid[i] = mid[i - 1]

    bid_max = max((max(row) for row in bid_amt), default=1.0) or 1.0
    ask_max = max((max(row) for row in ask_amt), default=1.0) or 1.0

    def to_heat(v: float, mx: float) -> float:
        if v <= 0 or mx <= 0:
            return 0.0
        return math.log1p(v) / math.log1p(mx)

    bid_heat: List[float] = []
    ask_heat: List[float] = []
    for bi in range(n_times):
        for r in range(n_prices):
            bid_heat.append(round(to_heat(bid_amt[bi][r], bid_max), 4))
            ask_heat.append(round(to_heat(ask_amt[bi][r], ask_max), 4))

    times = []
    for bi in range(n_times):
        ms = start_ms + bi * bucket_seconds * 1000
        times.append(datetime.fromtimestamp(ms / 1000, tz=timezone.utc).strftime("%H:%M:%S"))

    # trades
    trade_out = []
    if trades_path and trades_path.exists():
        with gzip.open(trades_path, "rt") as f:
            reader = csv.DictReader(f)
            for row in reader:
                try:
                    ts_us = int(float(row.get("timestamp") or 0))
                    ts_ms = ts_us // 1000
                    bi = int((ts_ms - start_ms) // (bucket_seconds * 1000))
                    if bi < 0 or bi >= n_times:
                        continue
                    price = float(row["price"])
                    amount = float(row["amount"])
                    side = row.get("side") or "buy"
                    trade_out.append(
                        {"t": bi, "price": price, "side": side, "amount": amount}
                    )
                except (TypeError, ValueError, KeyError):
                    continue
        trade_out.sort(key=lambda x: x["amount"], reverse=True)
        trade_out = trade_out[:2500]
        trade_out.sort(key=lambda x: x["t"])

    end_ms = start_ms + (n_times - 1) * bucket_seconds * 1000
    return {
        "symbol": symbol.upper(),
        "date": day,
        "source": "tardis.dev · binance-futures · book_snapshot_25 + trades",
        "bucketSeconds": bucket_seconds,
        "priceMin": round(pmin, 8),
        "priceMax": round(pmax, 8),
        "priceStep": round(step, 10),
        "nTimes": n_times,
        "nPrices": n_prices,
        "times": times,
        "mid": [round(x, 8) for x in mid],
        "bidHeat": bid_heat,
        "askHeat": ask_heat,
        "bidMaxAmount": bid_max,
        "askMaxAmount": ask_max,
        "trades": trade_out,
        "rowsRead": rows_read,
        "startUtc": f"{day}T00:00:00Z",
        "endUtc": datetime.fromtimestamp(end_ms / 1000, tz=timezone.utc)
        .isoformat()
        .replace("+00:00", "Z"),
        "durationHours": round(n_times * bucket_seconds / 3600, 3),
    }


def process_symbol(symbol: str, day: str, year: str, month: str, dom: str) -> bool:
    sym = symbol.upper()
    out = REPO / "artifacts" / "tardis" / sym
    out.mkdir(parents=True, exist_ok=True)
    snap = out / f"book_snapshot_25_{day}.csv.gz"
    trades = out / f"trades_{day}.csv.gz"
    heat = out / f"heatmap_{day}.json"
    candles_path = out / f"candles_5m_{day}.json"

    print(f"\n=== {sym} {day} ===", flush=True)
    # Tardis dataset paths use lowercase symbol ids
    sid = sym.lower()
    ok_s = download(f"{BASE}/book_snapshot_25/{year}/{month}/{dom}/{sid}.csv.gz", snap)
    ok_t = download(f"{BASE}/trades/{year}/{month}/{dom}/{sid}.csv.gz", trades)
    if not ok_s:
        return False

    if heat.exists() and heat.stat().st_size > 10000:
        print(f"  heatmap exists ({heat.stat().st_size} B)")
    else:
        print("  building heatmap…")
        hm = build_heatmap_from_snapshot(sym, day, snap, trades if ok_t else None)
        if not hm:
            return False
        heat.write_text(json.dumps(hm, separators=(",", ":")))
        print(f"  heatmap {heat.stat().st_size} B · trades={len(hm['trades'])}")

    try:
        bars = fetch_candles(sym, day)
        candles_path.write_text(json.dumps({"symbol": sym, "date": day, "bars": bars}))
        print(f"  candles {len(bars)}")
    except Exception as e:
        print(f"  candles FAIL {e}")
    return True


def fetch_all_usdt_perp_symbols() -> List[str]:
    """All Binance USDT-M perpetual contracts currently TRADING (ASCII symbols)."""
    url = f"{FAPI}/fapi/v1/exchangeInfo"
    raw = json.loads(
        subprocess.check_output(["curl", "-fsSL", "--max-time", "60", url], text=True)
    )
    out: List[str] = []
    for s in raw.get("symbols") or []:
        if s.get("contractType") != "PERPETUAL":
            continue
        if s.get("quoteAsset") != "USDT":
            continue
        if s.get("status") != "TRADING":
            continue
        sym = str(s.get("symbol") or "")
        # Skip non-ASCII tickers (not on Tardis free samples)
        if not sym.isascii() or not sym.endswith("USDT"):
            continue
        out.append(sym)
    return sorted(set(out))


def main() -> int:
    ap = argparse.ArgumentParser()
    ap.add_argument("--date", default="2026-12-01", help="UTC day (must be 1st of month for free)")
    ap.add_argument("--symbols", default=",".join(DEFAULT_SYMBOLS))
    ap.add_argument(
        "--all-futures",
        action="store_true",
        help="All Binance USDT-M perpetual contracts (not the 75 bakeoff list)",
    )
    ap.add_argument(
        "--limit",
        type=int,
        default=0,
        help="Optional cap when using --all-futures (0 = no cap)",
    )
    ap.add_argument(
        "--skip-existing-heatmap",
        action="store_true",
        help="Skip symbol if heatmap_*.json already exists",
    )
    args = ap.parse_args()
    day = args.date
    y, m, d = day.split("-")

    if args.all_futures:
        symbols = fetch_all_usdt_perp_symbols()
        uni_path = REPO / "artifacts" / "paper" / "magnet_s2" / "futures_universe.json"
        uni_path.parent.mkdir(parents=True, exist_ok=True)
        uni_path.write_text(
            json.dumps(
                {
                    "quote": "USDT",
                    "contractType": "PERPETUAL",
                    "count": len(symbols),
                    "symbols": symbols,
                    "note": "Full Binance USDT-M perps (ASCII) — not the 75 bakeoff list",
                },
                indent=2,
            )
        )
        print(f"Universe: {len(symbols)} USDT-M perps → {uni_path}", flush=True)
        if args.limit and args.limit > 0:
            symbols = symbols[: args.limit]
            print(f"Limited to first {len(symbols)}", flush=True)
    else:
        symbols = [s.strip().upper() for s in args.symbols.split(",") if s.strip()]

    ok = []
    fail = []
    for i, sym in enumerate(symbols, 1):
        heat = REPO / "artifacts" / "tardis" / sym / f"heatmap_{day}.json"
        if args.skip_existing_heatmap and heat.exists() and heat.stat().st_size > 10000:
            print(f"\n[{i}/{len(symbols)}] {sym} heatmap exists — skip", flush=True)
            ok.append(sym)
            continue
        print(f"\n[{i}/{len(symbols)}]", flush=True)
        if process_symbol(sym, day, y, m, d):
            ok.append(sym)
        else:
            fail.append(sym)

    print(f"\nDONE ok={len(ok)} fail={len(fail)}", flush=True)
    print(f"ok={ok}", flush=True)
    if fail:
        print(f"fail={fail[:40]}{'…' if len(fail) > 40 else ''}", flush=True)
    return 0 if ok else 1


if __name__ == "__main__":
    raise SystemExit(main())

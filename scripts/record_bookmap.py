#!/usr/bin/env python3
"""
Live Bookmap-style recorder for Binance USD-M Futures.

Records order-book top-20 (1 Hz snapshots) + aggTrades, and periodically
rebuilds heatmap_YYYY-MM-DD.json + candles_5m_YYYY-MM-DD.json under
artifacts/tardis/<SYMBOL>/ so the dashboard Bookmap tab can load them.

Usage:
  python3 scripts/record_bookmap.py --symbol EDENUSDT
  python3 scripts/record_bookmap.py --symbol EDENUSDT --until-eod

Notes:
  - Cannot backfill earlier hours of "today". Recording starts now.
  - Press Ctrl+C to stop; heatmap is rebuilt on exit.
"""

from __future__ import annotations

import argparse
import asyncio
import json
import math
import signal
import sys
import time
from datetime import datetime, timezone
from pathlib import Path
from typing import Any, Dict, List, Optional, Set

try:
    import aiohttp
except ImportError:
    print("pip install aiohttp", file=sys.stderr)
    raise

REPO = Path(__file__).resolve().parents[1]
WS_URL = "wss://fstream.binance.com/stream"
REST = "https://fapi.binance.com"


def utc_today() -> str:
    return datetime.now(timezone.utc).strftime("%Y-%m-%d")


def day_start_ms(day: str) -> int:
    return int(datetime.strptime(day, "%Y-%m-%d").replace(tzinfo=timezone.utc).timestamp() * 1000)


def out_dir(symbol: str) -> Path:
    d = REPO / "artifacts" / "tardis" / symbol.upper()
    d.mkdir(parents=True, exist_ok=True)
    return d


async def fetch_klines(session: aiohttp.ClientSession, symbol: str, day: str) -> list[dict]:
    start = day_start_ms(day)
    end = start + 24 * 3600 * 1000 - 1
    url = f"{REST}/fapi/v1/klines"
    params = {
        "symbol": symbol.upper(),
        "interval": "5m",
        "startTime": start,
        "endTime": end,
        "limit": 1500,
    }
    bars: list[dict] = []
    async with session.get(url, params=params, timeout=aiohttp.ClientTimeout(total=30)) as resp:
        resp.raise_for_status()
        raw = await resp.json()
    for k in raw:
        bars.append(
            {
                "t": int(k[0]),
                "o": float(k[1]),
                "h": float(k[2]),
                "l": float(k[3]),
                "c": float(k[4]),
                "v": float(k[5]),
            }
        )
    return bars


def build_heatmap(
    symbol: str,
    day: str,
    snapshots: list[dict],
    trades: list[dict],
    bucket_seconds: int = 30,
    n_prices: int = 76,
) -> dict[str, Any] | None:
    if not snapshots:
        return None

    prices: list[float] = []
    for s in snapshots:
        for side in ("bids", "asks"):
            for px, _ in s[side]:
                prices.append(px)
    if not prices:
        return None

    pmin = min(prices)
    pmax = max(prices)
    if pmax <= pmin:
        pmax = pmin * 1.01
    # pad 5%
    pad = (pmax - pmin) * 0.05
    pmin -= pad
    pmax += pad
    step = (pmax - pmin) / max(1, n_prices - 1)

    start_ms = day_start_ms(day)
    # cover from first snapshot to last (or full day grid)
    first_t = snapshots[0]["ts"]
    last_t = snapshots[-1]["ts"]
    t0_bucket = max(0, int((first_t - start_ms) // (bucket_seconds * 1000)))
    t1_bucket = max(t0_bucket, int((last_t - start_ms) // (bucket_seconds * 1000)))
    n_times = t1_bucket - t0_bucket + 1

    bid_amt = [[0.0] * n_prices for _ in range(n_times)]
    ask_amt = [[0.0] * n_prices for _ in range(n_times)]
    mid = [0.0] * n_times
    mid_n = [0] * n_times

    def row_of(px: float) -> int:
        r = int(round((px - pmin) / step))
        return max(0, min(n_prices - 1, r))

    for s in snapshots:
        bi = int((s["ts"] - start_ms) // (bucket_seconds * 1000)) - t0_bucket
        if bi < 0 or bi >= n_times:
            continue
        bb = s["bids"][0][0] if s["bids"] else 0.0
        ba = s["asks"][0][0] if s["asks"] else 0.0
        if bb and ba:
            mid[bi] += (bb + ba) / 2
            mid_n[bi] += 1
        for px, qty in s["bids"]:
            r = row_of(px)
            if qty > bid_amt[bi][r]:
                bid_amt[bi][r] = qty
        for px, qty in s["asks"]:
            r = row_of(px)
            if qty > ask_amt[bi][r]:
                ask_amt[bi][r] = qty

    for i in range(n_times):
        if mid_n[i]:
            mid[i] /= mid_n[i]
        elif i > 0 and mid[i - 1]:
            mid[i] = mid[i - 1]

    bid_max = max((max(row) for row in bid_amt), default=1.0) or 1.0
    ask_max = max((max(row) for row in ask_amt), default=1.0) or 1.0

    def to_heat(v: float, mx: float) -> float:
        if v <= 0 or mx <= 0:
            return 0.0
        return math.log1p(v) / math.log1p(mx)

    bid_heat: list[float] = []
    ask_heat: list[float] = []
    for bi in range(n_times):
        for r in range(n_prices):
            bid_heat.append(round(to_heat(bid_amt[bi][r], bid_max), 4))
            ask_heat.append(round(to_heat(ask_amt[bi][r], ask_max), 4))

    times = []
    for bi in range(n_times):
        ms = start_ms + (t0_bucket + bi) * bucket_seconds * 1000
        times.append(datetime.fromtimestamp(ms / 1000, tz=timezone.utc).strftime("%H:%M:%S"))

    # trades indexed by bucket relative to t0
    trade_out = []
    for tr in trades:
        bi = int((tr["ts"] - start_ms) // (bucket_seconds * 1000)) - t0_bucket
        if bi < 0 or bi >= n_times:
            continue
        trade_out.append(
            {
                "t": bi,
                "price": tr["price"],
                "side": tr["side"],
                "amount": tr["amount"],
            }
        )
    # keep largest 2500
    trade_out.sort(key=lambda x: x["amount"], reverse=True)
    trade_out = trade_out[:2500]
    trade_out.sort(key=lambda x: x["t"])

    end_ms = start_ms + (t0_bucket + n_times - 1) * bucket_seconds * 1000
    return {
        "symbol": symbol.upper(),
        "date": day,
        "source": "live · binance-futures · depth20@100ms + aggTrade",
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
        "rowsRead": len(snapshots),
        "startUtc": datetime.fromtimestamp(
            (start_ms + t0_bucket * bucket_seconds * 1000) / 1000, tz=timezone.utc
        )
        .isoformat()
        .replace("+00:00", "Z"),
        "endUtc": datetime.fromtimestamp(end_ms / 1000, tz=timezone.utc)
        .isoformat()
        .replace("+00:00", "Z"),
        "durationHours": round(n_times * bucket_seconds / 3600, 3),
    }


class Recorder:
    def __init__(self, symbol: str, day: str, rebuild_every: int = 60):
        self.symbol = symbol.upper()
        self.day = day
        self.rebuild_every = rebuild_every
        self.dir = out_dir(self.symbol)
        self.snap_path = self.dir / f"live_snapshots_{day}.jsonl"
        self.trade_path = self.dir / f"live_trades_{day}.jsonl"
        self.heat_path = self.dir / f"heatmap_{day}.json"
        self.candle_path = self.dir / f"candles_5m_{day}.json"
        self.bids: list[list[float]] = []
        self.asks: list[list[float]] = []
        self.snapshots: list[dict] = []
        self.trades: list[dict] = []
        self.last_snap_write = 0.0
        self.last_rebuild = 0.0
        self.running = True
        self.msg_count = 0
        self.last_trade_id: Optional[int] = None
        self._seen_trade_ids: Set[int] = set()
        self._load_existing()

    def _load_existing(self) -> None:
        if self.snap_path.exists():
            with self.snap_path.open() as f:
                for line in f:
                    line = line.strip()
                    if not line:
                        continue
                    self.snapshots.append(json.loads(line))
        if self.trade_path.exists():
            with self.trade_path.open() as f:
                for line in f:
                    line = line.strip()
                    if not line:
                        continue
                    row = json.loads(line)
                    self.trades.append(row)
                    tid = row.get("id")
                    if tid is not None:
                        tid = int(tid)
                        self._seen_trade_ids.add(tid)
                        if self.last_trade_id is None or tid > self.last_trade_id:
                            self.last_trade_id = tid
        print(
            f"[load] {len(self.snapshots)} snapshots, {len(self.trades)} trades from disk"
            + (f" · lastId={self.last_trade_id}" if self.last_trade_id else ""),
            flush=True,
        )

    def stop(self, *_args: Any) -> None:
        self.running = False
        print("\n[stop] shutting down…", flush=True)

    def on_depth(self, data: dict) -> None:
        # Partial book (@depth20) uses bids/asks; diff stream uses b/a.
        raw_bids = data.get("bids") or data.get("b") or []
        raw_asks = data.get("asks") or data.get("a") or []
        self.bids = [[float(p), float(q)] for p, q in raw_bids if float(q) > 0]
        self.asks = [[float(p), float(q)] for p, q in raw_asks if float(q) > 0]
        now = time.time()
        if now - self.last_snap_write < 1.0:
            return
        if not self.bids or not self.asks:
            return
        self.last_snap_write = now
        ts = int(data.get("E") or data.get("T") or (now * 1000))
        row = {"ts": ts, "bids": self.bids[:20], "asks": self.asks[:20]}
        self.snapshots.append(row)
        with self.snap_path.open("a") as f:
            f.write(json.dumps(row, separators=(",", ":")) + "\n")

    def on_trade(self, data: dict) -> None:
        # aggTrade WS or REST: p/price, q/qty, m buyer is maker => sell if m
        tid = data.get("a") or data.get("id")
        if tid is not None:
            tid = int(tid)
            if tid in self._seen_trade_ids:
                return
            self._seen_trade_ids.add(tid)
            # bound memory
            if len(self._seen_trade_ids) > 20000:
                self._seen_trade_ids = set(list(self._seen_trade_ids)[-10000:])
            if self.last_trade_id is None or tid > self.last_trade_id:
                self.last_trade_id = tid
        price = float(data.get("p") or data.get("price"))
        amount = float(data.get("q") or data.get("qty") or data.get("amount"))
        ts = int(data.get("T") or data.get("E") or data.get("ts") or time.time() * 1000)
        side = "sell" if data.get("m") else "buy"
        if data.get("side") in ("buy", "sell"):
            side = data["side"]
        row = {"ts": ts, "price": price, "amount": amount, "side": side, "id": tid}
        self.trades.append(row)
        with self.trade_path.open("a") as f:
            f.write(json.dumps(row, separators=(",", ":")) + "\n")

    async def poll_trades(self, session: aiohttp.ClientSession) -> None:
        """REST aggTrades poll — more reliable than WS in some networks."""
        url = f"{REST}/fapi/v1/aggTrades"
        while self.running:
            try:
                params: Dict[str, Any] = {"symbol": self.symbol, "limit": 1000}
                if self.last_trade_id is not None:
                    params["fromId"] = self.last_trade_id + 1
                async with session.get(url, params=params, timeout=aiohttp.ClientTimeout(total=15)) as resp:
                    if resp.status == 200:
                        rows = await resp.json()
                        for t in rows:
                            self.on_trade(t)
                    else:
                        text = await resp.text()
                        print(f"[trades] HTTP {resp.status} {text[:120]}", flush=True)
            except Exception as e:
                print(f"[trades] poll error: {e}", flush=True)
            await asyncio.sleep(1.0)

    async def rebuild(self, session: aiohttp.ClientSession) -> None:
        hm = build_heatmap(self.symbol, self.day, self.snapshots, self.trades)
        if hm:
            tmp = self.heat_path.with_suffix(".tmp")
            tmp.write_text(json.dumps(hm, separators=(",", ":")))
            tmp.replace(self.heat_path)
        try:
            bars = await fetch_klines(session, self.symbol, self.day)
            self.candle_path.write_text(json.dumps({"symbol": self.symbol, "date": self.day, "bars": bars}))
        except Exception as e:
            print(f"[candles] {e}", flush=True)
        print(
            f"[rebuild] snaps={len(self.snapshots)} trades={len(self.trades)} "
            f"→ {self.heat_path.name} ({self.heat_path.stat().st_size if self.heat_path.exists() else 0} B)",
            flush=True,
        )
        self.last_rebuild = time.time()

    async def run(self) -> None:
        # Depth via WS; trades via REST poll (aggTrade WS often blocked/empty here).
        url = f"{WS_URL}?streams={self.symbol.lower()}@depth20@100ms"
        print(f"[start] {self.symbol} {self.day} UTC", flush=True)
        print(f"[ws] {url}", flush=True)
        print(f"[trades] REST poll {REST}/fapi/v1/aggTrades", flush=True)
        print(f"[out] {self.dir}", flush=True)
        print(
            "Recording from NOW only (no backfill of earlier hours). Ctrl+C to stop.",
            flush=True,
        )

        signal.signal(signal.SIGINT, self.stop)
        signal.signal(signal.SIGTERM, self.stop)

        timeout = aiohttp.ClientTimeout(total=None, sock_connect=30, sock_read=60)
        async with aiohttp.ClientSession(timeout=timeout) as session:
            # If no prior trades on disk, seed id so we only capture new prints.
            if self.last_trade_id is None:
                try:
                    async with session.get(
                        f"{REST}/fapi/v1/aggTrades",
                        params={"symbol": self.symbol, "limit": 1},
                    ) as resp:
                        rows = await resp.json()
                        if rows:
                            self.last_trade_id = int(rows[-1]["a"])
                            print(f"[trades] seed fromId>{self.last_trade_id}", flush=True)
                except Exception as e:
                    print(f"[trades] seed failed: {e}", flush=True)
            else:
                print(f"[trades] resume fromId>{self.last_trade_id}", flush=True)

            trade_task = asyncio.create_task(self.poll_trades(session))
            await self.rebuild(session)
            while self.running:
                try:
                    async with session.ws_connect(url, heartbeat=20) as ws:
                        print("[ws] connected", flush=True)
                        async for msg in ws:
                            if not self.running:
                                break
                            if msg.type != aiohttp.WSMsgType.TEXT:
                                if msg.type in (aiohttp.WSMsgType.CLOSED, aiohttp.WSMsgType.ERROR):
                                    break
                                continue
                            self.msg_count += 1
                            payload = json.loads(msg.data)
                            data = payload.get("data") or payload
                            if "bids" in data or "b" in data or "asks" in data or "a" in data:
                                self.on_depth(data)
                            if time.time() - self.last_rebuild >= self.rebuild_every:
                                await self.rebuild(session)
                except Exception as e:
                    if not self.running:
                        break
                    print(f"[ws] reconnect in 3s: {e}", flush=True)
                    await asyncio.sleep(3)
            trade_task.cancel()
            try:
                await trade_task
            except asyncio.CancelledError:
                pass
            await self.rebuild(session)
        print("[done]", flush=True)


def main() -> int:
    ap = argparse.ArgumentParser(description="Record Binance futures book + trades for Bookmap")
    ap.add_argument("--symbol", default="EDENUSDT")
    ap.add_argument("--day", default=None, help="UTC day YYYY-MM-DD (default: today)")
    ap.add_argument("--rebuild-every", type=int, default=60, help="seconds between heatmap rebuilds")
    args = ap.parse_args()
    day = args.day or utc_today()
    rec = Recorder(args.symbol, day, rebuild_every=args.rebuild_every)
    asyncio.run(rec.run())
    return 0


if __name__ == "__main__":
    sys.exit(main())

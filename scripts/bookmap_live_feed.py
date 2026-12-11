#!/usr/bin/env python3
"""
Live Bookmap feed — streams Binance Futures depth20 + aggTrade into
artifacts/tardis/{SYMBOL}/heatmap_{today}.json so the dashboard LIVE toggle
actually moves.

Also refreshes candles_5m_{today}.json from 1m klines for the Chart panel.

Usage:
  python3 -u scripts/bookmap_live_feed.py --symbol IOTXUSDT
"""

from __future__ import annotations

import argparse
import asyncio
import json
import math
import time
from collections import deque
from datetime import datetime, timezone
from pathlib import Path
from typing import Deque, Dict, List, Optional, Tuple

import aiohttp

REPO = Path(__file__).resolve().parents[1]
OUT_ROOT = REPO / "artifacts" / "tardis"

BUCKET_SEC = 1.0
KEEP_SEC = 45 * 60  # rolling 45 minutes
N_PRICES = 80
RANGE_PCT = 1.2  # ±% around mid for price grid
FLUSH_SEC = 2.0
CANDLE_REFRESH_SEC = 60.0
# Futures @aggTrade WS often stalls here; REST aggTrades keeps section (3) alive.
TRADE_POLL_SEC = 1.5
FAPI = "https://fapi.binance.com"


def utc_now() -> datetime:
    return datetime.now(timezone.utc)


def day_str() -> str:
    return utc_now().strftime("%Y-%m-%d")


def to_heat(v: float, mx: float) -> float:
    if v <= 0 or mx <= 0:
        return 0.0
    return round(math.log1p(v) / math.log1p(mx), 4)


class LiveBookmapFeed:
    def __init__(self, symbol: str):
        self.symbol = symbol.upper()
        self.sym_l = self.symbol.lower()
        self.out = OUT_ROOT / self.symbol
        self.out.mkdir(parents=True, exist_ok=True)
        # bucket_idx -> {bids: {row: qty}, asks: {row: qty}, mid_sum, mid_n, trades}
        self.buckets: Dict[int, dict] = {}
        self.t0 = time.time()
        self.pmin = 0.0
        self.pmax = 0.0
        self.step = 0.0
        self.grid_mid = 0.0
        self.last_mid = 0.0
        self.depth_ok = 0
        self.trade_n = 0
        self.last_flush = 0.0
        self.last_candle = 0.0
        self.last_trade_poll = 0.0
        self.last_agg_id = 0
        self.seen_trade_ids: Deque[int] = deque(maxlen=5000)
        self.seen_trade_set = set()
        self.stop = asyncio.Event()
        self.recent_mids: Deque[float] = deque(maxlen=30)

    def bi(self, ts: Optional[float] = None) -> int:
        t = ts if ts is not None else time.time()
        return int((t - self.t0) / BUCKET_SEC)

    def ensure_grid(self, mid: float) -> None:
        if mid <= 0:
            return
        need = (
            self.step <= 0
            or abs(mid - self.grid_mid) / mid * 100 > RANGE_PCT * 0.45
        )
        if not need:
            return
        # Re-grid: drop old heat (acceptable for live rolling view)
        half = mid * (RANGE_PCT / 100)
        self.pmin = mid - half
        self.pmax = mid + half
        self.step = (self.pmax - self.pmin) / max(1, N_PRICES - 1)
        self.grid_mid = mid
        self.buckets.clear()
        print(
            f"[grid] {self.symbol} mid={mid:.8g} range={self.pmin:.8g}..{self.pmax:.8g}",
            flush=True,
        )

    def row(self, px: float) -> Optional[int]:
        if self.step <= 0:
            return None
        r = int(round((px - self.pmin) / self.step))
        if r < 0 or r >= N_PRICES:
            return None
        return r

    def bucket(self, bi: int) -> dict:
        b = self.buckets.get(bi)
        if b is None:
            b = {
                "bids": {},
                "asks": {},
                "mid_sum": 0.0,
                "mid_n": 0,
                "trades": [],
            }
            self.buckets[bi] = b
        return b

    def on_depth(self, data: dict) -> None:
        bids = [(float(p), float(q)) for p, q in (data.get("b") or data.get("bids") or [])]
        asks = [(float(p), float(q)) for p, q in (data.get("a") or data.get("asks") or [])]
        if not bids or not asks:
            return
        mid = (bids[0][0] + asks[0][0]) / 2.0
        self.last_mid = mid
        self.recent_mids.append(mid)
        self.ensure_grid(mid)
        bi = self.bi()
        b = self.bucket(bi)
        b["mid_sum"] += mid
        b["mid_n"] += 1
        for px, qty in bids:
            r = self.row(px)
            if r is None:
                continue
            prev = b["bids"].get(r, 0.0)
            if qty > prev:
                b["bids"][r] = qty
        for px, qty in asks:
            r = self.row(px)
            if r is None:
                continue
            prev = b["asks"].get(r, 0.0)
            if qty > prev:
                b["asks"][r] = qty
        self.depth_ok += 1

    def _remember_trade_id(self, tid: int) -> bool:
        """Return True if new."""
        if tid in self.seen_trade_set:
            return False
        self.seen_trade_set.add(tid)
        self.seen_trade_ids.append(tid)
        while len(self.seen_trade_set) > len(self.seen_trade_ids):
            # rebuild if deque dropped ids
            self.seen_trade_set = set(self.seen_trade_ids)
        if len(self.seen_trade_ids) == self.seen_trade_ids.maxlen:
            # drop oldest from set when deque overwrites — rebuild periodically
            if self.trade_n % 200 == 0:
                self.seen_trade_set = set(self.seen_trade_ids)
        return True

    def ingest_trade(self, *, px: float, qty: float, side: str, ts_ms: Optional[int] = None, tid: Optional[int] = None) -> None:
        if tid is not None and not self._remember_trade_id(int(tid)):
            return
        if px <= 0 or qty <= 0:
            return
        if ts_ms is not None and ts_ms > 0:
            bi = self.bi(ts_ms / 1000.0)
        else:
            bi = self.bi()
        # trades at/before feed start → bucket 0; don't invent far-future holes
        bi = max(0, bi)
        if self.buckets:
            bi = min(bi, max(self.buckets.keys()) + 1)
        b = self.bucket(bi)
        b["trades"].append({"t": bi, "price": px, "side": side, "amount": qty, "id": tid})
        self.trade_n += 1

    def on_trade(self, data: dict) -> None:
        try:
            px = float(data["p"])
            qty = float(data["q"])
        except (KeyError, TypeError, ValueError):
            return
        side = "sell" if data.get("m") else "buy"
        tid = data.get("a")
        ts = data.get("T") or data.get("E")
        self.ingest_trade(px=px, qty=qty, side=side, ts_ms=int(ts) if ts else None, tid=int(tid) if tid is not None else None)

    async def poll_agg_trades(self, session: aiohttp.ClientSession) -> int:
        """Pull recent aggTrades via REST (reliable when WS trade stream is dead)."""
        params = {"symbol": self.symbol, "limit": 100}
        if self.last_agg_id > 0:
            params["fromId"] = self.last_agg_id + 1
        url = f"{FAPI}/fapi/v1/aggTrades"
        try:
            async with session.get(url, params=params, timeout=aiohttp.ClientTimeout(total=8)) as resp:
                if resp.status in (418, 429):
                    await asyncio.sleep(2.0)
                    return 0
                if resp.status != 200:
                    return 0
                rows = await resp.json()
        except Exception:
            return 0
        if not isinstance(rows, list) or not rows:
            return 0
        added = 0
        for row in rows:
            try:
                tid = int(row["a"])
                px = float(row["p"])
                qty = float(row["q"])
                ts = int(row["T"])
                side = "sell" if row.get("m") else "buy"
            except (KeyError, TypeError, ValueError):
                continue
            before = self.trade_n
            self.ingest_trade(px=px, qty=qty, side=side, ts_ms=ts, tid=tid)
            if self.trade_n > before:
                added += 1
            self.last_agg_id = max(self.last_agg_id, tid)
        return added

    def prune(self) -> None:
        keep_from = self.bi() - int(KEEP_SEC / BUCKET_SEC)
        dead = [k for k in self.buckets if k < keep_from]
        for k in dead:
            del self.buckets[k]

    def build_heatmap(self) -> Optional[dict]:
        if not self.buckets or self.step <= 0:
            return None
        self.prune()
        keys = sorted(self.buckets)
        if not keys:
            return None
        # compact to contiguous indices 0..n-1 for the file
        n_times = len(keys)
        key_to_i = {k: i for i, k in enumerate(keys)}
        bid_amt = [[0.0] * N_PRICES for _ in range(n_times)]
        ask_amt = [[0.0] * N_PRICES for _ in range(n_times)]
        mid = [0.0] * n_times
        trades_out = []
        for k in keys:
            i = key_to_i[k]
            b = self.buckets[k]
            if b["mid_n"]:
                mid[i] = b["mid_sum"] / b["mid_n"]
            for r, qty in b["bids"].items():
                bid_amt[i][r] = qty
            for r, qty in b["asks"].items():
                ask_amt[i][r] = qty
            for tr in b["trades"]:
                trades_out.append(
                    {
                        "t": i,
                        "price": tr["price"],
                        "side": tr["side"],
                        "amount": tr["amount"],
                        "id": tr.get("id"),
                    }
                )
        # forward-fill mid
        last = 0.0
        for i in range(n_times):
            if mid[i]:
                last = mid[i]
            else:
                mid[i] = last
        bid_max = max((max(row) for row in bid_amt), default=1.0) or 1.0
        ask_max = max((max(row) for row in ask_amt), default=1.0) or 1.0
        bid_heat, ask_heat = [], []
        for i in range(n_times):
            for r in range(N_PRICES):
                bid_heat.append(to_heat(bid_amt[i][r], bid_max))
                ask_heat.append(to_heat(ask_amt[i][r], ask_max))
        day = day_str()
        start_ts = self.t0 + keys[0] * BUCKET_SEC
        end_ts = self.t0 + keys[-1] * BUCKET_SEC
        start_dt = datetime.fromtimestamp(start_ts, tz=timezone.utc)
        end_dt = datetime.fromtimestamp(end_ts, tz=timezone.utc)
        times = [
            datetime.fromtimestamp(self.t0 + k * BUCKET_SEC, tz=timezone.utc).strftime("%H:%M:%S")
            for k in keys
        ]
        # keep largest trades
        trades_out.sort(key=lambda x: x["amount"], reverse=True)
        trades_out = trades_out[:2500]
        trades_out.sort(key=lambda x: x["t"])
        return {
            "symbol": self.symbol,
            "date": day,
            "source": "binance-futures · LIVE WS depth20+aggTrade",
            "live": True,
            "updatedAt": utc_now().isoformat().replace("+00:00", "Z"),
            "bucketSeconds": BUCKET_SEC,
            "priceMin": round(self.pmin, 12),
            "priceMax": round(self.pmax, 12),
            "priceStep": round(self.step, 14),
            "nTimes": n_times,
            "nPrices": N_PRICES,
            "times": times,
            "mid": [round(x, 12) for x in mid],
            "bidHeat": bid_heat,
            "askHeat": ask_heat,
            "bidMaxAmount": bid_max,
            "askMaxAmount": ask_max,
            "trades": trades_out,
            "rowsRead": self.depth_ok,
            "startUtc": start_dt.isoformat().replace("+00:00", "Z"),
            "endUtc": end_dt.isoformat().replace("+00:00", "Z"),
            "durationHours": round(max(0.001, (end_ts - start_ts) / 3600), 6),
        }

    def flush(self) -> None:
        hm = self.build_heatmap()
        if not hm:
            return
        day = hm["date"]
        path = self.out / f"heatmap_{day}.json"
        tmp = path.with_suffix(".json.tmp")
        tmp.write_text(json.dumps(hm, separators=(",", ":")))
        tmp.replace(path)
        self.last_flush = time.time()

    async def refresh_candles(self, session: aiohttp.ClientSession) -> None:
        url = f"https://fapi.binance.com/fapi/v1/klines?symbol={self.symbol}&interval=1m&limit=180"
        try:
            async with session.get(url, timeout=aiohttp.ClientTimeout(total=12)) as r:
                if r.status != 200:
                    return
                kl = await r.json()
        except Exception as exc:
            print(f"[candles] {exc}", flush=True)
            return
        if not isinstance(kl, list) or not kl:
            return
        candles = []
        for i in range(0, len(kl) - 4, 5):
            chunk = kl[i : i + 5]
            if len(chunk) < 5:
                break
            candles.append(
                {
                    "t": int(chunk[0][0]) // 1000,
                    "o": float(chunk[0][1]),
                    "h": max(float(x[2]) for x in chunk),
                    "l": min(float(x[3]) for x in chunk),
                    "c": float(chunk[-1][4]),
                    "v": sum(float(x[5]) for x in chunk),
                }
            )
        # also expose as bars for API compatibility
        bars = [
            {
                "t": c["t"] * 1000,
                "T": c["t"] * 1000 + 299999,
                "o": c["o"],
                "h": c["h"],
                "l": c["l"],
                "c": c["c"],
                "v": c["v"],
            }
            for c in candles
        ]
        day = day_str()
        payload = {
            "symbol": self.symbol,
            "date": day,
            "interval": "5m",
            "source": "binance-futures · live klines 1m→5m",
            "updatedAt": utc_now().isoformat().replace("+00:00", "Z"),
            "candles": candles,
            "bars": bars,
        }
        path = self.out / f"candles_5m_{day}.json"
        path.write_text(json.dumps(payload))
        self.last_candle = time.time()

    async def run(self) -> None:
        streams = f"{self.sym_l}@depth20@100ms/{self.sym_l}@aggTrade"
        url = f"wss://fstream.binance.com/stream?streams={streams}"
        print(
            f"=== Bookmap LIVE feed · {self.symbol} · rolling {KEEP_SEC/60:.0f}m · "
            f"flush {FLUSH_SEC:.0f}s · NO ORDERS ===",
            flush=True,
        )
        backoff = 2.0
        async with aiohttp.ClientSession() as session:
            await self.refresh_candles(session)
            # seed trades immediately so UI section (3) is not empty
            n0 = await self.poll_agg_trades(session)
            print(f"[trades] REST seed +{n0} (lastId={self.last_agg_id})", flush=True)
            self.flush()

            async def trade_poll_loop() -> None:
                while not self.stop.is_set():
                    try:
                        added = await self.poll_agg_trades(session)
                        self.last_trade_poll = time.time()
                        if added and time.time() - self.last_flush >= 0.8:
                            self.flush()
                    except Exception as exc:
                        print(f"[trades] poll err {exc}", flush=True)
                    await asyncio.sleep(TRADE_POLL_SEC)

            poll_task = asyncio.create_task(trade_poll_loop(), name="trade-poll")
            try:
                while not self.stop.is_set():
                    try:
                        async with session.ws_connect(url, heartbeat=20) as ws:
                            print(f"[ws] connected {self.symbol} (depth+aggTrade)", flush=True)
                            backoff = 2.0
                            while not self.stop.is_set():
                                try:
                                    msg = await asyncio.wait_for(ws.receive(), timeout=2.0)
                                except asyncio.TimeoutError:
                                    if time.time() - self.last_flush >= FLUSH_SEC:
                                        self.flush()
                                        print(
                                            f"[live] {self.symbol} mid={self.last_mid:.8g} "
                                            f"buckets={len(self.buckets)} depth={self.depth_ok} "
                                            f"trades={self.trade_n}",
                                            flush=True,
                                        )
                                    if time.time() - self.last_candle >= CANDLE_REFRESH_SEC:
                                        await self.refresh_candles(session)
                                    continue
                                if msg.type == aiohttp.WSMsgType.TEXT:
                                    payload = json.loads(msg.data)
                                    stream = payload.get("stream", "")
                                    data = payload.get("data") or payload
                                    if "depth20" in stream:
                                        self.on_depth(data)
                                    elif "aggTrade" in stream or stream.endswith("@trade"):
                                        self.on_trade(data)
                                    now = time.time()
                                    if now - self.last_flush >= FLUSH_SEC:
                                        self.flush()
                                        print(
                                            f"[live] {self.symbol} mid={self.last_mid:.8g} "
                                            f"buckets={len(self.buckets)} depth={self.depth_ok} "
                                            f"trades={self.trade_n}",
                                            flush=True,
                                        )
                                    if now - self.last_candle >= CANDLE_REFRESH_SEC:
                                        await self.refresh_candles(session)
                                elif msg.type in (
                                    aiohttp.WSMsgType.CLOSED,
                                    aiohttp.WSMsgType.ERROR,
                                ):
                                    break
                    except asyncio.CancelledError:
                        raise
                    except Exception as exc:
                        print(f"[ws] error {exc} · retry {backoff:.0f}s", flush=True)
                    if self.stop.is_set():
                        break
                    await asyncio.sleep(backoff)
                    backoff = min(30.0, backoff * 1.6)
            finally:
                poll_task.cancel()
                await asyncio.gather(poll_task, return_exceptions=True)
        self.flush()
        print("[done] bookmap live feed stopped", flush=True)


async def amain(symbol: str) -> int:
    feed = LiveBookmapFeed(symbol)
    loop = asyncio.get_running_loop()
    try:
        await feed.run()
    except KeyboardInterrupt:
        feed.stop.set()
    return 0


def main() -> int:
    ap = argparse.ArgumentParser(description="Live Bookmap heatmap feed for dashboard")
    ap.add_argument("--symbol", default="IOTXUSDT")
    args = ap.parse_args()
    try:
        return asyncio.run(amain(args.symbol))
    except KeyboardInterrupt:
        return 0


if __name__ == "__main__":
    raise SystemExit(main())

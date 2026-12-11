#!/usr/bin/env python3
"""
LIVE paper Magnet S2 bot for Binance USDT-M Futures.

- Uses live depth only (no historical Tardis)
- Opens/closes PAPER trades only — never sends real orders
- Writes state for the dashboard Magnet Paper tab

Usage:
  python3 scripts/magnet_live_paper.py
  python3 scripts/magnet_live_paper.py --top 80
  python3 scripts/magnet_live_paper.py --top 0          # all USDT-M perps
  python3 scripts/magnet_live_paper.py --symbols BTCUSDT,ETHUSDT,SOLUSDT
"""

from __future__ import annotations

import argparse
import asyncio
import json
import math
import signal
import time
from dataclasses import asdict, dataclass, field
from datetime import datetime, timezone
from pathlib import Path
from typing import Any, Dict, List, Optional, Tuple

try:
    import aiohttp
except ImportError as e:
    raise SystemExit("pip install aiohttp") from e

REPO = Path(__file__).resolve().parents[1]
OUT = REPO / "artifacts" / "paper" / "magnet_live"
REST = "https://fapi.binance.com"
WS_BASE = "wss://fstream.binance.com/stream"
FAPI_EXCHANGE = f"{REST}/fapi/v1/exchangeInfo"
FAPI_TICKER = f"{REST}/fapi/v1/ticker/24hr"
# Binance combined-stream soft limit ~200 streams/connection
WS_CHUNK = 40

# Magnet LIVE S3 — strict walls + BE (loose $12k spam → many SL; tighten hard)
WALL_RATIO = 0.88           # near-dominant in visible book
NEAR_PCT = 0.50
MIN_DIST = 0.24
MAX_OPP = 0.32              # opposite must stay weak
MIN_ASYM = 0.55
MIN_PERSIST = 0.80
MIN_WALL_USD = 35_000.0     # absolute resting notional (px * qty)
MIN_WALL_USD_WHALE = 100_000.0
MIN_WALL_SHARE = 0.20       # ≥20% of same-side book
MIN_AGE_SEC = 12.0          # wall must live before entry
MAX_PATH_BLOCK = 0.22
REQUIRE_DRIFT = True
DRIFT_MIN_PCT = 0.012
MAGNET_TP_FRAC = 0.55
MIN_RR = 2.2
SL_PCT = 0.12
BREAKEVEN_AT_R = 0.8  # move SL→entry after +0.8R
COOLDOWN_SEC = 150
NOTIONAL = 50.0
CAPITAL = 1000.0
MAX_OPEN_TOTAL = 3          # fewer concurrent = less spray
SIGNAL_COOLDOWN_SEC = 12.0


def utc_now() -> str:
    return datetime.now(timezone.utc).isoformat().replace("+00:00", "Z")


def day_utc() -> str:
    return datetime.now(timezone.utc).strftime("%Y-%m-%d")


@dataclass
class PaperPos:
    id: str
    symbol: str
    side: str
    entry: float
    stop: float
    take: float
    notional: float
    openedAt: str
    magnetPx: float
    wallStrength: float
    initialStop: float = 0.0
    beArmed: bool = False


@dataclass
class PaperFill:
    id: str
    symbol: str
    side: str
    entry: float
    exit_price: float
    stop: float
    take: float
    notional: float
    openedAt: str
    closedAt: str
    outcome: str
    pnl_usd: float
    pnl_r: float
    result: str  # win | loss | flat


@dataclass
class SymState:
    symbol: str
    mid: float = 0.0
    bids: List[Tuple[float, float]] = field(default_factory=list)
    asks: List[Tuple[float, float]] = field(default_factory=list)
    # recent wall amounts at magnet price for persist: list of (ts, side, px, amt, local)
    hist: List[Tuple[float, str, float, float, float]] = field(default_factory=list)
    mid_hist: List[Tuple[float, float]] = field(default_factory=list)  # (ts, mid)
    cool_until: float = 0.0
    last_depth_at: float = 0.0
    last_signal_at: float = 0.0
    equity: float = CAPITAL
    open_pos: Optional[PaperPos] = None


class LivePaperBot:
    def __init__(
        self,
        symbols: List[str],
        *,
        poll_sec: float = 2.0,
        concurrency: int = 8,
        notional: float = NOTIONAL,
    ):
        self.symbols = [s.upper() for s in symbols]
        self.poll_sec = poll_sec
        self.concurrency = concurrency
        self.notional = notional
        self.states: Dict[str, SymState] = {s: SymState(symbol=s) for s in self.symbols}
        self.fills: List[PaperFill] = []
        self.stop_event = asyncio.Event()
        self.started_at = utc_now()
        self.cycles = 0
        self.depth_ok = 0
        self.depth_fail = 0
        self.ws_reconnects = 0
        self.last_msg_at = 0.0
        OUT.mkdir(parents=True, exist_ok=True)
        self._load_persisted()

    def _load_persisted(self) -> None:
        path = OUT / "fills.jsonl"
        if not path.exists():
            return
        today = day_utc()
        for line in path.read_text().splitlines():
            line = line.strip()
            if not line:
                continue
            try:
                row = json.loads(line)
            except json.JSONDecodeError:
                continue
            if not str(row.get("closedAt") or "").startswith(today):
                continue
            self.fills.append(
                PaperFill(
                    id=row["id"],
                    symbol=row["symbol"],
                    side=row["side"],
                    entry=float(row["entry"]),
                    exit_price=float(row["exit_price"]),
                    stop=float(row["stop"]),
                    take=float(row["take"]),
                    notional=float(row["notional"]),
                    openedAt=row["openedAt"],
                    closedAt=row["closedAt"],
                    outcome=row["outcome"],
                    pnl_usd=float(row["pnl_usd"]),
                    pnl_r=float(row["pnl_r"]),
                    result=row["result"],
                )
            )
            st = self.states.get(row["symbol"])
            if st:
                st.equity += float(row["pnl_usd"])

    def _append_fill(self, fill: PaperFill) -> None:
        self.fills.append(fill)
        path = OUT / "fills.jsonl"
        with path.open("a") as f:
            f.write(json.dumps(asdict(fill), ensure_ascii=False) + "\n")

    def _open_count(self) -> int:
        return sum(1 for st in self.states.values() if st.open_pos)

    def _path_block(
        self,
        side: str,
        mid: float,
        magnet_px: float,
        bids: List[Tuple[float, float]],
        asks: List[Tuple[float, float]],
        local: float,
    ) -> float:
        """Max opposing wall strength between mid and magnet."""
        lo, hi = sorted([mid, magnet_px])
        mx = 0.0
        levels = asks if side == "long" else bids
        for px, amt in levels:
            if px <= lo or px >= hi:
                continue
            mx = max(mx, amt / local)
        return mx

    def _magnet_signal(
        self, st: SymState, bids: List[Tuple[float, float]], asks: List[Tuple[float, float]]
    ) -> Optional[Tuple[str, float, float, float, float]]:
        """Return (side, entry, take, stop, magnet_px) only for large/persistent walls."""
        if not bids or not asks:
            return None
        if self._open_count() >= MAX_OPEN_TOTAL:
            return None
        best_bid = bids[0][0]
        best_ask = asks[0][0]
        mid = (best_bid + best_ask) / 2.0
        if mid <= 0:
            return None
        st.mid = mid
        now = time.time()
        st.mid_hist.append((now, mid))
        st.mid_hist = [h for h in st.mid_hist if now - h[0] <= 30][-30:]

        local = max([a for _, a in bids + asks] + [1e-12])
        ask_side_qty = sum(a for _, a in asks) or 1e-12
        bid_side_qty = sum(a for _, a in bids) or 1e-12

        best_ask_wall = None
        best_bid_wall = None
        for px, amt in asks:
            if px <= mid:
                continue
            dist = abs(px - mid) / mid * 100
            if dist < MIN_DIST or dist > NEAR_PCT:
                continue
            st_ratio = amt / local
            wall_usd = amt * px
            share = amt / ask_side_qty
            # Normal large wall OR whale wall with slightly looser ratio
            ok = (
                (wall_usd >= MIN_WALL_USD and st_ratio >= WALL_RATIO and share >= MIN_WALL_SHARE)
                or (wall_usd >= MIN_WALL_USD_WHALE and st_ratio >= 0.75 and share >= 0.12)
            )
            if not ok:
                continue
            if best_ask_wall is None or wall_usd > best_ask_wall[4]:
                best_ask_wall = (st_ratio, amt, px, dist, wall_usd)
        for px, amt in bids:
            if px >= mid:
                continue
            dist = abs(px - mid) / mid * 100
            if dist < MIN_DIST or dist > NEAR_PCT:
                continue
            st_ratio = amt / local
            wall_usd = amt * px
            share = amt / bid_side_qty
            ok = (
                (wall_usd >= MIN_WALL_USD and st_ratio >= WALL_RATIO and share >= MIN_WALL_SHARE)
                or (wall_usd >= MIN_WALL_USD_WHALE and st_ratio >= 0.75 and share >= 0.12)
            )
            if not ok:
                continue
            if best_bid_wall is None or wall_usd > best_bid_wall[4]:
                best_bid_wall = (st_ratio, amt, px, dist, wall_usd)

        # record hist every depth (for age/persist) even if we don't trade
        if best_ask_wall:
            st.hist.append((now, "ask", best_ask_wall[2], best_ask_wall[1], local))
        if best_bid_wall:
            st.hist.append((now, "bid", best_bid_wall[2], best_bid_wall[1], local))
        st.hist = [h for h in st.hist if now - h[0] <= 90][-60:]

        scored: List[Tuple] = []
        for side, wall in (("long", best_ask_wall), ("short", best_bid_wall)):
            if not wall:
                continue
            strength, amt, wpx, dist, wall_usd = wall
            opp = best_bid_wall if side == "long" else best_ask_wall
            opp_st = opp[0] if opp else 0.0
            if opp_st > MAX_OPP:
                continue
            asym = strength - opp_st
            if asym < MIN_ASYM:
                continue

            # persistence + age: same wall band must have lived ≥ MIN_AGE_SEC
            side_key = "ask" if side == "long" else "bid"
            band = [
                h
                for h in st.hist
                if h[1] == side_key and abs(h[2] - wpx) / max(wpx, 1e-12) < 0.0012
            ]
            if len(band) < 3:
                continue
            age = now - band[0][0]
            if age < MIN_AGE_SEC:
                continue
            recent = [h[3] for h in band if now - h[0] <= 30]
            if not recent or amt < MIN_PERSIST * max(recent):
                continue
            # reject collapsing walls (shrinking fast)
            if len(recent) >= 3 and recent[-1] < recent[0] * 0.70:
                continue

            block = self._path_block(side, mid, wpx, bids, asks, local)
            if block > MAX_PATH_BLOCK:
                continue

            if REQUIRE_DRIFT and len(st.mid_hist) >= 4:
                m0 = st.mid_hist[0][1]
                drift_pct = (mid - m0) / m0 * 100
                # long toward ask magnet → need slight upward drift; short → down
                if side == "long" and drift_pct < DRIFT_MIN_PCT:
                    continue
                if side == "short" and drift_pct > -DRIFT_MIN_PCT:
                    continue

            # score: big USD wall + asymmetry + age − path block
            score = (wall_usd / 1e5) + asym * 2 + min(age, 60) / 30 - block * 3
            scored.append((score, side, mid, wall))

        if not scored:
            return None

        scored.sort(reverse=True)
        _, side, entry, wall = scored[0]
        strength, amt, wpx, dist, wall_usd = wall

        if side == "long":
            stop = entry * (1 - SL_PCT / 100)
            take = min(entry * (1 + dist * MAGNET_TP_FRAC / 100), wpx * 0.9995)
        else:
            stop = entry * (1 + SL_PCT / 100)
            take = max(entry * (1 - dist * MAGNET_TP_FRAC / 100), wpx * 1.0005)
        risk = abs(entry - stop)
        reward = abs(take - entry)
        if risk <= 0 or reward <= 0 or reward < risk * MIN_RR:
            return None
        return (side, entry, take, stop, wpx)

    def _open(self, st: SymState, sig: Tuple[str, float, float, float, float]) -> None:
        side, entry, take, stop, wpx = sig
        pid = f"{st.symbol}-{int(time.time() * 1000)}"
        st.open_pos = PaperPos(
            id=pid,
            symbol=st.symbol,
            side=side,
            entry=entry,
            stop=stop,
            take=take,
            notional=self.notional,
            openedAt=utc_now(),
            magnetPx=wpx,
            wallStrength=0.0,
            initialStop=stop,
            beArmed=False,
        )
        print(
            f"[OPEN paper S3] {st.symbol} {side} @ {entry:.6g} "
            f"TP {take:.6g} SL {stop:.6g} magnet={wpx:.6g} BE@{BREAKEVEN_AT_R}R",
            flush=True,
        )

    def _close(self, st: SymState, px: float, outcome: str) -> None:
        pos = st.open_pos
        if not pos:
            return
        qty = pos.notional / pos.entry
        init_sl = pos.initialStop or pos.stop
        if pos.side == "long":
            pnl = (px - pos.entry) * qty
            risk = (pos.entry - init_sl) * qty
        else:
            pnl = (pos.entry - px) * qty
            risk = (init_sl - pos.entry) * qty
        pnl_r = pnl / risk if risk > 1e-12 else 0.0
        result = "win" if pnl > 0 else ("loss" if pnl < 0 else "flat")
        fill = PaperFill(
            id=pos.id,
            symbol=pos.symbol,
            side=pos.side,
            entry=pos.entry,
            exit_price=px,
            stop=init_sl,
            take=pos.take,
            notional=pos.notional,
            openedAt=pos.openedAt,
            closedAt=utc_now(),
            outcome=outcome,
            pnl_usd=round(pnl, 6),
            pnl_r=round(pnl_r, 4),
            result=result,
        )
        st.equity += pnl
        st.cool_until = time.time() + COOLDOWN_SEC
        st.open_pos = None
        self._append_fill(fill)
        print(
            f"[CLOSE paper] {fill.symbol} {fill.side} {outcome} PnL {fill.pnl_usd:+.4f} ({result})",
            flush=True,
        )

    def _manage(self, st: SymState, mid: float) -> None:
        pos = st.open_pos
        if not pos or mid <= 0:
            return
        init_sl = pos.initialStop or pos.stop
        risk_px = abs(pos.entry - init_sl)
        # Arm breakeven after favorable move of BREAKEVEN_AT_R * risk
        if (
            BREAKEVEN_AT_R > 0
            and not pos.beArmed
            and risk_px > 0
        ):
            if pos.side == "long" and mid >= pos.entry + risk_px * BREAKEVEN_AT_R:
                pos.stop = pos.entry
                pos.beArmed = True
                print(f"[BE] {pos.symbol} long SL→entry @{mid:.6g}", flush=True)
            elif pos.side == "short" and mid <= pos.entry - risk_px * BREAKEVEN_AT_R:
                pos.stop = pos.entry
                pos.beArmed = True
                print(f"[BE] {pos.symbol} short SL→entry @{mid:.6g}", flush=True)
        if pos.side == "long":
            if mid <= pos.stop:
                self._close(st, pos.stop, "BE" if pos.beArmed and pos.stop == pos.entry else "SL")
            elif mid >= pos.take:
                self._close(st, pos.take, "TP")
        else:
            if mid >= pos.stop:
                self._close(st, pos.stop, "BE" if pos.beArmed and pos.stop == pos.entry else "SL")
            elif mid <= pos.take:
                self._close(st, pos.take, "TP")

    def _on_depth(self, symbol: str, data: dict) -> None:
        """Handle one WS partial book depth20 event (no REST)."""
        st = self.states.get(symbol)
        if not st:
            return
        raw_bids = data.get("bids") or data.get("b") or []
        raw_asks = data.get("asks") or data.get("a") or []
        try:
            bids = [(float(p), float(a)) for p, a in raw_bids]
            asks = [(float(p), float(a)) for p, a in raw_asks]
        except (TypeError, ValueError):
            self.depth_fail += 1
            return
        if not bids or not asks:
            return
        now = time.time()
        self.last_msg_at = now
        self.depth_ok += 1
        st.bids = bids
        st.asks = asks
        st.last_depth_at = now
        mid = (bids[0][0] + asks[0][0]) / 2.0
        st.mid = mid
        self._manage(st, mid)
        if st.open_pos:
            return
        if now < st.cool_until:
            return
        if now - st.last_signal_at < SIGNAL_COOLDOWN_SEC:
            return
        st.last_signal_at = now
        sig = self._magnet_signal(st, bids, asks)
        if sig:
            self._open(st, sig)

    async def _ws_chunk(self, session: aiohttp.ClientSession, chunk: List[str]) -> None:
        """One combined-stream WS for a chunk of symbols — reconnect with backoff."""
        streams = "/".join(f"{s.lower()}@depth20@100ms" for s in chunk)
        url = f"{WS_BASE}?streams={streams}"
        backoff = 1.0
        while not self.stop_event.is_set():
            try:
                print(f"[ws] connect {len(chunk)} streams…", flush=True)
                async with session.ws_connect(url, heartbeat=20, autoping=True) as ws:
                    backoff = 1.0
                    async for msg in ws:
                        if self.stop_event.is_set():
                            break
                        if msg.type == aiohttp.WSMsgType.TEXT:
                            try:
                                payload = json.loads(msg.data)
                            except json.JSONDecodeError:
                                continue
                            stream = str(payload.get("stream") or "")
                            data = payload.get("data") or {}
                            # stream like btcusdt@depth20@100ms
                            sym = stream.split("@", 1)[0].upper() if stream else ""
                            if not sym:
                                continue
                            self._on_depth(sym, data)
                        elif msg.type in (
                            aiohttp.WSMsgType.CLOSED,
                            aiohttp.WSMsgType.ERROR,
                        ):
                            break
            except asyncio.CancelledError:
                raise
            except Exception as exc:
                self.ws_reconnects += 1
                self.depth_fail += 1
                print(f"[ws] disconnect ({exc}) · retry in {backoff:.0f}s", flush=True)
            if self.stop_event.is_set():
                break
            await asyncio.sleep(backoff)
            backoff = min(30.0, backoff * 1.7)
            self.ws_reconnects += 1

    async def _status_loop(self) -> None:
        while not self.stop_event.is_set():
            self.cycles += 1
            self._write_state()
            if self.cycles % 3 == 0:
                s = json.loads((OUT / "state.json").read_text())["summary"]
                lag = time.time() - self.last_msg_at if self.last_msg_at else -1
                print(
                    f"[live] tick={self.cycles} open={s['openCount']} "
                    f"trades={s['trades']} WR={s['winRate']:.1f}% "
                    f"PnL={s['pnlUsd']:+.2f} depth_ok={self.depth_ok} "
                    f"fail={self.depth_fail} ws_reconn={self.ws_reconnects} "
                    f"lag={lag:.1f}s",
                    flush=True,
                )
            await asyncio.sleep(max(2.0, self.poll_sec))

    def _write_state(self) -> None:
        today_fills = [f for f in self.fills if f.closedAt.startswith(day_utc())]
        wins = [f for f in today_fills if f.result == "win"]
        losses = [f for f in today_fills if f.result == "loss"]
        open_positions = [
            asdict(st.open_pos) for st in self.states.values() if st.open_pos
        ]
        pnl = sum(f.pnl_usd for f in today_fills)
        state = {
            "mode": "live_paper",
            "liveOrders": False,
            "strategy": "magnet_S3",
            "running": not self.stop_event.is_set(),
            "startedAt": self.started_at,
            "updatedAt": utc_now(),
            "day": day_utc(),
            "symbolsTracked": len(self.symbols),
            "cycles": self.cycles,
            "depthOk": self.depth_ok,
            "depthFail": self.depth_fail,
            "wsReconnects": self.ws_reconnects,
            "transport": "websocket_depth20",
            "pollSec": self.poll_sec,
            "params": {
                "mode": "s3_strict_walls_be",
                "wallRatio": WALL_RATIO,
                "nearPct": NEAR_PCT,
                "minDist": MIN_DIST,
                "maxOpp": MAX_OPP,
                "minAsym": MIN_ASYM,
                "minWallUsd": MIN_WALL_USD,
                "minWallUsdWhale": MIN_WALL_USD_WHALE,
                "minWallShare": MIN_WALL_SHARE,
                "minAgeSec": MIN_AGE_SEC,
                "maxPathBlock": MAX_PATH_BLOCK,
                "requireDrift": REQUIRE_DRIFT,
                "driftMinPct": DRIFT_MIN_PCT,
                "breakevenAtR": BREAKEVEN_AT_R,
                "magnetTpFrac": MAGNET_TP_FRAC,
                "minRr": MIN_RR,
                "slPct": SL_PCT,
                "notional": self.notional,
                "cooldownSec": COOLDOWN_SEC,
                "maxOpenTotal": MAX_OPEN_TOTAL,
            },
            "summary": {
                "trades": len(today_fills),
                "wins": len(wins),
                "losses": len(losses),
                "winRate": (len(wins) / len(today_fills) * 100) if today_fills else 0.0,
                "pnlUsd": round(pnl, 4),
                "openCount": len(open_positions),
            },
            "openPositions": open_positions,
            "winners": [asdict(f) for f in wins[-80:]],
            "losers": [asdict(f) for f in losses[-80:]],
            "recentFills": [asdict(f) for f in today_fills[-60:]],
            "symbols": [
                {
                    "symbol": s,
                    "mid": self.states[s].mid,
                    "equity": round(self.states[s].equity, 4),
                    "open": self.states[s].open_pos is not None,
                    "lastDepthAt": self.states[s].last_depth_at,
                }
                for s in self.symbols
                if self.states[s].mid > 0 or self.states[s].open_pos
            ][:200],
        }
        (OUT / "state.json").write_text(json.dumps(state, indent=2))
        # also mirror into magnet_s2 index-style for MagentPaper fallback
        index = {
            "mode": "live_paper",
            "liveOrders": False,
            "strategy": "magnet_S2",
            "universe": "binance_usdtm_perpetual_live",
            "universeNote": "LIVE paper Magnet — no real orders, no historical Tardis",
            "universeCount": len(self.symbols),
            "updatedAt": utc_now(),
            "live": state,
            "totals": {
                "symbols": len(self.symbols),
                "trades": len(today_fills),
                "wins": len(wins),
                "losses": len(losses),
                "winRate": (len(wins) / len(today_fills) * 100) if today_fills else 0.0,
                "pnlUsd": round(pnl, 4),
                "endEquityPool": CAPITAL * len(self.symbols) + pnl,
                "openCount": len(open_positions),
            },
            "runs": [
                {
                    "symbol": "LIVE",
                    "date": day_utc(),
                    "trades": len(today_fills),
                    "wins": len(wins),
                    "losses": len(losses),
                    "winRate": (len(wins) / len(today_fills) * 100) if today_fills else 0.0,
                    "profitFactor": _pf(today_fills),
                    "pnlUsd": round(pnl, 4),
                    "endEquity": CAPITAL + pnl,
                    "file": "live",
                }
            ],
        }
        live_idx = REPO / "artifacts" / "paper" / "magnet_s2" / "live_index.json"
        live_idx.parent.mkdir(parents=True, exist_ok=True)
        live_idx.write_text(json.dumps(index, indent=2))

    async def run(self) -> None:
        chunks = [
            self.symbols[i : i + WS_CHUNK] for i in range(0, len(self.symbols), WS_CHUNK)
        ]
        print(
            f"=== Magnet S3 LIVE PAPER · {len(self.symbols)} symbols · "
            f"WS depth20 ({len(chunks)} conn × ≤{WS_CHUNK}) · "
            f"NOTIONAL ${self.notional} · NO REAL ORDERS · NO REST spam ===",
            flush=True,
        )
        timeout = aiohttp.ClientTimeout(total=None, sock_connect=30)
        async with aiohttp.ClientSession(timeout=timeout) as session:
            tasks = [
                asyncio.create_task(self._ws_chunk(session, ch), name=f"ws-{i}")
                for i, ch in enumerate(chunks)
            ]
            tasks.append(asyncio.create_task(self._status_loop(), name="status"))
            # Wait until stop; cancel children
            await self.stop_event.wait()
            for t in tasks:
                t.cancel()
            await asyncio.gather(*tasks, return_exceptions=True)


def _pf(fills: List[PaperFill]) -> float:
    gp = sum(f.pnl_usd for f in fills if f.pnl_usd > 0)
    gl = abs(sum(f.pnl_usd for f in fills if f.pnl_usd < 0))
    if gl < 1e-9:
        return 999.0 if gp > 0 else 0.0
    return round(gp / gl, 4)


def _load_cached_universe() -> List[str]:
    for path in (
        OUT / "universe.json",
        REPO / "artifacts" / "paper" / "magnet_s2" / "futures_universe.json",
    ):
        if not path.exists():
            continue
        try:
            data = json.loads(path.read_text())
            syms = [str(s).upper() for s in (data.get("symbols") or []) if str(s).isascii()]
            if syms:
                print(f"[universe] cached {len(syms)} from {path}", flush=True)
                return syms
        except Exception:
            continue
    return []


async def fetch_symbols(
    session: aiohttp.ClientSession,
    top: int,
    explicit: List[str],
    *,
    skip_rest: bool = True,
) -> List[str]:
    if explicit:
        return [s.upper() for s in explicit]

    # Prefer cache first — avoids Binance 418 ban from REST spam
    all_syms: List[str] = _load_cached_universe()
    if skip_rest and all_syms:
        print(f"[universe] skip REST (ban-safe) · cached {len(all_syms)}", flush=True)
        return all_syms if top <= 0 else all_syms[:top]

    if not all_syms:
        try:
            async with session.get(FAPI_EXCHANGE, timeout=aiohttp.ClientTimeout(total=20)) as resp:
                if resp.status in (418, 429):
                    print(f"[universe] REST {resp.status} (rate-limit) → need cache", flush=True)
                else:
                    resp.raise_for_status()
                    ex = await resp.json()
                    for s in ex.get("symbols") or []:
                        if s.get("contractType") != "PERPETUAL":
                            continue
                        if s.get("quoteAsset") != "USDT" or s.get("status") != "TRADING":
                            continue
                        sym = str(s.get("symbol") or "")
                        if sym.isascii() and sym.endswith("USDT"):
                            all_syms.append(sym)
                    all_syms = sorted(set(all_syms))
        except Exception as exc:
            print(f"[universe] exchangeInfo failed: {exc}", flush=True)

    if not all_syms:
        raise RuntimeError("No symbol universe (REST banned and no cache).")

    if top <= 0:
        return all_syms

    if skip_rest:
        return all_syms[:top]

    try:
        async with session.get(FAPI_TICKER, timeout=aiohttp.ClientTimeout(total=20)) as resp:
            if resp.status in (418, 429):
                print(f"[universe] ticker {resp.status} → unranked top-{top}", flush=True)
                return all_syms[:top]
            resp.raise_for_status()
            tickers = await resp.json()
        vol = {
            t["symbol"]: float(t.get("quoteVolume") or 0)
            for t in tickers
            if t.get("symbol") in set(all_syms)
        }
        ranked = sorted(all_syms, key=lambda s: vol.get(s, 0.0), reverse=True)
        return ranked[:top]
    except Exception as exc:
        print(f"[universe] ticker failed: {exc} → unranked top-{top}", flush=True)
        return all_syms[:top]


async def amain(args: argparse.Namespace) -> int:
    bot_holder: Dict[str, LivePaperBot] = {}

    def handle_sig(*_a: Any) -> None:
        print("\n[stop] shutting down live paper…", flush=True)
        if bot_holder.get("bot"):
            bot_holder["bot"].stop_event.set()

    signal.signal(signal.SIGINT, handle_sig)
    signal.signal(signal.SIGTERM, handle_sig)

    explicit = [s.strip().upper() for s in (args.symbols or "").split(",") if s.strip()]
    async with aiohttp.ClientSession() as session:
        symbols = await fetch_symbols(
            session, args.top, explicit, skip_rest=not args.rest_universe
        )

    uni = {
        "quote": "USDT",
        "contractType": "PERPETUAL",
        "count": len(symbols),
        "symbols": symbols,
        "mode": "live_paper",
        "note": "Live paper universe — not historical, not the 75 bakeoff list",
        "updatedAt": utc_now(),
    }
    OUT.mkdir(parents=True, exist_ok=True)
    (OUT / "universe.json").write_text(json.dumps(uni, indent=2))
    (REPO / "artifacts" / "paper" / "magnet_s2" / "futures_universe.json").write_text(
        json.dumps(uni, indent=2)
    )

    bot = LivePaperBot(
        symbols,
        poll_sec=args.poll,
        concurrency=args.concurrency,
        notional=args.notional,
    )
    bot_holder["bot"] = bot
    await bot.run()
    bot._write_state()
    print("[done] live paper stopped · state saved", flush=True)
    return 0


def main() -> int:
    ap = argparse.ArgumentParser(description="Live Magnet S3 PAPER bot (no real orders)")
    ap.add_argument("--top", type=int, default=0, help="Top N (0 = ALL cached USDT-M perps)")
    ap.add_argument("--symbols", default="", help="Comma list override")
    ap.add_argument("--poll", type=float, default=5.0, help="Status write interval seconds")
    ap.add_argument("--concurrency", type=int, default=8, help="Unused (WS mode); kept for CLI compat")
    ap.add_argument("--notional", type=float, default=NOTIONAL)
    ap.add_argument(
        "--rest-universe",
        action="store_true",
        help="Allow REST exchangeInfo/ticker (may 418). Default: cache-only, ban-safe",
    )
    args = ap.parse_args()
    try:
        return asyncio.run(amain(args))
    except Exception:
        import traceback

        print("[FATAL] magnet live crashed:", flush=True)
        traceback.print_exc()
        try:
            (OUT / "bot.crash.log").write_text(traceback.format_exc())
        except Exception:
            pass
        return 1


if __name__ == "__main__":
    raise SystemExit(main())

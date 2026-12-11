#!/usr/bin/env python3
"""
Strategy 1 live PAPER bot — Double Top/Bottom on H4 + H1.

Writes the same Magnet Paper state paths so the dashboard tab stays live:
  artifacts/paper/magnet_live/state.json
  artifacts/paper/magnet_s2/live_index.json

No real orders. Mark-price WS for exits; REST klines (rate-limited) for entries.

Usage:
  PYTHONUNBUFFERED=1 python3 scripts/dtb_live_paper.py
  bash scripts/start_magnet_live.sh
"""

from __future__ import annotations

import argparse
import asyncio
import json
import signal
import sys
import time
import traceback
from dataclasses import asdict, dataclass, field
from datetime import datetime, timezone
from pathlib import Path
from typing import Dict, List, Optional, Set, Tuple

import aiohttp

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
from dtb_agpro_quality_bt import agpro_quality_score  # noqa: E402
from dtb_coin_quality import evaluate_coin_at_entry  # noqa: E402
from dtb_manage_bakeoff import wilder_atr  # noqa: E402

OUT = REPO / "artifacts" / "paper" / "magnet_live"
CFG_PATH = REPO / "artifacts" / "strategies" / "01_double_top_bottom" / "config.json"
FAPI = "https://fapi.binance.com"
WS_BASE = "wss://fstream.binance.com/stream?streams="

MODE = "D3A-10-09"
ARM_R = 1.0
ATR_MULT = 0.9
ATR_PERIOD = 14
TOL = 0.018
SL_BUFFER = 0.003
TP_MULT = 2.5
RR_FALLBACK = 2.5
VOL_MIN = 1.3
AGPRO_MIN = 60.0
CAPITAL = 3000.0
RISK_FRAC = 0.20
FIXED_NOTIONAL = 300.0
SIZING_MODE = "fixed_notional"  # primary; compound is reference-only
MAX_OPEN = 15
MAX_GROSS_EXPOSURE_FRAC = 3.0
RT_BPS = 14.0
PAUSE_AFTER_LOSSES = 4
PAUSE_HOURS = 24
DD_PAUSE_PCT = 20.0
DD_RESUME_PCT = 10.0
COOLDOWN_SEC = 3600
WS_CHUNK = 40
N_TRANCHES = 1
SCALE_FRACS = (0.0,)
SCALE_IN_ENABLED = False

# H1 scaled pattern geometry
H1_DET = dict(tol=TOL, min_sep=12, max_sep=192, max_after_i2=96, swing_lookback=12)
H1_RETEST = 40
# H4 defaults
H4_DET = dict(tol=TOL, min_sep=3, max_sep=48, max_after_i2=24, swing_lookback=12)
H4_RETEST = 10


def utc_now() -> str:
    return datetime.now(timezone.utc).isoformat().replace("+00:00", "Z")


def day_utc() -> str:
    return datetime.now(timezone.utc).strftime("%Y-%m-%d")


def load_cfg() -> dict:
    if CFG_PATH.exists():
        return json.loads(CFG_PATH.read_text())
    return {}


def apply_cfg(cfg: dict) -> None:
    global CAPITAL, RISK_FRAC, FIXED_NOTIONAL, SIZING_MODE, VOL_MIN, AGPRO_MIN
    global TOL, SL_BUFFER, TP_MULT, RR_FALLBACK, MAX_OPEN, MAX_GROSS_EXPOSURE_FRAC, RT_BPS
    global PAUSE_AFTER_LOSSES, PAUSE_HOURS, DD_PAUSE_PCT, DD_RESUME_PCT, ARM_R, ATR_MULT
    if not cfg:
        return
    CAPITAL = float(cfg.get("capital", CAPITAL))
    RISK_FRAC = float(cfg.get("riskFrac", RISK_FRAC))
    FIXED_NOTIONAL = float(cfg.get("fixedNotional", FIXED_NOTIONAL))
    SIZING_MODE = str(cfg.get("sizing") or SIZING_MODE)
    paper = cfg.get("paper") or {}
    if paper.get("fixedNotional") is not None:
        FIXED_NOTIONAL = float(paper["fixedNotional"])
    if paper.get("sizing"):
        SIZING_MODE = str(paper["sizing"])
    ent = cfg.get("entry") or {}
    filt = ent.get("filters") or {}
    VOL_MIN = float(filt.get("volBreakMin", VOL_MIN))
    AGPRO_MIN = float(filt.get("agproMin", AGPRO_MIN))
    TOL = float(ent.get("tol", TOL))
    SL_BUFFER = float(ent.get("slBuffer", SL_BUFFER))
    TP_MULT = float(ent.get("tpMultPattern", TP_MULT))
    RR_FALLBACK = float(ent.get("rrFallback", RR_FALLBACK))
    rm = cfg.get("riskManagement") or {}
    MAX_OPEN = int(rm.get("maxConcurrentOpens", MAX_OPEN))
    MAX_GROSS_EXPOSURE_FRAC = float(rm.get("maxGrossExposureFrac", MAX_GROSS_EXPOSURE_FRAC))
    pause = rm.get("pause") or {}
    PAUSE_AFTER_LOSSES = int(pause.get("afterConsecutiveLosses", PAUSE_AFTER_LOSSES))
    PAUSE_HOURS = int(pause.get("pauseHoursAfterLossStreak", PAUSE_HOURS))
    DD_PAUSE_PCT = float(pause.get("maxDrawdownPausePct", DD_PAUSE_PCT))
    DD_RESUME_PCT = float(pause.get("resumeWhenDrawdownPctBelow", DD_RESUME_PCT))
    costs = cfg.get("costs") or {}
    RT_BPS = float(costs.get("roundTripBps", RT_BPS))
    ex = cfg.get("exit") or {}
    ARM_R = float(ex.get("trailArmR", ARM_R))
    ATR_MULT = float(ex.get("trailAtrMult", ATR_MULT))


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
    tf: str = "4h"
    pattern: str = ""
    agpro: float = 0.0
    vol_ratio: float = 0.0
    initialStop: float = 0.0
    risk: float = 0.0
    atrTrail: float = 0.0
    armed: bool = False
    peak: float = 0.0
    magnetPx: float = 0.0  # dashboard compat
    wallStrength: float = 0.0
    tranche: int = 0
    setup_id: str = ""


@dataclass
class PendingScale:
    setup_id: str
    symbol: str
    side: str
    tf: str
    pattern: str
    stop: float
    take: float
    risk: float
    atrTrail: float
    agpro: float
    vol_ratio: float
    notional: float
    levels: List[Tuple[int, float]]  # (tranche, price) for unfilled 1..3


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
    result: str
    tf: str = ""
    pattern: str = ""


@dataclass
class SymState:
    symbol: str
    mid: float = 0.0
    cool_until: float = 0.0
    last_depth_at: float = 0.0
    open_pos: Optional[PaperPos] = None  # primary / latest for dashboard compat
    open_positions: List[PaperPos] = field(default_factory=list)
    pending: Optional[PendingScale] = None
    equity: float = 0.0


class DtbLivePaper:
    def __init__(self, symbols: List[str], *, poll_sec: float = 5.0):
        self.symbols = [s.upper() for s in symbols]
        self.poll_sec = poll_sec
        self.states: Dict[str, SymState] = {s: SymState(symbol=s) for s in self.symbols}
        self.fills: List[PaperFill] = []
        self.equity = CAPITAL
        self.peak_equity = CAPITAL
        self.max_dd = 0.0
        self.consec_losses = 0
        self.pause_until = 0.0
        self.dd_paused = False
        self.stop_event = asyncio.Event()
        self.started_at = utc_now()
        self.cycles = 0
        self.scan_i = 0
        self.ws_reconnects = 0
        self.depth_ok = 0  # mark ticks
        self.depth_fail = 0
        self.last_msg_at = 0.0
        self.seen_keys: Set[Tuple] = set()
        self.bars5_cache: Dict[str, List[dict]] = {}
        self.rest_sem = asyncio.Semaphore(3)
        self._scan_lock = asyncio.Lock()
        OUT.mkdir(parents=True, exist_ok=True)
        self._load_fills()

    def _load_fills(self) -> None:
        path = OUT / "fills.jsonl"
        if not path.exists():
            return
        today = day_utc()
        for line in path.read_text().splitlines():
            if not line.strip():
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
                    pnl_r=float(row.get("pnl_r") or 0),
                    result=row["result"],
                    tf=str(row.get("tf") or ""),
                    pattern=str(row.get("pattern") or ""),
                )
            )
            self.equity += float(row["pnl_usd"])
        self.peak_equity = max(self.peak_equity, self.equity)

    def _append_fill(self, fill: PaperFill) -> None:
        self.fills.append(fill)
        with (OUT / "fills.jsonl").open("a") as fh:
            fh.write(json.dumps(asdict(fill), default=float) + "\n")

    def open_count(self) -> int:
        return sum(len(st.open_positions) for st in self.states.values())

    def gross_open_notional(self) -> float:
        return sum(
            float(p.notional)
            for st in self.states.values()
            for p in st.open_positions
        )

    def dd_pct(self) -> float:
        if self.peak_equity <= 0:
            return 0.0
        return (self.peak_equity - self.equity) / self.peak_equity * 100.0

    def _risk_blocks_entry(self, notional: float) -> Optional[str]:
        now = time.time()
        if now < self.pause_until:
            return "paused_loss_streak"
        if self.dd_pct() >= DD_PAUSE_PCT:
            self.dd_paused = True
        if self.dd_paused:
            if self.dd_pct() < DD_RESUME_PCT:
                self.dd_paused = False
            else:
                return "paused_drawdown"
        if self.open_count() >= MAX_OPEN:
            return "max_concurrent"
        if self.gross_open_notional() + notional > self.equity * MAX_GROSS_EXPOSURE_FRAC + 1e-9:
            return "max_exposure"
        return None

    def _ticket_notional(self) -> float:
        if SIZING_MODE == "compound_20pct_equity_at_entry":
            return max(10.0, self.equity * RISK_FRAC)
        return max(10.0, float(FIXED_NOTIONAL))

    def _bars5(self, sym: str) -> List[dict]:
        if sym not in self.bars5_cache:
            self.bars5_cache[sym] = load_5m(sym) or []
        return self.bars5_cache[sym]

    async def _fetch_klines(
        self, session: aiohttp.ClientSession, symbol: str, interval: str, limit: int = 6
    ) -> List[dict]:
        url = f"{FAPI}/fapi/v1/klines"
        params = {"symbol": symbol, "interval": interval, "limit": limit}
        async with self.rest_sem:
            try:
                async with session.get(url, params=params, timeout=aiohttp.ClientTimeout(total=12)) as resp:
                    if resp.status in (418, 429):
                        self.depth_fail += 1
                        await asyncio.sleep(2.0)
                        return []
                    if resp.status != 200:
                        self.depth_fail += 1
                        return []
                    raw = await resp.json()
            except Exception:
                self.depth_fail += 1
                return []
        out = []
        for k in raw:
            out.append(
                {
                    "t": int(k[0]),
                    "o": float(k[1]),
                    "h": float(k[2]),
                    "l": float(k[3]),
                    "c": float(k[4]),
                    "v": float(k[5]),
                }
            )
        return out

    async def _refresh_5m_tail(self, session: aiohttp.ClientSession, sym: str) -> None:
        fresh = await self._fetch_klines(session, sym, "5m", limit=30)
        if not fresh:
            return
        cur = self._bars5(sym)
        by_t = {int(b["t"]): b for b in cur}
        for b in fresh:
            by_t[int(b["t"])] = b
        merged = [by_t[t] for t in sorted(by_t)]
        # keep ~90d of 5m max in memory
        if len(merged) > 30_000:
            merged = merged[-30_000:]
        self.bars5_cache[sym] = merged

    def _build_levels(
        self, bars: List[dict], sig: dict, entry_i: int, entry: float, entry_mode: str
    ) -> Optional[Tuple[float, float, float]]:
        neck = float(sig["neck"])
        height = float(sig["height"])
        if sig["side"] == "long":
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
        if risk <= 0:
            return None
        if risk / entry > 0.08:
            if sig["side"] == "long":
                stop = entry * (1 - 0.035)
                take = max(take, entry + RR_FALLBACK * (entry - stop))
            else:
                stop = entry * (1 + 0.035)
                take = min(take, entry - RR_FALLBACK * (stop - entry))
            risk = abs(entry - stop)
        return entry, stop, take

    def _scan_tf(
        self, sym: str, bars: List[dict], bars_5m: List[dict], bars_1d: List[dict], tf: str
    ) -> Optional[dict]:
        if len(bars) < 80:
            return None
        det = H1_DET if tf == "1h" else H4_DET
        retest_bars = H1_RETEST if tf == "1h" else H4_RETEST
        highs, lows = find_swings(bars)
        atr = wilder_atr(bars, ATR_PERIOD)
        # only recent closed bars (exclude forming last bar)
        end = len(bars) - 1
        start = max(20, end - 6)
        now_ms = int(time.time() * 1000)
        for i in range(start, end):
            sig = detect_double_bottom(bars, i, lows, **det) or detect_double_top(
                bars, i, highs, **det
            )
            if not sig:
                continue
            key = (sym, tf, sig["pattern"], sig["i1"], sig["i2"])
            if key in self.seen_keys:
                continue
            resolved = resolve_quality_entry(
                bars, sig, retest_bars=retest_bars, retest_only=True
            )
            if not resolved:
                continue
            entry_i, entry, entry_mode = resolved
            # live: entry must be recent (last 2 closed bars)
            if entry_i < end - 2:
                self.seen_keys.add(key)
                continue
            entry_t = int(bars[entry_i]["t"])
            # bar must be closed
            bar_ms = 3600_000 if tf == "1h" else 4 * 3600_000
            if entry_t + bar_ms > now_ms:
                continue

            vol = float(bars[entry_i].get("v") or 0)
            vol_avg = sum(float(bars[k].get("v") or 0) for k in range(max(0, entry_i - 20), entry_i)) / max(
                1, min(20, entry_i)
            )
            vol_ratio = vol / vol_avg if vol_avg > 0 else 1.0
            if vol_ratio < VOL_MIN:
                self.seen_keys.add(key)
                continue
            score, _ = agpro_quality_score(bars, atr, sig)
            if score < AGPRO_MIN:
                self.seen_keys.add(key)
                continue
            trend = daily_trend_at(bars_1d, entry_t, sma_period=20)
            if sig["side"] == "long" and trend != "up":
                self.seen_keys.add(key)
                continue
            if sig["side"] == "short" and trend != "down":
                self.seen_keys.add(key)
                continue
            gate = evaluate_coin_at_entry(
                sym,
                bars_5m,
                entry_t,
                min_quote_vol_24h=5_000_000,
                min_age_days=30,
                require_quality_coin=True,
            )
            if not gate.ok:
                self.seen_keys.add(key)
                continue
            levels = self._build_levels(bars, sig, entry_i, entry, entry_mode)
            if not levels:
                self.seen_keys.add(key)
                continue
            entry, stop, take = levels
            risk = abs(entry - stop)
            atr_j = atr[entry_i] if entry_i < len(atr) and atr[entry_i] > 0 else risk
            self.seen_keys.add(key)
            return {
                "symbol": sym,
                "tf": tf,
                "side": sig["side"],
                "pattern": sig["pattern"],
                "entry": entry,
                "stop": stop,
                "take": take,
                "risk": risk,
                "atrTrail": atr_j * ATR_MULT,
                "agpro": score,
                "vol_ratio": vol_ratio,
                "key": key,
            }
        return None

    def _open_tranche(self, st: SymState, *, sig: dict, tranche: int, entry: float, notional: float, setup_id: str) -> None:
        pos = PaperPos(
            id=f"{sig['symbol']}-T{tranche}-{int(time.time()*1000)}",
            symbol=sig["symbol"],
            side=sig["side"],
            entry=entry,
            stop=sig["stop"],
            take=sig["take"],
            notional=notional,
            openedAt=utc_now(),
            tf=sig["tf"],
            pattern=sig.get("pattern", ""),
            agpro=float(sig.get("agpro") or 0),
            vol_ratio=float(sig.get("vol_ratio") or 0),
            initialStop=sig["stop"],
            risk=abs(entry - sig["stop"]),
            atrTrail=float(sig.get("atrTrail") or 0),
            armed=False,
            peak=entry,
            magnetPx=entry,
            tranche=tranche,
            setup_id=setup_id,
        )
        st.open_positions.append(pos)
        st.open_pos = pos
        print(
            f"[OPEN paper {sig['tf']} T{tranche}] {sig['symbol']} {sig['side']} @ {entry:.6g} "
            f"TP {sig['take']:.6g} SL {sig['stop']:.6g} notional=${notional:.0f}",
            flush=True,
        )

    def _try_open(self, sig: dict) -> None:
        sym = sig["symbol"]
        st = self.states[sym]
        if st.open_positions or st.pending or time.time() < st.cool_until:
            return
        entry0 = float(sig["entry"])
        # Primary: fixed notional. Compound sizing is reference-only in config.
        notional = self._ticket_notional()
        block = self._risk_blocks_entry(notional)
        if block:
            return
        setup_id = f"{sym}|{sig['tf']}|{int(time.time())}"
        self._open_tranche(
            st, sig=sig, tranche=0, entry=entry0, notional=notional, setup_id=setup_id
        )
        st.pending = None

    def _manage_one(self, st: SymState, pos: PaperPos, px: float) -> None:
        side = pos.side
        risk = pos.risk or abs(pos.entry - pos.initialStop) or abs(pos.entry - pos.stop)
        if risk <= 0:
            return
        dist = max(pos.atrTrail, ATR_MULT * risk * 0.5)
        # ambiguous tick/bar: stop first (never prefer TP when both could be hit)
        if side == "long":
            pos.peak = max(pos.peak, px)
            if px <= pos.stop:
                tag = "BE" if pos.armed and abs(pos.stop - pos.entry) < 1e-12 else (
                    "TRAIL" if pos.armed else "SL"
                )
                self._close(st, pos, pos.stop, tag)
                return
            if px >= pos.take:
                self._close(st, pos, pos.take, "TP")
                return
            lvl_arm = pos.entry + ARM_R * risk
            if not pos.armed and px >= lvl_arm:
                pos.armed = True
                pos.stop = max(pos.entry, pos.peak - dist)
            elif pos.armed:
                pos.stop = max(pos.stop, pos.entry, pos.peak - dist)
        else:
            pos.peak = min(pos.peak, px) if pos.peak else px
            if px >= pos.stop:
                tag = "BE" if pos.armed and abs(pos.stop - pos.entry) < 1e-12 else (
                    "TRAIL" if pos.armed else "SL"
                )
                self._close(st, pos, pos.stop, tag)
                return
            if px <= pos.take:
                self._close(st, pos, pos.take, "TP")
                return
            lvl_arm = pos.entry - ARM_R * risk
            if not pos.armed and px <= lvl_arm:
                pos.armed = True
                pos.stop = min(pos.entry, pos.peak + dist)
            elif pos.armed:
                pos.stop = min(pos.stop, pos.entry, pos.peak + dist)

    def _manage_tick(self, sym: str, px: float) -> None:
        st = self.states[sym]
        st.mid = px
        st.last_depth_at = time.time()
        self.last_msg_at = st.last_depth_at
        self.depth_ok += 1

        # fill pending scale-in levels
        pend = st.pending
        if pend:
            # cancel remaining if stop/take hit before fill
            cancel = (pend.side == "long" and (px <= pend.stop or px >= pend.take)) or (
                pend.side == "short" and (px >= pend.stop or px <= pend.take)
            )
            if cancel:
                st.pending = None
            else:
                still: List[Tuple[int, float]] = []
                for tranche, lvl in pend.levels:
                    hit = px <= lvl if pend.side == "long" else px >= lvl
                    if hit and self.open_count() < MAX_OPEN:
                        sig = {
                            "symbol": pend.symbol,
                            "side": pend.side,
                            "tf": pend.tf,
                            "pattern": pend.pattern,
                            "stop": pend.stop,
                            "take": pend.take,
                            "atrTrail": pend.atrTrail,
                            "agpro": pend.agpro,
                            "vol_ratio": pend.vol_ratio,
                        }
                        self._open_tranche(
                            st,
                            sig=sig,
                            tranche=tranche,
                            entry=lvl,
                            notional=pend.notional,
                            setup_id=pend.setup_id,
                        )
                    else:
                        still.append((tranche, lvl))
                if still:
                    pend.levels = still
                else:
                    st.pending = None

        for pos in list(st.open_positions):
            self._manage_one(st, pos, px)

    def _close(self, st: SymState, pos: PaperPos, exit_px: float, outcome: str) -> None:
        qty = pos.notional / pos.entry
        if pos.side == "long":
            pnl = (exit_px - pos.entry) * qty
        else:
            pnl = (pos.entry - exit_px) * qty
        risk = pos.risk or abs(pos.entry - pos.initialStop) or 1e-12
        pnl_r = ((exit_px - pos.entry) if pos.side == "long" else (pos.entry - exit_px)) / risk
        pnl -= abs(pos.notional) * (RT_BPS / 10000.0)
        result = "win" if pnl > 0 else ("loss" if pnl < 0 else "flat")
        fill = PaperFill(
            id=pos.id,
            symbol=pos.symbol,
            side=pos.side,
            entry=pos.entry,
            exit_price=exit_px,
            stop=pos.stop,
            take=pos.take,
            notional=pos.notional,
            openedAt=pos.openedAt,
            closedAt=utc_now(),
            outcome=outcome,
            pnl_usd=round(pnl, 6),
            pnl_r=round(pnl_r, 4),
            result=result,
            tf=pos.tf,
            pattern=pos.pattern,
        )
        self._append_fill(fill)
        self.equity += pnl
        self.peak_equity = max(self.peak_equity, self.equity)
        self.max_dd = max(self.max_dd, self.peak_equity - self.equity)
        if pnl < 0:
            self.consec_losses += 1
            if self.consec_losses >= PAUSE_AFTER_LOSSES:
                self.pause_until = time.time() + PAUSE_HOURS * 3600
                print(
                    f"[PAUSE] {PAUSE_AFTER_LOSSES} consecutive losses → "
                    f"{PAUSE_HOURS}h no new entries",
                    flush=True,
                )
        else:
            self.consec_losses = 0
        if self.dd_pct() >= DD_PAUSE_PCT:
            self.dd_paused = True
            print(f"[PAUSE] drawdown {self.dd_pct():.1f}% ≥ {DD_PAUSE_PCT}%", flush=True)
        elif self.dd_paused and self.dd_pct() < DD_RESUME_PCT:
            self.dd_paused = False
            print(f"[RESUME] drawdown {self.dd_pct():.1f}% < {DD_RESUME_PCT}%", flush=True)
        st.open_positions = [p for p in st.open_positions if p.id != pos.id]
        st.open_pos = st.open_positions[-1] if st.open_positions else None
        if not st.open_positions and not st.pending:
            st.cool_until = time.time() + COOLDOWN_SEC
        st.equity = self.equity
        print(
            f"[CLOSE paper T{pos.tranche}] {fill.symbol} {fill.side} {outcome} "
            f"PnL {fill.pnl_usd:+.4f} ({result}) equity=${self.equity:.2f}",
            flush=True,
        )

    async def _price_loop(self, session: aiohttp.ClientSession) -> None:
        """Manage exits via REST all-tickers (WS mark streams often stall here)."""
        url = f"{FAPI}/fapi/v1/ticker/price"
        while not self.stop_event.is_set():
            try:
                async with self.rest_sem:
                    async with session.get(url, timeout=aiohttp.ClientTimeout(total=12)) as resp:
                        if resp.status in (418, 429):
                            self.depth_fail += 1
                            await asyncio.sleep(3.0)
                            continue
                        if resp.status != 200:
                            self.depth_fail += 1
                            await asyncio.sleep(2.0)
                            continue
                        rows = await resp.json()
                if isinstance(rows, list):
                    for row in rows:
                        sym = str(row.get("symbol") or "").upper()
                        px = float(row.get("price") or 0)
                        if sym in self.states and px > 0:
                            # Always refresh mid for tracked; manage if open
                            if self.states[sym].open_pos or self.states[sym].mid == 0:
                                self._manage_tick(sym, px)
                            else:
                                self.states[sym].mid = px
                                self.states[sym].last_depth_at = time.time()
                                self.last_msg_at = self.states[sym].last_depth_at
                                self.depth_ok += 1
            except asyncio.CancelledError:
                raise
            except Exception as e:
                self.depth_fail += 1
                print(f"[price] err {e}", flush=True)
            await asyncio.sleep(2.0)

    async def _scan_loop(self, session: aiohttp.ClientSession) -> None:
        # Prefer symbols with local 5m cache
        cached = [s for s in self.symbols if (REPO / "artifacts/backtests/candles/5m" / f"{s}.json").exists()]
        scan_syms = cached or self.symbols
        print(f"[scan] universe {len(scan_syms)} (cached 5m first)", flush=True)
        while not self.stop_event.is_set():
            async with self._scan_lock:
                batch = []
                for _ in range(8):
                    if not scan_syms:
                        break
                    batch.append(scan_syms[self.scan_i % len(scan_syms)])
                    self.scan_i += 1
                for sym in batch:
                    if self.states[sym].open_positions or self.states[sym].pending:
                        continue
                    if self.open_count() >= MAX_OPEN:
                        break
                    try:
                        await self._refresh_5m_tail(session, sym)
                        bars5 = self._bars5(sym)
                        if len(bars5) < 500:
                            continue
                        bars1 = agg_1h(bars5)
                        bars4 = agg_4h(bars5)
                        bars_d = agg_1d(bars5)
                        # H4 first (merge policy)
                        for tf, bars in (("4h", bars4), ("1h", bars1)):
                            if self.states[sym].open_positions or self.states[sym].pending:
                                break
                            sig = self._scan_tf(sym, bars, bars5, bars_d, tf)
                            if sig:
                                self._try_open(sig)
                                break
                    except Exception as e:
                        print(f"[scan] {sym} err {e}", flush=True)
            await asyncio.sleep(1.2)

    def _write_state(self) -> None:
        today_fills = [f for f in self.fills if f.closedAt.startswith(day_utc())]
        wins = [f for f in today_fills if f.result == "win"]
        losses = [f for f in today_fills if f.result == "loss"]
        open_positions = [
            asdict(p) for st in self.states.values() for p in st.open_positions
        ]
        pnl = sum(f.pnl_usd for f in today_fills)
        state = {
            "mode": "live_paper",
            "liveOrders": False,
            "strategy": "strategy_01_dtb_H4H1",
            "strategyNameAr": "الاستراتيجية الأولى — دبل توب وبوتوم",
            "running": not self.stop_event.is_set(),
            "startedAt": self.started_at,
            "updatedAt": utc_now(),
            "day": day_utc(),
            "symbolsTracked": len(self.symbols),
            "cycles": self.cycles,
            "depthOk": self.depth_ok,
            "depthFail": self.depth_fail,
            "wsReconnects": self.ws_reconnects,
            "transport": "REST ticker/price + REST klines",
            "pollSec": self.poll_sec,
            "equity": round(self.equity, 2),
            "peakEquity": round(self.peak_equity, 2),
            "maxDrawdownUsd": round(self.max_dd, 2),
            "params": {
                "mode": MODE,
                "volBreakMin": VOL_MIN,
                "agproMin": AGPRO_MIN,
                "dailyTrend": "WITH",
                "trailArmR": ARM_R,
                "trailAtrMult": ATR_MULT,
                "sizing": SIZING_MODE,
                "fixedNotional": FIXED_NOTIONAL,
                "riskFrac": RISK_FRAC,
                "roundTripBps": RT_BPS,
                "capital": CAPITAL,
                "maxOpenTotal": MAX_OPEN,
                "maxGrossExposureFrac": MAX_GROSS_EXPOSURE_FRAC,
                "pauseAfterLosses": PAUSE_AFTER_LOSSES,
                "pauseHours": PAUSE_HOURS,
                "ddPausePct": DD_PAUSE_PCT,
                "ddResumePct": DD_RESUME_PCT,
                "ambiguousBarPolicy": "stop_first",
                "timeframes": ["4h", "1h"],
                "cooldownSec": COOLDOWN_SEC,
                "scaleIn": False,
                "scaleInTranches": 1,
                "riskLayerFrozen": True,
            },
            "riskStatus": {
                "consecLosses": self.consec_losses,
                "pauseUntil": self.pause_until,
                "ddPaused": self.dd_paused,
                "ddPct": round(self.dd_pct(), 2),
                "grossOpenNotional": round(self.gross_open_notional(), 2),
            },
            "summary": {
                "trades": len(today_fills),
                "wins": len(wins),
                "losses": len(losses),
                "winRate": (len(wins) / len(today_fills) * 100) if today_fills else 0.0,
                "pnlUsd": round(pnl, 4),
                "openCount": len(open_positions),
                "equity": round(self.equity, 2),
            },
            "openPositions": open_positions,
            "winners": [asdict(f) for f in wins[-80:]],
            "losers": [asdict(f) for f in losses[-80:]],
            "recentFills": [asdict(f) for f in today_fills[-60:]],
            "symbols": [
                {
                    "symbol": s,
                    "mid": self.states[s].mid,
                    "equity": round(self.equity, 4),
                    "open": self.states[s].open_pos is not None,
                    "lastDepthAt": self.states[s].last_depth_at,
                }
                for s in self.symbols
                if self.states[s].mid > 0 or self.states[s].open_pos
            ][:200],
        }
        (OUT / "state.json").write_text(json.dumps(state, indent=2))
        index = {
            "mode": "live_paper",
            "liveOrders": False,
            "strategy": "strategy_01_dtb_H4H1",
            "universe": "binance_usdtm_perpetual_live",
            "universeNote": "LIVE paper Strategy 1 DT/DB H4+H1 — no real orders",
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
                "endEquityPool": round(self.equity, 2),
                "openCount": len(open_positions),
            },
            "runs": [
                {
                    "symbol": "LIVE",
                    "date": day_utc(),
                    "trades": len(today_fills),
                    "wins": len(wins),
                    "losses": len(losses),
                    "winRate": (len(today_fills) and len(wins) / len(today_fills) * 100) or 0.0,
                    "profitFactor": _pf(today_fills),
                    "pnlUsd": round(pnl, 4),
                    "endEquity": round(self.equity, 2),
                    "file": "live",
                }
            ],
        }
        live_idx = REPO / "artifacts" / "paper" / "magnet_s2" / "live_index.json"
        live_idx.parent.mkdir(parents=True, exist_ok=True)
        live_idx.write_text(json.dumps(index, indent=2))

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
                    f"PnL={s['pnlUsd']:+.2f} equity=${self.equity:.0f} "
                    f"marks={self.depth_ok} fail={self.depth_fail} "
                    f"ws_reconn={self.ws_reconnects} lag={lag:.1f}s",
                    flush=True,
                )
            await asyncio.sleep(max(2.0, self.poll_sec))

    async def run(self) -> None:
        print(
            f"=== Strategy 1 DT/DB LIVE PAPER · {len(self.symbols)} symbols · "
            f"REST prices + kline scan · VOL≥{VOL_MIN} AGPro≥{AGPRO_MIN} · "
            f"sizing {SIZING_MODE} ${FIXED_NOTIONAL:.0f} · maxOpen {MAX_OPEN} · "
            f"D3A-10-09 · NO REAL ORDERS ===",
            flush=True,
        )
        timeout = aiohttp.ClientTimeout(total=None, sock_connect=30)
        async with aiohttp.ClientSession(timeout=timeout) as session:
            tasks = [
                asyncio.create_task(self._price_loop(session), name="prices"),
                asyncio.create_task(self._scan_loop(session), name="scan"),
                asyncio.create_task(self._status_loop(), name="status"),
            ]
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


def _load_universe() -> List[str]:
    for path in (
        OUT / "universe.json",
        REPO / "artifacts" / "paper" / "magnet_s2" / "futures_universe.json",
    ):
        if path.exists():
            try:
                data = json.loads(path.read_text())
                syms = [str(s).upper() for s in (data.get("symbols") or []) if str(s).isascii()]
                if syms:
                    return syms
            except Exception:
                pass
    # fallback: candle cache
    cache = REPO / "artifacts/backtests/candles/5m"
    return sorted({p.stem.upper() for p in cache.glob("*.json") if p.stat().st_size > 1000})


async def amain(args: argparse.Namespace) -> None:
    cfg = load_cfg()
    apply_cfg(cfg)
    symbols = _load_universe()
    if args.symbols:
        symbols = [s.strip().upper() for s in args.symbols.split(",") if s.strip()]
    elif args.top and args.top > 0:
        symbols = symbols[: args.top]
    bot = DtbLivePaper(symbols, poll_sec=args.poll)
    loop = asyncio.get_running_loop()
    for sig in (signal.SIGINT, signal.SIGTERM):
        try:
            loop.add_signal_handler(sig, bot.stop_event.set)
        except NotImplementedError:
            pass
    try:
        await bot.run()
    finally:
        bot.stop_event.set()
        bot._write_state()
        print("[done] Strategy 1 paper stopped · state saved", flush=True)


def main() -> int:
    ap = argparse.ArgumentParser(description="Strategy 1 DT/DB live PAPER (Magnet Paper tab)")
    ap.add_argument("--top", type=int, default=0, help="limit symbols (0=all cached universe)")
    ap.add_argument("--symbols", type=str, default="", help="comma symbols")
    ap.add_argument("--poll", type=float, default=5.0)
    args = ap.parse_args()
    try:
        asyncio.run(amain(args))
    except KeyboardInterrupt:
        pass
    except Exception:
        print("[FATAL] dtb live paper crashed:", flush=True)
        traceback.print_exc()
        return 1
    return 0


if __name__ == "__main__":
    raise SystemExit(main())

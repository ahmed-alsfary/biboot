#!/usr/bin/env python3
"""Download futures klines for backtest from multiple sources to avoid Binance REST bans.

Priority:
  1) Binance Vision CDN (bulk zip/csv — same OHLC TradingView shows for BINANCE perps)
  2) Bybit linear
  3) Bitget USDT-FUTURES
  4) Gate.io USDT futures

Usage:
  python3 scripts/download_backtest_candles.py --days 30 --interval 5m
"""

from __future__ import annotations

import argparse
import csv
import io
import json
import re
import sys
import time
import zipfile
from concurrent.futures import ThreadPoolExecutor, as_completed
from datetime import datetime, timedelta, timezone
from pathlib import Path
from typing import Any
from urllib.error import HTTPError, URLError
from urllib.request import Request, urlopen

_BAR_COUNT_RE = re.compile(r'"barCount"\s*:\s*(\d+)')

ROOT = Path(__file__).resolve().parents[1]
DEFAULT_UNIVERSE = ROOT / "artifacts" / "backtests" / "universe_symbols.json"
DEFAULT_OUT = ROOT / "artifacts" / "backtests" / "candles"

UA = "BibootRadarCandleCache/1.0 (+local-backtest)"


def http_get(url: str, timeout: int = 60) -> bytes:
    req = Request(url, headers={"User-Agent": UA, "Accept": "*/*"})
    with urlopen(req, timeout=timeout) as resp:
        return resp.read()


def http_get_json(url: str, timeout: int = 45) -> Any:
    raw = http_get(url, timeout=timeout)
    return json.loads(raw.decode("utf-8"))


def parse_interval_minutes(interval: str) -> int:
    interval = interval.strip().lower()
    if interval.endswith("m"):
        return int(interval[:-1])
    if interval.endswith("h"):
        return int(interval[:-1]) * 60
    raise ValueError(f"unsupported interval: {interval}")


def daterange_days(days: int) -> list[datetime]:
    end = datetime.now(timezone.utc).date()
    start = end - timedelta(days=days - 1)
    out = []
    cur = start
    while cur <= end:
        out.append(datetime(cur.year, cur.month, cur.day, tzinfo=timezone.utc))
        cur += timedelta(days=1)
    return out


def months_covering(days: list[datetime]) -> list[tuple[int, int]]:
    seen = []
    for d in days:
        key = (d.year, d.month)
        if key not in seen:
            seen.append(key)
    return seen


def bar_from_parts(
    open_ms: int,
    o: float,
    h: float,
    l: float,
    c: float,
    v: float,
    qv: float = 0.0,
    n: int = 0,
    tbv: float = 0.0,
    tbq: float = 0.0,
    close_ms: int | None = None,
) -> dict[str, Any]:
    if close_ms is None:
        close_ms = open_ms + 60_000  # placeholder; caller should set
    return {
        "t": open_ms,
        "T": close_ms,
        "o": o,
        "h": h,
        "l": l,
        "c": c,
        "v": v,
        "qv": qv,
        "n": n,
        "tbv": tbv,
        "tbq": tbq,
    }


def merge_bars(existing: list[dict], incoming: list[dict]) -> list[dict]:
    by_t: dict[int, dict] = {int(b["t"]): b for b in existing}
    for b in incoming:
        by_t[int(b["t"])] = b
    return [by_t[k] for k in sorted(by_t)]


# ── Binance Vision ──────────────────────────────────────────────────────────

def vision_daily_url(symbol: str, interval: str, day: datetime) -> str:
    ds = day.strftime("%Y-%m-%d")
    return (
        f"https://data.binance.vision/data/futures/um/daily/klines/"
        f"{symbol}/{interval}/{symbol}-{interval}-{ds}.zip"
    )


def vision_monthly_url(symbol: str, interval: str, year: int, month: int) -> str:
    return (
        f"https://data.binance.vision/data/futures/um/monthly/klines/"
        f"{symbol}/{interval}/{symbol}-{interval}-{year}-{month:02d}.zip"
    )


def parse_vision_csv(data: bytes, interval_ms: int) -> list[dict]:
    text = data.decode("utf-8", errors="replace")
    reader = csv.reader(io.StringIO(text))
    bars: list[dict] = []
    for row in reader:
        if not row or row[0].lower().startswith("open"):
            continue
        try:
            open_ms = int(float(row[0]))
            o, h, l, c = map(float, row[1:5])
            v = float(row[5])
            close_ms = int(float(row[6])) if len(row) > 6 else open_ms + interval_ms - 1
            qv = float(row[7]) if len(row) > 7 else 0.0
            n = int(float(row[8])) if len(row) > 8 else 0
            tbv = float(row[9]) if len(row) > 9 else 0.0
            tbq = float(row[10]) if len(row) > 10 else 0.0
            bars.append(bar_from_parts(open_ms, o, h, l, c, v, qv, n, tbv, tbq, close_ms))
        except (ValueError, IndexError):
            continue
    return bars


def load_vision_zip(url: str, interval_ms: int) -> list[dict] | None:
    try:
        blob = http_get(url, timeout=90)
    except HTTPError as e:
        if e.code == 404:
            return None
        raise
    except URLError:
        return None
    try:
        with zipfile.ZipFile(io.BytesIO(blob)) as zf:
            names = [n for n in zf.namelist() if n.endswith(".csv")]
            if not names:
                return None
            return parse_vision_csv(zf.read(names[0]), interval_ms)
    except zipfile.BadZipFile:
        return None


def fetch_vision(symbol: str, interval: str, days: int, interval_ms: int) -> tuple[list[dict], str]:
    day_list = daterange_days(days)
    bars: list[dict] = []
    used_monthly: set[tuple[int, int]] = set()

    # Prefer monthly archives when the whole month is inside the window (except current month).
    today = datetime.now(timezone.utc).date()
    for year, month in months_covering(day_list):
        if year == today.year and month == today.month:
            continue
        url = vision_monthly_url(symbol, interval, year, month)
        chunk = load_vision_zip(url, interval_ms)
        if chunk:
            bars = merge_bars(bars, chunk)
            used_monthly.add((year, month))

    for day in day_list:
        if (day.year, day.month) in used_monthly:
            continue
        url = vision_daily_url(symbol, interval, day)
        chunk = load_vision_zip(url, interval_ms)
        if chunk:
            bars = merge_bars(bars, chunk)

    if not bars:
        return [], ""
    # trim to window
    start_ms = int(day_list[0].timestamp() * 1000)
    end_ms = int((day_list[-1] + timedelta(days=1)).timestamp() * 1000)
    bars = [b for b in bars if start_ms <= int(b["t"]) < end_ms]
    return bars, "binance-vision"


# ── Bybit / Bitget / Gate fallbacks ─────────────────────────────────────────

def bybit_interval(interval: str) -> str:
    return interval.replace("m", "") if interval.endswith("m") else interval


def fetch_bybit(symbol: str, interval: str, days: int, interval_ms: int) -> tuple[list[dict], str]:
    end_ms = int(datetime.now(timezone.utc).timestamp() * 1000)
    start_ms = end_ms - days * 86_400_000
    bars: list[dict] = []
    cursor = end_ms
    iv = bybit_interval(interval)
    for _ in range(80):
        url = (
            "https://api.bybit.com/v5/market/kline"
            f"?category=linear&symbol={symbol}&interval={iv}&limit=1000&end={cursor}"
        )
        try:
            data = http_get_json(url)
        except Exception:
            break
        rows = (((data or {}).get("result") or {}).get("list")) or []
        if not rows:
            break
        chunk = []
        for r in rows:
            open_ms = int(r[0])
            o, h, l, c = map(float, r[1:5])
            v = float(r[5])
            qv = float(r[6]) if len(r) > 6 else 0.0
            chunk.append(bar_from_parts(open_ms, o, h, l, c, v, qv, 0, 0, 0, open_ms + interval_ms - 1))
        bars = merge_bars(bars, chunk)
        oldest = min(int(r[0]) for r in rows)
        if oldest <= start_ms:
            break
        cursor = oldest - 1
        time.sleep(0.12)
    bars = [b for b in bars if start_ms <= int(b["t"]) <= end_ms]
    return bars, "bybit"


def fetch_bitget(symbol: str, interval: str, days: int, interval_ms: int) -> tuple[list[dict], str]:
    end_ms = int(datetime.now(timezone.utc).timestamp() * 1000)
    start_ms = end_ms - days * 86_400_000
    bars: list[dict] = []
    cursor_end = end_ms
    for _ in range(80):
        url = (
            "https://api.bitget.com/api/v2/mix/market/candles"
            f"?symbol={symbol}&productType=USDT-FUTURES&granularity={interval}"
            f"&limit=1000&endTime={cursor_end}"
        )
        try:
            data = http_get_json(url)
        except Exception:
            break
        rows = (data or {}).get("data") or []
        if not rows:
            break
        chunk = []
        for r in rows:
            open_ms = int(r[0])
            o, h, l, c = map(float, r[1:5])
            v = float(r[5])
            qv = float(r[6]) if len(r) > 6 else 0.0
            chunk.append(bar_from_parts(open_ms, o, h, l, c, v, qv, 0, 0, 0, open_ms + interval_ms - 1))
        bars = merge_bars(bars, chunk)
        oldest = min(int(r[0]) for r in rows)
        if oldest <= start_ms:
            break
        cursor_end = oldest - 1
        time.sleep(0.12)
    bars = [b for b in bars if start_ms <= int(b["t"]) <= end_ms]
    return bars, "bitget"


def gate_contract(symbol: str) -> str:
    # BTCUSDT -> BTC_USDT
    if symbol.endswith("USDT"):
        return f"{symbol[:-4]}_USDT"
    return symbol


def fetch_gate(symbol: str, interval: str, days: int, interval_ms: int) -> tuple[list[dict], str]:
    contract = gate_contract(symbol)
    end_s = int(datetime.now(timezone.utc).timestamp())
    start_s = end_s - days * 86_400
    bars: list[dict] = []
    cursor_to = end_s
    for _ in range(80):
        url = (
            "https://api.gateio.ws/api/v4/futures/usdt/candlesticks"
            f"?contract={contract}&interval={interval}&limit=1000&to={cursor_to}"
        )
        try:
            rows = http_get_json(url)
        except Exception:
            break
        if not isinstance(rows, list) or not rows:
            break
        chunk = []
        for r in rows:
            # Gate returns dicts: t (sec), o,h,l,c,v,sum
            open_ms = int(r["t"]) * 1000
            o, h, l, c = float(r["o"]), float(r["h"]), float(r["l"]), float(r["c"])
            v = float(r.get("v") or 0)
            qv = float(r.get("sum") or 0)
            chunk.append(bar_from_parts(open_ms, o, h, l, c, v, qv, 0, 0, 0, open_ms + interval_ms - 1))
        bars = merge_bars(bars, chunk)
        oldest = min(int(r["t"]) for r in rows)
        if oldest <= start_s:
            break
        cursor_to = oldest - 1
        time.sleep(0.12)
    start_ms = start_s * 1000
    end_ms = end_s * 1000
    bars = [b for b in bars if start_ms <= int(b["t"]) <= end_ms]
    return bars, "gate"


def fetch_symbol(symbol: str, interval: str, days: int) -> dict[str, Any]:
    interval_ms = parse_interval_minutes(interval) * 60_000
    sources_tried: list[str] = []
    bars: list[dict] = []
    source = ""

    for fetcher in (fetch_vision, fetch_bybit, fetch_bitget, fetch_gate):
        try:
            chunk, src = fetcher(symbol, interval, days, interval_ms)
            sources_tried.append(src or fetcher.__name__)
            if chunk and len(chunk) >= 40:
                bars, source = chunk, src
                break
            if chunk and len(chunk) > len(bars):
                bars, source = chunk, src
        except Exception as ex:
            sources_tried.append(f"{fetcher.__name__}:err:{ex.__class__.__name__}")

    return {
        "symbol": symbol,
        "interval": interval,
        "days": days,
        "source": source or "none",
        "sourcesTried": sources_tried,
        "savedAt": datetime.now(timezone.utc).isoformat(),
        "barCount": len(bars),
        "bars": bars,
        # TradingView-compatible ticker hint (same perps Vision feeds TV charts)
        "tradingViewSymbol": f"BINANCE:{symbol}.P",
    }


def save_symbol(payload: dict[str, Any], out_dir: Path) -> Path:
    path = out_dir / f"{payload['symbol']}.json"
    path.write_text(json.dumps(payload, separators=(",", ":"), ensure_ascii=False) + "\n")
    return path


def min_bars_for_days(days: int) -> int:
    """~75% of ideal 5m/1m coverage so partial listings still count as 'enough'."""
    return max(200, int(days * 24 * 12 * 0.75)) if days >= 60 else max(200, int(days * 24 * 12 * 0.5))


def read_bar_count(path: Path) -> int:
    """Peek header only — avoid loading multi‑MB candle arrays."""
    try:
        with path.open("r", encoding="utf-8") as f:
            chunk = f.read(8192)
        m = _BAR_COUNT_RE.search(chunk)
        return int(m.group(1)) if m else 0
    except Exception:
        return 0


def count_ready(out_dir: Path, days: int) -> tuple[int, list[str]]:
    need = min_bars_for_days(days)
    ready: list[str] = []
    for p in out_dir.glob("*.json"):
        if read_bar_count(p) >= need:
            ready.append(p.stem)
    return len(ready), sorted(ready)


def write_progress(path: Path, payload: dict[str, Any]) -> None:
    path.parent.mkdir(parents=True, exist_ok=True)
    tmp = path.with_suffix(".tmp")
    tmp.write_text(json.dumps(payload, indent=2, ensure_ascii=False) + "\n")
    tmp.replace(path)


def rewrite_cached_universe(ready: list[str], days: int, interval: str) -> Path:
    dest = ROOT / "artifacts" / "backtests" / "universe_symbols_cached.json"
    dest.parent.mkdir(parents=True, exist_ok=True)
    dest.write_text(
        json.dumps(
            {
                "savedAt": datetime.now(timezone.utc).isoformat(),
                "source": "candle-cache-subset",
                "count": len(ready),
                "interval": interval,
                "days": days,
                "symbols": ready,
            },
            indent=2,
            ensure_ascii=False,
        )
        + "\n"
    )
    return dest


def main() -> int:
    ap = argparse.ArgumentParser()
    ap.add_argument("--universe", type=Path, default=DEFAULT_UNIVERSE)
    ap.add_argument("--out", type=Path, default=DEFAULT_OUT)
    ap.add_argument("--interval", default="5m")
    ap.add_argument("--days", type=int, default=30)
    ap.add_argument("--workers", type=int, default=3)
    ap.add_argument("--limit", type=int, default=0, help="0 = all symbols")
    ap.add_argument("--resume", action="store_true", help="skip symbols that already have enough bars")
    ap.add_argument("--missing-only", action="store_true", help="only download symbols not yet on disk")
    ap.add_argument(
        "--progress-file",
        type=Path,
        default=DEFAULT_OUT / "download_progress.json",
        help="JSON status file polled by the dashboard API",
    )
    args = ap.parse_args()

    uni = json.loads(args.universe.read_text())
    symbols = list(uni.get("symbols") or [])
    universe_total = len(symbols)
    out_dir = args.out / args.interval
    out_dir.mkdir(parents=True, exist_ok=True)
    need_bars = min_bars_for_days(args.days)
    started = time.time()

    if args.resume or args.missing_only:
        keep = []
        for s in symbols:
            dest = out_dir / f"{s}.json"
            if not dest.exists():
                keep.append(s)
                continue
            if read_bar_count(dest) < need_bars:
                keep.append(s)
        print(
            f"resume/missing filter: {len(symbols)} -> {len(keep)} remaining "
            f"(need>={need_bars} bars for {args.days}d)",
            flush=True,
        )
        symbols = keep

    if args.limit > 0:
        symbols = symbols[: args.limit]

    manifest_path = args.out / f"manifest_{args.interval}_{args.days}d.json"
    ready_n, ready_syms = count_ready(out_dir, args.days)
    ready_baseline = ready_n
    already = sum(1 for _ in out_dir.glob("*.json"))
    print(
        f"queue={len(symbols)} already_on_disk={already} ready_yearish={ready_n}/{universe_total} "
        f"interval={args.interval} days={args.days} out={out_dir} workers={args.workers}",
        flush=True,
    )

    def emit(
        *,
        state: str,
        done: int,
        total: int,
        ok: int,
        fail: int,
        last: dict[str, Any] | None = None,
        error: str | None = None,
        message: str = "",
    ) -> None:
        elapsed = max(0.0, time.time() - started)
        rate = (done / elapsed) if elapsed > 0 and done > 0 else 0.0
        remaining = max(0, total - done)
        eta = (remaining / rate) if rate > 0 else None
        # Cheap dir count; full ready recount only every 10 completions / terminal states.
        on_disk = sum(1 for _ in out_dir.glob("*.json"))
        ready_now = ready_baseline + ok
        if state != "running" or done == 0 or done % 10 == 0 or remaining == 0:
            ready_now, _ = count_ready(out_dir, args.days)
        pct = round(100.0 * done / total, 1) if total > 0 else (100.0 if state == "completed" else 0.0)
        write_progress(
            args.progress_file,
            {
                "state": state,
                "phase": "downloading" if state == "running" else state,
                "percent": pct,
                "done": done,
                "total": total,
                "remaining": remaining,
                "ok": ok,
                "fail": fail,
                "onDisk": on_disk,
                "ready": ready_now,
                "universe": universe_total,
                "needBars": need_bars,
                "days": args.days,
                "interval": args.interval,
                "lastSymbol": (last or {}).get("symbol"),
                "lastSource": (last or {}).get("source"),
                "lastBars": (last or {}).get("barCount"),
                "elapsedSeconds": int(elapsed),
                "etaSeconds": int(eta) if eta is not None else None,
                "startedAt": datetime.fromtimestamp(started, timezone.utc).isoformat(),
                "updatedAt": datetime.now(timezone.utc).isoformat(),
                "message": message
                or (
                    f"{done}/{total} · جاهز سنة {ready_now}/{universe_total} · "
                    f"متبقي {remaining} · {args.interval}/{args.days}d"
                ),
                "error": error,
            },
        )

    emit(state="running", done=0, total=len(symbols), ok=0, fail=0, message="بدء التحميل…")

    ok = 0
    fail = 0
    results: list[dict[str, Any]] = []
    in_flight: set[str] = set()
    flight_lock = __import__("threading").Lock()
    emit_lock = __import__("threading").Lock()

    def safe_emit(**kwargs: Any) -> None:
        with emit_lock:
            emit(**kwargs)

    def job(sym: str) -> dict[str, Any]:
        with flight_lock:
            in_flight.add(sym)
            flying = len(in_flight)
        safe_emit(
            state="running",
            done=len(results),
            total=len(symbols),
            ok=ok,
            fail=fail,
            last={"symbol": sym, "source": "fetching", "barCount": 0},
            message=f"تحميل {sym} · جاري {flying} · متبقي في الطابور {max(0, len(symbols) - len(results) - flying)}",
        )
        try:
            payload = fetch_symbol(sym, args.interval, args.days)
            save_symbol(payload, out_dir)
            return {
                "symbol": sym,
                "ok": payload["barCount"] >= 40,
                "skipped": False,
                "source": payload["source"],
                "barCount": payload["barCount"],
                "sourcesTried": payload["sourcesTried"],
            }
        finally:
            with flight_lock:
                in_flight.discard(sym)

    # Prefer modest concurrency — high pools were dying silently in the IDE shell.
    workers = max(1, min(args.workers, 4))
    try:
        if not symbols:
            emit(
                state="completed",
                done=0,
                total=0,
                ok=0,
                fail=0,
                message=f"لا شيء ناقص — جاهز {ready_n}/{universe_total}",
            )
            rewrite_cached_universe(ready_syms, args.days, args.interval)
            print("DONE nothing to download", flush=True)
            return 0

        with ThreadPoolExecutor(max_workers=workers) as pool:
            futs = {pool.submit(job, s): s for s in symbols}
            done = 0
            total = len(symbols)
            for fut in as_completed(futs):
                done += 1
                try:
                    r = fut.result()
                except Exception as ex:
                    r = {
                        "symbol": futs[fut],
                        "ok": False,
                        "error": str(ex),
                        "barCount": 0,
                        "source": "error",
                    }
                results.append(r)
                if r.get("ok"):
                    ok += 1
                else:
                    fail += 1
                safe_emit(state="running", done=done, total=total, ok=ok, fail=fail, last=r)
                if done % 1 == 0 or done == total:
                    on_disk = sum(1 for _ in out_dir.glob("*.json"))
                    print(
                        f"[{done}/{total}] ok={ok} fail={fail} on_disk={on_disk}/{universe_total} "
                        f"last={r.get('symbol')} src={r.get('source')} bars={r.get('barCount')}",
                        flush=True,
                    )
    except Exception as ex:
        emit(
            state="failed",
            done=len(results),
            total=len(symbols),
            ok=ok,
            fail=fail,
            error=str(ex),
            message=f"فشل التحميل: {ex}",
        )
        raise

    ready_n, ready_syms = count_ready(out_dir, args.days)
    rewrite_cached_universe(ready_syms, args.days, args.interval)

    manifest = {
        "savedAt": datetime.now(timezone.utc).isoformat(),
        "interval": args.interval,
        "days": args.days,
        "universe": str(args.universe),
        "outDir": str(out_dir),
        "total": len(symbols),
        "ok": ok,
        "fail": fail,
        "ready": ready_n,
        "universeTotal": universe_total,
        "note": "Primary: Binance Vision CDN (OHLC TradingView uses for BINANCE perps). Fallbacks: Bybit, Bitget, Gate.",
        "results": sorted(results, key=lambda x: x.get("symbol") or ""),
    }
    manifest_path.write_text(json.dumps(manifest, indent=2, ensure_ascii=False) + "\n")
    emit(
        state="completed",
        done=len(symbols),
        total=len(symbols),
        ok=ok,
        fail=fail,
        message=f"اكتمل · ok={ok} fail={fail} · جاهز {ready_n}/{universe_total}",
    )
    print(f"DONE ok={ok} fail={fail} ready={ready_n}/{universe_total} manifest={manifest_path}", flush=True)
    return 0 if ok > 0 or ready_n > 0 else 1


if __name__ == "__main__":
    sys.exit(main())

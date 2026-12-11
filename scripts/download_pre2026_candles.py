#!/usr/bin/env python3
"""
Download 5m UM futures klines for calendar 2025 (+ Dec 2024 warmup) via Binance Vision.
Writes to artifacts/backtests/candles_pre2026/5m — does not touch the 2026 cache.
"""

from __future__ import annotations

import json
import subprocess
import sys
import tempfile
import time
import zipfile
from concurrent.futures import ThreadPoolExecutor, as_completed
from datetime import datetime, timezone
from pathlib import Path
from typing import Any, List, Tuple

REPO = Path(__file__).resolve().parents[1]
sys.path.insert(0, str(REPO / "scripts"))

from download_backtest_candles import (  # noqa: E402
    merge_bars,
    parse_interval_minutes,
    parse_vision_csv,
    vision_monthly_url,
)

OUT = REPO / "artifacts" / "backtests" / "candles_pre2026" / "5m"
UNIVERSE = REPO / "artifacts" / "backtests" / "universe_symbols_cached.json"

# Warmup Dec 2024 + full 2025
MONTHS: List[Tuple[int, int]] = [(2024, 12)] + [(2025, m) for m in range(1, 13)]
INTERVAL = "5m"
INTERVAL_MS = parse_interval_minutes(INTERVAL) * 60_000
# Analysis window markers (saved in each file)
START_MS = int(datetime(2024, 12, 1, tzinfo=timezone.utc).timestamp() * 1000)
END_MS = int(datetime(2026, 1, 1, tzinfo=timezone.utc).timestamp() * 1000)


def symbols() -> List[str]:
    raw = json.loads(UNIVERSE.read_text())
    if isinstance(raw, dict):
        return list(raw.get("symbols") or [])
    return list(raw)


def fetch_month(sym: str, y: int, m: int, retries: int = 5) -> list | None:
    """Prefer curl (more reliable than urllib through some proxies)."""
    url = vision_monthly_url(sym, INTERVAL, y, m)
    last_err: Exception | None = None
    for attempt in range(retries):
        try:
            with tempfile.NamedTemporaryFile(suffix=".zip", delete=False) as tmp:
                tmp_path = Path(tmp.name)
            proc = subprocess.run(
                [
                    "curl",
                    "-fsSL",
                    "--retry",
                    "3",
                    "--retry-delay",
                    "1",
                    "-A",
                    "BibootRadarCandleCache/1.0",
                    "-o",
                    str(tmp_path),
                    url,
                ],
                capture_output=True,
                text=True,
                timeout=120,
            )
            if proc.returncode != 0:
                # 404 → no archive for that month/symbol
                err = (proc.stderr or "").strip()
                if "404" in err or "Not Found" in err:
                    tmp_path.unlink(missing_ok=True)
                    return None
                raise RuntimeError(err or f"curl exit {proc.returncode}")
            with zipfile.ZipFile(tmp_path) as zf:
                names = [n for n in zf.namelist() if n.endswith(".csv")]
                if not names:
                    tmp_path.unlink(missing_ok=True)
                    return None
                bars = parse_vision_csv(zf.read(names[0]), INTERVAL_MS)
            tmp_path.unlink(missing_ok=True)
            return bars
        except Exception as ex:
            last_err = ex
            time.sleep(0.6 * (attempt + 1))
            try:
                tmp_path.unlink(missing_ok=True)
            except Exception:
                pass
    if last_err:
        raise last_err
    return None


def fetch_symbol(sym: str) -> dict[str, Any]:
    bars: list = []
    used = 0
    for y, m in MONTHS:
        chunk = fetch_month(sym, y, m)
        if chunk:
            bars = merge_bars(bars, chunk)
            used += 1
        time.sleep(0.12)
    bars = [b for b in bars if START_MS <= int(b["t"]) < END_MS]
    return {
        "symbol": sym,
        "interval": INTERVAL,
        "barCount": len(bars),
        "monthsOk": used,
        "source": "binance-vision",
        "window": {"startMs": START_MS, "endMs": END_MS, "label": "2024-12..2025-12"},
        "bars": bars,
        "savedAt": datetime.now(timezone.utc).isoformat(),
    }


def main() -> int:
    OUT.mkdir(parents=True, exist_ok=True)
    syms = symbols()
    print(f"Downloading {len(syms)} symbols · months={MONTHS[0]}..{MONTHS[-1]} → {OUT}", flush=True)

    # resume: skip symbols already on disk with enough bars
    pending = []
    for s in syms:
        p = OUT / f"{s}.json"
        if p.exists():
            try:
                n = json.loads(p.read_text()).get("barCount") or 0
                if n >= 10_000:
                    continue
            except Exception:
                pass
        pending.append(s)
    print(f"Pending {len(pending)} / {len(syms)} (resume)", flush=True)

    ok = fail = 0
    results = []
    with ThreadPoolExecutor(max_workers=2) as pool:
        futs = {pool.submit(fetch_symbol, s): s for s in pending}
        done = 0
        total = len(pending)
        for fut in as_completed(futs):
            done += 1
            sym = futs[fut]
            try:
                payload = fut.result()
                path = OUT / f"{sym}.json"
                path.write_text(json.dumps(payload, separators=(",", ":")))
                good = payload["barCount"] >= 10_000
                if good:
                    ok += 1
                else:
                    fail += 1
                results.append(
                    {
                        "symbol": sym,
                        "ok": good,
                        "barCount": payload["barCount"],
                        "monthsOk": payload["monthsOk"],
                    }
                )
                print(
                    f"[{done}/{total}] {sym} bars={payload['barCount']} months={payload['monthsOk']}",
                    flush=True,
                )
            except Exception as ex:
                fail += 1
                results.append({"symbol": sym, "ok": False, "error": str(ex)})
                print(f"[{done}/{total}] FAIL {sym}: {ex}", flush=True)

    manifest = {
        "savedAt": datetime.now(timezone.utc).isoformat(),
        "outDir": str(OUT),
        "months": MONTHS,
        "ok": ok,
        "fail": fail,
        "results": sorted(results, key=lambda x: x.get("symbol") or ""),
    }
    man = OUT.parent / "manifest_5m_pre2026.json"
    man.write_text(json.dumps(manifest, indent=2))
    print(f"DONE ok={ok} fail={fail} manifest={man}", flush=True)
    return 0 if ok > 0 else 1


if __name__ == "__main__":
    raise SystemExit(main())

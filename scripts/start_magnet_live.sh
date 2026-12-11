#!/usr/bin/env bash
# Detach Strategy 1 (DT/DB H4+H1) live paper bot — feeds Magnet Paper dashboard tab.
set -euo pipefail
ROOT="$(cd "$(dirname "$0")/.." && pwd)"
OUT="$ROOT/artifacts/paper/magnet_live"
mkdir -p "$OUT"
cd "$ROOT"

if [[ -f "$OUT/bot.pid" ]]; then
  old="$(cat "$OUT/bot.pid" || true)"
  if [[ -n "${old:-}" ]] && kill -0 "$old" 2>/dev/null; then
    # If already Strategy 1, keep; else restart
    if pgrep -P "$old" -f 'dtb_live_paper.py' >/dev/null 2>&1 || \
       ps -p "$old" -o command= 2>/dev/null | grep -q 'dtb_live_paper.py'; then
      echo "already running Strategy 1 paper pid=$old"
      exit 0
    fi
  fi
fi

pkill -f 'magnet_live_paper.py' 2>/dev/null || true
pkill -f 'dtb_live_paper.py' 2>/dev/null || true
sleep 1

# Archive prior magnet fills and reset state for Strategy 1
python3 - <<'PY'
import json
from pathlib import Path
from datetime import datetime, timezone
out = Path("artifacts/paper/magnet_live")
fills = out / "fills.jsonl"
if fills.exists() and fills.stat().st_size > 0:
    ts = datetime.now(timezone.utc).strftime("%Y%m%dT%H%M%SZ")
    fills.rename(out / f"fills_archive_magnet_{ts}.jsonl")
    print("archived previous fills")
fills.write_text("")
now = datetime.now(timezone.utc).isoformat().replace("+00:00", "Z")
state = {
    "mode": "live_paper",
    "liveOrders": False,
    "strategy": "strategy_01_dtb_H4H1",
    "strategyNameAr": "الاستراتيجية الأولى — دبل توب وبوتوم",
    "running": False,
    "startedAt": now,
    "updatedAt": now,
    "day": datetime.now(timezone.utc).strftime("%Y-%m-%d"),
    "symbolsTracked": 0,
    "cycles": 0,
    "depthOk": 0,
    "depthFail": 0,
    "wsReconnects": 0,
    "transport": "websocket_markPrice + REST klines",
    "equity": 3000.0,
    "params": {
        "mode": "D3A-10-09",
        "volBreakMin": 1.3,
        "agproMin": 60,
        "dailyTrend": "WITH",
        "sizing": "compound_20pct_equity_at_entry",
        "fixedNotional": 300.0,
        "roundTripBps": 14,
        "riskFrac": 0.2,
        "capital": 3000.0,
        "maxOpenTotal": 15,
        "maxGrossExposureFrac": 3.0,
        "ddPausePct": 20.0,
        "ambiguousBarPolicy": "stop_first",
        "riskLayerFrozen": True,
        "timeframes": ["4h", "1h"],
    },
    "paperStartRef": "artifacts/paper/magnet_live/PAPER_START.md",
    "summary": {"trades": 0, "wins": 0, "losses": 0, "winRate": 0.0, "pnlUsd": 0.0, "openCount": 0, "equity": 3000.0},
    "openPositions": [],
    "winners": [],
    "losers": [],
    "recentFills": [],
    "symbols": [],
}
(out / "state.json").write_text(json.dumps(state, indent=2))
print("state reset for Strategy 1")
PY

echo "===== START Strategy1 $(date -u +%Y-%m-%dT%H:%M:%SZ) =====" >> "$OUT/bot.log"

python3 - <<PY
import os, subprocess, sys
from pathlib import Path
root = Path(r"$ROOT")
out = root / "artifacts" / "paper" / "magnet_live"
log = open(out / "bot.log", "a", buffering=1)
proc = subprocess.Popen(
    [sys.executable, "-u", str(root / "scripts" / "dtb_live_paper.py"),
     "--top", "0", "--poll", "5"],
    cwd=str(root),
    stdout=log,
    stderr=subprocess.STDOUT,
    start_new_session=True,
    close_fds=True,
)
(out / "bot.pid").write_text(str(proc.pid))
print(f"started Strategy 1 paper pid={proc.pid}")
PY

sleep 12
pid="$(cat "$OUT/bot.pid")"
if kill -0 "$pid" 2>/dev/null; then
  echo "alive pid=$pid"
  tail -n 25 "$OUT/bot.log"
  python3 -c "import json; d=json.load(open('artifacts/paper/magnet_live/state.json')); print('strategy', d.get('strategy'), 'running', d.get('running'), 'equity', d.get('equity'), 'summary', d.get('summary'))"
else
  echo "FAILED to stay up"
  tail -n 60 "$OUT/bot.log"
  exit 1
fi

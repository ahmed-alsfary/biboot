#!/usr/bin/env bash
set -euo pipefail
ROOT="$(cd "$(dirname "$0")/.." && pwd)"
SYM="${1:-IOTXUSDT}"
SYM="$(echo "$SYM" | tr '[:lower:]' '[:upper:]')"
OUT="$ROOT/artifacts/tardis/$SYM"
mkdir -p "$OUT"
cd "$ROOT"

PIDF="$OUT/live_feed.pid"
if [[ -f "$PIDF" ]]; then
  old="$(cat "$PIDF" || true)"
  if [[ -n "${old:-}" ]] && kill -0 "$old" 2>/dev/null; then
    echo "already running pid=$old symbol=$SYM"
    exit 0
  fi
fi

# stop other bookmap feeds (one at a time for clarity)
pkill -f 'bookmap_live_feed.py' 2>/dev/null || true
sleep 1

python3 - <<PY
import subprocess, sys
from pathlib import Path
root = Path(r"$ROOT")
sym = "$SYM"
out = root / "artifacts" / "tardis" / sym
log = open(out / "live_feed.log", "a", buffering=1)
proc = subprocess.Popen(
    [sys.executable, "-u", str(root / "scripts" / "bookmap_live_feed.py"), "--symbol", sym],
    cwd=str(root),
    stdout=log,
    stderr=subprocess.STDOUT,
    start_new_session=True,
    close_fds=True,
)
(out / "live_feed.pid").write_text(str(proc.pid))
print(f"started bookmap live feed {sym} pid={proc.pid}")
PY

sleep 6
pid="$(cat "$PIDF")"
if kill -0 "$pid" 2>/dev/null; then
  echo "alive pid=$pid"
  tail -n 12 "$OUT/live_feed.log"
else
  echo "FAILED"
  tail -n 40 "$OUT/live_feed.log"
  exit 1
fi

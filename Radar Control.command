#!/bin/bash
# Double-click to open the Radar start/stop control panel.
cd "$(dirname "$0")"
chmod +x scripts/radar-ctl.sh scripts/radar-panel.py 2>/dev/null || true
# If panel already running, just open it.
if curl -fsS --max-time 1 http://127.0.0.1:5099/api/status >/dev/null 2>&1; then
  open "http://127.0.0.1:5099"
  exit 0
fi
exec /usr/bin/env python3 scripts/radar-panel.py

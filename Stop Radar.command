#!/bin/bash
cd "$(dirname "$0")"
chmod +x scripts/radar-ctl.sh 2>/dev/null || true
./scripts/radar-ctl.sh stop
echo
read -r -p "Press Enter to close…"

#!/usr/bin/env bash
# Biboot Radar — start / stop / restart / status
set -euo pipefail

ROOT="$(cd "$(dirname "$0")/.." && pwd)"
RUN_DIR="$ROOT/artifacts/run"
LOG_DIR="$ROOT/artifacts/logs"
API_BIN="$ROOT/src/Biboot.Radar.Api/bin/Debug/net10.0/Biboot.Radar.Api"
WORKER_BIN="$ROOT/src/Biboot.Radar.Worker/bin/Debug/net10.0/Biboot.Radar.Worker"
API_URL="${RADAR_API_URL:-http://127.0.0.1:5080}"
DASH_URL="${RADAR_DASH_URL:-http://127.0.0.1:5173}"
PANEL_URL="${RADAR_PANEL_URL:-http://127.0.0.1:5099}"

export PATH="/opt/homebrew/opt/postgresql@16/bin:/opt/homebrew/bin:/usr/local/bin:$PATH"
mkdir -p "$RUN_DIR" "$LOG_DIR"

ts() { date '+%Y-%m-%d %H:%M:%S'; }

port_pid() {
  lsof -tiTCP:"$1" -sTCP:LISTEN 2>/dev/null | head -n1 || true
}

is_up() {
  local name="$1"
  case "$name" in
    api) curl -fsS --max-time 2 "$API_URL/api/health" >/dev/null 2>&1 ;;
    dash) curl -fsS --max-time 2 "$DASH_URL" >/dev/null 2>&1 ;;
    panel) curl -fsS --max-time 2 "$PANEL_URL/api/status" >/dev/null 2>&1 ;;
    redis) redis-cli ping 2>/dev/null | grep -q PONG ;;
    postgres) psql -U radar -d biboot_radar -c 'SELECT 1' >/dev/null 2>&1 ;;
    worker)
      if [[ -f "$RUN_DIR/worker.pid" ]] && kill -0 "$(cat "$RUN_DIR/worker.pid")" 2>/dev/null; then
        return 0
      fi
      pgrep -f 'Biboot\.Radar\.Worker' >/dev/null 2>&1
      ;;
    *) return 1 ;;
  esac
}

ensure_infra() {
  if ! is_up postgres; then
    brew services start postgresql@16 >/dev/null 2>&1 || true
    sleep 1
  fi
  createuser -s radar 2>/dev/null || true
  psql postgres -c "ALTER USER radar WITH PASSWORD 'radar';" >/dev/null 2>&1 || true
  createdb -O radar biboot_radar 2>/dev/null || true

  if ! is_up redis; then
    brew services start redis >/dev/null 2>&1 || true
    sleep 1
  fi
}

ensure_built() {
  if [[ ! -x "$API_BIN" || ! -x "$WORKER_BIN" ]]; then
    echo "[$(ts)] Building API + Worker…"
    dotnet build "$ROOT/src/Biboot.Radar.Api/Biboot.Radar.Api.csproj" -c Debug >/dev/null
    dotnet build "$ROOT/src/Biboot.Radar.Worker/Biboot.Radar.Worker.csproj" -c Debug >/dev/null
  fi
}

kill_pidfile() {
  local file="$1"
  if [[ -f "$file" ]]; then
    local pid
    pid="$(cat "$file" 2>/dev/null || true)"
    if [[ -n "${pid:-}" ]] && kill -0 "$pid" 2>/dev/null; then
      kill "$pid" 2>/dev/null || true
      sleep 0.4
      kill -9 "$pid" 2>/dev/null || true
    fi
    rm -f "$file"
  fi
}

stop_port() {
  local port="$1"
  local pid
  pid="$(port_pid "$port")"
  if [[ -n "${pid:-}" ]]; then
    kill "$pid" 2>/dev/null || true
    sleep 0.3
    kill -9 "$pid" 2>/dev/null || true
  fi
}

cmd_stop() {
  echo "[$(ts)] Stopping Radar…"
  kill_pidfile "$RUN_DIR/worker.pid"
  kill_pidfile "$RUN_DIR/api.pid"
  kill_pidfile "$RUN_DIR/dash.pid"
  pkill -f 'Biboot\.Radar\.Worker' 2>/dev/null || true
  pkill -f 'Biboot\.Radar\.Api' 2>/dev/null || true
  stop_port 5080
  # Only stop vite for this project
  if [[ -f "$RUN_DIR/dash.pid" ]]; then
    kill_pidfile "$RUN_DIR/dash.pid"
  fi
  local dash_pid
  dash_pid="$(port_pid 5173)"
  if [[ -n "${dash_pid:-}" ]]; then
    local cwd
    cwd="$(lsof -a -p "$dash_pid" -d cwd -Fn 2>/dev/null | sed -n 's/^n//p' | head -n1 || true)"
    if [[ "${cwd:-}" == *"biboot/apps/dashboard"* ]] || pgrep -P "$dash_pid" -f 'vite' >/dev/null 2>&1; then
      kill "$dash_pid" 2>/dev/null || true
      sleep 0.2
      kill -9 "$dash_pid" 2>/dev/null || true
    fi
  fi
  echo "[$(ts)] Stopped (Postgres/Redis left running)."
}

# Fully detach so processes survive Cursor/agent shell teardown (macOS has no setsid).
daemonize() {
  local logfile="$1"
  shift
  perl -e '
    use POSIX qw(setsid);
    my $log = shift @ARGV;
    POSIX::setsid();
    if (fork()) { exit 0; }
    open STDIN, "</dev/null" or exit 1;
    open STDOUT, ">>", $log or exit 1;
    open STDERR, ">&STDOUT" or exit 1;
    exec @ARGV;
  ' "$logfile" "$@"
}

start_api() {
  if is_up api; then
    echo "[$(ts)] API already up"
    return 0
  fi
  stop_port 5080
  (
    cd "$ROOT/src/Biboot.Radar.Api"
    daemonize "$LOG_DIR/api.log" \
      env ASPNETCORE_ENVIRONMENT=Development ASPNETCORE_URLS=http://127.0.0.1:5080 \
      "$API_BIN"
  )
  for _ in $(seq 1 40); do
    if is_up api; then
      port_pid 5080 >"$RUN_DIR/api.pid" || true
      echo "[$(ts)] API ready · $API_URL"
      return 0
    fi
    sleep 0.25
  done
  echo "[$(ts)] API failed to become healthy — see $LOG_DIR/api.log" >&2
  return 1
}

start_worker() {
  if is_up worker; then
    echo "[$(ts)] Worker already up"
    return 0
  fi
  pkill -f 'Biboot\.Radar\.Worker' 2>/dev/null || true
  sleep 0.5
  (
    cd "$ROOT/src/Biboot.Radar.Worker"
    daemonize "$LOG_DIR/worker.log" \
      env ASPNETCORE_ENVIRONMENT=Development \
      "$WORKER_BIN"
  )
  sleep 1
  if is_up worker; then
    pgrep -f 'Biboot\.Radar\.Worker' | head -n1 >"$RUN_DIR/worker.pid" || true
    echo "[$(ts)] Worker ready"
    return 0
  fi
  echo "[$(ts)] Worker may still be starting — see $LOG_DIR/worker.log" >&2
}

start_dash() {
  if is_up dash; then
    echo "[$(ts)] Dashboard already up"
    return 0
  fi
  if [[ ! -d "$ROOT/apps/dashboard/node_modules" ]]; then
    (cd "$ROOT/apps/dashboard" && npm install)
  fi
  (
    cd "$ROOT/apps/dashboard"
    daemonize "$LOG_DIR/dashboard.log" \
      npm run dev -- --host 127.0.0.1 --port 5173
  )
  for _ in $(seq 1 40); do
    if is_up dash; then
      port_pid 5173 >"$RUN_DIR/dash.pid" || true
      echo "[$(ts)] Dashboard ready · $DASH_URL"
      return 0
    fi
    sleep 0.25
  done
  echo "[$(ts)] Dashboard slow to start — see $LOG_DIR/dashboard.log" >&2
}

cmd_start() {
  echo "[$(ts)] Starting Radar…"
  ensure_infra
  ensure_built
  start_api
  start_worker
  start_dash
  echo "[$(ts)] Done."
  cmd_status
}

cmd_restart() {
  cmd_stop
  sleep 1
  cmd_start
}

json_bool() {
  if "$1"; then echo true; else echo false; fi
}

cmd_status() {
  local api worker dash postgres redis
  api=false; worker=false; dash=false; postgres=false; redis=false
  is_up api && api=true
  is_up worker && worker=true
  is_up dash && dash=true
  is_up postgres && postgres=true
  is_up redis && redis=true

  if [[ "${1:-}" == "--json" ]]; then
    cat <<EOF
{"api":$api,"worker":$worker,"dashboard":$dash,"postgres":$postgres,"redis":$redis,"apiUrl":"$API_URL","dashboardUrl":"$DASH_URL","panelUrl":"$PANEL_URL"}
EOF
    return 0
  fi

  echo "Radar status @ $(ts)"
  echo "  postgres   $postgres"
  echo "  redis      $redis"
  echo "  api        $api   $API_URL"
  echo "  worker     $worker"
  echo "  dashboard  $dash  $DASH_URL"
}

cmd_open() {
  open "$DASH_URL" 2>/dev/null || true
}

usage() {
  cat <<EOF
Usage: $(basename "$0") <start|stop|restart|status|open>

  start    Postgres/Redis + API + Worker + Dashboard
  stop     API + Worker + Dashboard (keeps DB/Redis)
  restart  stop then start
  status   show component health
  open     open dashboard in browser
EOF
}

main() {
  local cmd="${1:-}"
  case "$cmd" in
    start) cmd_start ;;
    stop) cmd_stop ;;
    restart) cmd_restart ;;
    status) cmd_status "${2:-}" ;;
    open) cmd_open ;;
    *) usage; exit 1 ;;
  esac
}

main "$@"

# Binance Futures Pump & Dump Radar

Signal-first radar for USDT-M perpetual futures. Detects early pump, early dump, and squeeze candidates using volume anomalies, taker flow, open interest, funding, and BTC context — before coins dominate the top gainers/losers board.

## Stack

| Layer | Tech |
| --- | --- |
| Market scanner | ASP.NET Core Worker (`.NET 10`) |
| API | ASP.NET Core Minimal API |
| Domain | C# indicators + scoring |
| Database | PostgreSQL + TimescaleDB |
| Cache | Redis |
| Dashboard | Vue 3 + Vite |
| Alerts | In-app Notifications page |

**MVP scope:** collect → detect → score → alert/dashboard. Optional one-click Binance Futures entry + SL/TP1 from Alerts (manual confirm only; keys stored locally).

## Repository layout

```text
src/Biboot.Radar.Domain/           # entities, indicators, detectors, scoring
src/Biboot.Radar.Infrastructure/   # Binance, EF Core, Redis, notifications
src/Biboot.Radar.Worker/           # continuous market scan
src/Biboot.Radar.Api/              # REST for dashboard
apps/dashboard/                    # Vue live board
docker-compose.yml
```

## Quick start (Docker)

`docker` is required. On macOS without Docker Desktop, use Colima:

```bash
brew install docker docker-compose colima
colima start
```

If Colima fails on a corrupted image download:

```bash
colima delete -f
rm -rf ~/Library/Caches/colima
colima start
```

Or install [Docker Desktop](https://www.docker.com/products/docker-desktop/) and open the app once.

Then (Homebrew installs standalone Compose — use the hyphenated command):

```bash
cp .env.example .env
# optional read-only Binance keys

docker-compose up --build
```

Services:

- API: http://localhost:5080/api/health
- Dashboard: http://localhost:5173
- TimescaleDB: `localhost:5432` (`radar` / `radar` / `biboot_radar`)
- Redis: `localhost:6379`

## Start / stop (fastest)

Double-click in Finder (repo root):

| File | Action |
| --- | --- |
| `Radar Control.command` | Small UI: تشغيل / إيقاف / إعادة تشغيل |
| `Start Radar.command` | Start API + Worker + Dashboard |
| `Stop Radar.command` | Stop API + Worker + Dashboard |

Or from terminal:

```bash
./scripts/radar-ctl.sh start
./scripts/radar-ctl.sh stop
./scripts/radar-ctl.sh status
python3 scripts/radar-panel.py   # http://127.0.0.1:5099
```

Closing the Mac stops Radar processes. Postgres/Redis stay as brew services. After reboot, open `Radar Control.command` → **تشغيل**.

## Local development (no Docker)

### 1) Infrastructure via Homebrew

```bash
brew install postgresql@16 redis
brew services start postgresql@16
brew services start redis

# create DB user/db (adjust if your local postgres auth differs)
createuser -s radar || true
psql postgres -c "ALTER USER radar WITH PASSWORD 'radar';" || true
createdb -O radar biboot_radar || true
```

Timescale extension is optional locally; the app continues on plain PostgreSQL if Timescale is unavailable.

### 2) Worker + API

```bash
dotnet restore
dotnet run --project src/Biboot.Radar.Worker
dotnet run --project src/Biboot.Radar.Api --urls http://localhost:5080
```

If Redis is unavailable, set in `appsettings`:

```json
"Radar": { "UseInMemoryCache": true }
```

### 3) Dashboard

```bash
cd apps/dashboard
npm install
npm run dev
```

Vite proxies `/api` to `http://localhost:5080`.

## Detection summary

**Universe filter**

- USDT perpetual, status `TRADING`
- 24h quote volume > $5M
- 1m quote volume > $50K
- Spread < 0.15%

**Early Pump (Long)** — volume spike + taker buy dominance + early price rise + rising OI + BTC not crashing

**Early Dump (Short)** — volume spike + sell dominance + early price drop; OI rise is optional

**Squeeze** — extreme funding + OI spike + taker flow against crowded side

Scores are 0–100. Long/Short alerts with score ≥ 65 appear on the dashboard **Alerts** page (with per-symbol cooldown).

Suggested levels on each signal:

- Entry / SL (swing + ATR pad)
- TP1 / TP2 / TP3 = 1R / 2R / 3R
- Time stop 10–15 minutes (informational)

## API

| Endpoint | Description |
| --- | --- |
| `GET /api/health` | Liveness |
| `GET /api/summary` | Long / short / watch counts (6h) |
| `GET /api/signals` | Ranked recent signals |
| `GET /api/signals/{id}` | Signal detail |
| `GET /api/universe` | Tradable universe snapshot |
| `GET /api/notifications` | In-app alert feed |
| `GET /api/notifications/unread-count` | Unread badge count |
| `POST /api/notifications/{id}/read` | Mark one alert read |
| `POST /api/notifications/read-all` | Mark all alerts read |

## Security notes

- Start with **Binance read-only** keys only (public market data often needs none).
- Do **not** enable trading or withdrawal permissions.
- Execution engine is intentionally out of MVP scope.

## Next phases

1. Walk-forward backtesting (4 confluence scenarios)
2. Paper trading 2–4 weeks
3. Isolated execution engine after proven expectancy

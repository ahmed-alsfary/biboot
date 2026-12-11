const API_BASE = import.meta.env.VITE_API_BASE || ''

async function getJson(path, { cache = 'default' } = {}) {
  const response = await fetch(`${API_BASE}${path}`, {
    cache: cache === 'no-store' ? 'no-store' : undefined
  })
  if (!response.ok) {
    throw new Error(`API ${response.status}`)
  }
  return response.json()
}

async function postJson(path, body) {
  const response = await fetch(`${API_BASE}${path}`, {
    method: 'POST',
    headers: body ? { 'Content-Type': 'application/json' } : undefined,
    body: body ? JSON.stringify(body) : undefined
  })
  if (!response.ok) {
    let detail = `API ${response.status}`
    try {
      const data = await response.json()
      if (data?.message) detail = data.message
    } catch {
      // ignore
    }
    throw new Error(detail)
  }
  if (response.status === 204) return null
  return response.json()
}

async function deleteJson(path) {
  const response = await fetch(`${API_BASE}${path}`, { method: 'DELETE' })
  if (!response.ok) {
    let detail = `API ${response.status}`
    try {
      const data = await response.json()
      if (data?.message) detail = data.message
    } catch {
      // ignore
    }
    throw new Error(detail)
  }
  if (response.status === 204) return null
  return response.json()
}

export function fetchSummary() {
  return getJson('/api/summary')
}

export function fetchSignals(limit = 50) {
  return getJson(`/api/signals?limit=${limit}`)
}

export function fetchUniverse() {
  return getJson('/api/universe')
}

export function fetchSymbolAnalysis(symbol) {
  return getJson(`/api/universe/${encodeURIComponent(symbol)}/analysis`)
}

export function fetchCoinLab(symbol) {
  return getJson(`/api/coin/${encodeURIComponent(symbol)}/lab`)
}

export function fetchCoinCandles(symbol, interval = '15m', limit = 160) {
  const params = new URLSearchParams({
    interval: String(interval),
    limit: String(limit)
  })
  return getJson(`/api/coin/${encodeURIComponent(symbol)}/candles?${params}`)
}

export function fetchTardisList() {
  return getJson('/api/tardis', { cache: 'no-store' })
}

export function fetchTardisHeatmap(symbol, date, { live = false } = {}) {
  const params = new URLSearchParams()
  if (date) params.set('date', String(date))
  if (live) params.set('_', String(Date.now()))
  const q = params.toString()
  return getJson(`/api/tardis/${encodeURIComponent(symbol)}/heatmap${q ? `?${q}` : ''}`, {
    cache: 'no-store'
  })
}

export function fetchTardisCandles(symbol, date, { live = false } = {}) {
  const params = new URLSearchParams()
  if (date) params.set('date', String(date))
  if (live) params.set('_', String(Date.now()))
  const q = params.toString()
  return getJson(`/api/tardis/${encodeURIComponent(symbol)}/candles${q ? `?${q}` : ''}`, {
    cache: 'no-store'
  })
}

export function fetchWallScalp(symbol, date) {
  const params = new URLSearchParams()
  if (date) params.set('date', String(date))
  const q = params.toString()
  return getJson(`/api/tardis/${encodeURIComponent(symbol)}/wall-scalp${q ? `?${q}` : ''}`, {
    cache: 'no-store'
  })
}

/** Paper-only Magnet S2 index (no live orders). Prefers live bot when running. */
export function fetchMagnetPaperIndex() {
  return getJson('/api/paper/magnet', { cache: 'no-store' })
}

/** Live paper Magnet state (running bot). */
export function fetchMagnetLive() {
  return getJson('/api/paper/magnet/live', { cache: 'no-store' })
}

/** Paper-only Magnet S2 detail for one symbol/day (or LIVE). */
export function fetchMagnetPaperRun(symbol, date) {
  const params = new URLSearchParams()
  if (date) params.set('date', String(date))
  const q = params.toString()
  return getJson(`/api/paper/magnet/${encodeURIComponent(symbol)}${q ? `?${q}` : ''}`, {
    cache: 'no-store'
  })
}

export function fetchNotifications(limit = 100, unreadOnly = false) {
  const params = new URLSearchParams({ limit: String(limit) })
  if (unreadOnly) params.set('unreadOnly', 'true')
  return getJson(`/api/notifications?${params}`)
}

export function fetchUnreadCount() {
  return getJson('/api/notifications/unread-count')
}

export function markNotificationRead(id) {
  return postJson(`/api/notifications/${id}/read`)
}

export function markAllNotificationsRead() {
  return postJson('/api/notifications/read-all')
}

export function deleteNotification(id) {
  return deleteJson(`/api/notifications/${id}`)
}

export function fetchStatus() {
  return getJson('/api/status')
}

export function startEngine() {
  return postJson('/api/engine/start')
}

export function stopEngine() {
  return postJson('/api/engine/stop')
}

export function fetchLogs(limit = 120) {
  return getJson(`/api/logs?limit=${limit}`)
}

export function fetchBacktestStatus() {
  return getJson('/api/backtest/status')
}

export function fetchBacktestFilters() {
  return getJson('/api/backtest/filters')
}

export function runBacktest(payload) {
  return postJson('/api/backtest/run', payload)
}

export function fetchCandleCacheStatus() {
  return getJson('/api/backtest/cache/status')
}

export function startCandleCacheDownload(payload) {
  return postJson('/api/backtest/cache/download', payload || { days: 365, interval: '5m', workers: 3, resume: true })
}

export function fetchTradingStatus() {
  return getJson('/api/trading/status')
}

export function connectTrading(payload) {
  return postJson('/api/trading/connect', payload)
}

export function testTrading() {
  return postJson('/api/trading/test')
}

export function disconnectTrading() {
  return deleteJson('/api/trading/connect')
}

export function openTrade(payload) {
  return postJson('/api/trading/open', payload)
}

export function protectTrade(payload) {
  return postJson('/api/trading/protect', payload)
}

export function setAutoTrade(enabled) {
  return postJson('/api/trading/auto', { enabled: !!enabled })
}

export function fetchOpenPositions() {
  return getJson('/api/trading/positions')
}

export function fetchTradeHistory(days = 7) {
  return getJson(`/api/trading/history?days=${encodeURIComponent(String(days))}`)
}

export function fetchTradeKpi(days = 7) {
  return getJson(`/api/trading/kpi?days=${encodeURIComponent(String(days))}`)
}

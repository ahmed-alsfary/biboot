const API_BASE = import.meta.env.VITE_API_BASE || ''

async function getJson(path) {
  const response = await fetch(`${API_BASE}${path}`)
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

export function fetchStatus() {
  return getJson('/api/status')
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

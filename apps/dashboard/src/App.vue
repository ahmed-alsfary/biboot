<script setup>
import { computed, onMounted, onUnmounted, ref, watch } from 'vue'
import {
  connectTrading,
  deleteNotification,
  disconnectTrading,
  fetchBacktestFilters,
  fetchBacktestStatus,
  fetchLogs,
  fetchNotifications,
  fetchOpenPositions,
  fetchTradeHistory,
  fetchTradeKpi,
  fetchSignals,
  fetchStatus,
  fetchSummary,
  fetchSymbolAnalysis,
  fetchTradingStatus,
  fetchUniverse,
  markAllNotificationsRead,
  markNotificationRead,
  runBacktest,
  setAutoTrade,
  startEngine,
  stopEngine,
  testTrading
} from './api/client'
import {
  isAlertSoundEnabled,
  playAlertSound,
  setAlertSoundEnabled,
  unlockAlertSound
} from './alertSound'

const page = ref('positions')
const summary = ref({ longAlerts: 0, shortAlerts: 0, watchlist: 0, unreadNotifications: 0 })
const signals = ref([])
const notifications = ref([])
const universe = ref([])
const logs = ref([])
const runtime = ref({
  healthy: false,
  engineEnabled: true,
  phase: 'unknown',
  detail: '',
  tradableSymbols: 0,
  lastScanCandidates: 0,
  db: { candles: 0, openInterest: 0, signals: 0, tradable: 0 }
})
const engineBusy = ref(false)
const trading = ref({
  configured: false,
  enabled: false,
  autoTradeEnabled: false,
  useTestnet: false,
  apiKeyMasked: '',
  leverage: 6,
  riskPercentPerTrade: 0.5,
  maxNotionalUsdt: 250,
  availableUsdt: null
})
const showConnect = ref(false)
const connectBusy = ref(false)
const autoTradeBusy = ref(false)
const tradeMsg = ref('')
const positions = ref([])
const positionsMeta = ref({
  ok: true,
  message: '',
  availableUsdt: null,
  totalUnrealizedPnl: 0,
  openCount: 0,
  fetchedAt: null
})
const positionsBusy = ref(false)
const positionsError = ref('')
const historyDays = ref(7)
const historyItems = ref([])
const historyMeta = ref({
  ok: true,
  message: '',
  days: 7,
  realizedPnl: 0,
  floatingPnl: 0,
  netPnl: 0,
  openCount: 0,
  closedCount: 0,
  periodStart: null,
  periodEnd: null,
  fetchedAt: null
})
const historyBusy = ref(false)
const historyError = ref('')
const historyStatusFilter = ref('all')
const kpiDays = ref(7)
const kpiBusy = ref(false)
const kpiError = ref('')
const kpiMeta = ref({
  ok: true,
  message: '',
  days: 7,
  periodStart: null,
  periodEnd: null,
  fetchedAt: null
})
const kpiOverall = ref(null)
const kpiByStrategy = ref([])
const connectForm = ref({
  apiKey: '',
  apiSecret: '',
  useTestnet: false,
  enabled: true,
  autoTradeEnabled: false,
  leverage: 6,
  riskPercentPerTrade: 0.5,
  maxNotionalUsdt: 250
})
const selectedId = ref(null)
const selectedNotificationId = ref(null)
const alertStrategyTab = ref('all')
const selectedCoin = ref(null)
const coinAnalysis = ref(null)
const coinLoading = ref(false)
const coinQuery = ref('')
const error = ref('')
const loading = ref(true)
const backtest = ref({
  state: 'idle',
  progress: '',
  error: null,
  result: null
})
const backtestFilters = ref(null)
const backtestForm = ref({
  days: 30,
  symbolCount: 20,
  capital: 1000,
  leverage: 3,
  interval: '5m',
  volumeRatio1mMin: 3,
  volumeRatio5mMin: 2,
  takerBuyRatioLongMin: 60,
  takerBuyRatioShortMax: 40,
  openInterestChange5mMin: 1,
  tradeCountRatioMin: 2,
  minScoreToAlert: 65,
  timeStopMinutes: 15,
  riskPercentPerTrade: 0.5
})
const backtestBusy = ref(false)
const backtestMsg = ref('')
const soundEnabled = ref(isAlertSoundEnabled())
const knownAlertIds = ref(new Set())
const alertsBootstrapped = ref(false)
let timer
let backtestTimer
let unlockSoundOnce

function syncAlertSound(nextIds, items) {
  const incoming = Array.isArray(items) ? items : []
  const next = nextIds instanceof Set ? nextIds : new Set(nextIds)
  if (!alertsBootstrapped.value) {
    knownAlertIds.value = next
    alertsBootstrapped.value = true
    return
  }

  const fresh = incoming.filter(
    (n) => n?.id != null && !knownAlertIds.value.has(n.id) && !n.isResult
  )
  knownAlertIds.value = next
  if (fresh.length > 0 && soundEnabled.value) {
    playAlertSound()
  }
}

function toggleAlertSound() {
  soundEnabled.value = !soundEnabled.value
  setAlertSoundEnabled(soundEnabled.value)
  unlockAlertSound()
  if (soundEnabled.value) {
    playAlertSound()
  }
}

const filteredUniverse = computed(() => {
  const q = coinQuery.value.trim().toUpperCase()
  if (!q) return universe.value
  return universe.value.filter((row) => String(row.symbol || '').toUpperCase().includes(q))
})

const selected = computed(() =>
  signals.value.find((s) => s.id === selectedId.value) || signals.value[0] || null
)

const alertStrategyTabs = [
  { id: 'all', label: 'All' },
  { id: 'scalp', label: 'Scalp · Momentum' },
  { id: 'failedRally', label: 'Failed Rally Short' },
  { id: 'cascade', label: 'Cascade Flush Short' },
  { id: 'crowded', label: 'Crowded Fade Short' },
  { id: 'trend', label: 'Trend Breakout 15m' }
]

function strategyTabId(kind) {
  const value = String(kind || '')
  if (value.includes('TrendBreakout')) return 'trend'
  if (value.includes('CascadeFlush')) return 'cascade'
  if (value.includes('CrowdedFade')) return 'crowded'
  if (value.includes('FailedRally')) return 'failedRally'
  if (value.includes('Scalp') || value.includes('Momentum')) return 'scalp'
  if (value.includes('Squeeze')) return 'squeeze'
  if (value.includes('Dump')) return 'dump'
  if (value.includes('Pump')) return 'pump'
  return 'other'
}

const filteredNotifications = computed(() => {
  const tab = alertStrategyTab.value
  if (tab === 'all') return notifications.value
  return notifications.value.filter((n) => strategyTabId(n.kind) === tab)
})

const alertStrategyCounts = computed(() => {
  const counts = {
    all: notifications.value.length,
    pump: 0,
    dump: 0,
    squeeze: 0,
    scalp: 0,
    failedRally: 0,
    cascade: 0,
    crowded: 0,
    trend: 0,
    other: 0
  }
  for (const n of notifications.value) {
    const key = strategyTabId(n.kind)
    counts[key] = (counts[key] || 0) + 1
  }
  return counts
})

const selectedNotification = computed(() =>
  filteredNotifications.value.find((n) => n.id === selectedNotificationId.value) ||
  filteredNotifications.value[0] ||
  null
)

const unreadCount = computed(() => summary.value.unreadNotifications || 0)

function setAlertStrategyTab(tabId) {
  alertStrategyTab.value = tabId
  const list = tabId === 'all'
    ? notifications.value
    : notifications.value.filter((n) => strategyTabId(n.kind) === tabId)
  if (!list.some((n) => n.id === selectedNotificationId.value)) {
    selectedNotificationId.value = list[0]?.id || null
  }
}

const workerLabel = computed(() => {
  if (runtime.value.engineEnabled === false) return 'Engine stopped'
  if (!runtime.value.healthy) return 'Worker offline / warming up'
  return runtime.value.phase || 'running'
})

const engineRunning = computed(() => runtime.value.engineEnabled !== false)
const tradingReady = computed(() => trading.value.configured && trading.value.enabled)
const autoTradeOn = computed(() => !!trading.value.autoTradeEnabled)

function applyTradingStatus(status) {
  trading.value = {
    configured: !!status.configured,
    enabled: !!status.enabled,
    autoTradeEnabled: !!status.autoTradeEnabled,
    useTestnet: !!status.useTestnet,
    apiKeyMasked: status.apiKeyMasked || '',
    leverage: status.leverage || 6,
    riskPercentPerTrade: status.riskPercentPerTrade || 0.5,
    maxNotionalUsdt: status.maxNotionalUsdt || 250,
    availableUsdt: status.availableUsdt ?? trading.value.availableUsdt ?? null
  }
  connectForm.value.leverage = trading.value.leverage
  connectForm.value.riskPercentPerTrade = trading.value.riskPercentPerTrade
  connectForm.value.maxNotionalUsdt = trading.value.maxNotionalUsdt
  connectForm.value.useTestnet = trading.value.useTestnet
  connectForm.value.enabled = trading.value.enabled || !trading.value.configured
  connectForm.value.autoTradeEnabled = trading.value.autoTradeEnabled
}

async function refreshTrading() {
  try {
    const status = await fetchTradingStatus()
    applyTradingStatus(status)
  } catch {
    // trading endpoints optional during boot
  }
}

async function refreshPositions() {
  if (!tradingReady.value) {
    positions.value = []
    positionsMeta.value = {
      ok: true,
      message: 'Connect Binance to load open positions',
      availableUsdt: null,
      totalUnrealizedPnl: 0,
      openCount: 0,
      fetchedAt: null
    }
    positionsError.value = ''
    return
  }

  positionsBusy.value = true
  try {
    const data = await fetchOpenPositions()
    positions.value = Array.isArray(data.positions) ? data.positions : []
    positionsMeta.value = {
      ok: data.ok !== false,
      message: data.message || '',
      availableUsdt: data.availableUsdt ?? null,
      totalUnrealizedPnl: Number(data.totalUnrealizedPnl || 0),
      openCount: data.openCount ?? positions.value.length,
      fetchedAt: data.fetchedAt || null
    }
    positionsError.value = ''
    if (data.availableUsdt != null) {
      trading.value.availableUsdt = data.availableUsdt
    }
  } catch (err) {
    positionsError.value = err.message || 'Failed to load positions'
    positionsMeta.value = {
      ...positionsMeta.value,
      ok: false,
      message: positionsError.value
    }
  } finally {
    positionsBusy.value = false
  }
}

const totalFloatingPnl = computed(() => Number(positionsMeta.value.totalUnrealizedPnl || 0))
const totalNetHistoryPnl = computed(() => Number(historyMeta.value.netPnl || 0))

const filteredHistoryItems = computed(() => {
  const status = historyStatusFilter.value
  if (status === 'all') return historyItems.value
  return historyItems.value.filter(
    (row) => String(row.status || '').toUpperCase() === status.toUpperCase()
  )
})

function pnlClass(value) {
  const n = Number(value || 0)
  if (n > 0) return 'pnl-pos'
  if (n < 0) return 'pnl-neg'
  return ''
}

function trimTrailingZeros(text) {
  if (!String(text).includes('.')) return String(text)
  return String(text).replace(/\.?0+$/, '')
}

function formatPnl(value) {
  const n = Number(value || 0)
  if (!Number.isFinite(n)) return '—'
  const sign = n > 0 ? '+' : n < 0 ? '-' : ''
  const body = trimTrailingZeros(Math.abs(n).toFixed(4))
  return `${sign}${body}`
}

/** Floating PnL: whole dollars only (no cents). */
function formatPnlDollars(value) {
  const n = Number(value || 0)
  if (!Number.isFinite(n)) return '—'
  const rounded = Math.trunc(n)
  const sign = rounded > 0 ? '+' : rounded < 0 ? '-' : ''
  return `${sign}${Math.abs(rounded)}`
}

function tradePnl(row) {
  if (String(row.status || '').toUpperCase() === 'OPEN') return row.unrealizedPnl
  return row.realizedPnl
}

async function refreshKpi() {
  kpiBusy.value = true
  try {
    const data = await fetchTradeKpi(kpiDays.value)
    kpiOverall.value = data.overall || null
    kpiByStrategy.value = Array.isArray(data.byStrategy) ? data.byStrategy : []
    kpiMeta.value = {
      ok: data.ok !== false,
      message: data.message || '',
      days: data.days || kpiDays.value,
      periodStart: data.periodStart || null,
      periodEnd: data.periodEnd || null,
      fetchedAt: data.fetchedAt || null
    }
    kpiError.value = ''
  } catch (err) {
    kpiError.value = err.message || 'Failed to load KPI'
    kpiMeta.value = { ...kpiMeta.value, ok: false, message: kpiError.value }
  } finally {
    kpiBusy.value = false
  }
}

function fmtKpiPct(v) {
  const n = Number(v || 0)
  if (!Number.isFinite(n)) return '—'
  return `${trimTrailingZeros(n.toFixed(2))}%`
}

function fmtKpiNum(v, digits = 2) {
  const n = Number(v || 0)
  if (!Number.isFinite(n)) return '—'
  return trimTrailingZeros(n.toFixed(digits))
}

async function refreshHistory() {
  historyBusy.value = true
  try {
    const data = await fetchTradeHistory(historyDays.value)
    historyItems.value = Array.isArray(data.items) ? data.items : []
    historyMeta.value = {
      ok: data.ok !== false,
      message: data.message || '',
      days: data.days || historyDays.value,
      realizedPnl: Number(data.realizedPnl || 0),
      floatingPnl: Number(data.floatingPnl || 0),
      netPnl: Number(data.netPnl || 0),
      openCount: data.openCount || 0,
      closedCount: data.closedCount || 0,
      periodStart: data.periodStart || null,
      periodEnd: data.periodEnd || null,
      fetchedAt: data.fetchedAt || null
    }
    historyError.value = ''
  } catch (err) {
    historyError.value = err.message || 'Failed to load radar trade history'
    historyMeta.value = {
      ...historyMeta.value,
      ok: false,
      message: historyError.value
    }
  } finally {
    historyBusy.value = false
  }
}

async function toggleAutoTrade() {
  if (!tradingReady.value) {
    openConnectModal()
    tradeMsg.value = 'Connect Binance first, then enable Auto-trade.'
    return
  }
  if (autoTradeBusy.value) return
  const next = !autoTradeOn.value
  if (next && !window.confirm(
    'Enable AUTO-TRADE?\n\nEvery new Alert opens Market + SL + TP1 (50%), then BE stop + TP2 on the rest.'
  )) {
    return
  }
  autoTradeBusy.value = true
  try {
    const status = await setAutoTrade(next)
    applyTradingStatus(status)
    tradeMsg.value = next ? 'AUTO-TRADE ON' : 'AUTO-TRADE OFF'
  } catch (err) {
    tradeMsg.value = err.message || 'Failed to toggle auto-trade'
    window.alert(tradeMsg.value)
  } finally {
    autoTradeBusy.value = false
  }
}

function openConnectModal() {
  showConnect.value = true
  tradeMsg.value = ''
}

async function saveTradingConnect() {
  if (connectBusy.value) return
  connectBusy.value = true
  tradeMsg.value = ''
  try {
    const status = await connectTrading({
      apiKey: connectForm.value.apiKey.trim(),
      apiSecret: connectForm.value.apiSecret.trim(),
      useTestnet: !!connectForm.value.useTestnet,
      enabled: !!connectForm.value.enabled,
      autoTradeEnabled: !!connectForm.value.autoTradeEnabled,
      leverage: Number(connectForm.value.leverage) || 6,
      riskPercentPerTrade: Number(connectForm.value.riskPercentPerTrade) || 0.5,
      maxNotionalUsdt: Number(connectForm.value.maxNotionalUsdt) || 250
    })
    applyTradingStatus(status)
    if (status.availableUsdt != null) {
      trading.value.availableUsdt = status.availableUsdt
    }
    connectForm.value.apiSecret = ''
    tradeMsg.value = status.availableUsdt != null
      ? `Connected · available ${Number(status.availableUsdt).toFixed(2)} USDT` +
        (status.autoTradeEnabled ? ' · AUTO ON' : '')
      : 'Connected'
    showConnect.value = false
  } catch (err) {
    tradeMsg.value = err.message || 'Failed to connect Binance'
  } finally {
    connectBusy.value = false
  }
}

async function runTradingTest() {
  if (connectBusy.value) return
  connectBusy.value = true
  try {
    const result = await testTrading()
    tradeMsg.value = result.message || 'OK'
    if (result.availableUsdt != null) {
      trading.value.availableUsdt = result.availableUsdt
    }
  } catch (err) {
    tradeMsg.value = err.message || 'Connection test failed'
  } finally {
    connectBusy.value = false
  }
}

async function clearTradingConnect() {
  if (connectBusy.value) return
  if (!window.confirm('Disconnect Binance API keys from this local radar?')) return
  connectBusy.value = true
  try {
    await disconnectTrading()
    trading.value = {
      configured: false,
      enabled: false,
      autoTradeEnabled: false,
      useTestnet: false,
      apiKeyMasked: '',
      leverage: 6,
      riskPercentPerTrade: 0.5,
      maxNotionalUsdt: 250,
      availableUsdt: null
    }
    connectForm.value.apiKey = ''
    connectForm.value.apiSecret = ''
    connectForm.value.leverage = 6
    connectForm.value.autoTradeEnabled = false
    tradeMsg.value = 'Disconnected'
    showConnect.value = false
  } catch (err) {
    tradeMsg.value = err.message || 'Failed to disconnect'
  } finally {
    connectBusy.value = false
  }
}

async function toggleEngine() {
  if (engineBusy.value) return
  engineBusy.value = true
  try {
    if (engineRunning.value) {
      await stopEngine()
      runtime.value = {
        ...runtime.value,
        engineEnabled: false,
        phase: 'paused',
        detail: 'Engine stopped — press Start to resume'
      }
    } else {
      await startEngine()
      runtime.value = {
        ...runtime.value,
        engineEnabled: true,
        phase: 'starting',
        detail: 'Engine starting…'
      }
    }
  } catch (err) {
    error.value = err.message || 'Failed to toggle engine'
  } finally {
    engineBusy.value = false
  }
}

async function refresh() {
  try {
    const [summaryData, signalData, notificationData, statusData, logData, universeData] = await Promise.all([
      fetchSummary(),
      fetchSignals(80),
      fetchNotifications(120),
      fetchStatus(),
      fetchLogs(150),
      fetchUniverse()
    ])
    summary.value = summaryData
    signals.value = signalData
    notifications.value = notificationData
    runtime.value = statusData
    logs.value = logData
    universe.value = Array.isArray(universeData) ? universeData : []
    syncAlertSound(
      new Set((notificationData || []).map((n) => n.id).filter((id) => id != null)),
      notificationData
    )
    if (!selectedId.value && signalData.length) {
      selectedId.value = signalData[0].id
    }
    if (!selectedNotificationId.value && notificationData.length) {
      selectedNotificationId.value = notificationData[0].id
    }
    error.value = ''
    await refreshTrading()
    if (page.value === 'positions') {
      await refreshPositions()
    }
    if (page.value === 'history') {
      await refreshHistory()
    }
    if (page.value === 'kpi') {
      await refreshKpi()
    }
  } catch (err) {
    error.value = err.message || 'Failed to load radar data'
  } finally {
    loading.value = false
  }
}

async function openNotification(item) {
  selectedNotificationId.value = item.id
  if (!item.isRead) {
    try {
      await markNotificationRead(item.id)
      item.isRead = true
      summary.value.unreadNotifications = Math.max(0, (summary.value.unreadNotifications || 1) - 1)
    } catch {
      // keep UI usable even if mark-read fails
    }
  }
}

async function readAll() {
  try {
    await markAllNotificationsRead()
    notifications.value = notifications.value.map((n) => ({ ...n, isRead: true }))
    summary.value.unreadNotifications = 0
  } catch (err) {
    error.value = err.message || 'Failed to mark notifications as read'
  }
}

async function removeNotification(item, event) {
  event?.stopPropagation?.()
  if (!item?.id) return
  try {
    const result = await deleteNotification(item.id)
    const removed = new Set((result?.ids || [item.id]).map(Number))
    notifications.value = notifications.value.filter((n) => !removed.has(n.id))
    if (selectedNotificationId.value && removed.has(selectedNotificationId.value)) {
      const remaining = alertStrategyTab.value === 'all'
        ? notifications.value
        : notifications.value.filter((n) => strategyTabId(n.kind) === alertStrategyTab.value)
      selectedNotificationId.value = remaining[0]?.id || null
    }
    const unreadRemoved = result?.unreadRemoved ?? (item.isRead ? 0 : 1)
    summary.value.unreadNotifications = Math.max(
      0,
      (summary.value.unreadNotifications || 0) - unreadRemoved
    )
  } catch (err) {
    error.value = err.message || 'Failed to delete alert'
  }
}

async function openCoin(row) {
  selectedCoin.value = row.symbol
  coinLoading.value = true
  try {
    coinAnalysis.value = await fetchSymbolAnalysis(row.symbol)
  } catch (err) {
    coinAnalysis.value = {
      symbol: row.symbol,
      recommendation: 'WAIT',
      regime: 'ERROR',
      summary: err.message || 'Failed to load analysis',
      longScore: 0,
      shortScore: 0,
      recentSignals: []
    }
  } finally {
    coinLoading.value = false
  }
}

function recommendationClass(value) {
  const v = (value || '').toUpperCase()
  if (v === 'BUY') return 'long'
  if (v === 'SELL') return 'short'
  if (v === 'WATCH') return 'watch'
  return 'wait'
}

function regimeLabel(value) {
  const map = {
    MOMENTUM_SCALP_LONG: 'Momentum scalp · Long',
    MOMENTUM_SCALP_SHORT: 'Momentum scalp · Short',
    FAILED_RALLY_SHORT: 'Failed rally short',
    CASCADE_FLUSH_SHORT: 'Cascade flush short',
    CROWDED_FADE_SHORT: 'Crowded fade short',
    TREND_BREAKOUT_LONG: 'Trend breakout · Long',
    TREND_BREAKOUT_SHORT: 'Trend breakout · Short',
    MOMENTUM_LONG_BIAS: 'Momentum long bias',
    MOMENTUM_SHORT_BIAS: 'Momentum short bias',
    LONG_WATCH: 'Long watch',
    SHORT_WATCH: 'Short watch',
    NEUTRAL: 'Neutral',
    INSUFFICIENT_DATA: 'Collecting data',
    ERROR: 'Error'
  }
  return map[value] || value || '—'
}

function strategyLabel(kind) {
  const map = {
    EarlyPump: 'Pump',
    EarlyDump: 'Dump',
    ShortSqueeze: 'Short squeeze',
    LongSqueeze: 'Long squeeze',
    MomentumScalpLong: 'Scalp · Momentum',
    MomentumScalpShort: 'Scalp · Momentum',
    FailedRallyShort: 'Failed Rally Short',
    CascadeFlushShort: 'Cascade Flush Short',
    CrowdedFadeShort: 'Crowded Fade Short',
    TrendBreakoutLong: 'Trend Breakout · Long',
    TrendBreakoutShort: 'Trend Breakout · Short'
  }
  return map[kind] || kind || '—'
}

function strategyClass(kind) {
  const value = String(kind || '')
  if (value.includes('TrendBreakout')) return 'trend'
  if (value.includes('CascadeFlush')) return 'cascade'
  if (value.includes('CrowdedFade')) return 'crowded'
  if (value.includes('FailedRally')) return 'failedRally'
  if (value.includes('Scalp') || value.includes('Momentum')) return 'scalp'
  if (value.includes('Squeeze')) return 'squeeze'
  if (value.includes('Dump') || value.includes('LongSqueeze')) return 'dump'
  if (value.includes('Pump') || value.includes('ShortSqueeze')) return 'pump'
  return 'open'
}

function sideClass(side) {
  const value = (side || '').toUpperCase()
  if (value === 'LONG') return 'long'
  if (value === 'SHORT') return 'short'
  return 'watch'
}

function sideTradeLabel(side) {
  const value = (side || '').toUpperCase()
  if (value === 'LONG') return 'Buy'
  if (value === 'SHORT') return 'Sell'
  return 'Watch'
}

function outcomeClass(label) {
  const value = (label || '').toUpperCase()
  if (value.startsWith('TP')) return 'tp'
  if (value === 'STOP' || value === 'SL') return 'stop'
  if (value === 'TIME' || value === 'EOD') return 'time'
  return 'open'
}

function outcomeText(row) {
  return row.outcomeLabel || row.outcome || 'OPEN'
}

function formatPrice(value) {
  if (value == null || value === '') return '—'
  const n = Number(value)
  if (!Number.isFinite(n)) return '—'
  const decimals = n >= 100 ? 2 : n >= 1 ? 4 : n >= 0.01 ? 6 : 8
  return trimTrailingZeros(n.toFixed(decimals))
}

function formatUsd(value) {
  const n = Number(value || 0)
  if (n >= 1_000_000_000) return `${(n / 1_000_000_000).toFixed(2)}B`
  if (n >= 1_000_000) return `${(n / 1_000_000).toFixed(2)}M`
  if (n >= 1_000) return `${(n / 1_000).toFixed(1)}K`
  return n.toFixed(0)
}

function formatTime(value) {
  if (!value) return '—'
  return new Date(value).toLocaleString()
}

function binanceFuturesUrl(symbol) {
  const s = String(symbol || '').trim().toUpperCase()
  if (!s) return 'https://www.binance.com/en/futures'
  return `https://www.binance.com/en/futures/${encodeURIComponent(s)}`
}

function formatPct(value) {
  if (value == null || Number.isNaN(Number(value))) return '—'
  const n = Number(value)
  const sign = n > 0 ? '+' : ''
  return `${sign}${n.toFixed(2)}%`
}

function formatMoney(value) {
  if (value == null || Number.isNaN(Number(value))) return '—'
  return `$${Number(value).toFixed(2)}`
}

async function loadBacktest() {
  try {
    const [status, filters] = await Promise.all([fetchBacktestStatus(), fetchBacktestFilters()])
    backtest.value = status
    backtestFilters.value = filters
    if (filters?.detection) {
      const d = filters.detection
      const r = filters.risk || {}
      const a = filters.alerts || {}
      backtestForm.value = {
        ...backtestForm.value,
        leverage: r.defaultLeverage ?? backtestForm.value.leverage,
        volumeRatio1mMin: d.volumeRatio1mMin ?? backtestForm.value.volumeRatio1mMin,
        volumeRatio5mMin: d.volumeRatio5mMin ?? backtestForm.value.volumeRatio5mMin,
        takerBuyRatioLongMin: d.takerBuyRatioLongMin ?? backtestForm.value.takerBuyRatioLongMin,
        takerBuyRatioShortMax: d.takerBuyRatioShortMax ?? backtestForm.value.takerBuyRatioShortMax,
        openInterestChange5mMin: d.openInterestChange5mMin ?? backtestForm.value.openInterestChange5mMin,
        tradeCountRatioMin: d.tradeCountRatioMin ?? backtestForm.value.tradeCountRatioMin,
        minScoreToAlert: a.minScoreToAlert ?? backtestForm.value.minScoreToAlert,
        timeStopMinutes: r.timeStopMinutes ?? backtestForm.value.timeStopMinutes,
        riskPercentPerTrade: r.riskPercentPerTrade ?? backtestForm.value.riskPercentPerTrade
      }
    }
  } catch (err) {
    backtestMsg.value = err.message || 'Failed to load backtest status'
  }
}

async function startBacktest() {
  backtestBusy.value = true
  backtestMsg.value = ''
  try {
    await runBacktest({ ...backtestForm.value })
    backtestMsg.value = 'Backtest started — fetching Binance history…'
    await loadBacktest()
    if (!backtestTimer) {
      backtestTimer = setInterval(async () => {
        await loadBacktest()
        if (backtest.value.state !== 'running') {
          clearInterval(backtestTimer)
          backtestTimer = null
          backtestBusy.value = false
          backtestMsg.value =
            backtest.value.state === 'completed'
              ? 'Backtest finished'
              : backtest.value.error || 'Backtest stopped'
        }
      }, 2500)
    }
  } catch (err) {
    backtestBusy.value = false
    backtestMsg.value = err.message || 'Failed to start backtest'
  }
}

watch(page, (next) => {
  if (next === 'positions') {
    refreshPositions()
  }
  if (next === 'history') {
    refreshHistory()
  }
  if (next === 'kpi') {
    refreshKpi()
  }
})

onMounted(async () => {
  unlockSoundOnce = () => {
    unlockAlertSound()
    window.removeEventListener('pointerdown', unlockSoundOnce)
    unlockSoundOnce = null
  }
  window.addEventListener('pointerdown', unlockSoundOnce, { once: true })
  await refresh()
  await loadBacktest()
  timer = setInterval(refresh, 5000)
})

onUnmounted(() => {
  if (timer) clearInterval(timer)
  if (backtestTimer) clearInterval(backtestTimer)
  if (unlockSoundOnce) {
    window.removeEventListener('pointerdown', unlockSoundOnce)
    unlockSoundOnce = null
  }
})
</script>

<template>
  <div class="radar">
    <header class="hero">
      <div class="hero-top">
        <div>
          <p class="eyebrow">Binance USDT-M · Signal first</p>
          <h1>Futures Radar</h1>
        </div>
        <nav class="tabs" aria-label="Main">
          <button :class="{ active: page === 'positions' }" @click="page = 'positions'">
            Positions
            <span v-if="positionsMeta.openCount" class="badge">{{ positionsMeta.openCount }}</span>
          </button>
          <button :class="{ active: page === 'alerts' }" @click="page = 'alerts'">
            Alerts
            <span v-if="unreadCount" class="badge">{{ unreadCount }}</span>
          </button>
          <button :class="{ active: page === 'history' }" @click="page = 'history'">History</button>
          <button :class="{ active: page === 'kpi' }" @click="page = 'kpi'">KPI</button>
          <button :class="{ active: page === 'radar' }" @click="page = 'radar'">Radar</button>
          <button :class="{ active: page === 'live' }" @click="page = 'live'">Live Log</button>
          <button :class="{ active: page === 'backtest' }" @click="page = 'backtest'">Backtest</button>
        </nav>
      </div>
      <p class="lede">
        Binance USDT-M stack: Scalp, Failed Rally, Cascade, Crowded Fade, Trend Breakout 15m/1h.
      </p>
      <div class="worker-bar">
        <p class="worker-line" :class="{ ok: runtime.healthy && engineRunning, paused: !engineRunning }">
          {{ workerLabel }}
          <span v-if="runtime.detail"> · {{ runtime.detail }}</span>
        </p>
        <button
          class="ghost engine-btn"
          :class="{ stop: engineRunning, start: !engineRunning }"
          :disabled="engineBusy"
          @click="toggleEngine"
        >
          {{ engineBusy ? '…' : engineRunning ? 'Stop engine' : 'Start engine' }}
        </button>
        <button
          class="ghost trade-connect-btn"
          :class="{ connected: tradingReady }"
          @click="openConnectModal"
        >
          {{ tradingReady ? `Binance · ${trading.apiKeyMasked}` : 'Connect Binance' }}
        </button>
        <button
          class="ghost auto-trade-btn"
          :class="{ on: autoTradeOn }"
          :disabled="autoTradeBusy"
          :title="autoTradeOn ? 'Disable auto-trade' : 'Auto-open every new Alert'"
          @click="toggleAutoTrade"
        >
          {{ autoTradeBusy ? '…' : autoTradeOn ? 'AUTO-TRADE ON' : 'Auto-trade off' }}
        </button>
        <button
          class="ghost sound-btn"
          :class="{ muted: !soundEnabled }"
          :title="soundEnabled ? 'Mute alert sound' : 'Enable alert sound'"
          @click="toggleAlertSound"
        >
          {{ soundEnabled ? 'Sound on' : 'Sound off' }}
        </button>
      </div>
      <p v-if="tradeMsg" class="trade-msg">{{ tradeMsg }}</p>
    </header>

    <div v-if="showConnect" class="modal-backdrop" @click.self="showConnect = false">
      <div class="modal-card" role="dialog" aria-label="Connect Binance Futures">
        <div class="alerts-toolbar">
          <h2>Connect Binance Futures</h2>
          <button class="ghost" @click="showConnect = false">Close</button>
        </div>
        <p class="meta">
          Keys stay on this machine (Postgres). Create an API key with <strong>Futures</strong> enabled.
          With Auto-trade on: Market + SL + TP1 (half), then breakeven SL + TP2 on the rest.
        </p>
        <label class="field">
          <span>API Key</span>
          <input v-model="connectForm.apiKey" type="text" autocomplete="off" :placeholder="trading.apiKeyMasked || 'Binance API key'" />
        </label>
        <label class="field">
          <span>API Secret</span>
          <input v-model="connectForm.apiSecret" type="password" autocomplete="off" placeholder="Binance API secret" />
        </label>
        <div class="connect-grid">
          <label class="field">
            <span>Leverage</span>
            <input v-model.number="connectForm.leverage" type="number" min="1" max="125" step="1" />
          </label>
          <label class="field">
            <span>Risk % / trade</span>
            <input v-model.number="connectForm.riskPercentPerTrade" type="number" min="0.1" max="5" step="0.1" />
          </label>
          <label class="field">
            <span>Max notional USDT</span>
            <input v-model.number="connectForm.maxNotionalUsdt" type="number" min="5" step="5" />
          </label>
        </div>
        <label class="check">
          <input v-model="connectForm.useTestnet" type="checkbox" />
          Use Futures Testnet
        </label>
        <label class="check">
          <input v-model="connectForm.enabled" type="checkbox" />
          Enable trading
        </label>
        <label class="check">
          <input v-model="connectForm.autoTradeEnabled" type="checkbox" />
          Auto-trade: Market + SL + TP1½ then BE + TP2
        </label>
        <div class="modal-actions">
          <button class="ghost" :disabled="connectBusy" @click="saveTradingConnect">
            {{ connectBusy ? '…' : 'Save & verify' }}
          </button>
          <button class="ghost" :disabled="connectBusy || !trading.configured" @click="runTradingTest">
            Test
          </button>
          <button class="ghost danger-btn" :disabled="connectBusy || !trading.configured" @click="clearTradingConnect">
            Disconnect
          </button>
        </div>
        <p v-if="trading.availableUsdt != null" class="meta">
          Available: {{ Number(trading.availableUsdt).toFixed(2) }} USDT
          <span v-if="trading.useTestnet"> · testnet</span>
        </p>
      </div>
    </div>

    <section class="stats" aria-label="Alert summary">
      <article>
        <span>Long Alerts</span>
        <strong>{{ summary.longAlerts }}</strong>
      </article>
      <article>
        <span>Short Alerts</span>
        <strong>{{ summary.shortAlerts }}</strong>
      </article>
      <article>
        <span>
          {{
            page === 'live'
              ? 'Watching'
              : page === 'alerts'
                ? 'Unread'
                : page === 'positions'
                  ? 'Floating PnL'
                  : page === 'history'
                    ? 'Radar net'
                    : page === 'backtest'
                      ? 'Growth'
                      : 'Watchlist'
          }}
        </span>
        <strong
          :class="
            page === 'positions'
              ? pnlClass(totalFloatingPnl)
              : page === 'history'
                ? pnlClass(totalNetHistoryPnl)
                : ''
          "
        >
          {{
            page === 'live'
              ? (runtime.tradableSymbols || 0)
              : page === 'alerts'
                ? unreadCount
                : page === 'positions'
                  ? formatPnlDollars(totalFloatingPnl) + ' USDT'
                  : page === 'history'
                    ? formatPnl(totalNetHistoryPnl) + ' USDT'
                    : page === 'backtest'
                      ? formatPct(backtest.result?.growthPct)
                      : summary.watchlist
          }}
        </strong>
      </article>
    </section>

    <p v-if="loading" class="status">Loading live radar…</p>
    <p v-else-if="error" class="status error">{{ error }} · ensure API is running on :5080</p>

    <section v-if="page === 'radar'" class="board">
      <div class="table-wrap">
        <table>
          <thead>
            <tr>
              <th>Coin</th>
              <th>Signal</th>
              <th>Strategy</th>
              <th>Score</th>
              <th>Volume</th>
            </tr>
          </thead>
          <tbody>
            <tr
              v-for="row in signals"
              :key="row.id"
              :class="{ active: selected && selected.id === row.id }"
              @click="selectedId = row.id"
            >
              <td>{{ row.symbol }}</td>
              <td>
                <span class="pill" :class="sideClass(row.side)">{{ row.side }}</span>
              </td>
              <td>
                <span class="pill" :class="strategyClass(row.kind)">{{ strategyLabel(row.kind) }}</span>
              </td>
              <td>{{ row.score }}</td>
              <td>{{ row.volume }}</td>
            </tr>
            <tr v-if="!loading && !signals.length">
              <td colspan="5" class="empty">
                No signals matched yet.
                Worker phase: {{ runtime.phase || 'unknown' }} ·
                last scan candidates: {{ runtime.lastScanCandidates ?? 0 }} ·
                open Live Log to watch activity.
              </td>
            </tr>
          </tbody>
        </table>
      </div>

      <aside class="detail" v-if="selected">
        <h2>Signal detail</h2>
        <p class="meta">
          <span class="pill" :class="strategyClass(selected.kind)">{{ strategyLabel(selected.kind) }}</span>
          · {{ selected.tier }}
        </p>
        <dl>
          <div><dt>Entry</dt><dd>{{ formatPrice(selected.entry) }}</dd></div>
          <div><dt>Stop Loss</dt><dd>{{ formatPrice(selected.stopLoss) }}</dd></div>
          <div><dt>TP1</dt><dd>{{ formatPrice(selected.takeProfit1) }}</dd></div>
          <div><dt>TP2</dt><dd>{{ formatPrice(selected.takeProfit2) }}</dd></div>
          <div><dt>TP3</dt><dd>{{ formatPrice(selected.takeProfit3) }}</dd></div>
          <div><dt>TBR</dt><dd>{{ Number(selected.takerBuyRatio).toFixed(1) }}%</dd></div>
          <div><dt>OI 5m</dt><dd>{{ Number(selected.openInterestChange5mPercent).toFixed(2) }}%</dd></div>
          <div><dt>Time stop</dt><dd>{{ selected.timeStopMinutes }}m</dd></div>
          <div><dt>Result</dt><dd>
            <span class="pill" :class="outcomeClass(outcomeText(selected))">{{ outcomeText(selected) }}</span>
          </dd></div>
          <div><dt>Exit</dt><dd>{{ formatPrice(selected.exitPrice) }}</dd></div>
        </dl>
        <p class="reason">{{ selected.reason }}</p>
      </aside>
    </section>

    <section v-else-if="page === 'live'" class="board live-board-split">
      <div class="table-wrap">
        <div class="alerts-toolbar">
          <h2>Live activity</h2>
          <span class="meta">auto-refresh 5s</span>
        </div>
        <div class="status-grid">
          <div><span>Engine</span><strong>{{ engineRunning ? 'running' : 'stopped' }}</strong></div>
          <div><span>Healthy</span><strong>{{ runtime.healthy ? 'yes' : 'no' }}</strong></div>
          <div><span>Phase</span><strong>{{ runtime.phase || '—' }}</strong></div>
          <div><span>Symbols</span><strong>{{ universe.length || runtime.tradableSymbols || 0 }}</strong></div>
          <div><span>Data ready</span><strong>{{ runtime.lastScanSnapshots ?? 0 }}/{{ runtime.lastScanSymbols ?? 0 }}</strong></div>
          <div><span>Setups</span><strong>{{ runtime.lastScanCandidates ?? 0 }}</strong></div>
          <div><span>Alerts last scan</span><strong>{{ runtime.lastScanAlerts ?? 0 }}</strong></div>
          <div><span>Cooldown block</span><strong>{{ runtime.lastScanCooldownBlocked ?? 0 }}</strong></div>
          <div><span>Candles DB</span><strong>{{ runtime.db?.candles ?? 0 }}</strong></div>
          <div><span>OI snapshots</span><strong>{{ runtime.db?.openInterest ?? 0 }}</strong></div>
          <div><span>Last scan</span><strong>{{ formatTime(runtime.lastScanAt) }}</strong></div>
          <div><span>Heartbeat</span><strong>{{ formatTime(runtime.lastHeartbeatAt) }}</strong></div>
        </div>
        <p v-if="runtime.lastScanSummary || runtime.detail" class="scan-summary">
          {{ runtime.lastScanSummary || runtime.detail }}
        </p>

        <div class="alerts-toolbar">
          <h2>Watched coins</h2>
          <span class="meta">{{ filteredUniverse.length }}/{{ universe.length }} · click a coin</span>
        </div>
        <input
          v-model="coinQuery"
          class="coin-search"
          type="search"
          placeholder="Search symbol… e.g. PEPE"
        />
        <table>
          <thead>
            <tr>
              <th>Coin</th>
              <th>Price</th>
              <th>24h Volume</th>
              <th>1m Volume</th>
              <th>Spread</th>
            </tr>
          </thead>
          <tbody>
            <tr
              v-for="row in filteredUniverse"
              :key="row.symbol"
              :class="{ active: selectedCoin === row.symbol }"
              @click="openCoin(row)"
            >
              <td>{{ row.symbol }}</td>
              <td>{{ formatPrice(row.lastPrice) }}</td>
              <td>{{ formatUsd(row.quoteVolume24h) }}</td>
              <td>{{ formatUsd(row.volume1mUsd) }}</td>
              <td>{{ Number(row.spreadPercent || 0).toFixed(4) }}%</td>
            </tr>
            <tr v-if="!loading && !filteredUniverse.length">
              <td colspan="5" class="empty">No matching symbols.</td>
            </tr>
          </tbody>
        </table>

        <div class="alerts-toolbar" style="margin-top: 16px">
          <h2>Activity log</h2>
        </div>
        <div class="log-stream">
          <article v-for="row in logs" :key="row.id" :class="['log-row', row.level]">
            <time>{{ formatTime(row.createdAt) }}</time>
            <span class="src">{{ row.source }}</span>
            <p>{{ row.message }}</p>
          </article>
          <p v-if="!loading && !logs.length" class="empty">
            Waiting for worker logs… restart Worker after this update to begin streaming.
          </p>
        </div>
      </div>

      <aside class="detail coin-detail" v-if="selectedCoin">
        <h2>{{ selectedCoin }}</h2>
        <p v-if="coinLoading" class="meta">Analyzing…</p>
        <template v-else-if="coinAnalysis">
          <p class="meta">{{ regimeLabel(coinAnalysis.regime) }} · {{ coinAnalysis.confidence }}</p>
          <div class="reco" :class="recommendationClass(coinAnalysis.recommendation)">
            {{ coinAnalysis.recommendation }}
          </div>
          <dl>
            <div><dt>Long score</dt><dd>{{ coinAnalysis.longScore }}/100</dd></div>
            <div><dt>Short score</dt><dd>{{ coinAnalysis.shortScore }}/100</dd></div>
            <div><dt>Price</dt><dd>{{ formatPrice(coinAnalysis.metrics?.lastPrice) }}</dd></div>
            <div><dt>Vol 1m</dt><dd>{{ Number(coinAnalysis.metrics?.volumeRatio1m || 0).toFixed(2) }}×</dd></div>
            <div><dt>Vol 5m</dt><dd>{{ Number(coinAnalysis.metrics?.volumeRatio5m || 0).toFixed(2) }}×</dd></div>
            <div><dt>Taker buy</dt><dd>{{ Number(coinAnalysis.metrics?.takerBuyRatio || 0).toFixed(1) }}%</dd></div>
            <div><dt>Δ Price 1m</dt><dd>{{ Number(coinAnalysis.metrics?.priceChange1mPercent || 0).toFixed(2) }}%</dd></div>
            <div><dt>OI 5m</dt><dd>{{ Number(coinAnalysis.metrics?.openInterestChange5mPercent || 0).toFixed(2) }}%</dd></div>
            <div><dt>Trades ratio</dt><dd>{{ Number(coinAnalysis.metrics?.tradeCountRatio || 0).toFixed(2) }}×</dd></div>
            <div><dt>Funding</dt><dd>{{ Number(coinAnalysis.metrics?.fundingRate || 0).toFixed(6) }}</dd></div>
            <div><dt>Setup quality</dt><dd>{{ coinAnalysis.metrics?.setupQuality || '—' }}</dd></div>
            <div><dt>Retail long %</dt><dd>{{ coinAnalysis.metrics?.hasPositioning ? (Number(coinAnalysis.metrics.globalLongAccount) * 100).toFixed(1) + '%' : '—' }}</dd></div>
            <div><dt>Top trader LS</dt><dd>{{ coinAnalysis.metrics?.hasPositioning ? Number(coinAnalysis.metrics.topTraderLongShortRatio || 0).toFixed(2) : '—' }}</dd></div>
            <div><dt>Taker buy/sell</dt><dd>{{ coinAnalysis.metrics?.hasPositioning ? Number(coinAnalysis.metrics.takerBuySellRatio || 0).toFixed(2) : '—' }}</dd></div>
            <div><dt>External intel</dt><dd>{{ coinAnalysis.metrics?.externalNote || '—' }}</dd></div>
          </dl>

          <template v-if="coinAnalysis.entry != null">
            <p class="meta" style="margin-top: 14px">Suggested levels</p>
            <dl>
              <div><dt>Entry</dt><dd>{{ formatPrice(coinAnalysis.entry) }}</dd></div>
              <div><dt>Stop</dt><dd>{{ formatPrice(coinAnalysis.stopLoss) }}</dd></div>
              <div><dt>TP1</dt><dd>{{ formatPrice(coinAnalysis.takeProfit1) }}</dd></div>
              <div><dt>TP2</dt><dd>{{ formatPrice(coinAnalysis.takeProfit2) }}</dd></div>
            </dl>
          </template>

          <p class="reason">{{ coinAnalysis.summary }}</p>

          <div v-if="coinAnalysis.recentSignals?.length" class="recent-box">
            <h3>Previous Scalp · Momentum signals</h3>
            <ul>
              <li v-for="(item, idx) in coinAnalysis.recentSignals" :key="idx">
                <span class="pill" :class="sideClass(item.side)">{{ item.side }}</span>
                <span class="pill" :class="strategyClass(item.kind)">{{ strategyLabel(item.kind) }}</span>
                · {{ item.score }} · {{ formatTime(item.createdAt) }}
              </li>
            </ul>
          </div>
          <p v-else class="meta">No previous scalp alerts for this coin yet.</p>
        </template>
      </aside>
      <aside class="detail" v-else>
        <h2>Coin details</h2>
        <p class="meta">اختر عملة من الجدول لعرض توصية Scalp · Momentum الحالية.</p>
      </aside>
    </section>

    <section v-else-if="page === 'positions'" class="board">
      <div class="table-wrap">
        <div class="alerts-toolbar">
          <div class="alerts-heading">
            <h2>Open positions</h2>
            <p class="meta">
              Live from Binance Futures
              <span v-if="positionsMeta.fetchedAt"> · {{ formatTime(positionsMeta.fetchedAt) }}</span>
            </p>
          </div>
          <button class="ghost" :disabled="positionsBusy || !tradingReady" @click="refreshPositions">
            {{ positionsBusy ? '…' : 'Refresh' }}
          </button>
        </div>

        <div class="status-grid positions-summary">
          <div><span>Open</span><strong>{{ positionsMeta.openCount || 0 }}</strong></div>
          <div>
            <span>Floating PnL</span>
            <strong :class="pnlClass(totalFloatingPnl)">{{ formatPnlDollars(totalFloatingPnl) }} USDT</strong>
          </div>
          <div>
            <span>Available</span>
            <strong>
              {{
                positionsMeta.availableUsdt != null
                  ? Number(positionsMeta.availableUsdt).toFixed(2) + ' USDT'
                  : '—'
              }}
            </strong>
          </div>
          <div>
            <span>Auto-trade</span>
            <strong :class="autoTradeOn ? 'pnl-pos' : ''">{{ autoTradeOn ? 'ON' : 'off' }}</strong>
          </div>
        </div>

        <p v-if="!tradingReady" class="status">Connect Binance to load open positions.</p>
        <p v-else-if="positionsError" class="status error">{{ positionsError }}</p>
        <p v-else-if="positionsBusy && !positions.length" class="status">Loading positions…</p>

        <table>
          <thead>
            <tr>
              <th>Symbol</th>
              <th>Side</th>
              <th>Size</th>
              <th>Entry</th>
              <th>Mark</th>
              <th>Liq.</th>
              <th>Lev</th>
              <th>Notional</th>
              <th>Floating PnL</th>
              <th>ROE</th>
              <th>Margin</th>
              <th></th>
            </tr>
          </thead>
          <tbody>
            <tr v-for="row in positions" :key="row.symbol + row.positionSide + row.side">
              <td>
                {{ row.symbol }}
                <a
                  class="binance-inline"
                  :href="binanceFuturesUrl(row.symbol)"
                  target="_blank"
                  rel="noopener noreferrer"
                  title="Open on Binance Futures"
                  @click.stop
                >↗</a>
              </td>
              <td>
                <span class="pill" :class="row.side === 'LONG' ? 'long' : 'short'">
                  {{ row.side === 'LONG' ? 'Buy' : 'Sell' }}
                </span>
              </td>
              <td>{{ Math.abs(Number(row.positionAmt || 0)) }}</td>
              <td>{{ formatPrice(row.entryPrice) }}</td>
              <td>{{ formatPrice(row.markPrice) }}</td>
              <td>{{ formatPrice(row.liquidationPrice) }}</td>
              <td>{{ row.leverage }}x</td>
              <td>{{ Number(row.notional || 0).toFixed(2) }}</td>
              <td :class="pnlClass(row.unrealizedPnl)">{{ formatPnlDollars(row.unrealizedPnl) }}</td>
              <td :class="pnlClass(row.roePercent)">{{ formatPnl(row.roePercent) }}%</td>
              <td>{{ row.marginType || '—' }}</td>
              <td class="actions-cell">
                <a
                  class="ghost"
                  :href="binanceFuturesUrl(row.symbol)"
                  target="_blank"
                  rel="noopener noreferrer"
                >Chart</a>
              </td>
            </tr>
            <tr v-if="tradingReady && !positionsBusy && !positions.length && !positionsError">
              <td colspan="12" class="empty">No open positions on Binance Futures.</td>
            </tr>
          </tbody>
        </table>
      </div>
    </section>

    <section v-else-if="page === 'history'" class="board">
      <div class="table-wrap">
        <div class="alerts-toolbar">
          <div class="alerts-heading">
            <h2>Radar auto-trades</h2>
            <p class="meta">
              Only trades opened automatically by this bot
              <span v-if="historyMeta.fetchedAt"> · {{ formatTime(historyMeta.fetchedAt) }}</span>
            </p>
          </div>
          <div class="history-controls">
            <label class="field inline-field">
              <span>Days</span>
              <select v-model.number="historyDays" @change="refreshHistory">
                <option :value="1">1</option>
                <option :value="7">7</option>
                <option :value="14">14</option>
                <option :value="30">30</option>
                <option :value="90">90</option>
              </select>
            </label>
            <label class="field inline-field">
              <span>Status</span>
              <select v-model="historyStatusFilter">
                <option value="all">All</option>
                <option value="OPEN">Open</option>
                <option value="CLOSED">Closed</option>
              </select>
            </label>
            <button class="ghost" :disabled="historyBusy" @click="refreshHistory">
              {{ historyBusy ? '…' : 'Refresh' }}
            </button>
          </div>
        </div>

        <div class="status-grid positions-summary">
          <div><span>Auto trades</span><strong>{{ historyItems.length }}</strong></div>
          <div><span>Open</span><strong>{{ historyMeta.openCount || 0 }}</strong></div>
          <div><span>Closed</span><strong>{{ historyMeta.closedCount || 0 }}</strong></div>
          <div>
            <span>Realized</span>
            <strong :class="pnlClass(historyMeta.realizedPnl)">{{ formatPnl(historyMeta.realizedPnl) }}</strong>
          </div>
          <div>
            <span>Floating</span>
            <strong :class="pnlClass(historyMeta.floatingPnl)">{{ formatPnlDollars(historyMeta.floatingPnl) }}</strong>
          </div>
          <div>
            <span>Net</span>
            <strong :class="pnlClass(totalNetHistoryPnl)">{{ formatPnl(totalNetHistoryPnl) }} USDT</strong>
          </div>
        </div>

        <p v-if="historyError" class="status error">{{ historyError }}</p>
        <p v-else-if="historyBusy && !historyItems.length" class="status">Loading radar trades…</p>

        <table>
          <thead>
            <tr>
              <th>Opened</th>
              <th>Symbol</th>
              <th>Side</th>
              <th>Qty</th>
              <th>Entry</th>
              <th>SL</th>
              <th>TP1</th>
              <th>Lev</th>
              <th>Status</th>
              <th>PnL</th>
              <th>Order</th>
            </tr>
          </thead>
          <tbody>
            <tr v-for="row in filteredHistoryItems" :key="row.id">
              <td>{{ formatTime(row.openedAt) }}</td>
              <td>
                {{ row.symbol }}
                <a
                  class="binance-inline"
                  :href="binanceFuturesUrl(row.symbol)"
                  target="_blank"
                  rel="noopener noreferrer"
                  @click.stop
                >↗</a>
              </td>
              <td>
                <span class="pill" :class="row.side === 'BUY' ? 'long' : 'short'">
                  {{ row.side === 'BUY' ? 'Buy' : 'Sell' }}
                </span>
              </td>
              <td>{{ trimTrailingZeros(Number(row.quantity || 0).toFixed(6)) }}</td>
              <td>{{ formatPrice(row.entry) }}</td>
              <td>{{ formatPrice(row.stopLoss) }}</td>
              <td>{{ formatPrice(row.takeProfit) }}</td>
              <td>{{ row.leverage }}x</td>
              <td>
                <span class="pill" :class="row.status === 'OPEN' ? 'watch' : row.status === 'CLOSED' ? 'tp' : ''">
                  {{ row.status }}
                </span>
              </td>
              <td :class="pnlClass(tradePnl(row))">{{ formatPnl(tradePnl(row)) }}</td>
              <td class="meta">{{ row.entryOrderId || '—' }}</td>
            </tr>
            <tr v-if="!historyBusy && !filteredHistoryItems.length && !historyError">
              <td colspan="11" class="empty">
                {{
                  historyItems.length
                    ? 'No rows for this filter.'
                    : `No radar auto-trades in the last ${historyDays} day(s). New AUTO opens will appear here.`
                }}
              </td>
            </tr>
          </tbody>
        </table>
      </div>
    </section>

    <section v-else-if="page === 'kpi'" class="board">
      <div class="table-wrap">
        <div class="alerts-toolbar">
          <div class="alerts-heading">
            <h2>Weekly KPI</h2>
            <p class="meta">
              Auto-trades only · overall + per strategy
              <span v-if="kpiMeta.fetchedAt"> · {{ formatTime(kpiMeta.fetchedAt) }}</span>
            </p>
          </div>
          <div class="history-controls">
            <label class="field inline-field">
              <span>Days</span>
              <select v-model.number="kpiDays" @change="refreshKpi">
                <option :value="7">7</option>
                <option :value="14">14</option>
                <option :value="30">30</option>
                <option :value="90">90</option>
              </select>
            </label>
            <button class="ghost" :disabled="kpiBusy" @click="refreshKpi">
              {{ kpiBusy ? '…' : 'Refresh' }}
            </button>
          </div>
        </div>

        <p v-if="kpiError" class="status error">{{ kpiError }}</p>
        <p v-else-if="kpiBusy && !kpiOverall" class="status">Loading KPI…</p>
        <p v-else-if="kpiMeta.message" class="meta" style="margin-bottom: 12px">{{ kpiMeta.message }}</p>

        <template v-if="kpiOverall">
          <div class="status-grid positions-summary kpi-grid">
            <div><span>Win Rate</span><strong>{{ fmtKpiPct(kpiOverall.winRatePct) }}</strong></div>
            <div><span>Profit Factor</span><strong>{{ fmtKpiNum(kpiOverall.profitFactor) }}</strong></div>
            <div><span>Average R</span><strong :class="pnlClass(kpiOverall.averageR)">{{ fmtKpiNum(kpiOverall.averageR, 3) }}</strong></div>
            <div><span>Expectancy</span><strong :class="pnlClass(kpiOverall.expectancyUsdt)">{{ formatPnl(kpiOverall.expectancyUsdt) }} / {{ fmtKpiNum(kpiOverall.expectancyR, 3) }}R</strong></div>
            <div><span>Max Drawdown</span><strong class="pnl-neg">{{ formatPnlDollars(kpiOverall.maxDrawdownUsdt) }} ({{ fmtKpiPct(kpiOverall.maxDrawdownPct) }})</strong></div>
            <div><span>Net PnL</span><strong :class="pnlClass(kpiOverall.netPnl)">{{ formatPnl(kpiOverall.netPnl) }}</strong></div>
            <div><span>Slippage</span><strong>{{ kpiOverall.slippageSamples ? fmtKpiPct(kpiOverall.slippagePctAvg) : 'n/a' }}</strong></div>
            <div><span>Protection Fail</span><strong>{{ fmtKpiPct(kpiOverall.protectionFailurePct) }}</strong></div>
            <div><span>TP1 Conversion</span><strong>{{ fmtKpiPct(kpiOverall.tp1ConversionPct) }}</strong></div>
            <div><span>BE Exit Rate</span><strong>{{ fmtKpiPct(kpiOverall.beExitRatePct) }}</strong></div>
          </div>

          <h3 style="margin: 18px 0 8px; font-size: 1rem">By strategy</h3>
          <table>
            <thead>
              <tr>
                <th>Strategy</th>
                <th>Trades</th>
                <th>WR%</th>
                <th>PF</th>
                <th>Avg R</th>
                <th>Expectancy</th>
                <th>Max DD</th>
                <th>Net</th>
                <th>Slip%</th>
                <th>ProtFail%</th>
                <th>TP1%</th>
                <th>BE%</th>
              </tr>
            </thead>
            <tbody>
              <tr v-for="row in kpiByStrategy" :key="row.strategy">
                <td>{{ row.strategy }}</td>
                <td>{{ row.closedTrades }}/{{ row.trades }}</td>
                <td>{{ fmtKpiPct(row.winRatePct) }}</td>
                <td>{{ fmtKpiNum(row.profitFactor) }}</td>
                <td :class="pnlClass(row.averageR)">{{ fmtKpiNum(row.averageR, 3) }}</td>
                <td :class="pnlClass(row.expectancyUsdt)">{{ formatPnl(row.expectancyUsdt) }}</td>
                <td class="pnl-neg">{{ formatPnlDollars(row.maxDrawdownUsdt) }}</td>
                <td :class="pnlClass(row.netPnl)">{{ formatPnl(row.netPnl) }}</td>
                <td>{{ row.slippageSamples ? fmtKpiPct(row.slippagePctAvg) : '—' }}</td>
                <td>{{ fmtKpiPct(row.protectionFailurePct) }}</td>
                <td>{{ fmtKpiPct(row.tp1ConversionPct) }}</td>
                <td>{{ fmtKpiPct(row.beExitRatePct) }}</td>
              </tr>
              <tr v-if="!kpiByStrategy.length">
                <td colspan="12" class="empty">No strategy buckets yet — wait for AUTO trades.</td>
              </tr>
            </tbody>
          </table>
        </template>
      </div>
    </section>

    <section v-else-if="page === 'backtest'" class="board live-board-split">
      <div class="table-wrap">
        <div class="alerts-toolbar">
          <h2>Filter backtest</h2>
          <span class="meta">uses current Radar filters · ~2–5 min</span>
        </div>
        <p class="meta" style="margin-bottom: 12px">
          شغّل المحاكاة بعد أي تعديل على الفلاتر للتأكد إن النتيجة ما زالت مقبولة قبل الاعتماد على الإشارات الحية.
        </p>

        <div class="bt-form">
          <label>Days <input v-model.number="backtestForm.days" type="number" min="7" max="45" /></label>
          <label>Symbols <input v-model.number="backtestForm.symbolCount" type="number" min="5" max="40" /></label>
          <label>Capital $ <input v-model.number="backtestForm.capital" type="number" min="100" step="100" /></label>
          <label>Leverage <input v-model.number="backtestForm.leverage" type="number" min="1" max="20" step="0.5" /></label>
          <label>Vol 1m ≥ <input v-model.number="backtestForm.volumeRatio1mMin" type="number" step="0.1" /></label>
          <label>Vol 5m ≥ <input v-model.number="backtestForm.volumeRatio5mMin" type="number" step="0.1" /></label>
          <label>TBR Long ≥ <input v-model.number="backtestForm.takerBuyRatioLongMin" type="number" step="1" /></label>
          <label>TBR Short ≤ <input v-model.number="backtestForm.takerBuyRatioShortMax" type="number" step="1" /></label>
          <label>OI 5m ≥ <input v-model.number="backtestForm.openInterestChange5mMin" type="number" step="0.1" /></label>
          <label>Trades ≥ <input v-model.number="backtestForm.tradeCountRatioMin" type="number" step="0.1" /></label>
          <label>Min score <input v-model.number="backtestForm.minScoreToAlert" type="number" min="40" max="95" /></label>
          <label>Time stop m <input v-model.number="backtestForm.timeStopMinutes" type="number" min="5" max="60" /></label>
          <label>Risk % <input v-model.number="backtestForm.riskPercentPerTrade" type="number" step="0.1" /></label>
        </div>

        <div class="alerts-toolbar" style="margin-top: 12px">
          <button class="ghost" :disabled="backtestBusy || backtest.state === 'running'" @click="startBacktest">
            {{ backtest.state === 'running' ? 'Running…' : 'Run backtest' }}
          </button>
          <span class="meta">{{ backtest.progress || backtestMsg || 'Idle' }}</span>
        </div>
        <p v-if="backtest.error" class="status error">{{ backtest.error }}</p>

        <div v-if="backtest.result" class="status-grid" style="margin-top: 16px">
          <div><span>Start</span><strong>{{ formatMoney(backtest.result.startEquity) }}</strong></div>
          <div><span>End</span><strong>{{ formatMoney(backtest.result.endEquity) }}</strong></div>
          <div><span>Growth</span><strong>{{ formatPct(backtest.result.growthPct) }}</strong></div>
          <div><span>Max DD</span><strong>{{ formatPct(backtest.result.maxDrawdownPct) }}</strong></div>
          <div><span>Trades</span><strong>{{ backtest.result.trades }}</strong></div>
          <div><span>Win rate</span><strong>{{ formatPct(backtest.result.winRatePct) }}</strong></div>
          <div><span>Profit factor</span><strong>{{ Number(backtest.result.profitFactor || 0).toFixed(2) }}</strong></div>
          <div><span>Avg R</span><strong>{{ Number(backtest.result.avgR || 0).toFixed(2) }}</strong></div>
        </div>

        <div class="alerts-toolbar" style="margin-top: 16px">
          <h2>Recent simulated trades</h2>
        </div>
        <table>
          <thead>
            <tr>
              <th>Symbol</th>
              <th>Side</th>
              <th>Result</th>
              <th>PnL</th>
              <th>R</th>
            </tr>
          </thead>
          <tbody>
            <tr v-for="(row, i) in (backtest.result?.tradeList || []).slice(0, 40)" :key="i">
              <td>{{ row.symbol }}</td>
              <td><span class="pill" :class="sideClass(row.side)">{{ row.side }}</span></td>
              <td><span class="pill" :class="outcomeClass(row.reason)">{{ row.reason }}</span></td>
              <td>{{ formatMoney(row.pnl) }}</td>
              <td>{{ Number(row.pnlR || 0).toFixed(2) }}</td>
            </tr>
            <tr v-if="!(backtest.result?.tradeList || []).length">
              <td colspan="5" class="empty">No trades yet — run a backtest after changing filters.</td>
            </tr>
          </tbody>
        </table>
      </div>

      <aside class="detail">
        <h2>How it works</h2>
        <p class="meta">Paper sim on Binance public {{ backtestForm.interval }} history</p>
        <dl>
          <div><dt>Capital</dt><dd>{{ formatMoney(backtestForm.capital) }}</dd></div>
          <div><dt>Leverage</dt><dd>{{ backtestForm.leverage }}×</dd></div>
          <div><dt>Symbols</dt><dd>{{ backtestForm.symbolCount }} mid-caps</dd></div>
          <div><dt>Days</dt><dd>{{ backtestForm.days }}</dd></div>
          <div><dt>Exit</dt><dd>TP2 / SL / TIME</dd></div>
        </dl>
        <p class="reason">
          الفلاتر هنا تُطبَّق مباشرة على محرك الإشارات نفسه. بعد تعديل Vol / TBR / OI / Score اضغط Run وتأكد من النمو والدروب داون قبل الاعتماد على Alerts الحية.
        </p>
        <p v-if="backtest.result?.periodStart" class="meta" style="margin-top: 12px">
          Last run: {{ formatTime(backtest.result.periodStart) }} → {{ formatTime(backtest.result.periodEnd) }}
        </p>
      </aside>
    </section>

    <section v-else class="board">
      <div class="table-wrap">
        <div class="alerts-toolbar">
          <div class="alerts-heading">
            <h2>Notifications</h2>
            <div class="strategy-tabs" role="tablist" aria-label="Strategy filter">
              <button
                v-for="tab in alertStrategyTabs"
                :key="tab.id"
                type="button"
                role="tab"
                :class="{ active: alertStrategyTab === tab.id }"
                :aria-selected="alertStrategyTab === tab.id"
                @click="setAlertStrategyTab(tab.id)"
              >
                {{ tab.label }}
                <span class="tab-count">{{ alertStrategyCounts[tab.id] || 0 }}</span>
              </button>
            </div>
          </div>
          <button class="ghost" :disabled="!unreadCount" @click="readAll">Mark all read</button>
        </div>
        <table>
          <thead>
            <tr>
              <th>Time</th>
              <th>Alert</th>
              <th>Side</th>
              <th>Strategy</th>
              <th>Score</th>
              <th>Result</th>
              <th>Status</th>
              <th></th>
            </tr>
          </thead>
          <tbody>
            <tr
              v-for="row in filteredNotifications"
              :key="row.id"
              :class="{ active: selectedNotification && selectedNotification.id === row.id, unread: !row.isRead }"
              @click="openNotification(row)"
            >
              <td>{{ formatTime(row.createdAt) }}</td>
              <td>
                {{ row.symbol }}
                <span v-if="row.isResult" class="meta"> · result</span>
                <a
                  class="binance-inline"
                  :href="binanceFuturesUrl(row.symbol)"
                  target="_blank"
                  rel="noopener noreferrer"
                  title="Open on Binance Futures"
                  @click.stop
                >↗</a>
              </td>
              <td>
                <span class="pill" :class="sideClass(row.side)">{{ sideTradeLabel(row.side) }}</span>
              </td>
              <td>
                <span class="pill" :class="strategyClass(row.kind)">{{ strategyLabel(row.kind) }}</span>
              </td>
              <td>{{ row.score }}</td>
              <td>
                <span class="pill" :class="outcomeClass(outcomeText(row))">{{ outcomeText(row) }}</span>
              </td>
              <td>{{ row.isRead ? 'Read' : 'New' }}</td>
              <td class="actions-cell">
                <button
                  class="ghost danger-btn"
                  title="Remove from Alerts"
                  @click="removeNotification(row, $event)"
                >
                  Delete
                </button>
              </td>
            </tr>
            <tr v-if="!loading && !filteredNotifications.length">
              <td colspan="8" class="empty">
                {{ notifications.length ? 'No alerts for this strategy.' : 'No alerts yet. Strong signals (score ≥ 65) appear here.' }}
              </td>
            </tr>
          </tbody>
        </table>
      </div>

      <aside class="detail" v-if="selectedNotification">
        <div class="alerts-toolbar">
          <h2>{{ selectedNotification.title }}</h2>
          <button class="ghost danger-btn" @click="removeNotification(selectedNotification, $event)">
            Delete
          </button>
        </div>
        <p class="meta">{{ selectedNotification.tier }} · {{ formatTime(selectedNotification.createdAt) }}</p>
        <div class="reco" :class="sideClass(selectedNotification.side)">
          {{ sideTradeLabel(selectedNotification.side) }}
        </div>
        <div class="reco" :class="strategyClass(selectedNotification.kind)">
          {{ strategyLabel(selectedNotification.kind) }}
        </div>
        <div class="reco" :class="outcomeClass(outcomeText(selectedNotification))">
          {{ outcomeText(selectedNotification) }}
        </div>
        <a
          class="binance-link"
          :href="binanceFuturesUrl(selectedNotification.symbol)"
          target="_blank"
          rel="noopener noreferrer"
        >
          Chart {{ selectedNotification.symbol }} on Binance Futures
        </a>
        <dl>
          <div><dt>Side</dt><dd>{{ sideTradeLabel(selectedNotification.side) }} ({{ selectedNotification.side }})</dd></div>
          <div><dt>Strategy</dt><dd>{{ strategyLabel(selectedNotification.kind) }}</dd></div>
          <div><dt>Kind</dt><dd>{{ selectedNotification.kind }}</dd></div>
          <div><dt>Entry</dt><dd>{{ formatPrice(selectedNotification.entry) }}</dd></div>
          <div><dt>Stop Loss</dt><dd>{{ formatPrice(selectedNotification.stopLoss) }}</dd></div>
          <div><dt>TP1</dt><dd>{{ formatPrice(selectedNotification.takeProfit1) }}</dd></div>
          <div><dt>TP2</dt><dd>{{ formatPrice(selectedNotification.takeProfit2) }}</dd></div>
          <div><dt>TP3</dt><dd>{{ formatPrice(selectedNotification.takeProfit3) }}</dd></div>
          <div><dt>Exit</dt><dd>{{ formatPrice(selectedNotification.exitPrice) }}</dd></div>
          <div><dt>Resolved</dt><dd>{{ formatTime(selectedNotification.resolvedAt) }}</dd></div>
          <div><dt>Score</dt><dd>{{ selectedNotification.score }}/100</dd></div>
        </dl>
        <p class="reason">{{ selectedNotification.body }}</p>
      </aside>
    </section>
  </div>
</template>

<style scoped>
.hero {
  margin-bottom: 28px;
  animation: rise 0.7s ease both;
}

.hero-top {
  display: flex;
  justify-content: space-between;
  gap: 16px;
  align-items: flex-start;
  flex-wrap: wrap;
}

.eyebrow {
  color: var(--accent);
  text-transform: uppercase;
  font-size: 0.78rem;
  letter-spacing: 0.14em;
  margin: 0 0 8px;
}

h1 {
  font-size: clamp(2.4rem, 5vw, 3.6rem);
  font-weight: 700;
}

.lede {
  max-width: 42rem;
  color: var(--muted);
  margin: 10px 0 0;
}

.worker-bar {
  display: flex;
  flex-wrap: wrap;
  align-items: center;
  gap: 12px;
  margin-top: 12px;
}

.worker-line {
  margin: 0;
  color: var(--watch);
  font-size: 0.92rem;
}

.worker-line.ok {
  color: var(--long);
}

.worker-line.paused {
  color: var(--short);
}

.engine-btn.stop {
  color: var(--short);
  border-color: rgba(255, 107, 107, 0.45);
}

.engine-btn.start {
  color: var(--long);
  border-color: rgba(47, 214, 123, 0.45);
}

.trade-connect-btn.connected {
  border-color: rgba(47, 214, 123, 0.4);
  color: var(--long);
}

.auto-trade-btn.on {
  border-color: rgba(255, 176, 32, 0.55);
  color: #ffb020;
  font-weight: 600;
}

.positions-summary {
  margin-bottom: 14px;
}

.kpi-grid {
  grid-template-columns: repeat(5, minmax(0, 1fr));
}

@media (max-width: 1100px) {
  .kpi-grid {
    grid-template-columns: repeat(3, minmax(0, 1fr));
  }
}

@media (max-width: 700px) {
  .kpi-grid {
    grid-template-columns: repeat(2, minmax(0, 1fr));
  }
}

.pnl-pos {
  color: var(--long);
}

.pnl-neg {
  color: var(--short);
}

.history-controls {
  display: flex;
  flex-wrap: wrap;
  align-items: end;
  gap: 10px;
}

.inline-field {
  min-width: 110px;
}

.inline-field select {
  background: rgba(0, 0, 0, 0.35);
  border: 1px solid rgba(255, 255, 255, 0.12);
  border-radius: 8px;
  color: inherit;
  padding: 8px 10px;
}

.sound-btn.muted {
  color: var(--muted);
  border-color: rgba(255, 255, 255, 0.12);
}

.scan-summary {
  margin: 10px 0 0;
  padding: 10px 12px;
  border-radius: 10px;
  background: rgba(255, 255, 255, 0.04);
  color: var(--muted);
  font-size: 0.9rem;
  line-height: 1.45;
}

.trade-msg {
  margin: 8px 0 0;
  color: var(--accent);
  font-size: 0.9rem;
}

.modal-backdrop {
  position: fixed;
  inset: 0;
  z-index: 40;
  background: rgba(5, 7, 12, 0.72);
  display: grid;
  place-items: center;
  padding: 16px;
}

.modal-card {
  width: min(520px, 100%);
  background: var(--panel, #121821);
  border: 1px solid rgba(120, 180, 255, 0.25);
  border-radius: 14px;
  padding: 18px 18px 16px;
  display: grid;
  gap: 12px;
}

.modal-card h2 {
  margin: 0;
  font-size: 1.15rem;
}

.field {
  display: grid;
  gap: 6px;
  font-size: 0.85rem;
  color: var(--muted);
}

.field input {
  background: rgba(0, 0, 0, 0.35);
  border: 1px solid rgba(255, 255, 255, 0.12);
  border-radius: 8px;
  color: inherit;
  padding: 8px 10px;
}

.connect-grid {
  display: grid;
  grid-template-columns: repeat(3, minmax(0, 1fr));
  gap: 10px;
}

.check {
  display: flex;
  align-items: center;
  gap: 8px;
  font-size: 0.9rem;
  color: var(--muted);
}

.modal-actions {
  display: flex;
  flex-wrap: wrap;
  gap: 8px;
}

.trade-btn {
  border-color: rgba(47, 214, 123, 0.4);
  color: var(--long);
  margin-inline-end: 6px;
}

.trade-cta {
  border: none;
  cursor: pointer;
  width: 100%;
  text-align: center;
  font: inherit;
}

.trade-cta:disabled {
  opacity: 0.6;
  cursor: wait;
}

@media (max-width: 720px) {
  .connect-grid {
    grid-template-columns: 1fr;
  }
}

.live-board {
  grid-template-columns: 1fr;
}

.live-board-split {
  grid-template-columns: 1.45fr 0.9fr;
}

.reco {
  display: inline-block;
  margin: 4px 0 14px;
  padding: 8px 14px;
  font-family: "Space Grotesk", sans-serif;
  font-size: 1.3rem;
  font-weight: 700;
  letter-spacing: 0.04em;
}

.reco.long {
  color: var(--long);
  background: rgba(47, 214, 123, 0.12);
}

.reco.short {
  color: var(--short);
  background: rgba(255, 107, 107, 0.12);
}

.reco.watch {
  color: var(--watch);
  background: rgba(240, 180, 41, 0.12);
}

.reco.wait {
  color: var(--muted);
  background: rgba(140, 180, 210, 0.1);
}

.reco.tp {
  color: var(--long);
  background: rgba(47, 214, 123, 0.12);
}

.reco.stop {
  color: var(--short);
  background: rgba(255, 107, 107, 0.12);
}

.reco.time {
  color: var(--watch);
  background: rgba(240, 180, 41, 0.12);
}

.reco.open {
  color: var(--muted);
  background: rgba(140, 180, 210, 0.1);
}

.binance-link {
  display: inline-block;
  margin: 0 0 14px;
  padding: 10px 14px;
  border: 1px solid rgba(240, 185, 11, 0.45);
  color: #f0b90b;
  text-decoration: none;
  font-family: "Space Grotesk", sans-serif;
  font-weight: 600;
  letter-spacing: 0.02em;
  background: rgba(240, 185, 11, 0.08);
  transition: background 0.2s ease, border-color 0.2s ease;
}

.binance-link:hover {
  background: rgba(240, 185, 11, 0.16);
  border-color: rgba(240, 185, 11, 0.75);
}

.binance-inline {
  margin-inline-start: 6px;
  color: #f0b90b;
  text-decoration: none;
  font-weight: 700;
}

.binance-inline:hover {
  text-decoration: underline;
}

.recent-box {
  margin-top: 16px;
}

.recent-box h3 {
  font-size: 0.95rem;
  margin-bottom: 8px;
}

.recent-box ul {
  list-style: none;
  padding: 0;
  margin: 0;
}

.recent-box li {
  padding: 8px 0;
  border-bottom: 1px solid var(--line);
  font-size: 0.88rem;
  color: var(--muted);
}

.coin-search {
  width: 100%;
  margin: 0 0 12px;
  padding: 10px 12px;
  border: 1px solid var(--line);
  background: rgba(10, 21, 32, 0.7);
  color: var(--text);
  font: inherit;
}

.bt-form {
  display: grid;
  grid-template-columns: repeat(4, minmax(0, 1fr));
  gap: 10px;
}

.bt-form label {
  display: flex;
  flex-direction: column;
  gap: 6px;
  color: var(--muted);
  font-size: 0.78rem;
}

.bt-form input {
  padding: 8px 10px;
  border: 1px solid var(--line);
  background: rgba(10, 21, 32, 0.7);
  color: var(--text);
  font: inherit;
}

@media (max-width: 900px) {
  .bt-form {
    grid-template-columns: 1fr 1fr;
  }
}

.status-grid {
  display: grid;
  grid-template-columns: repeat(4, minmax(0, 1fr));
  gap: 10px;
  margin-bottom: 14px;
}

.status-grid div {
  border: 1px solid var(--line);
  padding: 10px;
  background: rgba(10, 21, 32, 0.55);
}

.status-grid span {
  display: block;
  color: var(--muted);
  font-size: 0.75rem;
}

.status-grid strong {
  display: block;
  margin-top: 4px;
  font-family: "Space Grotesk", sans-serif;
}

.log-stream {
  max-height: 520px;
  overflow: auto;
  border: 1px solid var(--line);
}

.log-row {
  display: grid;
  grid-template-columns: 170px 90px 1fr;
  gap: 10px;
  padding: 10px 12px;
  border-bottom: 1px solid var(--line);
  font-size: 0.9rem;
}

.log-row time,
.log-row .src {
  color: var(--muted);
}

.log-row p {
  margin: 0;
}

.log-row.warn {
  background: rgba(240, 180, 41, 0.08);
}

.log-row.error {
  background: rgba(255, 107, 107, 0.1);
}

@media (max-width: 860px) {
  .status-grid {
    grid-template-columns: 1fr 1fr;
  }

  .log-row {
    grid-template-columns: 1fr;
  }
}

.tabs {
  display: flex;
  gap: 8px;
}

.tabs button,
.ghost {
  border: 1px solid var(--line);
  background: rgba(19, 37, 54, 0.9);
  color: var(--text);
  padding: 10px 14px;
  cursor: pointer;
}

.tabs button.active {
  border-color: rgba(76, 201, 240, 0.55);
  box-shadow: 0 0 0 1px var(--glow) inset;
}

.badge {
  display: inline-block;
  margin-inline-start: 8px;
  min-width: 1.4rem;
  padding: 1px 6px;
  background: rgba(255, 107, 107, 0.2);
  color: var(--short);
  font-size: 0.75rem;
  font-weight: 700;
}

.stats {
  display: grid;
  grid-template-columns: repeat(3, minmax(0, 1fr));
  gap: 12px;
  margin-bottom: 22px;
  animation: rise 0.8s ease both;
}

.stats article {
  background: linear-gradient(180deg, rgba(19, 37, 54, 0.95), rgba(10, 21, 32, 0.9));
  border: 1px solid var(--line);
  padding: 16px 18px;
  box-shadow: 0 0 0 1px var(--glow) inset;
}

.stats span {
  display: block;
  color: var(--muted);
  font-size: 0.85rem;
}

.stats strong {
  font-family: "Space Grotesk", sans-serif;
  font-size: 2rem;
  display: block;
  margin-top: 6px;
}

.board {
  display: grid;
  grid-template-columns: 1.4fr 0.9fr;
  gap: 16px;
  animation: rise 0.95s ease both;
}

.table-wrap,
.detail {
  background: var(--panel);
  border: 1px solid var(--line);
  padding: 12px;
}

.alerts-toolbar {
  display: flex;
  justify-content: space-between;
  align-items: center;
  gap: 12px;
  margin-bottom: 8px;
}

.alerts-toolbar h2 {
  font-size: 1.05rem;
  margin: 0;
}

.alerts-heading {
  display: flex;
  flex-wrap: wrap;
  align-items: center;
  gap: 12px;
  min-width: 0;
}

.strategy-tabs {
  display: flex;
  flex-wrap: wrap;
  gap: 6px;
}

.strategy-tabs button {
  border: 1px solid var(--line);
  background: rgba(19, 37, 54, 0.9);
  color: var(--muted);
  padding: 6px 10px;
  cursor: pointer;
  font-size: 0.78rem;
}

.strategy-tabs button.active {
  color: var(--text);
  border-color: rgba(76, 201, 240, 0.55);
  box-shadow: 0 0 0 1px var(--glow) inset;
}

.strategy-tabs .tab-count {
  margin-inline-start: 6px;
  color: var(--muted);
  font-weight: 600;
}

.strategy-tabs button.active .tab-count {
  color: var(--accent);
}

.ghost:disabled {
  opacity: 0.45;
  cursor: not-allowed;
}

.actions-cell {
  width: 1%;
  white-space: nowrap;
  text-align: end;
}

.danger-btn {
  padding: 6px 10px;
  font-size: 0.78rem;
  color: var(--short);
  border-color: rgba(255, 107, 107, 0.45);
}

.danger-btn:hover {
  background: rgba(255, 107, 107, 0.12);
}

table {
  width: 100%;
  border-collapse: collapse;
}

th,
td {
  text-align: left;
  padding: 12px 10px;
  border-bottom: 1px solid var(--line);
  font-size: 0.95rem;
}

th {
  color: var(--muted);
  font-weight: 500;
}

tbody tr {
  cursor: pointer;
  transition: background 0.2s ease, transform 0.2s ease;
}

tbody tr:hover,
tbody tr.active {
  background: rgba(76, 201, 240, 0.08);
}

tbody tr.unread {
  background: rgba(240, 180, 41, 0.08);
}

.pill {
  display: inline-block;
  min-width: 64px;
  text-align: center;
  padding: 4px 8px;
  font-size: 0.78rem;
  font-weight: 600;
  letter-spacing: 0.04em;
}

.pill.long {
  color: var(--long);
  background: rgba(47, 214, 123, 0.12);
}

.pill.short {
  color: var(--short);
  background: rgba(255, 107, 107, 0.12);
}

.pill.tp {
  color: var(--long);
  background: rgba(47, 214, 123, 0.14);
}

.pill.stop {
  color: var(--short);
  background: rgba(255, 107, 107, 0.14);
}

.pill.time {
  color: var(--watch);
  background: rgba(240, 180, 41, 0.14);
}

.pill.open {
  color: var(--muted);
  background: rgba(140, 180, 210, 0.12);
}

.pill.pump {
  color: var(--long);
  background: rgba(47, 214, 123, 0.14);
}

.pill.dump {
  color: var(--short);
  background: rgba(255, 107, 107, 0.14);
}

.pill.scalp {
  color: #4cc9f0;
  background: rgba(76, 201, 240, 0.14);
}

.pill.failedRally {
  color: #ff8fab;
  background: rgba(255, 143, 171, 0.14);
}

.pill.cascade {
  color: #fb8500;
  background: rgba(251, 133, 0, 0.14);
}

.pill.crowded {
  color: #e9c46a;
  background: rgba(233, 196, 106, 0.16);
}

.pill.trend {
  color: #90be6d;
  background: rgba(144, 190, 109, 0.16);
}

.pill.squeeze {
  color: var(--watch);
  background: rgba(240, 180, 41, 0.14);
}

.reco.pump {
  color: var(--long);
  background: rgba(47, 214, 123, 0.12);
}

.reco.dump {
  color: var(--short);
  background: rgba(255, 107, 107, 0.12);
}

.reco.scalp {
  color: #4cc9f0;
  background: rgba(76, 201, 240, 0.12);
}

.reco.failedRally {
  color: #ff8fab;
  background: rgba(255, 143, 171, 0.12);
}

.reco.cascade {
  color: #fb8500;
  background: rgba(251, 133, 0, 0.12);
}

.reco.crowded {
  color: #e9c46a;
  background: rgba(233, 196, 106, 0.14);
}

.reco.squeeze {
  color: var(--watch);
  background: rgba(240, 180, 41, 0.12);
}

.pill.watch {
  color: var(--watch);
  background: rgba(240, 180, 41, 0.12);
}

.detail h2 {
  font-size: 1.2rem;
}

.meta {
  color: var(--muted);
  margin: 6px 0 16px;
}

dl {
  display: grid;
  grid-template-columns: 1fr 1fr;
  gap: 10px 14px;
  margin: 0;
}

dt {
  color: var(--muted);
  font-size: 0.78rem;
}

dd {
  margin: 2px 0 0;
  font-family: "Space Grotesk", sans-serif;
  font-size: 1.05rem;
}

.reason {
  margin-top: 18px;
  color: var(--muted);
  font-size: 0.9rem;
}

.status {
  color: var(--muted);
  margin-bottom: 14px;
}

.status.error {
  color: var(--short);
}

.empty {
  color: var(--muted);
  text-align: center;
}

@keyframes rise {
  from {
    opacity: 0;
    transform: translateY(10px);
  }
  to {
    opacity: 1;
    transform: translateY(0);
  }
}

@media (max-width: 860px) {
  .stats,
  .board,
  .live-board-split {
    grid-template-columns: 1fr;
  }
}
</style>

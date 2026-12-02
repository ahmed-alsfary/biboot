<script setup>
import { computed, onMounted, onUnmounted, ref } from 'vue'
import {
  fetchBacktestFilters,
  fetchBacktestStatus,
  fetchLogs,
  fetchNotifications,
  fetchSignals,
  fetchStatus,
  fetchSummary,
  fetchSymbolAnalysis,
  fetchUniverse,
  markAllNotificationsRead,
  markNotificationRead,
  runBacktest
} from './api/client'

const page = ref('live')
const summary = ref({ longAlerts: 0, shortAlerts: 0, watchlist: 0, unreadNotifications: 0 })
const signals = ref([])
const notifications = ref([])
const universe = ref([])
const logs = ref([])
const runtime = ref({
  healthy: false,
  phase: 'unknown',
  detail: '',
  tradableSymbols: 0,
  lastScanCandidates: 0,
  db: { candles: 0, openInterest: 0, signals: 0, tradable: 0 }
})
const selectedId = ref(null)
const selectedNotificationId = ref(null)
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
let timer
let backtestTimer

const filteredUniverse = computed(() => {
  const q = coinQuery.value.trim().toUpperCase()
  if (!q) return universe.value
  return universe.value.filter((row) => String(row.symbol || '').toUpperCase().includes(q))
})

const selected = computed(() =>
  signals.value.find((s) => s.id === selectedId.value) || signals.value[0] || null
)

const selectedNotification = computed(() =>
  notifications.value.find((n) => n.id === selectedNotificationId.value) || notifications.value[0] || null
)

const unreadCount = computed(() => summary.value.unreadNotifications || 0)

const workerLabel = computed(() => {
  if (!runtime.value.healthy) return 'Worker offline / warming up'
  return runtime.value.phase || 'running'
})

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
    if (!selectedId.value && signalData.length) {
      selectedId.value = signalData[0].id
    }
    if (!selectedNotificationId.value && notificationData.length) {
      selectedNotificationId.value = notificationData[0].id
    }
    error.value = ''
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
    PUMP: 'Pump',
    DUMP: 'Dump',
    EARLY_PUMP_BIAS: 'Early pump bias',
    EARLY_DUMP_BIAS: 'Early dump bias',
    PUMP_WATCH: 'Pump watch',
    DUMP_WATCH: 'Dump watch',
    SHORT_SQUEEZE: 'Short squeeze',
    LONG_SQUEEZE: 'Long squeeze',
    NEUTRAL: 'Neutral',
    INSUFFICIENT_DATA: 'Collecting data',
    ERROR: 'Error'
  }
  return map[value] || value || '—'
}

function sideClass(side) {
  const value = (side || '').toUpperCase()
  if (value === 'LONG') return 'long'
  if (value === 'SHORT') return 'short'
  return 'watch'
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
  if (value == null) return '—'
  const n = Number(value)
  if (n >= 100) return n.toFixed(2)
  if (n >= 1) return n.toFixed(4)
  return n.toFixed(6)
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

onMounted(async () => {
  await refresh()
  await loadBacktest()
  timer = setInterval(refresh, 5000)
})

onUnmounted(() => {
  if (timer) clearInterval(timer)
  if (backtestTimer) clearInterval(backtestTimer)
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
          <button :class="{ active: page === 'live' }" @click="page = 'live'">Live Log</button>
          <button :class="{ active: page === 'radar' }" @click="page = 'radar'">Radar</button>
          <button :class="{ active: page === 'alerts' }" @click="page = 'alerts'">
            Alerts
            <span v-if="unreadCount" class="badge">{{ unreadCount }}</span>
          </button>
          <button :class="{ active: page === 'backtest' }" @click="page = 'backtest'">Backtest</button>
        </nav>
      </div>
      <p class="lede">
        Early pump, dump, and squeeze detection before coins hit the top movers board.
      </p>
      <p class="worker-line" :class="{ ok: runtime.healthy }">
        {{ workerLabel }}
        <span v-if="runtime.detail"> · {{ runtime.detail }}</span>
      </p>
    </header>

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
                : page === 'backtest'
                  ? 'Growth'
                  : 'Watchlist'
          }}
        </span>
        <strong>
          {{
            page === 'live'
              ? (runtime.tradableSymbols || 0)
              : page === 'alerts'
                ? unreadCount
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
              <td>{{ row.score }}</td>
              <td>{{ row.volume }}</td>
            </tr>
            <tr v-if="!loading && !signals.length">
              <td colspan="4" class="empty">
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
        <p class="meta">{{ selected.kind }} · {{ selected.tier }}</p>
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
          <div><span>Healthy</span><strong>{{ runtime.healthy ? 'yes' : 'no' }}</strong></div>
          <div><span>Phase</span><strong>{{ runtime.phase || '—' }}</strong></div>
          <div><span>Symbols</span><strong>{{ universe.length || runtime.tradableSymbols || 0 }}</strong></div>
          <div><span>Last scan hits</span><strong>{{ runtime.lastScanCandidates ?? 0 }}</strong></div>
          <div><span>Candles DB</span><strong>{{ runtime.db?.candles ?? 0 }}</strong></div>
          <div><span>OI snapshots</span><strong>{{ runtime.db?.openInterest ?? 0 }}</strong></div>
          <div><span>Last scan</span><strong>{{ formatTime(runtime.lastScanAt) }}</strong></div>
          <div><span>Heartbeat</span><strong>{{ formatTime(runtime.lastHeartbeatAt) }}</strong></div>
        </div>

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
            <h3>Previous pump / dump signals</h3>
            <ul>
              <li v-for="(item, idx) in coinAnalysis.recentSignals" :key="idx">
                <span class="pill" :class="sideClass(item.side)">{{ item.side }}</span>
                {{ item.kind }} · {{ item.score }} · {{ formatTime(item.createdAt) }}
              </li>
            </ul>
          </div>
          <p v-else class="meta">No previous stored pump/dump alerts for this coin yet.</p>
        </template>
      </aside>
      <aside class="detail" v-else>
        <h2>Coin details</h2>
        <p class="meta">اختر عملة من الجدول لعرض التوصية الحالية وحالة الـ pump/dump.</p>
      </aside>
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
          <h2>Notifications</h2>
          <button class="ghost" :disabled="!unreadCount" @click="readAll">Mark all read</button>
        </div>
        <table>
          <thead>
            <tr>
              <th>Time</th>
              <th>Alert</th>
              <th>Score</th>
              <th>Result</th>
              <th>Status</th>
            </tr>
          </thead>
          <tbody>
            <tr
              v-for="row in notifications"
              :key="row.id"
              :class="{ active: selectedNotification && selectedNotification.id === row.id, unread: !row.isRead }"
              @click="openNotification(row)"
            >
              <td>{{ formatTime(row.createdAt) }}</td>
              <td>
                <span class="pill" :class="sideClass(row.side)">{{ row.side }}</span>
                {{ row.symbol }}
                <span v-if="row.isResult" class="meta"> · result</span>
              </td>
              <td>{{ row.score }}</td>
              <td>
                <span class="pill" :class="outcomeClass(outcomeText(row))">{{ outcomeText(row) }}</span>
              </td>
              <td>{{ row.isRead ? 'Read' : 'New' }}</td>
            </tr>
            <tr v-if="!loading && !notifications.length">
              <td colspan="5" class="empty">No alerts yet. Strong signals (score ≥ 65) appear here.</td>
            </tr>
          </tbody>
        </table>
      </div>

      <aside class="detail" v-if="selectedNotification">
        <h2>{{ selectedNotification.title }}</h2>
        <p class="meta">{{ selectedNotification.kind }} · {{ selectedNotification.tier }} · {{ formatTime(selectedNotification.createdAt) }}</p>
        <div class="reco" :class="outcomeClass(outcomeText(selectedNotification))">
          {{ outcomeText(selectedNotification) }}
        </div>
        <dl>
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

.worker-line {
  margin: 12px 0 0;
  color: var(--watch);
  font-size: 0.92rem;
}

.worker-line.ok {
  color: var(--long);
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
}

.ghost:disabled {
  opacity: 0.45;
  cursor: not-allowed;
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

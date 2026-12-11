<script setup>
import { createChart, CandlestickSeries, HistogramSeries } from 'lightweight-charts'
import { computed, nextTick, onBeforeUnmount, onMounted, ref, watch } from 'vue'
import { fetchCoinCandles } from './api/client'

const props = defineProps({
  symbol: { type: String, default: '' },
  candles15m: { type: Array, default: () => [] },
  candles1h: { type: Array, default: () => [] },
  volumeProfile24h: { type: Object, default: null },
  volumeProfile72h: { type: Object, default: null }
})

const tf = ref('15m')
const vpWindow = ref('24h')
const showVp = ref(true)
const host = ref(null)
const live = ref(false)
const lastTick = ref('')
const vpPaint = ref([])
const vaBand = ref(null)

const activeVp = computed(() =>
  vpWindow.value === '72h' ? props.volumeProfile72h : props.volumeProfile24h
)

const vpSummary = computed(() => {
  const vp = activeVp.value
  if (!vp) return ''
  const buy = Number(vp.takerBuyPercent)
  const bias = Number.isFinite(buy) ? (buy >= 55 ? 'شراء غالب' : buy <= 45 ? 'بيع غالب' : 'متوازن') : '—'
  return `POC ${Number(vp.poc).toPrecision(6)} · VA ${Number(vp.val).toPrecision(6)}→${Number(vp.vah).toPrecision(6)} · ${bias} ${Number.isFinite(buy) ? buy.toFixed(0) + '%' : ''}`
})

let chart = null
let candleSeries = null
let volumeSeries = null
let resizeObs = null
let ws = null
let pollTimer = null
let seeded = false
let rowsByTime = new Map()
let priceLines = []
let onRangeChange = null
let paintRaf = 0

function toRow(b) {
  return {
    time: Math.floor(Number(b.t ?? b.time) / (Number(b.t) > 1e12 ? 1000 : 1)),
    open: Number(b.o ?? b.open),
    high: Number(b.h ?? b.high),
    low: Number(b.l ?? b.low),
    close: Number(b.c ?? b.close),
    value: Number(b.v ?? b.value) || 0
  }
}

function validRow(b) {
  return (
    Number.isFinite(b.time) &&
    Number.isFinite(b.open) &&
    Number.isFinite(b.high) &&
    Number.isFinite(b.low) &&
    Number.isFinite(b.close)
  )
}

function clearPriceLines() {
  for (const line of priceLines) {
    try {
      candleSeries?.removePriceLine(line)
    } catch {
      /* ignore */
    }
  }
  priceLines = []
}

function applyVpLevels() {
  clearPriceLines()
  if (!showVp.value || !candleSeries || !activeVp.value) return
  const vp = activeVp.value
  const add = (price, color, title) => {
    const p = Number(price)
    if (!Number.isFinite(p) || p <= 0) return
    priceLines.push(
      candleSeries.createPriceLine({
        price: p,
        color,
        lineWidth: 2,
        lineStyle: 2, // Dashed
        axisLabelVisible: true,
        title
      })
    )
  }
  add(vp.vah, '#7aa2ff', 'VAH')
  add(vp.poc, '#f0b429', 'POC')
  add(vp.val, '#c084fc', 'VAL')
}

function schedulePaintVp() {
  if (paintRaf) cancelAnimationFrame(paintRaf)
  paintRaf = requestAnimationFrame(() => {
    paintRaf = 0
    paintVpOverlay()
  })
}

function paintVpOverlay() {
  if (!showVp.value || !candleSeries || !activeVp.value?.bins?.length) {
    vpPaint.value = []
    vaBand.value = null
    return
  }

  const vp = activeVp.value
  const bins = vp.bins
  const maxPct = Math.max(1, ...bins.map((b) => Number(b.volumePercent) || 0))
  const lo = Number(vp.rangeLow)
  const hi = Number(vp.rangeHigh)
  const step = bins.length > 0 && Number.isFinite(hi - lo) ? (hi - lo) / bins.length : 0
  const maxBarW = 148
  const items = []

  const yVah = candleSeries.priceToCoordinate(Number(vp.vah))
  const yVal = candleSeries.priceToCoordinate(Number(vp.val))
  if (yVah != null && yVal != null) {
    vaBand.value = {
      top: Math.min(yVah, yVal),
      height: Math.max(4, Math.abs(yVal - yVah))
    }
  } else {
    vaBand.value = null
  }

  for (const b of bins) {
    const price = Number(b.price)
    if (!Number.isFinite(price)) continue
    const half = step > 0 ? step / 2 : price * 0.0008
    const y1 = candleSeries.priceToCoordinate(price + half)
    const y2 = candleSeries.priceToCoordinate(price - half)
    if (y1 == null || y2 == null) continue
    const top = Math.min(y1, y2)
    const height = Math.max(2, Math.abs(y2 - y1) - 0.5)
    const w = Math.max(5, (Number(b.volumePercent) / maxPct) * maxBarW)
    const buyPct = Math.min(100, Math.max(0, Number(b.takerBuyPercent ?? 50)))
    const buyW = (w * buyPct) / 100
    const sellW = w - buyW
    let kind = 'normal'
    if (b.isPoc) kind = 'poc'
    else if (b.isVah) kind = 'vah'
    else if (b.isVal) kind = 'val'
    else if (b.isNow) kind = 'now'
    items.push({
      top,
      height,
      width: w,
      buyW,
      sellW,
      inVa: !!b.inValueArea,
      kind,
      label: b.isPoc ? 'POC' : b.isVah ? 'VAH' : b.isVal ? 'VAL' : b.isNow ? 'NOW' : ''
    })
  }

  vpPaint.value = items
}

function seedFrom(list, { fit = true } = {}) {
  const rows = (list || []).map(toRow).filter(validRow).sort((a, b) => a.time - b.time)
  rowsByTime = new Map(rows.map((r) => [r.time, r]))
  if (!host.value) return
  ensureChart()
  if (!candleSeries) return
  candleSeries.setData(rows.map(({ time, open, high, low, close }) => ({ time, open, high, low, close })))
  volumeSeries.setData(
    rows.map((b) => ({
      time: b.time,
      value: b.value,
      color: b.close >= b.open ? 'rgba(61,214,140,0.35)' : 'rgba(240,113,120,0.35)'
    }))
  )
  if (fit) chart.timeScale().fitContent()
  seeded = rows.length > 0
  applyVpLevels()
  schedulePaintVp()
}

function upsertLiveBar(bar, { fit = false } = {}) {
  if (!validRow(bar)) return
  rowsByTime.set(bar.time, bar)
  ensureChart()
  if (!candleSeries) return
  candleSeries.update({
    time: bar.time,
    open: bar.open,
    high: bar.high,
    low: bar.low,
    close: bar.close
  })
  volumeSeries.update({
    time: bar.time,
    value: bar.value,
    color: bar.close >= bar.open ? 'rgba(61,214,140,0.35)' : 'rgba(240,113,120,0.35)'
  })
  lastTick.value = new Date().toLocaleTimeString()
  if (fit) chart.timeScale().fitContent()
  schedulePaintVp()
}

function destroyChart() {
  if (paintRaf) cancelAnimationFrame(paintRaf)
  paintRaf = 0
  clearPriceLines()
  if (onRangeChange && chart) {
    try {
      chart.timeScale().unsubscribeVisibleLogicalRangeChange(onRangeChange)
    } catch {
      /* ignore */
    }
    onRangeChange = null
  }
  resizeObs?.disconnect?.()
  resizeObs = null
  chart?.remove?.()
  chart = null
  candleSeries = null
  volumeSeries = null
  seeded = false
  vpPaint.value = []
}

function ensureChart() {
  if (chart || !host.value) return
  chart = createChart(host.value, {
    layout: {
      background: { color: 'transparent' },
      textColor: '#9db0c0'
    },
    grid: {
      vertLines: { color: 'rgba(120,140,160,0.12)' },
      horzLines: { color: 'rgba(120,140,160,0.12)' }
    },
    rightPriceScale: { borderVisible: false },
    timeScale: { borderVisible: false, timeVisible: true, secondsVisible: false },
    crosshair: { mode: 1 },
    autoSize: true
  })

  candleSeries = chart.addSeries(CandlestickSeries, {
    upColor: '#3dd68c',
    downColor: '#f07178',
    borderUpColor: '#3dd68c',
    borderDownColor: '#f07178',
    wickUpColor: '#3dd68c',
    wickDownColor: '#f07178'
  })

  volumeSeries = chart.addSeries(HistogramSeries, {
    priceFormat: { type: 'volume' },
    priceScaleId: 'vol'
  })
  chart.priceScale('vol').applyOptions({
    scaleMargins: { top: 0.78, bottom: 0 }
  })

  onRangeChange = () => schedulePaintVp()
  chart.timeScale().subscribeVisibleLogicalRangeChange(onRangeChange)

  resizeObs = new ResizeObserver(() => schedulePaintVp())
  resizeObs.observe(host.value)
}

function stopLive() {
  live.value = false
  if (ws) {
    try {
      ws.onopen = null
      ws.onclose = null
      ws.onerror = null
      ws.onmessage = null
      ws.close()
    } catch {
      /* ignore */
    }
    ws = null
  }
  if (pollTimer) {
    clearInterval(pollTimer)
    pollTimer = null
  }
}

function startLive() {
  stopLive()
  const sym = String(props.symbol || '').trim().toUpperCase()
  if (!sym) return

  const stream = `${sym.toLowerCase()}@kline_${tf.value}`
  const url = `wss://fstream.binance.com/ws/${stream}`
  ws = new WebSocket(url)
  ws.onopen = () => {
    live.value = true
  }
  ws.onclose = () => {
    live.value = false
  }
  ws.onerror = () => {
    live.value = false
  }
  ws.onmessage = (ev) => {
    try {
      const msg = JSON.parse(ev.data)
      const k = msg.k
      if (!k) return
      upsertLiveBar({
        time: Math.floor(Number(k.t) / 1000),
        open: Number(k.o),
        high: Number(k.h),
        low: Number(k.l),
        close: Number(k.c),
        value: Number(k.q) || 0
      })
    } catch {
      /* ignore bad frames */
    }
  }

  pollTimer = setInterval(() => {
    refreshCandles({ quiet: true })
  }, 15000)
}

async function refreshCandles({ quiet = false, fit = false } = {}) {
  const sym = String(props.symbol || '').trim()
  if (!sym) return
  try {
    const res = await fetchCoinCandles(sym, tf.value, 160)
    const list = res?.candles || []
    if (!list.length) return
    if (!seeded || !quiet) {
      seedFrom(list, { fit: fit || !seeded })
    } else {
      for (const b of list.map(toRow).filter(validRow)) {
        const prev = rowsByTime.get(b.time)
        if (!prev || prev.close !== b.close || prev.high !== b.high || prev.low !== b.low || prev.value !== b.value) {
          upsertLiveBar(b)
        }
      }
    }
  } catch (e) {
    if (!quiet) console.warn('candle refresh failed', e)
  }
}

async function bootstrap() {
  await nextTick()
  const seed = tf.value === '1h' ? props.candles1h : props.candles15m
  if (seed?.length) {
    seedFrom(seed, { fit: true })
  } else {
    await refreshCandles({ fit: true })
  }
  startLive()
  applyVpLevels()
  schedulePaintVp()
}

watch(
  () => [props.symbol, tf.value],
  async () => {
    seeded = false
    rowsByTime = new Map()
    destroyChart()
    await bootstrap()
  }
)

watch(
  () => [props.candles15m, props.candles1h],
  () => {
    if (seeded) return
    const seed = tf.value === '1h' ? props.candles1h : props.candles15m
    if (seed?.length) seedFrom(seed, { fit: true })
  },
  { deep: true }
)

watch(
  () => [activeVp.value, showVp.value, vpWindow.value],
  async () => {
    await nextTick()
    applyVpLevels()
    schedulePaintVp()
  },
  { deep: true }
)

onMounted(() => {
  bootstrap()
})

onBeforeUnmount(() => {
  stopLive()
  destroyChart()
})
</script>

<template>
  <article class="panel candle-panel">
    <header class="candle-head">
      <h3>
        شارت الشموع · {{ symbol || '—' }}
        <span class="live-pill" :class="{ on: live }">{{ live ? 'LIVE' : '…' }}</span>
        <small v-if="lastTick" class="tick">{{ lastTick }}</small>
      </h3>
      <div class="tf-tabs">
        <button type="button" :class="{ active: tf === '15m' }" @click="tf = '15m'">15م</button>
        <button type="button" :class="{ active: tf === '1h' }" @click="tf = '1h'">1س</button>
        <span class="sep" />
        <button type="button" :class="{ active: showVp && vpWindow === '24h' }" @click="showVp = true; vpWindow = '24h'">
          VP 24س
        </button>
        <button type="button" :class="{ active: showVp && vpWindow === '72h' }" @click="showVp = true; vpWindow = '72h'">
          VP 72س
        </button>
        <button type="button" :class="{ active: !showVp }" @click="showVp = false">إخفاء VP</button>
      </div>
    </header>
    <p v-if="showVp && vpSummary" class="vp-summary">{{ vpSummary }}</p>
    <div class="chart-wrap">
      <div ref="host" class="chart-host" />
      <div v-if="showVp" class="vp-overlay" aria-hidden="true">
        <div
          v-if="vaBand"
          class="va-band"
          :style="{ top: vaBand.top + 'px', height: vaBand.height + 'px' }"
        />
        <div
          v-for="(bar, i) in vpPaint"
          :key="i"
          class="vp-bar"
          :class="[bar.kind, { inva: bar.inVa, out: !bar.inVa }]"
          :style="{ top: bar.top + 'px', height: bar.height + 'px', width: bar.width + 'px' }"
        >
          <span class="sell" :style="{ width: bar.sellW + 'px' }" />
          <span class="buy" :style="{ width: bar.buyW + 'px' }" />
          <span v-if="bar.label" class="vp-bar-label">{{ bar.label }}</span>
        </div>
      </div>
      <div v-if="showVp" class="vp-mini-legend">
        <span><i class="buy" /> شراء</span>
        <span><i class="sell" /> بيع</span>
        <span><i class="va" /> منطقة القيمة</span>
      </div>
    </div>
  </article>
</template>

<style scoped>
.candle-panel {
  margin-top: 4px;
  width: 100%;
  display: flex;
  flex-direction: column;
  min-height: calc(100vh - 160px);
}
.candle-head {
  display: flex;
  flex-wrap: wrap;
  gap: 10px;
  justify-content: space-between;
  align-items: center;
  margin-bottom: 8px;
  flex: 0 0 auto;
}
.candle-head h3 {
  margin: 0;
  display: flex;
  flex-wrap: wrap;
  gap: 8px;
  align-items: center;
}
.live-pill {
  font-size: 0.72rem;
  letter-spacing: 0.06em;
  padding: 2px 8px;
  border-radius: 999px;
  border: 1px solid var(--line);
  color: var(--muted);
  font-weight: 700;
}
.live-pill.on {
  color: #041018;
  background: #3dd68c;
  border-color: #3dd68c;
}
.tick {
  color: var(--muted);
  font-weight: 500;
  font-size: 0.78rem;
}
.tf-tabs {
  display: inline-flex;
  flex-wrap: wrap;
  gap: 6px;
  align-items: center;
}
.tf-tabs .sep {
  width: 1px;
  height: 18px;
  background: var(--line);
  margin: 0 4px;
}
.tf-tabs button {
  border: 1px solid var(--line);
  background: var(--bg2);
  color: var(--text);
  border-radius: 8px;
  padding: 6px 12px;
  cursor: pointer;
  font-weight: 600;
}
.tf-tabs button.active {
  border-color: var(--accent);
  color: var(--accent);
}
.vp-summary {
  margin: 0 0 8px;
  color: var(--muted);
  font-size: 0.86rem;
}
.chart-wrap {
  position: relative;
  width: 100%;
  flex: 1 1 auto;
  min-height: 640px;
  height: calc(100vh - 220px);
}
.chart-host {
  width: 100%;
  height: 100%;
}
.vp-overlay {
  position: absolute;
  inset: 0 56px 28px 0;
  pointer-events: none;
  z-index: 3;
  overflow: hidden;
}
.va-band {
  position: absolute;
  left: 0;
  right: 0;
  background: linear-gradient(
    90deg,
    rgba(240, 180, 41, 0.14),
    rgba(240, 180, 41, 0.04) 42%,
    transparent 78%
  );
  border-top: 1px dashed rgba(122, 162, 255, 0.45);
  border-bottom: 1px dashed rgba(192, 132, 252, 0.45);
}
.vp-bar {
  position: absolute;
  left: 0;
  display: flex;
  flex-direction: row;
  border-radius: 0 5px 5px 0;
  overflow: hidden;
  opacity: 0.92;
}
.vp-bar.out {
  opacity: 0.38;
}
.vp-bar.inva {
  opacity: 1;
}
.vp-bar .sell {
  display: block;
  height: 100%;
  background: rgba(240, 113, 120, 0.55);
}
.vp-bar .buy {
  display: block;
  height: 100%;
  background: rgba(61, 214, 140, 0.55);
}
.vp-bar.poc {
  box-shadow: 0 0 0 1px rgba(240, 180, 41, 0.85), 0 0 12px rgba(240, 180, 41, 0.35);
  z-index: 2;
}
.vp-bar.poc .buy {
  background: rgba(240, 180, 41, 0.75);
}
.vp-bar.poc .sell {
  background: rgba(210, 140, 40, 0.7);
}
.vp-bar.now {
  outline: 1px solid rgba(47, 214, 123, 0.8);
}
.vp-bar-label {
  position: absolute;
  left: 6px;
  top: 50%;
  transform: translateY(-50%);
  font-size: 0.65rem;
  font-weight: 800;
  letter-spacing: 0.04em;
  color: #e7f0f7;
  text-shadow: 0 1px 2px rgba(0, 0, 0, 0.75);
  z-index: 3;
}
.vp-mini-legend {
  position: absolute;
  left: 10px;
  bottom: 34px;
  z-index: 4;
  display: flex;
  gap: 10px;
  padding: 6px 10px;
  border-radius: 999px;
  background: rgba(7, 16, 24, 0.72);
  border: 1px solid var(--line);
  font-size: 0.72rem;
  color: var(--muted);
  pointer-events: none;
}
.vp-mini-legend i {
  display: inline-block;
  width: 10px;
  height: 10px;
  border-radius: 2px;
  margin-inline-end: 4px;
  vertical-align: -1px;
}
.vp-mini-legend i.buy { background: rgba(61, 214, 140, 0.85); }
.vp-mini-legend i.sell { background: rgba(240, 113, 120, 0.85); }
.vp-mini-legend i.va { background: rgba(240, 180, 41, 0.45); }
</style>

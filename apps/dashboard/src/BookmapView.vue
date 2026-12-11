<script setup>
import { createChart, CandlestickSeries } from 'lightweight-charts'
import { computed, nextTick, onMounted, onUnmounted, ref, watch } from 'vue'
import {
  fetchTardisCandles,
  fetchTardisHeatmap,
  fetchTardisList,
  fetchWallScalp
} from './api/client'

const loading = ref(true)
const error = ref('')
const datasets = ref([])
const selected = ref({
  symbol: 'IOTXUSDT',
  date: new Date().toISOString().slice(0, 10)
})
const data = ref(null)
const candles = ref([])
const canvasRef = ref(null)
const chartHost = ref(null)
const tip = ref(null)
const showTrades = ref(true)
const showCandlesOnHeat = ref(true)
const showDistZones = ref(true)
const liveFollow = ref(true)
const livePulse = ref(false)
const lastRefreshAt = ref('')
const prevLivePrice = ref(null)
const priceFlash = ref('') // 'up' | 'down' | ''
const wallScalp = ref(null)
const windowHours = ref(1)
const windowStartHour = ref(0)
/** Only walls ≥ this fraction of the strongest size in the visible window. */
const MIN_WALL_RATIO = 0.4
/** Large trades only (Bookmap dots) — fraction of max trade in window. */
const MIN_TRADE_RATIO = 0.35

let chart = null
let candleSeries = null
let resizeObs = null
let liveTimer = null
let pulseTimer = null

const rangeLabel = computed(() => {
  const d = data.value
  if (!d) return ''
  const start = d.startUtc || `${d.date}T00:00:00Z`
  const end = d.endUtc || `${d.date}T23:59:30Z`
  const hours = d.durationHours ?? 24
  return `الملف: ${start.replace('T', ' ').replace('Z', '')} → ${end.replace('T', ' ').replace('Z', '')} UTC · ${hours} ساعة`
})

const viewLabel = computed(() => {
  const d = data.value
  if (!d) return ''
  const { t0, t1 } = viewSlice(d)
  const a = formatTime(d, t0)
  const b = formatTime(d, Math.max(t0, t1 - 1))
  const mode = liveFollow.value ? ' · LIVE متابعة النهاية' : ''
  return `العرض الآن: ${a} → ${b} UTC · نافذة ${windowHours.value} ساعة${mode}`
})

const meta = computed(() => {
  const d = data.value
  if (!d) return ''
  return `${d.symbol} · ${d.date} · شموع 5m: ${candles.value.length} · صفقات: ${(d.trades || []).length}`
})

const livePrice = computed(() => {
  const d = data.value
  if (!d?.mid?.length) return null
  for (let i = d.mid.length - 1; i >= 0; i--) {
    if (d.mid[i]) return d.mid[i]
  }
  return null
})

const lastCandle = computed(() => {
  const bars = candles.value
  if (!bars.length) return null
  return bars[bars.length - 1]
})

const livePriceLabel = computed(() => {
  const p = livePrice.value ?? (lastCandle.value ? Number(lastCandle.value.c) : null)
  if (p == null || !Number.isFinite(p)) return '—'
  return p >= 1 ? p.toFixed(4) : p.toFixed(5)
})

const candleDelta = computed(() => {
  const b = lastCandle.value
  if (!b) return null
  const o = Number(b.o)
  const c = Number(b.c)
  if (!Number.isFinite(o) || !Number.isFinite(c) || !o) return null
  return { abs: c - o, pct: ((c - o) / o) * 100, up: c >= o }
})

/** Clear board: current price · pending walls · executed trades */
const orderBoard = computed(() => {
  const d = data.value
  if (!d?.nPrices || !d.mid?.length) return null
  const { t0, t1, span } = viewSlice(d)
  if (span <= 0) return null

  const tLast = Math.max(t0, t1 - 1)
  const mid = d.mid[tLast] || livePrice.value || 0
  const bidMax = d.bidMaxAmount || 1
  const askMax = d.askMaxAmount || 1
  const midRow = mid
    ? Math.max(
        0,
        Math.min(d.nPrices - 1, Math.round((mid - d.priceMin) / (d.priceStep || 1e-9)))
      )
    : Math.floor(d.nPrices / 2)

  // Pending: scan last ~90s (3 buckets) for max resting size at each price
  const lookback = Math.min(span, 3)
  const pendingBids = []
  const pendingAsks = []
  for (let p = 0; p < d.nPrices; p++) {
    let bAmt = 0
    let aAmt = 0
    for (let ti = span - lookback; ti < span; ti++) {
      const t = t0 + ti
      const i = t * d.nPrices + p
      if (p < midRow) {
        bAmt = Math.max(bAmt, heatToAmount(d.bidHeat[i], bidMax))
      } else if (p > midRow) {
        aAmt = Math.max(aAmt, heatToAmount(d.askHeat[i], askMax))
      }
    }
    const price = d.priceMin + p * d.priceStep
    if (bAmt > 0) pendingBids.push({ price, amount: bAmt, dist: mid - price })
    if (aAmt > 0) pendingAsks.push({ price, amount: aAmt, dist: price - mid })
  }

  const localPendMax = Math.max(
    1,
    ...pendingBids.map((x) => x.amount),
    ...pendingAsks.map((x) => x.amount)
  )
  const enrichPending = (rows, side) =>
    rows
      .filter((x) => x.amount / localPendMax >= MIN_WALL_RATIO)
      .sort((a, b) => a.dist - b.dist || b.amount - a.amount)
      .slice(0, 5)
      .map((x) => {
        const strength = Math.min(1, x.amount / localPendMax)
        const usd = x.amount * (mid || x.price)
        // impact: how much of the strongest wall + notional vs mid
        let impact = 'ضعيف'
        if (strength >= 0.85) impact = 'جدار ثقيل'
        else if (strength >= 0.65) impact = 'قوي'
        else if (strength >= 0.45) impact = 'متوسط'
        return {
          ...x,
          side,
          strength,
          strengthPct: Math.round(strength * 100),
          usd,
          impact
        }
      })

  const strongBids = enrichPending(pendingBids, 'bid')
  const strongAsks = enrichPending(pendingAsks, 'ask')

  // Executed: prefer newest large trades in visible window (live-friendly)
  const trades = Array.isArray(d.trades) ? d.trades : []
  const inView = trades.filter((tr) => {
    const tt = Number(tr.t)
    return Number.isFinite(tt) && tt >= t0 && tt < t1
  })
  let tradeMax = 0
  for (const tr of inView) if (tr.amount > tradeMax) tradeMax = tr.amount
  tradeMax = Math.max(tradeMax, 1)
  const minRatio = d.live ? Math.min(MIN_TRADE_RATIO, 0.12) : MIN_TRADE_RATIO
  const ranked = inView
    .slice()
    .sort((a, b) => b.t - a.t || b.amount - a.amount)
  // take recent first, then keep those above size floor (or top recent if all small)
  let picked = ranked.filter((tr) => tr.amount / tradeMax >= minRatio).slice(0, 10)
  if (!picked.length) picked = ranked.slice(0, 8)
  const executed = picked.map((tr) => {
      const strength = Math.min(1, tr.amount / tradeMax)
      let impact = 'عادي'
      if (strength >= 0.85) impact = 'ضربة ضخمة'
      else if (strength >= 0.65) impact = 'كبير'
      else if (strength >= 0.45) impact = 'ملحوظ'
      const vsMid = mid ? ((tr.price - mid) / mid) * 100 : 0
      const id = tr.id != null ? String(tr.id) : `${tr.t}-${tr.side}-${tr.price}-${tr.amount}`
      return {
        id,
        side: tr.side,
        price: tr.price,
        amount: tr.amount,
        time: formatTime(d, tr.t),
        usd: tr.amount * (mid || tr.price),
        strength,
        strengthPct: Math.round(strength * 100),
        impact,
        vsMid,
        priceLabel: tr.price >= 1 ? Number(tr.price).toFixed(4) : Number(tr.price).toFixed(5)
      }
    })

  const sumBuy = executed.filter((x) => x.side === 'buy').reduce((s, x) => s + x.amount, 0)
  const sumSell = executed.filter((x) => x.side === 'sell').reduce((s, x) => s + x.amount, 0)
  const flowTotal = sumBuy + sumSell
  const buyShare = flowTotal > 0 ? sumBuy / flowTotal : 0.5
  const sellShare = flowTotal > 0 ? sumSell / flowTotal : 0.5
  let pressure = 'متوازن'
  if (buyShare >= 0.62) pressure = 'ضغط شراء'
  else if (sellShare >= 0.62) pressure = 'ضغط بيع'

  return {
    mid,
    midLabel: mid >= 1 ? mid.toFixed(4) : mid.toFixed(5),
    time: formatTime(d, tLast),
    pendingBids: strongBids,
    pendingAsks: strongAsks,
    localPendMax,
    executed,
    tradeMax,
    sumBuy,
    sumSell,
    buySharePct: Math.round(buyShare * 100),
    sellSharePct: Math.round(sellShare * 100),
    pressure,
    pendingBidTotal: strongBids.reduce((s, x) => s + x.amount, 0),
    pendingAskTotal: strongAsks.reduce((s, x) => s + x.amount, 0)
  }
})

function formatTime(d, tIdx) {
  const label = d.times?.[tIdx] || ''
  if (tIdx === 0 && label === '23:59:30') return '00:00'
  return String(label).slice(0, 5)
}

function viewSlice(d) {
  const colsPerHour = Math.max(1, Math.round(3600 / (d.bucketSeconds || 30)))
  const span = Math.min(d.nTimes, Math.round(windowHours.value * colsPerHour))
  if (liveFollow.value) {
    const t1 = d.nTimes
    const t0 = Math.max(0, t1 - span)
    return { t0, t1, span: t1 - t0 }
  }
  const maxStart = Math.max(0, d.nTimes - span)
  const startHour = Math.max(0, Math.min(23, Number(windowStartHour.value) || 0))
  const t0 = Math.min(maxStart, Math.round(startHour * colsPerHour))
  const t1 = Math.min(d.nTimes, t0 + span)
  return { t0, t1, span: t1 - t0 }
}

function notePriceFlash(nextPrice) {
  const prev = prevLivePrice.value
  prevLivePrice.value = nextPrice
  if (prev == null || nextPrice == null || prev === nextPrice) return
  priceFlash.value = nextPrice > prev ? 'up' : 'down'
  livePulse.value = true
  if (pulseTimer) clearTimeout(pulseTimer)
  pulseTimer = setTimeout(() => {
    livePulse.value = false
    priceFlash.value = ''
  }, 700)
}

/** Heat was stored as log(1+qty)/log(1+max). Recover absolute size. */
function heatToAmount(heat, maxAmount) {
  const h = Number(heat) || 0
  const mx = Number(maxAmount) || 0
  if (h <= 0 || mx <= 0) return 0
  if (h >= 0.999999) return mx
  return Math.pow(1 + mx, Math.min(1, h)) - 1
}

function fmtSize(n) {
  const x = Number(n) || 0
  if (x >= 1e6) return (x / 1e6).toFixed(2) + 'M'
  if (x >= 1e3) return (x / 1e3).toFixed(1) + 'K'
  if (x >= 10) return x.toFixed(0)
  return x.toFixed(2)
}

function fmtUsd(qty, price) {
  const u = (Number(qty) || 0) * (Number(price) || 0)
  if (u >= 1e6) return '$' + (u / 1e6).toFixed(2) + 'M'
  if (u >= 1e3) return '$' + (u / 1e3).toFixed(1) + 'K'
  return '$' + u.toFixed(0)
}

/**
 * Map absolute size → visual strength using local window max.
 * Weak liquidity below MIN_WALL_RATIO is dropped entirely.
 */
function sizeStrength(amount, localMax) {
  if (!amount || !localMax || localMax <= 0) return 0
  const r = amount / localMax
  if (r < MIN_WALL_RATIO) return 0
  return Math.pow((r - MIN_WALL_RATIO) / (1 - MIN_WALL_RATIO), 0.55)
}

function bidColor(strength) {
  const t = Math.max(0, Math.min(1, strength))
  // weak: dark teal → strong: neon lime (big alpha jump)
  const a = 0.15 + t * 0.85
  const r = Math.round(5 + t * 40)
  const g = Math.round(90 + t * 165)
  const b = Math.round(70 + t * 60)
  return `rgba(${r}, ${g}, ${b}, ${a.toFixed(3)})`
}

function askColor(strength) {
  const t = Math.max(0, Math.min(1, strength))
  const a = 0.15 + t * 0.85
  const r = Math.round(120 + t * 135)
  const g = Math.round(25 + (1 - t) * 40)
  const b = Math.round(20 + (1 - t) * 15)
  return `rgba(${r}, ${g}, ${b}, ${a.toFixed(3)})`
}

function midYAt(d, t, padT, h) {
  const px = d.mid[t]
  if (!px) return null
  const row = (px - d.priceMin) / (d.priceMax - d.priceMin || 1)
  return padT + (1 - row) * h
}

function priceAt(y, h, d) {
  const row = Math.max(0, Math.min(d.nPrices - 1, Math.floor((1 - y / h) * d.nPrices)))
  return d.priceMin + row * d.priceStep
}

function midRowAt(d, t) {
  const mid = d.mid[t] || 0
  if (!mid) return Math.floor(d.nPrices / 2)
  return Math.max(
    0,
    Math.min(d.nPrices - 1, Math.round((mid - d.priceMin) / (d.priceStep || 1e-9)))
  )
}

async function loadList() {
  try {
    datasets.value = await fetchTardisList()
    if (!datasets.value.length) return
    const hasCurrent = datasets.value.some(
      (x) => x.symbol === selected.value.symbol && x.date === selected.value.date
    )
    if (!hasCurrent) {
      // Prefer newest date for same symbol, else newest overall
      const same = datasets.value.filter((x) => x.symbol === selected.value.symbol)
      const pool = same.length ? same : datasets.value
      const newest = [...pool].sort((a, b) => String(b.date).localeCompare(String(a.date)))[0]
      selected.value = { symbol: newest.symbol, date: newest.date }
    }
  } catch (e) {
    error.value = e.message || String(e)
  }
}

async function loadAll({ soft = false } = {}) {
  if (!soft) {
    loading.value = true
    tip.value = null
  }
  error.value = ''
  try {
    const [hm, c] = await Promise.all([
      fetchTardisHeatmap(selected.value.symbol, selected.value.date, { live: liveFollow.value }),
      fetchTardisCandles(selected.value.symbol, selected.value.date, {
        live: liveFollow.value
      }).catch(() => ({ bars: [] }))
    ])
    data.value = hm
    candles.value = Array.isArray(c?.bars) ? c.bars : []
    notePriceFlash(livePrice.value)
    lastRefreshAt.value = new Date().toLocaleTimeString('en-GB', { hour12: false })
    fetchWallScalp(selected.value.symbol, selected.value.date)
      .then((r) => {
        wallScalp.value = r
      })
      .catch(() => {
        if (!soft) wallScalp.value = null
      })
    await nextTick()
    if (soft && candleSeries) updateChartData()
    else buildChart()
    drawHeat()
  } catch (e) {
    if (!soft) {
      data.value = null
      candles.value = []
      wallScalp.value = null
    }
    error.value = e.message || String(e)
  } finally {
    loading.value = false
  }
}

function startLiveTimer() {
  stopLiveTimer()
  if (!liveFollow.value) return
  liveTimer = setInterval(() => {
    loadAll({ soft: true })
  }, 5000)
}

function stopLiveTimer() {
  if (liveTimer) {
    clearInterval(liveTimer)
    liveTimer = null
  }
}

function onSelectChange(ev) {
  const [symbol, date] = String(ev.target.value).split('|')
  selected.value = { symbol, date }
  loadAll()
}

function destroyChart() {
  if (resizeObs) {
    resizeObs.disconnect()
    resizeObs = null
  }
  if (chart) {
    chart.remove()
    chart = null
    candleSeries = null
  }
}

function buildChart() {
  destroyChart()
  const host = chartHost.value
  const d = data.value
  if (!host || !d || !candles.value.length) return

  chart = createChart(host, {
    layout: {
      background: { color: '#071018' },
      textColor: '#8aa0b5'
    },
    grid: {
      vertLines: { color: 'rgba(140,180,210,0.08)' },
      horzLines: { color: 'rgba(140,180,210,0.08)' }
    },
    rightPriceScale: { borderColor: 'rgba(140,180,210,0.2)' },
    timeScale: {
      borderColor: 'rgba(140,180,210,0.2)',
      timeVisible: true,
      secondsVisible: false
    },
    crosshair: { mode: 0 },
    height: 200
  })

  candleSeries = chart.addSeries(CandlestickSeries, {
    upColor: '#2fd67b',
    downColor: '#ff6b6b',
    borderUpColor: '#2fd67b',
    borderDownColor: '#ff6b6b',
    wickUpColor: '#2fd67b',
    wickDownColor: '#ff6b6b'
  })

  const rows = candles.value
    .map((b) => ({
      time: Math.floor(Number(b.t) / 1000),
      open: Number(b.o),
      high: Number(b.h),
      low: Number(b.l),
      close: Number(b.c)
    }))
    .filter(
      (r) =>
        Number.isFinite(r.time) &&
        Number.isFinite(r.open) &&
        Number.isFinite(r.high) &&
        Number.isFinite(r.low) &&
        Number.isFinite(r.close)
    )

  candleSeries.setData(rows)
  syncChartVisibleRange()

  resizeObs = new ResizeObserver(() => {
    if (!chart || !host) return
    chart.applyOptions({ width: host.clientWidth })
    drawHeat()
  })
  resizeObs.observe(host)
  chart.applyOptions({ width: host.clientWidth })
}

function updateChartData() {
  if (!candleSeries) {
    buildChart()
    return
  }
  const rows = candles.value
    .map((b) => ({
      time: Math.floor(Number(b.t) / 1000),
      open: Number(b.o),
      high: Number(b.h),
      low: Number(b.l),
      close: Number(b.c)
    }))
    .filter(
      (r) =>
        Number.isFinite(r.time) &&
        Number.isFinite(r.open) &&
        Number.isFinite(r.high) &&
        Number.isFinite(r.low) &&
        Number.isFinite(r.close)
    )
  candleSeries.setData(rows)
  syncChartVisibleRange()
}

function syncChartVisibleRange() {
  const d = data.value
  if (!chart || !d) return
  const { t0, t1 } = viewSlice(d)
  const dayStartSec = Math.floor(
    Date.parse((d.startUtc || `${d.date}T00:00:00Z`).replace('Z', '+00:00')) / 1000
  )
  const from = dayStartSec + t0 * (d.bucketSeconds || 30)
  const to = dayStartSec + t1 * (d.bucketSeconds || 30)
  try {
    chart.timeScale().setVisibleRange({ from, to })
  } catch {
    chart.timeScale().fitContent()
  }
}

function drawHeat() {
  const canvas = canvasRef.value
  const d = data.value
  if (!canvas || !d) return

  const { t0, t1, span } = viewSlice(d)
  if (span <= 0) return

  const wrap = canvas.parentElement
  const cssW = Math.max(640, wrap?.clientWidth || 960)
  const cssH = Math.max(440, Math.min(640, Math.round(cssW * 0.5)))
  const ratio = Math.min(window.devicePixelRatio || 1, 2)
  canvas.width = Math.floor(cssW * ratio)
  canvas.height = Math.floor(cssH * ratio)
  canvas.style.width = cssW + 'px'
  canvas.style.height = cssH + 'px'

  const ctx = canvas.getContext('2d')
  ctx.setTransform(ratio, 0, 0, ratio, 0, 0)

  const profileW = 72
  const padL = 72
  const padR = 100 + profileW
  const padT = 30
  const padB = 40
  const w = cssW - padL - padR
  const h = cssH - padT - padB
  const profileX = padL + w + 8

  const bidMax = d.bidMaxAmount || 1
  const askMax = d.askMaxAmount || 1

  // Recover absolute sizes for visible window + find local maxima
  let localBidMax = 0
  let localAskMax = 0
  const bidAmt = new Float64Array(span * d.nPrices)
  const askAmt = new Float64Array(span * d.nPrices)
  const profileBid = new Float64Array(d.nPrices)
  const profileAsk = new Float64Array(d.nPrices)

  for (let ti = 0; ti < span; ti++) {
    const t = t0 + ti
    const mr = midRowAt(d, t)
    for (let p = 0; p < d.nPrices; p++) {
      const i = t * d.nPrices + p
      const li = ti * d.nPrices + p
      let b = 0
      let a = 0
      if (p < mr) {
        b = heatToAmount(d.bidHeat[i], bidMax)
      } else if (p > mr) {
        a = heatToAmount(d.askHeat[i], askMax)
      }
      bidAmt[li] = b
      askAmt[li] = a
      if (b > localBidMax) localBidMax = b
      if (a > localAskMax) localAskMax = a
      profileBid[p] += b
      profileAsk[p] += a
    }
  }
  const localMax = Math.max(localBidMax, localAskMax, 1)
  let profileMax = 0
  for (let p = 0; p < d.nPrices; p++) {
    profileMax = Math.max(profileMax, profileBid[p], profileAsk[p])
  }
  if (profileMax <= 0) profileMax = 1

  // base
  ctx.fillStyle = '#040910'
  ctx.fillRect(0, 0, cssW, cssH)

  const midPts = []
  for (let ti = 0; ti < span; ti++) {
    const y = midYAt(d, t0 + ti, padT, h)
    midPts.push({
      x: padL + (ti + 0.5) * (w / span),
      y: y == null ? padT + h * 0.5 : y
    })
  }

  // zone washes
  ctx.beginPath()
  ctx.moveTo(padL, padT)
  ctx.lineTo(padL + w, padT)
  for (let i = midPts.length - 1; i >= 0; i--) ctx.lineTo(midPts[i].x, midPts[i].y)
  ctx.closePath()
  ctx.fillStyle = 'rgba(160, 35, 30, 0.09)'
  ctx.fill()

  ctx.beginPath()
  ctx.moveTo(padL, padT + h)
  ctx.lineTo(padL + w, padT + h)
  for (let i = midPts.length - 1; i >= 0; i--) ctx.lineTo(midPts[i].x, midPts[i].y)
  ctx.closePath()
  ctx.fillStyle = 'rgba(15, 120, 80, 0.09)'
  ctx.fill()

  const cellW = Math.max(1.4, w / span)
  const cellH = Math.max(1.8, h / d.nPrices)

  // liquidity cells — strength from absolute size vs local max
  for (let ti = 0; ti < span; ti++) {
    for (let p = 0; p < d.nPrices; p++) {
      const li = ti * d.nPrices + p
      const b = bidAmt[li]
      const a = askAmt[li]
      let amount = 0
      let isAsk = false
      if (a > 0) {
        amount = a
        isAsk = true
      } else if (b > 0) {
        amount = b
        isAsk = false
      } else continue

      const s = sizeStrength(amount, localMax)
      if (s <= 0) continue

      const x = padL + ti * cellW
      const y = padT + (d.nPrices - 1 - p) * cellH
      // bar thickness grows with size (Bookmap-like mass)
      const thick = 0.35 + s * 0.65
      const bw = cellW * thick + 0.5
      const bh = Math.max(cellH * (0.45 + s * 0.55), 1.2)
      const ox = x + (cellW - bw) / 2
      const oy = y + (cellH - bh) / 2

      ctx.fillStyle = isAsk ? askColor(s) : bidColor(s)
      ctx.fillRect(ox, oy, bw, bh)

      // strong walls: bright edge + size tag occasionally
      if (s >= 0.75) {
        ctx.strokeStyle = isAsk ? 'rgba(255,230,190,0.75)' : 'rgba(210,255,230,0.7)'
        ctx.lineWidth = 1.25
        ctx.strokeRect(ox + 0.25, oy + 0.25, Math.max(0.5, bw - 0.5), Math.max(0.5, bh - 0.5))
      }
    }
  }

  // —— Distribution zones (تصريف): strong ask bands above mid ——
  const distZones = []
  if (showDistZones.value) {
    let runStart = -1
    let runSum = 0
    for (let p = 0; p <= d.nPrices; p++) {
      const strong =
        p < d.nPrices && profileAsk[p] / profileMax >= Math.max(MIN_WALL_RATIO, 0.45)
      if (strong) {
        if (runStart < 0) {
          runStart = p
          runSum = profileAsk[p]
        } else runSum += profileAsk[p]
      } else if (runStart >= 0) {
        distZones.push({ p0: runStart, p1: p - 1, sum: runSum })
        runStart = -1
        runSum = 0
      }
    }
    for (const z of distZones) {
      const yTop = padT + (d.nPrices - 1 - z.p1) * cellH
      const yBot = padT + (d.nPrices - z.p0) * cellH
      const zh = Math.max(2, yBot - yTop)
      // hatched red band
      ctx.fillStyle = 'rgba(255, 55, 40, 0.14)'
      ctx.fillRect(padL, yTop, w, zh)
      ctx.strokeStyle = 'rgba(255, 90, 60, 0.85)'
      ctx.lineWidth = 1.5
      ctx.setLineDash([6, 4])
      ctx.strokeRect(padL + 0.5, yTop + 0.5, w - 1, zh - 1)
      ctx.setLineDash([])
      // diagonal hatch
      ctx.save()
      ctx.beginPath()
      ctx.rect(padL, yTop, w, zh)
      ctx.clip()
      ctx.strokeStyle = 'rgba(255, 80, 50, 0.22)'
      ctx.lineWidth = 1
      for (let hx = -h; hx < w + h; hx += 10) {
        ctx.beginPath()
        ctx.moveTo(padL + hx, yTop)
        ctx.lineTo(padL + hx + zh, yTop + zh)
        ctx.stroke()
      }
      ctx.restore()
      // label
      ctx.font = 'bold 11px IBM Plex Sans, ui-sans-serif, sans-serif'
      ctx.textAlign = 'left'
      ctx.fillStyle = 'rgba(255, 140, 110, 0.95)'
      ctx.fillText(`▼ تصريف ${fmtSize(z.sum)}`, padL + 8, yTop + Math.min(14, zh - 2))
    }
  }

  // size labels on top walls
  const walls = []
  for (let ti = 0; ti < span; ti++) {
    for (let p = 0; p < d.nPrices; p++) {
      const li = ti * d.nPrices + p
      const b = bidAmt[li]
      const a = askAmt[li]
      const amount = Math.max(b, a)
      if (amount / localMax < Math.max(MIN_WALL_RATIO, 0.55)) continue
      walls.push({ ti, p, amount, isAsk: a >= b })
    }
  }
  walls.sort((u, v) => v.amount - u.amount)
  ctx.font = 'bold 9px IBM Plex Sans, ui-sans-serif, sans-serif'
  ctx.textAlign = 'center'
  const labeled = walls.slice(0, 12)
  for (const wall of labeled) {
    const x = padL + (wall.ti + 0.5) * cellW
    const y = padT + (d.nPrices - 1 - wall.p) * cellH + cellH * 0.5
    ctx.fillStyle = wall.isAsk ? 'rgba(255,210,180,0.95)' : 'rgba(180,255,220,0.95)'
    ctx.fillText(fmtSize(wall.amount), x, y + 3)
  }

  // mid line
  ctx.beginPath()
  ctx.strokeStyle = '#ffffff'
  ctx.lineWidth = 2.25
  ctx.shadowColor = 'rgba(255,255,255,0.4)'
  ctx.shadowBlur = 5
  for (let ti = 0; ti < span; ti++) {
    const pt = midPts[ti]
    if (ti === 0) ctx.moveTo(pt.x, pt.y)
    else ctx.lineTo(pt.x, pt.y)
  }
  ctx.stroke()
  ctx.shadowBlur = 0

  // live mid endpoint + price tag
  const lastMid = midPts[midPts.length - 1]
  if (lastMid) {
    const lastPx = d.mid[Math.max(0, t1 - 1)] || 0
    ctx.fillStyle = liveFollow.value ? '#ffe566' : '#ffffff'
    ctx.beginPath()
    ctx.arc(lastMid.x, lastMid.y, liveFollow.value ? 5 : 3.5, 0, Math.PI * 2)
    ctx.fill()
    if (lastPx) {
      const tag = lastPx >= 1 ? lastPx.toFixed(4) : lastPx.toFixed(5)
      ctx.font = 'bold 12px IBM Plex Sans, ui-sans-serif, sans-serif'
      ctx.textAlign = 'left'
      const tw = ctx.measureText(tag).width + 10
      ctx.fillStyle = 'rgba(0,0,0,0.55)'
      ctx.fillRect(lastMid.x + 8, lastMid.y - 10, tw, 18)
      ctx.fillStyle = '#ffe566'
      ctx.fillText(tag, lastMid.x + 12, lastMid.y + 3)
    }
  }

  // strong ask price set for candle markers
  const strongAskPrices = new Set()
  for (const z of distZones) {
    for (let p = z.p0; p <= z.p1; p++) strongAskPrices.add(p)
  }
  for (let p = 0; p < d.nPrices; p++) {
    if (profileAsk[p] / profileMax >= Math.max(MIN_WALL_RATIO, 0.5)) strongAskPrices.add(p)
  }

  // —— Bookmap candles (clear bodies + markers) ——
  if (showCandlesOnHeat.value && candles.value.length) {
    const dayStart = Date.parse((d.startUtc || `${d.date}T00:00:00Z`).replace('Z', '+00:00'))
    const bucketMs = (d.bucketSeconds || 30) * 1000
    const viewStart = dayStart + t0 * bucketMs
    const viewEnd = dayStart + t1 * bucketMs
    const barsInView = candles.value.filter((b) => {
      const tMs = Number(b.t)
      return tMs >= viewStart && tMs <= viewEnd
    }).length
    const candleW = Math.max(7, Math.min(16, w / Math.max(8, barsInView * 1.35)))

    for (const b of candles.value) {
      const tMs = Number(b.t)
      if (tMs < viewStart || tMs > viewEnd) continue
      const frac = (tMs - viewStart) / Math.max(1, viewEnd - viewStart)
      const x = padL + frac * w
      const yH = padT + (1 - (b.h - d.priceMin) / (d.priceMax - d.priceMin || 1)) * h
      const yL = padT + (1 - (b.l - d.priceMin) / (d.priceMax - d.priceMin || 1)) * h
      const yO = padT + (1 - (b.o - d.priceMin) / (d.priceMax - d.priceMin || 1)) * h
      const yC = padT + (1 - (b.c - d.priceMin) / (d.priceMax - d.priceMin || 1)) * h
      const up = b.c >= b.o

      // wick
      ctx.strokeStyle = up ? '#f2fff7' : '#ffe4da'
      ctx.lineWidth = 2.25
      ctx.beginPath()
      ctx.moveTo(x, yH)
      ctx.lineTo(x, yL)
      ctx.stroke()

      // body
      const bodyTop = Math.min(yO, yC)
      const bodyH = Math.max(3.5, Math.abs(yC - yO))
      ctx.fillStyle = up ? 'rgba(40, 230, 145, 0.95)' : 'rgba(255, 70, 55, 0.95)'
      ctx.fillRect(x - candleW / 2, bodyTop, candleW, bodyH)
      ctx.strokeStyle = '#ffffff'
      ctx.lineWidth = 1.25
      ctx.strokeRect(x - candleW / 2 + 0.5, bodyTop + 0.5, candleW - 1, bodyH - 1)

      // Bookmap marker: candle wicked into distribution / strong ask
      const highRow = Math.round((b.h - d.priceMin) / (d.priceStep || 1e-9))
      const closeRow = Math.round((b.c - d.priceMin) / (d.priceStep || 1e-9))
      const hitDist =
        strongAskPrices.has(highRow) ||
        strongAskPrices.has(closeRow) ||
        [...strongAskPrices].some((pr) => pr >= closeRow && pr <= highRow)
      if (hitDist && !up) {
        // red down triangle above high = تصريف / rejected at ask wall
        const ty = yH - 10
        ctx.beginPath()
        ctx.moveTo(x, ty + 8)
        ctx.lineTo(x - 6, ty)
        ctx.lineTo(x + 6, ty)
        ctx.closePath()
        ctx.fillStyle = '#ff4d3a'
        ctx.fill()
        ctx.strokeStyle = '#ffd0c0'
        ctx.lineWidth = 1
        ctx.stroke()
      } else if (hitDist && up) {
        // absorbed into ask but closed up — diamond
        ctx.beginPath()
        ctx.moveTo(x, yH - 11)
        ctx.lineTo(x + 5, yH - 6)
        ctx.lineTo(x, yH - 1)
        ctx.lineTo(x - 5, yH - 6)
        ctx.closePath()
        ctx.fillStyle = '#ffb347'
        ctx.fill()
      }
    }
  }

  // —— Bookmap large-trade bubbles (شارات الحجم) ——
  if (showTrades.value && Array.isArray(d.trades)) {
    let tradeMax = 0
    const inView = []
    for (const tr of d.trades) {
      if (tr.t < t0 || tr.t >= t1) continue
      const row = (tr.price - d.priceMin) / (d.priceMax - d.priceMin || 1)
      if (row < 0 || row > 1) continue
      inView.push(tr)
      if (tr.amount > tradeMax) tradeMax = tr.amount
    }
    tradeMax = Math.max(tradeMax, 1)
    for (const tr of inView) {
      const ratio = tr.amount / tradeMax
      if (ratio < MIN_TRADE_RATIO) continue
      const row = (tr.price - d.priceMin) / (d.priceMax - d.priceMin || 1)
      const x = padL + (tr.t - t0 + 0.5) * cellW
      const y = padT + (1 - row) * h
      const r = 3.5 + Math.sqrt(ratio) * 9
      const isSell = tr.side === 'sell'
      ctx.beginPath()
      ctx.fillStyle = isSell ? 'rgba(255, 70, 55, 0.88)' : 'rgba(60, 230, 150, 0.88)'
      ctx.arc(x, y, r, 0, Math.PI * 2)
      ctx.fill()
      ctx.strokeStyle = isSell ? 'rgba(255, 210, 190, 0.95)' : 'rgba(200, 255, 230, 0.95)'
      ctx.lineWidth = 1.5
      ctx.stroke()
      // size label on biggest
      if (ratio >= 0.55) {
        ctx.font = 'bold 9px IBM Plex Sans, ui-sans-serif, sans-serif'
        ctx.textAlign = 'center'
        ctx.fillStyle = '#fff'
        ctx.fillText(fmtSize(tr.amount), x, y - r - 3)
      }
    }
  }

  // —— Volume profile (right): total size at each price in the window ——
  ctx.fillStyle = 'rgba(10, 18, 28, 0.9)'
  ctx.fillRect(profileX - 4, padT - 2, profileW + 8, h + 4)
  ctx.strokeStyle = 'rgba(140,180,210,0.2)'
  ctx.strokeRect(profileX - 4, padT - 2, profileW + 8, h + 4)

  for (let p = 0; p < d.nPrices; p++) {
    const y = padT + (d.nPrices - 1 - p) * cellH
    const midX = profileX + profileW / 2
    // same filter: only meaningful aggregated liquidity
    if (profileBid[p] / profileMax >= MIN_WALL_RATIO) {
      const bidBar = (profileBid[p] / profileMax) * (profileW * 0.48)
      ctx.fillStyle = 'rgba(45, 210, 150, 0.85)'
      ctx.fillRect(midX - bidBar, y + 0.5, bidBar, Math.max(1, cellH - 1))
    }
    if (profileAsk[p] / profileMax >= MIN_WALL_RATIO) {
      const askBar = (profileAsk[p] / profileMax) * (profileW * 0.48)
      ctx.fillStyle = 'rgba(255, 90, 60, 0.85)'
      ctx.fillRect(midX, y + 0.5, askBar, Math.max(1, cellH - 1))
    }
  }
  // profile center line
  ctx.strokeStyle = 'rgba(255,255,255,0.35)'
  ctx.beginPath()
  ctx.moveTo(profileX + profileW / 2, padT)
  ctx.lineTo(profileX + profileW / 2, padT + h)
  ctx.stroke()

  ctx.font = 'bold 9px IBM Plex Sans, ui-sans-serif, sans-serif'
  ctx.textAlign = 'center'
  ctx.fillStyle = '#ff7a5c'
  ctx.fillText('بيع', profileX + profileW * 0.75, padT - 8)
  ctx.fillStyle = '#3fd9a0'
  ctx.fillText('شراء', profileX + profileW * 0.25, padT - 8)
  ctx.fillStyle = '#8aa0b5'
  ctx.font = '8px IBM Plex Sans, ui-sans-serif, sans-serif'
  ctx.fillText('حجم مجمع', profileX + profileW / 2, padT + h + 12)

  // left price axis
  ctx.fillStyle = '#9eb4c8'
  ctx.font = '11px IBM Plex Sans, ui-sans-serif, sans-serif'
  ctx.textAlign = 'right'
  for (let i = 0; i <= 5; i++) {
    const p = d.priceMin + ((d.priceMax - d.priceMin) * i) / 5
    const y = padT + (1 - i / 5) * h
    ctx.fillStyle = 'rgba(140,180,210,0.1)'
    ctx.fillRect(padL, y, w, 1)
    ctx.fillStyle = '#9eb4c8'
    ctx.fillText(p.toFixed(5), padL - 8, y + 3)
  }

  // time axis
  ctx.textAlign = 'center'
  ctx.fillStyle = '#9eb4c8'
  const labelCount = Math.min(8, span)
  const step = Math.max(1, Math.floor(span / labelCount))
  for (let ti = 0; ti < span; ti += step) {
    const x = padL + (ti + 0.5) * cellW
    ctx.fillText(formatTime(d, t0 + ti), x, cssH - 10)
  }

  // side labels
  const avgMidY = midPts.reduce((s, p) => s + p.y, 0) / Math.max(1, midPts.length)
  const labelX = profileX + profileW + 28
  ctx.textAlign = 'center'
  ctx.font = 'bold 11px IBM Plex Sans, ui-sans-serif, sans-serif'
  ctx.fillStyle = 'rgba(255, 90, 70, 0.95)'
  ctx.fillText('بيع', labelX, Math.max(padT + 14, (padT + avgMidY) / 2))
  ctx.fillStyle = 'rgba(40, 220, 150, 0.95)'
  ctx.fillText('شراء', labelX, Math.min(padT + h - 8, (avgMidY + padT + h) / 2))
  ctx.fillStyle = '#fff'
  ctx.font = 'bold 10px IBM Plex Sans, ui-sans-serif, sans-serif'
  ctx.fillText('MID', labelX, avgMidY + 3)

  // header
  ctx.font = 'bold 11px IBM Plex Sans, ui-sans-serif, sans-serif'
  ctx.fillStyle = '#ff7a5c'
  ctx.fillText('↑ بيع Asks — كل ما أسطع = حجم أكبر', padL + w * 0.28, 16)
  ctx.fillStyle = '#3fd9a0'
  ctx.fillText('↓ شراء Bids — كل ما أسطع = حجم أكبر', padL + w * 0.72, 16)

  // intensity scale with real sizes
  const scaleX = padL + 4
  const scaleY = padT + h - 22
  const scaleW = 150
  const scaleH = 10
  for (let i = 0; i < scaleW; i++) {
    const s = i / (scaleW - 1)
    ctx.fillStyle = bidColor(s)
    ctx.fillRect(scaleX + i, scaleY, 1, scaleH / 2)
    ctx.fillStyle = askColor(s)
    ctx.fillRect(scaleX + i, scaleY + scaleH / 2, 1, scaleH / 2)
  }
  ctx.strokeStyle = 'rgba(200,220,240,0.35)'
  ctx.strokeRect(scaleX, scaleY, scaleW, scaleH)
  ctx.fillStyle = '#9eb4c8'
  ctx.font = '9px IBM Plex Sans, ui-sans-serif, sans-serif'
  ctx.textAlign = 'left'
  ctx.fillText(`حد أدنى ${fmtSize(localMax * MIN_WALL_RATIO)}`, scaleX, scaleY - 4)
  ctx.textAlign = 'right'
  ctx.fillText(`أقوى ${fmtSize(localMax)}`, scaleX + scaleW, scaleY - 4)

  // window totals — strong walls only
  let sumBid = 0
  let sumAsk = 0
  for (let ti = 0; ti < span; ti++) {
    for (let p = 0; p < d.nPrices; p++) {
      const li = ti * d.nPrices + p
      const b = bidAmt[li]
      const a = askAmt[li]
      if (b / localMax >= MIN_WALL_RATIO) sumBid += b
      if (a / localMax >= MIN_WALL_RATIO) sumAsk += a
    }
  }
  const midPx = d.mid[Math.min(t1 - 1, t0 + Math.floor(span / 2))] || d.priceMin
  ctx.textAlign = 'left'
  ctx.font = '10px IBM Plex Sans, ui-sans-serif, sans-serif'
  ctx.fillStyle = '#3fd9a0'
  ctx.fillText(
    `جدران شراء: ${fmtSize(sumBid)} (~${fmtUsd(sumBid, midPx)})`,
    padL + 170,
    scaleY + 9
  )
  ctx.fillStyle = '#ff7a5c'
  ctx.fillText(
    `جدران بيع: ${fmtSize(sumAsk)} (~${fmtUsd(sumAsk, midPx)})`,
    padL + 170,
    scaleY + 20
  )

  canvas._map = {
    padL,
    padT,
    padR,
    padB,
    w,
    h,
    cssW,
    cssH,
    t0,
    t1,
    span,
    cellW,
    cellH,
    bidAmt,
    askAmt,
    localMax,
    localBidMax,
    localAskMax,
    profileX,
    profileW
  }
  syncChartVisibleRange()
}

function onMove(ev) {
  const canvas = canvasRef.value
  const d = data.value
  if (!canvas || !d || !canvas._map) return
  const m = canvas._map
  const rect = canvas.getBoundingClientRect()
  const x = ev.clientX - rect.left
  const y = ev.clientY - rect.top
  if (x < m.padL || x > m.padL + m.w || y < m.padT || y > m.padT + m.h) {
    tip.value = null
    return
  }
  const ti = Math.min(m.span - 1, Math.max(0, Math.floor(((x - m.padL) / m.w) * m.span)))
  const t = m.t0 + ti
  const price = priceAt(y - m.padT, m.h, d)
  const pIdx = Math.min(
    d.nPrices - 1,
    Math.max(0, Math.round((price - d.priceMin) / d.priceStep))
  )
  const mid = d.mid[t] || 0
  const li = ti * d.nPrices + pIdx
  const bidQty = m.bidAmt[li] || 0
  const askQty = m.askAmt[li] || 0
  const side = price > mid + 1e-12 ? 'ask' : price < mid - 1e-12 ? 'bid' : 'mid'
  const qty = side === 'ask' ? askQty : side === 'bid' ? bidQty : 0
  const pct = m.localMax > 0 ? (qty / m.localMax) * 100 : 0
  const strong = m.localMax > 0 && qty / m.localMax >= MIN_WALL_RATIO
  tip.value = {
    x: Math.min(ev.clientX - rect.left + 14, m.cssW - 240),
    y: Math.min(ev.clientY - rect.top + 14, m.cssH - 130),
    time: formatTime(d, t),
    price: price.toFixed(5),
    mid: mid.toFixed(5),
    side,
    sideAr: side === 'ask' ? 'بيع · Ask' : side === 'bid' ? 'شراء · Bid' : 'منتصف · Mid',
    qtyLabel: fmtSize(qty),
    usdLabel: fmtUsd(qty, mid || price),
    pct: pct.toFixed(0),
    localMaxLabel: fmtSize(m.localMax),
    hasSize: strong
  }
}

function onLeave() {
  tip.value = null
}

function onResize() {
  if (chart && chartHost.value) {
    chart.applyOptions({ width: chartHost.value.clientWidth })
  }
  drawHeat()
}

function redraw() {
  drawHeat()
}

onMounted(async () => {
  window.addEventListener('resize', onResize)
  await loadList()
  // Prefer newest dataset (live day) when available
  if (datasets.value.length) {
    const newest = [...datasets.value].sort((a, b) =>
      String(b.date).localeCompare(String(a.date))
    )[0]
    selected.value = { symbol: newest.symbol, date: newest.date }
  }
  await loadAll()
  startLiveTimer()
})

onUnmounted(() => {
  window.removeEventListener('resize', onResize)
  stopLiveTimer()
  if (pulseTimer) clearTimeout(pulseTimer)
  destroyChart()
})

watch([showTrades, showCandlesOnHeat, showDistZones, windowHours, windowStartHour, liveFollow], redraw)
watch(liveFollow, (on) => {
  if (on) startLiveTimer()
  else stopLiveTimer()
})
watch(
  () => `${selected.value.symbol}|${selected.value.date}`,
  () => {
    if (liveFollow.value) startLiveTimer()
  }
)
</script>

<template>
  <div class="bookmap">
    <div class="alerts-toolbar">
      <h2>Bookmap · Strategy 01</h2>
      <select
        class="bm-select"
        :value="`${selected.symbol}|${selected.date}`"
        @change="onSelectChange"
      >
        <option
          v-for="ds in datasets"
          :key="ds.symbol + ds.date"
          :value="`${ds.symbol}|${ds.date}`"
        >
          {{ ds.symbol }} · {{ ds.date }}
        </option>
      </select>

      <select v-model.number="windowHours" class="bm-select" title="نافذة العرض">
        <option :value="1">1 ساعة</option>
        <option :value="2">2 ساعة</option>
        <option :value="4">4 ساعات</option>
        <option :value="8">8 ساعات</option>
        <option :value="12">12 ساعة</option>
        <option :value="24">يوم كامل</option>
      </select>

      <label v-if="!liveFollow" class="bm-check">
        بداية UTC
        <input
          v-model.number="windowStartHour"
          class="bm-hour"
          type="number"
          min="0"
          max="23"
          step="1"
        />
      </label>

      <label class="bm-check live-toggle" title="يحتاج scripts/bookmap_live_feed.py ليتحرك السعر">
        <input v-model="liveFollow" type="checkbox" />
        LIVE
      </label>
      <label class="bm-check">
        <input v-model="showCandlesOnHeat" type="checkbox" />
        شموع
      </label>
      <label class="bm-check">
        <input v-model="showTrades" type="checkbox" />
        شارات
      </label>
      <label class="bm-check">
        <input v-model="showDistZones" type="checkbox" />
        تصريف
      </label>
      <button class="ghost" :disabled="loading" @click="loadAll({ soft: false })">Refresh</button>
    </div>

    <div class="bm-price-bar" :class="[priceFlash, { pulse: livePulse, live: liveFollow }]">
      <div class="bm-price-main">
        <span class="bm-sym">{{ selected.symbol }}</span>
        <span class="bm-px">{{ livePriceLabel }}</span>
        <span v-if="candleDelta" class="bm-delta" :class="candleDelta.up ? 'up' : 'down'">
          {{ candleDelta.up ? '+' : '' }}{{ candleDelta.abs.toFixed(5) }}
          ({{ candleDelta.up ? '+' : '' }}{{ candleDelta.pct.toFixed(2) }}%)
        </span>
      </div>
      <div class="bm-price-meta">
        <span v-if="liveFollow" class="bm-live-dot">
          {{ data?.live ? 'LIVE FEED · ملف يتحدّث' : 'تحديث ملف ثابت كل 5ث' }}
          <template v-if="data?.updatedAt"> · {{ String(data.updatedAt).slice(11, 19) }}Z</template>
        </span>
        <span v-if="lastRefreshAt">آخر تحديث {{ lastRefreshAt }}</span>
        <span v-if="lastCandle">O {{ Number(lastCandle.o).toFixed(5) }} · H {{ Number(lastCandle.h).toFixed(5) }} · L {{ Number(lastCandle.l).toFixed(5) }} · C {{ Number(lastCandle.c).toFixed(5) }}</span>
      </div>
    </div>

    <div v-if="orderBoard" class="bm-board">
      <section class="bm-card bm-card-price">
        <header>1) السعر الحالي</header>
        <div class="bm-card-px">{{ orderBoard.midLabel }}</div>
        <p>Mid عند {{ orderBoard.time }} UTC</p>
        <p class="bm-card-hint">الخط الأبيض على الشارت = هذا السعر بين أفضل شراء وأفضل بيع.</p>
      </section>

      <section class="bm-card bm-card-pending">
        <header>2) أوامر معلّقة (لم تُنفَّذ)</header>
        <p class="bm-card-hint">
          الشريط = قوة الجدار مقابل أقوى سيولة معلّقة الآن ({{ fmtSize(orderBoard.localPendMax) }})
        </p>
        <div class="bm-split">
          <div>
            <h4 class="ask-h">بيع Ask فوق السعر · {{ fmtSize(orderBoard.pendingAskTotal) }}</h4>
            <ul v-if="orderBoard.pendingAsks.length" class="bm-pend-list">
              <li v-for="(w, i) in orderBoard.pendingAsks" :key="'a' + i" class="ask">
                <div class="pend-top">
                  <span class="pend-px">{{ w.price.toFixed(5) }}</span>
                  <strong>{{ fmtSize(w.amount) }}</strong>
                  <em class="pend-usd">≈ {{ fmtUsd(w.amount, orderBoard.mid) }}</em>
                </div>
                <div class="pend-bar-track" title="قوة بالنسبة لأقوى جدار">
                  <div
                    class="pend-bar ask"
                    :style="{ width: w.strengthPct + '%' }"
                  />
                </div>
                <div class="pend-meta">
                  <span>{{ w.strengthPct }}% قوة</span>
                  <span>{{ w.impact }}</span>
                  <span>+{{ w.dist.toFixed(5) }} عن السعر</span>
                </div>
              </li>
            </ul>
            <p v-else class="bm-empty-row">لا جدار بيع قوي قريب</p>
          </div>
          <div>
            <h4 class="bid-h">شراء Bid تحت السعر · {{ fmtSize(orderBoard.pendingBidTotal) }}</h4>
            <ul v-if="orderBoard.pendingBids.length" class="bm-pend-list">
              <li v-for="(w, i) in orderBoard.pendingBids" :key="'b' + i" class="bid">
                <div class="pend-top">
                  <span class="pend-px">{{ w.price.toFixed(5) }}</span>
                  <strong>{{ fmtSize(w.amount) }}</strong>
                  <em class="pend-usd">≈ {{ fmtUsd(w.amount, orderBoard.mid) }}</em>
                </div>
                <div class="pend-bar-track" title="قوة بالنسبة لأقوى جدار">
                  <div
                    class="pend-bar bid"
                    :style="{ width: w.strengthPct + '%' }"
                  />
                </div>
                <div class="pend-meta">
                  <span>{{ w.strengthPct }}% قوة</span>
                  <span>{{ w.impact }}</span>
                  <span>−{{ w.dist.toFixed(5) }} عن السعر</span>
                </div>
              </li>
            </ul>
            <p v-else class="bm-empty-row">لا جدار شراء قوي قريب</p>
          </div>
        </div>
      </section>

      <section class="bm-card bm-card-exec">
        <header>3) أوامر منفّذة · صفقات حقيقية</header>
        <p class="bm-card-hint">
          ● الدوائر على الشارت = تم التنفيذ · الشريط = الحجم مقابل أكبر صفقة ({{ fmtSize(orderBoard.tradeMax) }})
          <template v-if="data?.live"> · يتحدّث مع البث الحي</template>
          <template v-else> · ملف تاريخي ثابت</template>
        </p>

        <div class="exec-flow">
          <div class="exec-flow-labels">
            <span class="bid-h">شراء {{ orderBoard.buySharePct }}%</span>
            <span class="exec-pressure">{{ orderBoard.pressure }}</span>
            <span class="ask-h">بيع {{ orderBoard.sellSharePct }}%</span>
          </div>
          <div class="exec-flow-track">
            <div class="exec-flow-buy" :style="{ width: orderBoard.buySharePct + '%' }" />
            <div class="exec-flow-sell" :style="{ width: orderBoard.sellSharePct + '%' }" />
          </div>
          <div class="exec-flow-sizes">
            <span class="bid-h">{{ fmtSize(orderBoard.sumBuy) }} ≈ {{ fmtUsd(orderBoard.sumBuy, orderBoard.mid) }}</span>
            <span class="ask-h">{{ fmtSize(orderBoard.sumSell) }} ≈ {{ fmtUsd(orderBoard.sumSell, orderBoard.mid) }}</span>
          </div>
        </div>

        <ul v-if="orderBoard.executed.length" class="bm-exec-list">
          <li
            v-for="tr in orderBoard.executed"
            :key="tr.id"
            :class="tr.side"
          >
            <div class="exec-top">
              <span class="exec-badge" :class="tr.side">
                {{ tr.side === 'sell' ? 'بيع منفّذ' : 'شراء منفّذ' }}
              </span>
              <span class="exec-time">{{ tr.time }} UTC</span>
              <em class="exec-usd">≈ {{ fmtUsd(tr.amount, orderBoard.mid) }}</em>
            </div>
            <div class="exec-mid">
              <span class="exec-px">@ {{ tr.priceLabel }}</span>
              <strong>{{ fmtSize(tr.amount) }}</strong>
              <span class="exec-vs" :class="tr.vsMid >= 0 ? 'up' : 'down'">
                {{ tr.vsMid >= 0 ? '+' : '' }}{{ tr.vsMid.toFixed(3) }}% من Mid
              </span>
            </div>
            <div class="exec-bar-track" title="حجم الصفقة مقابل أكبر صفقة في النافذة">
              <div
                class="exec-bar"
                :class="tr.side"
                :style="{ width: tr.strengthPct + '%' }"
              />
            </div>
            <div class="exec-meta">
              <span>{{ tr.strengthPct }}% من أكبر صفقة</span>
              <span>{{ tr.impact }}</span>
            </div>
          </li>
        </ul>
        <p v-else class="bm-empty-row">
          {{ data?.live ? 'بانتظار صفقات من البث الحي… (شغّل bookmap_live_feed)' : 'لا صفقات كبيرة في هذه النافذة' }}
        </p>
      </section>
    </div>

    <div v-if="wallScalp" class="bm-scalp">
      <header>
        Wall Scalp BT · {{ wallScalp.symbol }} {{ wallScalp.date }}
        <span>TP {{ wallScalp.tpPct }}% / SL {{ wallScalp.slPct }}% · حجم ${{ Number(wallScalp.notionalPerTrade).toFixed(0) }}</span>
      </header>
      <div class="bm-scalp-grid">
        <div><em>صفقات</em><strong>{{ wallScalp.trades }}</strong></div>
        <div><em>Win%</em><strong>{{ Number(wallScalp.winRate).toFixed(1) }}%</strong></div>
        <div><em>TP/SL</em><strong>{{ wallScalp.tp }}/{{ wallScalp.sl }}</strong></div>
        <div><em>PF</em><strong>{{ Number(wallScalp.profitFactor).toFixed(2) }}</strong></div>
        <div><em>PnL</em><strong :class="wallScalp.pnlUsd >= 0 ? 'up' : 'down'">${{ Number(wallScalp.pnlUsd).toFixed(2) }}</strong></div>
        <div><em>AvgR</em><strong>{{ Number(wallScalp.avgR).toFixed(2) }}</strong></div>
      </div>
      <p>
        منطق: جدار Bid كبير → لونغ صغير · جدار Ask كبير → شورت صغير · ستوب/تيك سكالب ضيق جداً
      </p>
    </div>

    <p class="bm-range">{{ viewLabel }}</p>
    <p class="meta">{{ rangeLabel }}</p>
    <p class="meta">{{ meta }}</p>

    <p v-if="error" class="empty">{{ error }}</p>
    <p v-else-if="loading" class="empty">Loading chart + heatmap…</p>

    <div v-show="!loading && data" class="bm-stack">
      <div class="bm-chart-pane">
        <div class="bm-pane-label">شموع 5m (نفس نافذة الوقت)</div>
        <div ref="chartHost" class="bm-chart-host" />
      </div>

      <div class="bm-canvas-wrap">
        <div class="bm-pane-label">
          شموع + سعر + شارات · تصريف على جدران البيع
          <span v-if="liveFollow" class="bm-live-inline"> · يتحرك مع التسجيل</span>
        </div>
        <canvas ref="canvasRef" @mousemove="onMove" @mouseleave="onLeave" />
        <div
          v-if="tip"
          class="bm-tip"
          :class="tip.side"
          :style="{ left: tip.x + 'px', top: tip.y + 'px' }"
        >
          <div class="tip-side">{{ tip.sideAr }}</div>
          <div>{{ tip.time }} UTC · {{ tip.price }}</div>
          <div class="tip-muted">Mid {{ tip.mid }}</div>
          <template v-if="tip.hasSize">
            <div class="tip-size">الحجم: {{ tip.qtyLabel }} ≈ {{ tip.usdLabel }}</div>
            <div>{{ tip.pct }}% من أقوى جدار في النافذة ({{ tip.localMaxLabel }})</div>
          </template>
          <div v-else class="tip-muted">لا سيولة قوية هنا</div>
        </div>
        <div class="bm-legend">
          <span class="ask">بيع / تصريف</span>
          <span class="bid">شراء</span>
          <span class="mid">Mid</span>
          <span class="tri">▼ رفض عند العرض</span>
          <span class="bub">● صفقة كبيرة</span>
        </div>
      </div>
    </div>
  </div>
</template>

<style scoped>
.bookmap {
  display: flex;
  flex-direction: column;
  gap: 8px;
  min-height: 0;
}

.bm-select {
  background: var(--bg2, #132536);
  color: var(--text, #e7f0f7);
  border: 1px solid var(--line, rgba(140, 180, 210, 0.25));
  border-radius: 8px;
  padding: 6px 10px;
}

.bm-hour {
  width: 3.2rem;
  margin-inline-start: 6px;
  background: var(--bg2, #132536);
  color: var(--text, #e7f0f7);
  border: 1px solid var(--line, rgba(140, 180, 210, 0.25));
  border-radius: 6px;
  padding: 4px 6px;
}

.bm-check {
  display: inline-flex;
  align-items: center;
  gap: 6px;
  color: var(--muted, #8aa0b5);
  font-size: 0.9rem;
}

.bm-range {
  margin: 0;
  color: #e7f0f7;
  font-weight: 600;
  font-size: 0.95rem;
}

.live-toggle {
  color: #ffe566 !important;
  font-weight: 700;
}

.bm-price-bar {
  display: flex;
  flex-wrap: wrap;
  align-items: baseline;
  justify-content: space-between;
  gap: 10px 18px;
  padding: 12px 14px;
  border-radius: 12px;
  background: linear-gradient(90deg, rgba(8, 22, 34, 0.95), rgba(18, 40, 58, 0.9));
  border: 1px solid rgba(140, 180, 210, 0.22);
  transition: border-color 0.35s ease, box-shadow 0.35s ease;
}

.bm-price-bar.live {
  border-color: rgba(255, 229, 102, 0.35);
}

.bm-price-bar.pulse.up {
  box-shadow: 0 0 0 1px rgba(47, 214, 123, 0.55), 0 0 18px rgba(47, 214, 123, 0.25);
}
.bm-price-bar.pulse.down {
  box-shadow: 0 0 0 1px rgba(255, 90, 70, 0.55), 0 0 18px rgba(255, 90, 70, 0.25);
}

.bm-price-main {
  display: flex;
  align-items: baseline;
  gap: 12px;
  flex-wrap: wrap;
}

.bm-sym {
  font-size: 0.85rem;
  color: #8aa0b5;
  letter-spacing: 0.04em;
}

.bm-px {
  font-size: 1.85rem;
  font-weight: 750;
  font-variant-numeric: tabular-nums;
  color: #f4f7fb;
  line-height: 1;
}

.bm-price-bar.pulse.up .bm-px { color: #4ae0a8; }
.bm-price-bar.pulse.down .bm-px { color: #ff8a70; }

.bm-delta {
  font-size: 0.95rem;
  font-weight: 650;
  font-variant-numeric: tabular-nums;
}
.bm-delta.up { color: #4ae0a8; }
.bm-delta.down { color: #ff8a70; }

.bm-price-meta {
  display: flex;
  flex-wrap: wrap;
  gap: 10px 14px;
  font-size: 12px;
  color: #8aa0b5;
}

.bm-live-dot {
  color: #ffe566;
  font-weight: 700;
}

.bm-live-dot::before {
  content: '';
  display: inline-block;
  width: 7px;
  height: 7px;
  margin-right: 6px;
  border-radius: 50%;
  background: #ffe566;
  box-shadow: 0 0 8px #ffe566;
  animation: bm-blink 1.2s ease-in-out infinite;
  vertical-align: 0;
}

@keyframes bm-blink {
  0%, 100% { opacity: 1; }
  50% { opacity: 0.35; }
}

.bm-live-inline {
  color: #ffe566;
  font-weight: 600;
}

.bm-scalp {
  border-radius: 12px;
  padding: 12px 14px;
  background: rgba(12, 28, 22, 0.85);
  border: 1px solid rgba(74, 224, 168, 0.28);
}

.bm-scalp header {
  display: flex;
  flex-wrap: wrap;
  gap: 8px 14px;
  justify-content: space-between;
  font-weight: 700;
  color: #e7f0f7;
  font-size: 13px;
  margin-bottom: 10px;
}

.bm-scalp header span {
  font-weight: 500;
  color: #8aa0b5;
  font-size: 12px;
}

.bm-scalp-grid {
  display: grid;
  grid-template-columns: repeat(6, minmax(70px, 1fr));
  gap: 8px;
}

@media (max-width: 800px) {
  .bm-scalp-grid { grid-template-columns: repeat(3, 1fr); }
}

.bm-scalp-grid div {
  background: rgba(255, 255, 255, 0.04);
  border-radius: 8px;
  padding: 8px;
}

.bm-scalp-grid em {
  display: block;
  font-style: normal;
  font-size: 11px;
  color: #8aa0b5;
}

.bm-scalp-grid strong {
  font-size: 1.05rem;
  color: #f0f4f8;
}

.bm-scalp-grid strong.up { color: #4ae0a8; }
.bm-scalp-grid strong.down { color: #ff8a70; }

.bm-scalp > p {
  margin: 10px 0 0;
  font-size: 12px;
  color: #9eb4c8;
}

.bm-board {
  display: grid;
  grid-template-columns: minmax(160px, 0.7fr) minmax(260px, 1.4fr) minmax(220px, 1fr);
  gap: 10px;
}

@media (max-width: 960px) {
  .bm-board {
    grid-template-columns: 1fr;
  }
}

.bm-card {
  border-radius: 12px;
  padding: 12px 14px;
  background: rgba(6, 14, 22, 0.92);
  border: 1px solid rgba(140, 180, 210, 0.2);
  min-height: 0;
}

.bm-card header {
  font-weight: 750;
  font-size: 13px;
  margin-bottom: 8px;
  color: #e7f0f7;
}

.bm-card-price {
  border-color: rgba(255, 229, 102, 0.35);
  background: linear-gradient(160deg, rgba(40, 35, 10, 0.55), rgba(6, 14, 22, 0.95));
}

.bm-card-pending {
  border-color: rgba(140, 180, 210, 0.28);
}

.bm-pend-list li {
  display: flex;
  flex-direction: column;
  gap: 5px;
  padding: 8px;
  background: rgba(255, 255, 255, 0.035);
  border-radius: 8px;
}

.bm-pend-list li.ask {
  border-inline-start: 3px solid #ff8a70;
}
.bm-pend-list li.bid {
  border-inline-start: 3px solid #4ae0a8;
}

.pend-top {
  display: flex;
  flex-wrap: wrap;
  align-items: baseline;
  gap: 8px;
  font-variant-numeric: tabular-nums;
  font-size: 12px;
  color: #c5d6e6;
}

.pend-top strong {
  color: #f0f4f8;
  font-size: 13px;
}

.pend-usd {
  font-style: normal;
  color: #8aa0b5;
  margin-inline-start: auto;
}

.pend-bar-track {
  height: 8px;
  border-radius: 999px;
  background: rgba(255, 255, 255, 0.08);
  overflow: hidden;
}

.pend-bar {
  height: 100%;
  border-radius: 999px;
  transition: width 0.35s ease;
  min-width: 2px;
}

.pend-bar.ask {
  background: linear-gradient(90deg, #c9442e, #ff8a70 55%, #ffd0c0);
}
.pend-bar.bid {
  background: linear-gradient(90deg, #1a8f68, #4ae0a8 55%, #b8ffe0);
}

.pend-meta {
  display: flex;
  flex-wrap: wrap;
  gap: 6px 12px;
  font-size: 11px;
  color: #8aa0b5;
}

.bm-card-exec {
  border-color: rgba(255, 160, 80, 0.3);
}

.exec-flow {
  display: flex;
  flex-direction: column;
  gap: 6px;
  margin-bottom: 12px;
  padding: 10px;
  border-radius: 10px;
  background: rgba(255, 255, 255, 0.03);
}

.exec-flow-labels,
.exec-flow-sizes {
  display: flex;
  justify-content: space-between;
  align-items: center;
  gap: 8px;
  font-size: 12px;
  font-weight: 700;
}

.exec-pressure {
  color: #e7f0f7;
  font-size: 11px;
  font-weight: 650;
  padding: 2px 8px;
  border-radius: 999px;
  background: rgba(255, 255, 255, 0.06);
}

.exec-flow-track {
  display: flex;
  height: 10px;
  border-radius: 999px;
  overflow: hidden;
  background: rgba(255, 255, 255, 0.06);
}

.exec-flow-buy {
  background: linear-gradient(90deg, #1a8f68, #4ae0a8);
  min-width: 2px;
  transition: width 0.35s ease;
}
.exec-flow-sell {
  background: linear-gradient(90deg, #ff8a70, #c9442e);
  min-width: 2px;
  transition: width 0.35s ease;
}

.exec-flow-sizes {
  font-weight: 600;
  font-size: 11px;
}

.bm-exec-list {
  list-style: none;
  margin: 0;
  padding: 0;
  display: flex;
  flex-direction: column;
  gap: 8px;
  max-height: 320px;
  overflow: auto;
}

.bm-exec-list li {
  display: flex;
  flex-direction: column;
  gap: 5px;
  padding: 9px 10px;
  border-radius: 8px;
  background: rgba(255, 255, 255, 0.035);
}

.bm-exec-list li.buy {
  border-inline-start: 3px solid #4ae0a8;
}
.bm-exec-list li.sell {
  border-inline-start: 3px solid #ff8a70;
}

.exec-top,
.exec-mid,
.exec-meta {
  display: flex;
  flex-wrap: wrap;
  align-items: baseline;
  gap: 8px 10px;
  font-size: 12px;
}

.exec-badge {
  font-weight: 750;
  font-size: 11px;
  padding: 2px 8px;
  border-radius: 999px;
}
.exec-badge.buy {
  color: #0d3d2c;
  background: #4ae0a8;
}
.exec-badge.sell {
  color: #4a1510;
  background: #ff8a70;
}

.exec-time {
  color: #8aa0b5;
  font-variant-numeric: tabular-nums;
}

.exec-usd {
  margin-inline-start: auto;
  font-style: normal;
  color: #9eb4c8;
}

.exec-px {
  font-variant-numeric: tabular-nums;
  color: #c5d6e6;
}

.exec-mid strong {
  color: #f0f4f8;
  font-size: 13px;
}

.exec-vs {
  font-size: 11px;
  font-variant-numeric: tabular-nums;
}
.exec-vs.up { color: #4ae0a8; }
.exec-vs.down { color: #ff8a70; }

.exec-bar-track {
  height: 8px;
  border-radius: 999px;
  background: rgba(255, 255, 255, 0.08);
  overflow: hidden;
}

.exec-bar {
  height: 100%;
  border-radius: 999px;
  min-width: 2px;
  transition: width 0.35s ease;
}
.exec-bar.buy {
  background: linear-gradient(90deg, #1a8f68, #4ae0a8 55%, #b8ffe0);
}
.exec-bar.sell {
  background: linear-gradient(90deg, #c9442e, #ff8a70 55%, #ffd0c0);
}

.exec-meta {
  font-size: 11px;
  color: #8aa0b5;
}

.bm-card-px {
  font-size: 1.7rem;
  font-weight: 750;
  font-variant-numeric: tabular-nums;
  color: #ffe566;
  line-height: 1.1;
}

.bm-card p {
  margin: 4px 0 0;
  font-size: 12px;
  color: #8aa0b5;
}

.bm-card-hint {
  margin-bottom: 8px !important;
  color: #9eb4c8 !important;
}

.bm-split {
  display: grid;
  grid-template-columns: 1fr 1fr;
  gap: 10px;
}

.bm-card h4 {
  margin: 0 0 6px;
  font-size: 12px;
  font-weight: 700;
}

.ask-h { color: #ff8a70; }
.bid-h { color: #4ae0a8; }

.bm-card ul {
  list-style: none;
  margin: 0;
  padding: 0;
  display: flex;
  flex-direction: column;
  gap: 4px;
}

.bm-card li {
  display: grid;
  grid-template-columns: 1fr auto auto;
  gap: 8px;
  font-size: 12px;
  font-variant-numeric: tabular-nums;
  padding: 4px 6px;
  border-radius: 6px;
  background: rgba(255, 255, 255, 0.03);
  color: #c5d6e6;
}

.bm-card li strong { color: #f0f4f8; }
.bm-card li em {
  font-style: normal;
  color: #8aa0b5;
  font-size: 11px;
}

.bm-empty-row {
  font-size: 12px;
  color: #6d8296;
  margin: 0;
}

.meta {
  margin: 0;
  color: var(--muted, #8aa0b5);
  font-size: 0.85rem;
}

.bm-guide {
  display: grid;
  grid-template-columns: repeat(auto-fit, minmax(220px, 1fr));
  gap: 8px;
}

.bm-guide > div {
  border-radius: 10px;
  padding: 10px 12px;
  font-size: 12.5px;
  line-height: 1.45;
  color: #c5d6e6;
}

.bm-guide strong {
  display: block;
  margin-bottom: 2px;
  font-size: 13px;
}

.g-ask {
  background: rgba(180, 45, 40, 0.18);
  border: 1px solid rgba(255, 100, 80, 0.35);
}
.g-ask strong { color: #ff8a70; }

.g-bid {
  background: rgba(20, 120, 85, 0.18);
  border: 1px solid rgba(50, 210, 150, 0.35);
}
.g-bid strong { color: #4ae0a8; }

.g-mid {
  background: rgba(200, 210, 220, 0.08);
  border: 1px solid rgba(200, 210, 220, 0.22);
}
.g-mid strong { color: #f0f4f8; }

.bm-stack {
  display: flex;
  flex-direction: column;
  gap: 10px;
}

.bm-chart-pane,
.bm-canvas-wrap {
  position: relative;
  border: 1px solid var(--line, rgba(140, 180, 210, 0.18));
  border-radius: 12px;
  overflow: hidden;
  background: #040910;
}

.bm-pane-label {
  padding: 8px 12px 0;
  font-size: 12px;
  color: #8aa0b5;
}

.bm-chart-host {
  width: 100%;
  height: 200px;
}

.bm-tip {
  position: absolute;
  pointer-events: none;
  z-index: 2;
  background: rgba(5, 12, 20, 0.96);
  border: 1px solid rgba(140, 180, 210, 0.3);
  border-radius: 10px;
  padding: 10px 12px;
  font-size: 12px;
  color: #e7f0f7;
  min-width: 190px;
  line-height: 1.45;
  box-shadow: 0 8px 24px rgba(0, 0, 0, 0.45);
}

.bm-tip.ask { border-color: rgba(255, 100, 80, 0.55); }
.bm-tip.bid { border-color: rgba(50, 210, 150, 0.55); }
.bm-tip.mid { border-color: rgba(255, 255, 255, 0.45); }

.tip-side {
  font-weight: 700;
  margin-bottom: 4px;
  font-size: 13px;
}
.bm-tip.ask .tip-side { color: #ff8a70; }
.bm-tip.bid .tip-side { color: #4ae0a8; }
.bm-tip.mid .tip-side { color: #fff; }

.tip-size {
  font-weight: 700;
  font-size: 13px;
  margin-top: 4px;
}
.bm-tip.ask .tip-size { color: #ffb09a; }
.bm-tip.bid .tip-size { color: #7dffc4; }

.tip-muted { color: #8aa0b5; font-size: 11px; }

.bm-legend {
  display: flex;
  flex-wrap: wrap;
  gap: 16px;
  padding: 8px 12px 10px;
  font-size: 12px;
  color: #8aa0b5;
}

.bm-legend .bid::before,
.bm-legend .ask::before,
.bm-legend .mid::before,
.bm-legend .tri::before,
.bm-legend .bub::before {
  content: '';
  display: inline-block;
  width: 10px;
  height: 10px;
  border-radius: 2px;
  margin-right: 6px;
  vertical-align: -1px;
}

.bm-legend .bid::before { background: #2fd6a0; }
.bm-legend .ask::before { background: #ff6a3d; }
.bm-legend .mid::before { background: #f4f7fb; }
.bm-legend .tri::before {
  width: 0;
  height: 0;
  border-left: 5px solid transparent;
  border-right: 5px solid transparent;
  border-top: 9px solid #ff4d3a;
  background: transparent;
  border-radius: 0;
}
.bm-legend .bub::before {
  border-radius: 50%;
  background: #ff4637;
  box-shadow: 0 0 0 1px #ffd0be;
}
</style>

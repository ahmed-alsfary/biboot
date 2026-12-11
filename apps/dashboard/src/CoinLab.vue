<script setup>
import { computed, onMounted, ref, watch } from 'vue'
import { fetchCoinLab } from './api/client'
import CandleChart from './CandleChart.vue'

const STORAGE_KEY = 'biboot.coinWatchlist'

const input = ref('')
const busy = ref(false)
const error = ref('')
const report = ref(null)
const watchlist = ref([])
const active = ref('')

const overview = computed(() => report.value?.overview || null)
const vp24 = computed(() => report.value?.volumeProfile24h || null)
const vp72 = computed(() => report.value?.volumeProfile72h || null)
const mas = computed(() => report.value?.movingAverages || null)
const scenarios = computed(() => report.value?.scenarios || null)
const liq = computed(() => report.value?.liquidity || null)
const mom = computed(() => report.value?.momentum || null)
const flow = computed(() => report.value?.flow || null)
const gates = computed(() => report.value?.strategyGates || null)
const reading = computed(() => report.value?.reading || [])
const spark = computed(() => report.value?.sparkline || [])
const candles15m = computed(() => report.value?.candles15m || [])
const candles1h = computed(() => report.value?.candles1h || [])

const sparkPath = computed(() => {
  const pts = spark.value
  if (!pts.length) return ''
  const xs = pts.map((p) => p.t)
  const ys = pts.map((p) => p.c)
  const minX = Math.min(...xs)
  const maxX = Math.max(...xs)
  const minY = Math.min(...ys)
  const maxY = Math.max(...ys)
  const w = 320
  const h = 72
  const dx = maxX === minX ? 1 : maxX - minX
  const dy = maxY === minY ? 1 : maxY - minY
  return pts
    .map((p, i) => {
      const x = ((p.t - minX) / dx) * w
      const y = h - ((p.c - minY) / dy) * h
      return `${i === 0 ? 'M' : 'L'}${x.toFixed(1)},${y.toFixed(1)}`
    })
    .join(' ')
})

const maxBin24 = computed(() => {
  const bins = vp24.value?.bins || []
  return Math.max(1, ...bins.map((b) => Number(b.volumePercent) || 0))
})

const maxBin72 = computed(() => {
  const bins = vp72.value?.bins || []
  return Math.max(1, ...bins.map((b) => Number(b.volumePercent) || 0))
})

const vpBins24 = computed(() => [...(vp24.value?.bins || [])].reverse())
const vpBins72 = computed(() => [...(vp72.value?.bins || [])].reverse())

function normalize(raw) {
  let s = String(raw || '')
    .trim()
    .toUpperCase()
    .replace(/[-/\s]/g, '')
  if (!s) return ''
  if (!s.endsWith('USDT')) s += 'USDT'
  return s
}

function loadWatchlist() {
  try {
    const raw = localStorage.getItem(STORAGE_KEY)
    const list = raw ? JSON.parse(raw) : []
    watchlist.value = Array.isArray(list) ? list.filter((x) => typeof x === 'string') : []
  } catch {
    watchlist.value = []
  }
}

function saveWatchlist() {
  localStorage.setItem(STORAGE_KEY, JSON.stringify(watchlist.value))
}

function addCoin() {
  const sym = normalize(input.value)
  if (!sym) {
    error.value = 'اكتب اسم العملة'
    return
  }
  if (!watchlist.value.includes(sym)) {
    watchlist.value = [sym, ...watchlist.value]
    saveWatchlist()
  }
  input.value = ''
  selectCoin(sym)
}

function removeCoin(sym, e) {
  e?.stopPropagation?.()
  watchlist.value = watchlist.value.filter((x) => x !== sym)
  saveWatchlist()
  if (active.value === sym) {
    active.value = ''
    report.value = null
  }
}

async function selectCoin(sym) {
  active.value = sym
  await analyze(sym)
}

async function analyze(sym) {
  const symbol = normalize(sym || active.value || input.value)
  if (!symbol) {
    error.value = 'اختر عملة أو أضف واحدة'
    return
  }
  error.value = ''
  busy.value = true
  report.value = null
  active.value = symbol
  try {
    report.value = await fetchCoinLab(symbol)
    if (report.value?.error && !report.value?.overview) {
      error.value = report.value.error
    }
  } catch (e) {
    error.value = e.message || 'فشل التحليل'
  } finally {
    busy.value = false
  }
}

function onKey(e) {
  if (e.key === 'Enter') addCoin()
}

function fmt(n, d = 4) {
  if (n == null || Number.isNaN(Number(n))) return '—'
  const x = Number(n)
  if (Math.abs(x) >= 1000) return x.toLocaleString(undefined, { maximumFractionDigits: 0 })
  if (Math.abs(x) >= 1) return x.toFixed(Math.min(d, 4))
  return x.toFixed(Math.min(d, 6))
}

function pct(n) {
  if (n == null) return '—'
  const x = Number(n)
  return `${x >= 0 ? '+' : ''}${x.toFixed(2)}%`
}

function locLabel(loc) {
  if (loc === 'above_vah') return 'فوق منطقة القيمة (امتداد صاعد)'
  if (loc === 'below_val') return 'تحت منطقة القيمة (ضعف)'
  if (loc === 'inside_va') return 'داخل منطقة القيمة (توازن)'
  return loc || '—'
}

function locHint(loc) {
  if (loc === 'above_vah') return 'السعر يجري فوق أعلى منطقة تداول كثيفة — غالباً امتداد؛ راقب رفض العودة.'
  if (loc === 'below_val') return 'السعر تحت أدنى منطقة تداول كثيفة — ضغط بيع أو بحث عن دعم جديد.'
  if (loc === 'inside_va') return 'السعر يتداول حيث تركّز معظم الحجم — منطقة محايدة نسبياً.'
  return ''
}

function barWidth(pctVol, maxPct) {
  const m = maxPct || 1
  return `${Math.max(6, (Number(pctVol) / m) * 100)}%`
}

function vpRowClass(b) {
  return {
    poc: b.isPoc,
    vah: b.isVah,
    val: b.isVal,
    now: b.isNow,
    inva: b.inValueArea,
    out: !b.inValueArea
  }
}

function buyWidth(b, maxPct) {
  const total = Math.max(6, (Number(b.volumePercent) / (maxPct || 1)) * 100)
  const buy = Math.min(100, Math.max(0, Number(b.takerBuyPercent ?? 50)))
  return `${(total * buy) / 100}%`
}

function sellWidth(b, maxPct) {
  const total = Math.max(6, (Number(b.volumePercent) / (maxPct || 1)) * 100)
  const buy = Math.min(100, Math.max(0, Number(b.takerBuyPercent ?? 50)))
  return `${total - (total * buy) / 100}%`
}

function topNodes(vp) {
  return (vp?.topNodes || []).slice(0, 5)
}

function vpTag(b) {
  const tags = []
  if (b.isPoc) tags.push('POC')
  if (b.isVah) tags.push('VAH')
  if (b.isVal) tags.push('VAL')
  if (b.isNow) tags.push('الآن')
  return tags.join(' · ')
}

function rsiClass(v) {
  if (v == null) return ''
  const x = Number(v)
  if (x >= 70) return 'down'
  if (x <= 30) return 'up'
  return ''
}

function macdHistClass(v) {
  if (v == null) return ''
  const x = Number(v)
  if (x > 0) return 'up'
  if (x < 0) return 'down'
  return ''
}

function fmtMacd(v) {
  if (v == null || Number.isNaN(Number(v))) return '—'
  const x = Number(v)
  const abs = Math.abs(x)
  if (abs >= 1) return x.toFixed(4)
  if (abs >= 0.01) return x.toFixed(6)
  return x.toFixed(8)
}

function adxClass(v) {
  if (v == null) return ''
  const x = Number(v)
  if (x >= 40) return 'up'
  if (x < 20) return 'down'
  return ''
}

function volRatioClass(v) {
  if (v == null) return ''
  const x = Number(v)
  if (x >= 2) return 'up'
  if (x < 1) return 'down'
  return ''
}

function fmtVol(v) {
  if (v == null || Number.isNaN(Number(v))) return '—'
  const x = Number(v)
  if (x >= 1_000_000) return `${(x / 1_000_000).toFixed(2)}M`
  if (x >= 1_000) return `${(x / 1_000).toFixed(1)}K`
  return x.toFixed(0)
}

function scenarioBiasClass(bias) {
  if (!bias) return ''
  if (bias === 'long' || bias === 'long-lean') return 'up'
  if (bias === 'short' || bias === 'short-lean') return 'down'
  return ''
}

onMounted(() => {
  loadWatchlist()
})

watch(watchlist, saveWatchlist)
</script>

<template>
  <section class="coin-lab">
    <header class="lab-head">
      <div>
        <h2>مراقبة عملة</h2>
        <p class="muted">أضف العملة التي تريدها فقط — تحليل VP / MA / سيولة / تدفق. بدون رادار تلقائي.</p>
      </div>
      <div class="search">
        <input
          v-model="input"
          type="text"
          placeholder="مثال: EDEN أو ZETA"
          spellcheck="false"
          @keydown="onKey"
        />
        <button class="primary" :disabled="busy || !input.trim()" @click="addCoin">
          إضافة وتحليل
        </button>
      </div>
    </header>

    <div class="watch-row" v-if="watchlist.length">
      <button
        v-for="sym in watchlist"
        :key="sym"
        class="chip"
        :class="{ active: active === sym }"
        @click="selectCoin(sym)"
      >
        {{ sym.replace('USDT', '') }}
        <span class="x" title="إزالة" @click="removeCoin(sym, $event)">×</span>
      </button>
      <button
        v-if="active"
        class="ghost"
        :disabled="busy"
        @click="analyze(active)"
      >
        {{ busy ? 'جاري التحليل…' : 'تحديث' }}
      </button>
    </div>

    <p v-if="error" class="err">{{ error }}</p>

    <template v-if="overview">
      <div class="hero-row">
        <div class="price-card">
          <p class="sym">{{ report.symbol }}</p>
          <p class="px">{{ fmt(overview.lastPrice, 6) }}</p>
          <p class="chg" :class="overview.change24hPercent >= 0 ? 'up' : 'down'">
            {{ pct(overview.change24hPercent) }} · 24 ساعة
          </p>
          <svg class="spark" viewBox="0 0 320 72" preserveAspectRatio="none" aria-hidden="true">
            <path :d="sparkPath" fill="none" stroke="currentColor" stroke-width="2" />
          </svg>
        </div>
        <div class="stat-grid">
          <div><span>أعلى 24س</span><strong>{{ fmt(overview.high24h, 6) }}</strong></div>
          <div><span>أدنى 24س</span><strong>{{ fmt(overview.low24h, 6) }}</strong></div>
          <div><span>حجم اقتباس</span><strong>${{ fmt(overview.quoteVolume24h, 0) }}</strong></div>
          <div><span>صفقات</span><strong>{{ fmt(overview.trades24h, 0) }}</strong></div>
          <div>
            <span>تمويل</span>
            <strong>{{
              overview.lastFundingRate != null
                ? (overview.lastFundingRate * 100).toFixed(4) + '%'
                : '—'
            }}</strong>
          </div>
          <div>
            <span>OI</span>
            <strong>{{ overview.openInterest != null ? fmt(overview.openInterest, 0) : '—' }}</strong>
          </div>
        </div>
      </div>

      <CandleChart
        :symbol="report?.symbol || active"
        :candles15m="candles15m"
        :candles1h="candles1h"
        :volume-profile24h="vp24"
        :volume-profile72h="vp72"
      />

      <div class="reading" v-if="reading.length">
        <h3>الخلاصة</h3>
        <ul>
          <li v-for="(line, i) in reading" :key="i">{{ line }}</li>
        </ul>
      </div>

      <article v-if="scenarios" class="panel scenarios">
        <h3>سيناريو LONG / SHORT</h3>
        <p class="muted" :class="scenarioBiasClass(scenarios.primaryBias)">
          {{ scenarios.primaryNote }}
        </p>
        <div class="scenario-grid">
          <div
            v-for="side in [scenarios.long15m, scenarios.short15m, scenarios.long1h, scenarios.short1h]"
            :key="side.bias + side.timeframe"
            class="scenario-card"
            :class="[side.bias, { confluence: side.confluence }]"
          >
            <header>
              <strong>{{ side.bias === 'long' ? 'LONG' : 'SHORT' }} · {{ side.timeframe === '15m' ? '15م' : '1س' }}</strong>
              <span>{{ side.score }}/{{ side.maxScore }}</span>
            </header>
            <p class="verdict" :class="side.confluence ? (side.bias === 'long' ? 'up' : 'down') : ''">
              {{ side.verdict }}
            </p>
            <ul class="checks">
              <li v-for="c in side.checks" :key="c.id" :class="{ pass: c.pass, fail: !c.pass }">
                <span class="mark">{{ c.pass ? '✓' : '✗' }}</span>
                <div>
                  <strong>{{ c.label }}</strong>
                  <small>{{ c.detail }}</small>
                </div>
              </li>
            </ul>
          </div>
        </div>
      </article>

      <section v-if="vp24 || vp72" class="vp-section">
        <header class="vp-section-head">
          <div>
            <h3>Volume Profile · أين تركّز الحجم؟</h3>
            <p class="muted">
              يوضّح مستويات السعر التي تم فيها أكبر تداول. الشريط الأطول = حجم أكبر عند ذلك السعر.
            </p>
          </div>
          <ul class="vp-legend">
            <li><i class="lg poc" /> <b>POC</b> أكثر سعر تداولاً (نقطة تحكم)</li>
            <li><i class="lg vah" /> <b>VAH</b> أعلى منطقة القيمة (~70% من الحجم)</li>
            <li><i class="lg val" /> <b>VAL</b> أدنى منطقة القيمة</li>
            <li><i class="lg now" /> <b>الآن</b> سعر العملة الحالي</li>
            <li><i class="lg buy" /> شراء (تيكر باي) · <i class="lg sell" /> بيع</li>
          </ul>
        </header>

        <div class="vp-grid">
          <article v-if="vp24" class="panel vp-card">
            <div class="vp-card-head">
              <h4>آخر 24 ساعة</h4>
              <span class="vp-loc" :class="vp24.location">{{ locLabel(vp24.location) }}</span>
            </div>
            <p class="vp-hint">{{ locHint(vp24.location) }}</p>
            <div class="vp-metrics">
              <div>
                <span>POC · نقطة التحكم</span>
                <strong>{{ fmt(vp24.poc, 6) }}</strong>
                <small>السعر vs POC: {{ pct(vp24.priceVsPocPercent) }}</small>
              </div>
              <div>
                <span>VAL → VAH · منطقة القيمة</span>
                <strong>{{ fmt(vp24.val, 6) }} → {{ fmt(vp24.vah, 6) }}</strong>
                <small>عرض المنطقة {{ vp24.vaWidthPercent.toFixed(1) }}% من النطاق</small>
              </div>
              <div>
                <span>نطاق السعر</span>
                <strong>{{ fmt(vp24.rangeLow, 5) }} – {{ fmt(vp24.rangeHigh, 5) }}</strong>
                <small>تيكر شراء {{ vp24.takerBuyPercent.toFixed(1) }}%</small>
              </div>
            </div>
            <div class="vp-nodes" v-if="topNodes(vp24).length">
              <h5>أقوى عقد حجم (HVN)</h5>
              <div class="vp-node-row" v-for="(n, i) in topNodes(vp24)" :key="'n24-' + i">
                <span>{{ fmt(n.price, 6) }}</span>
                <strong>{{ Number(n.volumePercent).toFixed(1) }}%</strong>
                <em :class="n.takerBuyPercent >= 50 ? 'up' : 'down'">
                  شراء {{ Number(n.takerBuyPercent).toFixed(0) }}%
                </em>
              </div>
            </div>
            <div class="vp-bars" dir="ltr">
              <div
                v-for="(b, i) in vpBins24"
                :key="'24-' + i"
                class="vp-row"
                :class="vpRowClass(b)"
              >
                <span class="vp-px">{{ fmt(b.price, 5) }}</span>
                <div class="vp-track split">
                  <div class="vp-fill sell" :style="{ width: sellWidth(b, maxBin24) }" />
                  <div class="vp-fill buy" :style="{ width: buyWidth(b, maxBin24) }" />
                </div>
                <span class="vp-pct">{{ Number(b.volumePercent).toFixed(1) }}%</span>
                <span class="vp-tag">{{ vpTag(b) }}</span>
              </div>
            </div>
          </article>

          <article v-if="vp72" class="panel vp-card">
            <div class="vp-card-head">
              <h4>آخر 72 ساعة</h4>
              <span class="vp-loc" :class="vp72.location">{{ locLabel(vp72.location) }}</span>
            </div>
            <p class="vp-hint">{{ locHint(vp72.location) }}</p>
            <div class="vp-metrics">
              <div>
                <span>POC · نقطة التحكم</span>
                <strong>{{ fmt(vp72.poc, 6) }}</strong>
                <small>السعر vs POC: {{ pct(vp72.priceVsPocPercent) }}</small>
              </div>
              <div>
                <span>VAL → VAH · منطقة القيمة</span>
                <strong>{{ fmt(vp72.val, 6) }} → {{ fmt(vp72.vah, 6) }}</strong>
                <small>عرض المنطقة {{ vp72.vaWidthPercent.toFixed(1) }}% من النطاق</small>
              </div>
              <div>
                <span>نطاق السعر</span>
                <strong>{{ fmt(vp72.rangeLow, 5) }} – {{ fmt(vp72.rangeHigh, 5) }}</strong>
                <small>تيكر شراء {{ vp72.takerBuyPercent.toFixed(1) }}%</small>
              </div>
            </div>
            <div class="vp-nodes" v-if="topNodes(vp72).length">
              <h5>أقوى عقد حجم (HVN)</h5>
              <div class="vp-node-row" v-for="(n, i) in topNodes(vp72)" :key="'n72-' + i">
                <span>{{ fmt(n.price, 6) }}</span>
                <strong>{{ Number(n.volumePercent).toFixed(1) }}%</strong>
                <em :class="n.takerBuyPercent >= 50 ? 'up' : 'down'">
                  شراء {{ Number(n.takerBuyPercent).toFixed(0) }}%
                </em>
              </div>
            </div>
            <div class="vp-bars" dir="ltr">
              <div
                v-for="(b, i) in vpBins72"
                :key="'72-' + i"
                class="vp-row"
                :class="vpRowClass(b)"
              >
                <span class="vp-px">{{ fmt(b.price, 5) }}</span>
                <div class="vp-track split">
                  <div class="vp-fill sell" :style="{ width: sellWidth(b, maxBin72) }" />
                  <div class="vp-fill buy" :style="{ width: buyWidth(b, maxBin72) }" />
                </div>
                <span class="vp-pct">{{ Number(b.volumePercent).toFixed(1) }}%</span>
                <span class="vp-tag">{{ vpTag(b) }}</span>
              </div>
            </div>
          </article>
        </div>
      </section>

      <div class="panels">
        <article v-if="mas" class="panel">
          <h3>EMA 20 / 50 / 200 · RSI(14) · MACD(12,26,9) · ADX(14) · Vol+MA20</h3>
          <p class="muted">
            15م {{ mas.trend15m }} · 1س {{ mas.trend1h }} ·
            RSI15م {{ mas.rsi15mLabel }} · RSI1س {{ mas.rsi1hLabel }} ·
            MACD15م {{ mas.macd15mLabel }} · MACD1س {{ mas.macd1hLabel }} ·
            ADX15م {{ mas.adx15mLabel }} · ADX1س {{ mas.adx1hLabel }} ·
            Vol15م {{ mas.volume15mLabel }} · Vol1س {{ mas.volume1hLabel }}
          </p>
          <div class="kv">
            <div><span>EMA20 15م</span><strong>{{ fmt(mas.ema20_15m, 6) }}</strong></div>
            <div><span>EMA50 15م</span><strong>{{ fmt(mas.ema50_15m, 6) }}</strong></div>
            <div><span>EMA200 15م</span><strong>{{ fmt(mas.ema200_15m, 6) }}</strong></div>
            <div><span>EMA20 1س</span><strong>{{ fmt(mas.ema20_1h, 6) }}</strong></div>
            <div><span>EMA50 1س</span><strong>{{ fmt(mas.ema50_1h, 6) }}</strong></div>
            <div><span>EMA200 1س</span><strong>{{ fmt(mas.ema200_1h, 6) }}</strong></div>
            <div>
              <span>RSI(14) 15م</span>
              <strong :class="rsiClass(mas.rsi14_15m)">{{ mas.rsi14_15m != null ? Number(mas.rsi14_15m).toFixed(1) : '—' }}</strong>
            </div>
            <div>
              <span>RSI(14) 1س</span>
              <strong :class="rsiClass(mas.rsi14_1h)">{{ mas.rsi14_1h != null ? Number(mas.rsi14_1h).toFixed(1) : '—' }}</strong>
            </div>
            <div><span>MACD 15م</span><strong>{{ fmtMacd(mas.macd_15m) }}</strong></div>
            <div><span>Signal 15م</span><strong>{{ fmtMacd(mas.macdSignal_15m) }}</strong></div>
            <div>
              <span>Hist 15م</span>
              <strong :class="macdHistClass(mas.macdHist_15m)">{{ fmtMacd(mas.macdHist_15m) }}</strong>
            </div>
            <div><span>MACD 1س</span><strong>{{ fmtMacd(mas.macd_1h) }}</strong></div>
            <div><span>Signal 1س</span><strong>{{ fmtMacd(mas.macdSignal_1h) }}</strong></div>
            <div>
              <span>Hist 1س</span>
              <strong :class="macdHistClass(mas.macdHist_1h)">{{ fmtMacd(mas.macdHist_1h) }}</strong>
            </div>
            <div>
              <span>ADX(14) 15م</span>
              <strong :class="adxClass(mas.adx14_15m)">{{ mas.adx14_15m != null ? Number(mas.adx14_15m).toFixed(1) : '—' }}</strong>
            </div>
            <div>
              <span>+DI / −DI 15م</span>
              <strong>
                {{ mas.plusDi_15m != null ? Number(mas.plusDi_15m).toFixed(1) : '—' }}
                /
                {{ mas.minusDi_15m != null ? Number(mas.minusDi_15m).toFixed(1) : '—' }}
              </strong>
            </div>
            <div>
              <span>ADX(14) 1س</span>
              <strong :class="adxClass(mas.adx14_1h)">{{ mas.adx14_1h != null ? Number(mas.adx14_1h).toFixed(1) : '—' }}</strong>
            </div>
            <div>
              <span>+DI / −DI 1س</span>
              <strong>
                {{ mas.plusDi_1h != null ? Number(mas.plusDi_1h).toFixed(1) : '—' }}
                /
                {{ mas.minusDi_1h != null ? Number(mas.minusDi_1h).toFixed(1) : '—' }}
              </strong>
            </div>
            <div><span>Vol 15م</span><strong>${{ fmtVol(mas.volume_15m) }}</strong></div>
            <div><span>Vol MA20 15م</span><strong>${{ fmtVol(mas.volumeMa20_15m) }}</strong></div>
            <div>
              <span>Vol/MA 15م</span>
              <strong :class="volRatioClass(mas.volumeRatio_15m)">{{ mas.volumeRatio_15m != null ? `${Number(mas.volumeRatio_15m).toFixed(2)}×` : '—' }}</strong>
            </div>
            <div><span>Vol 1س</span><strong>${{ fmtVol(mas.volume_1h) }}</strong></div>
            <div><span>Vol MA20 1س</span><strong>${{ fmtVol(mas.volumeMa20_1h) }}</strong></div>
            <div>
              <span>Vol/MA 1س</span>
              <strong :class="volRatioClass(mas.volumeRatio_1h)">{{ mas.volumeRatio_1h != null ? `${Number(mas.volumeRatio_1h).toFixed(2)}×` : '—' }}</strong>
            </div>
          </div>
        </article>

        <article v-if="liq" class="panel">
          <h3>السيولة</h3>
          <div class="kv">
            <div><span>السبريد</span><strong>{{ liq.spreadPercent.toFixed(3) }}% · {{ liq.quality }}</strong></div>
            <div><span>عمق شراء</span><strong>${{ fmt(liq.bidNotional, 0) }}</strong></div>
            <div><span>عمق بيع</span><strong>${{ fmt(liq.askNotional, 0) }}</strong></div>
            <div><span>اختلال الدفتر</span><strong>{{ pct(liq.imbalancePercent) }}</strong></div>
            <div><span>حجم 24س</span><strong>{{ liq.volumeTier }}</strong></div>
          </div>
        </article>

        <article v-if="mom" class="panel">
          <h3>الزخم</h3>
          <div class="kv">
            <div><span>1س</span><strong :class="mom.change1hPercent >= 0 ? 'up' : 'down'">{{ pct(mom.change1hPercent) }}</strong></div>
            <div><span>4س</span><strong :class="mom.change4hPercent >= 0 ? 'up' : 'down'">{{ pct(mom.change4hPercent) }}</strong></div>
            <div><span>24س</span><strong :class="mom.change24hPercent >= 0 ? 'up' : 'down'">{{ pct(mom.change24hPercent) }}</strong></div>
            <div><span>72س</span><strong :class="mom.change72hPercent >= 0 ? 'up' : 'down'">{{ pct(mom.change72hPercent) }}</strong></div>
            <div><span>ضخ→قمة</span><strong>{{ pct(mom.pumpToPeak24hPercent) }}</strong></div>
            <div><span>من القمة</span><strong>{{ pct(mom.fromPeakPercent) }}</strong></div>
          </div>
        </article>

        <article v-if="flow" class="panel">
          <h3>التدفق · 4س</h3>
          <div class="kv">
            <div><span>تيكر باي</span><strong>{{ flow.takerBuyPercent4h.toFixed(1) }}%</strong></div>
            <div><span>حجم مقابل السابق</span><strong>×{{ flow.volumeRatio4hVsPrior.toFixed(2) }}</strong></div>
            <div><span>حجم 4س</span><strong>${{ fmt(flow.quoteVolume4h, 0) }}</strong></div>
          </div>
        </article>

        <article v-if="gates" class="panel gates">
          <h3>بوابات الاستراتيجية</h3>
          <p :class="gates.pumpFadeArmed ? 'armed' : 'muted'">{{ gates.pumpFadeNote }}</p>
          <p class="muted">{{ gates.fibFadeNote }}</p>
          <p v-if="gates.nearPeak" class="warn">قرب القمة — انتظر رفض قبل فيد.</p>
        </article>
      </div>
    </template>

    <p v-else-if="!busy && !error" class="hint">
      أضف عملة للمراقبة (مثل EDEN). لن نمسح السوق — فقط ما تضيفه أنت.
    </p>
  </section>
</template>

<style scoped>
.coin-lab {
  display: grid;
  gap: 18px;
  width: 100%;
}
.lab-head {
  display: flex;
  flex-wrap: wrap;
  gap: 16px;
  justify-content: space-between;
  align-items: end;
}
.muted {
  color: var(--muted);
  margin: 6px 0 0;
}
.search {
  display: flex;
  gap: 8px;
}
.search input {
  min-width: 200px;
  padding: 10px 12px;
  border-radius: 10px;
  border: 1px solid var(--line);
  background: var(--bg2);
  color: var(--text);
}
.primary,
.ghost {
  padding: 10px 16px;
  border-radius: 10px;
  border: 0;
  font-weight: 600;
  cursor: pointer;
}
.primary {
  background: var(--accent);
  color: #041018;
}
.ghost {
  background: transparent;
  border: 1px solid var(--line);
  color: var(--text);
}
.primary:disabled,
.ghost:disabled {
  opacity: 0.5;
  cursor: not-allowed;
}
.watch-row {
  display: flex;
  flex-wrap: wrap;
  gap: 8px;
  align-items: center;
}
.chip {
  display: inline-flex;
  align-items: center;
  gap: 8px;
  padding: 8px 12px;
  border-radius: 999px;
  border: 1px solid var(--line);
  background: var(--bg2);
  color: var(--text);
  cursor: pointer;
}
.chip.active {
  border-color: var(--accent);
  box-shadow: 0 0 0 1px rgba(76, 201, 240, 0.35);
}
.chip .x {
  opacity: 0.6;
  font-size: 1.1rem;
  line-height: 1;
}
.chip .x:hover {
  opacity: 1;
  color: var(--short);
}
.err {
  color: var(--short);
}
.hint {
  color: var(--muted);
}
.hero-row {
  display: grid;
  grid-template-columns: minmax(280px, 1fr) minmax(0, 2fr);
  gap: 14px;
  width: 100%;
}
.price-card,
.panel {
  background: var(--panel);
  border: 1px solid var(--line);
  border-radius: 14px;
  padding: 18px 20px;
  width: 100%;
}
.sym {
  margin: 0;
  color: var(--muted);
  letter-spacing: 0.08em;
}
.px {
  margin: 4px 0;
  font-size: 2rem;
  font-family: "Space Grotesk", sans-serif;
}
.chg.up,
.up {
  color: var(--long);
}
.chg.down,
.down {
  color: var(--short);
}
.spark {
  width: 100%;
  height: 72px;
  color: var(--accent);
  margin-top: 8px;
}
.stat-grid {
  display: grid;
  grid-template-columns: repeat(3, 1fr);
  gap: 10px;
  background: var(--panel);
  border: 1px solid var(--line);
  border-radius: 14px;
  padding: 16px;
}
.stat-grid span,
.kv span {
  display: block;
  color: var(--muted);
  font-size: 0.85rem;
}
.stat-grid strong,
.kv strong {
  font-size: 1.05rem;
}
.reading {
  background: rgba(76, 201, 240, 0.06);
  border: 1px solid var(--line);
  border-radius: 14px;
  padding: 14px 16px;
}
.reading ul {
  margin: 8px 0 0;
  padding-left: 18px;
}
.panels {
  display: grid;
  grid-template-columns: repeat(3, minmax(0, 1fr));
  gap: 16px;
  width: 100%;
}
.panel h3 {
  margin-bottom: 6px;
}
.kv {
  display: grid;
  grid-template-columns: 1fr 1fr;
  gap: 12px 16px;
  margin-top: 12px;
}
.vp-section {
  width: 100%;
  display: grid;
  gap: 14px;
}
.vp-section-head {
  display: flex;
  flex-wrap: wrap;
  gap: 16px;
  justify-content: space-between;
  align-items: start;
}
.vp-section-head h3 {
  margin-bottom: 4px;
}
.vp-legend {
  list-style: none;
  margin: 0;
  padding: 12px 14px;
  display: grid;
  gap: 8px;
  background: var(--panel);
  border: 1px solid var(--line);
  border-radius: 12px;
  min-width: min(100%, 340px);
  font-size: 0.88rem;
  color: var(--muted);
}
.vp-legend b {
  color: var(--text);
}
.vp-legend i.lg {
  display: inline-block;
  width: 12px;
  height: 12px;
  border-radius: 3px;
  margin-inline-end: 6px;
  vertical-align: -1px;
}
.vp-legend i.poc { background: var(--watch); }
.vp-legend i.vah { background: #7aa2ff; }
.vp-legend i.val { background: #c084fc; }
.vp-legend i.now { background: var(--long); }
.vp-legend i.buy { background: rgba(61, 214, 140, 0.9); }
.vp-legend i.sell { background: rgba(240, 113, 120, 0.9); }
.vp-nodes {
  margin-top: 14px;
  padding: 12px;
  border-radius: 12px;
  background: var(--bg2);
  border: 1px solid var(--line);
}
.vp-nodes h5 {
  margin: 0 0 8px;
  font-size: 0.9rem;
  color: var(--muted);
  font-weight: 600;
}
.vp-node-row {
  display: grid;
  grid-template-columns: 1fr auto auto;
  gap: 12px;
  align-items: center;
  padding: 4px 0;
  font-size: 0.9rem;
  border-top: 1px solid rgba(140, 180, 210, 0.1);
}
.vp-node-row:first-of-type {
  border-top: 0;
}
.vp-node-row em {
  font-style: normal;
  font-size: 0.82rem;
}
.vp-grid {
  display: grid;
  grid-template-columns: repeat(2, minmax(0, 1fr));
  gap: 16px;
  width: 100%;
}
.vp-card {
  min-height: 560px;
}
.vp-card-head {
  display: flex;
  flex-wrap: wrap;
  gap: 10px;
  justify-content: space-between;
  align-items: center;
}
.vp-card-head h4 {
  margin: 0;
  font-family: "Space Grotesk", sans-serif;
  font-size: 1.15rem;
}
.vp-loc {
  font-size: 0.85rem;
  font-weight: 700;
  padding: 4px 10px;
  border-radius: 999px;
  border: 1px solid var(--line);
  color: var(--muted);
}
.vp-loc.above_vah { color: var(--long); border-color: color-mix(in srgb, var(--long) 45%, var(--line)); }
.vp-loc.below_val { color: var(--short); border-color: color-mix(in srgb, var(--short) 45%, var(--line)); }
.vp-loc.inside_va { color: var(--watch); border-color: color-mix(in srgb, var(--watch) 45%, var(--line)); }
.vp-hint {
  margin: 8px 0 0;
  color: var(--muted);
  font-size: 0.92rem;
  line-height: 1.45;
}
.vp-metrics {
  display: grid;
  grid-template-columns: repeat(3, minmax(0, 1fr));
  gap: 12px;
  margin-top: 14px;
}
.vp-metrics > div {
  background: var(--bg2);
  border: 1px solid var(--line);
  border-radius: 12px;
  padding: 12px;
}
.vp-metrics span {
  display: block;
  color: var(--muted);
  font-size: 0.8rem;
}
.vp-metrics strong {
  display: block;
  margin-top: 4px;
  font-size: 1.05rem;
  font-family: "Space Grotesk", sans-serif;
}
.vp-metrics small {
  display: block;
  margin-top: 4px;
  color: var(--muted);
  font-size: 0.78rem;
}
.vp-bars {
  display: grid;
  gap: 3px;
  margin-top: 16px;
  max-height: min(62vh, 720px);
  overflow: auto;
  padding: 8px 4px;
  background: rgba(0, 0, 0, 0.18);
  border-radius: 12px;
}
.vp-row {
  display: grid;
  grid-template-columns: 88px 1fr 48px 72px;
  gap: 10px;
  align-items: center;
  font-size: 0.84rem;
  padding: 2px 6px;
  border-radius: 8px;
}
.vp-row.out { opacity: 0.45; }
.vp-row.inva { opacity: 1; }
.vp-row.poc { background: rgba(240, 180, 41, 0.14); }
.vp-row.vah { background: rgba(122, 162, 255, 0.1); }
.vp-row.val { background: rgba(192, 132, 252, 0.1); }
.vp-row.now { box-shadow: inset 0 0 0 1px rgba(47, 214, 123, 0.45); }
.vp-px {
  font-variant-numeric: tabular-nums;
  color: var(--text);
  text-align: right;
}
.vp-track {
  height: 16px;
  background: rgba(255, 255, 255, 0.06);
  border-radius: 6px;
  overflow: hidden;
}
.vp-track.split {
  display: flex;
  flex-direction: row;
}
.vp-fill {
  height: 100%;
  min-width: 2px;
}
.vp-fill.buy { background: rgba(61, 214, 140, 0.75); }
.vp-fill.sell { background: rgba(240, 113, 120, 0.7); }
.vp-row.poc .vp-fill.buy { background: rgba(240, 180, 41, 0.85); }
.vp-row.poc .vp-fill.sell { background: rgba(200, 140, 40, 0.75); }
.vp-pct {
  color: var(--muted);
  font-variant-numeric: tabular-nums;
  text-align: right;
}
.vp-tag {
  color: var(--text);
  font-size: 0.72rem;
  font-weight: 700;
  letter-spacing: 0.02em;
  min-height: 1em;
}
.gates .armed {
  color: var(--watch);
}
.gates .warn {
  color: var(--short);
}
.scenarios {
  margin-top: 4px;
  width: 100%;
}
.scenario-grid {
  display: grid;
  grid-template-columns: repeat(4, minmax(0, 1fr));
  gap: 14px;
  margin-top: 12px;
  width: 100%;
}
.scenario-card {
  border: 1px solid var(--line);
  border-radius: 12px;
  padding: 12px;
  background: var(--bg2);
}
.scenario-card.confluence.long {
  border-color: color-mix(in srgb, var(--long) 55%, var(--line));
}
.scenario-card.confluence.short {
  border-color: color-mix(in srgb, var(--short) 55%, var(--line));
}
.scenario-card header {
  display: flex;
  justify-content: space-between;
  gap: 8px;
  margin-bottom: 4px;
}
.scenario-card .verdict {
  margin: 0 0 8px;
  color: var(--muted);
  font-size: 0.92rem;
}
.checks {
  list-style: none;
  margin: 0;
  padding: 0;
  display: grid;
  gap: 8px;
}
.checks li {
  display: grid;
  grid-template-columns: 18px 1fr;
  gap: 8px;
  align-items: start;
}
.checks .mark {
  font-weight: 700;
  line-height: 1.3;
}
.checks .pass .mark {
  color: var(--long);
}
.checks .fail .mark {
  color: var(--short);
}
.checks strong {
  display: block;
  font-size: 0.92rem;
}
.checks small {
  display: block;
  color: var(--muted);
  font-size: 0.78rem;
  margin-top: 2px;
}
@media (max-width: 1200px) {
  .panels {
    grid-template-columns: repeat(2, minmax(0, 1fr));
  }
  .scenario-grid {
    grid-template-columns: repeat(2, minmax(0, 1fr));
  }
  .vp-grid {
    grid-template-columns: 1fr;
  }
  .vp-metrics {
    grid-template-columns: 1fr;
  }
}
@media (max-width: 860px) {
  .hero-row,
  .panels,
  .stat-grid,
  .scenario-grid {
    grid-template-columns: 1fr;
  }
  .vp-row {
    grid-template-columns: 72px 1fr 40px;
  }
  .vp-tag {
    display: none;
  }
}
</style>

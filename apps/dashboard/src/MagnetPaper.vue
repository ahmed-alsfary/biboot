<script setup>
import { computed, onMounted, onUnmounted, ref, watch } from 'vue'
import { fetchMagnetLive, fetchMagnetPaperIndex, fetchMagnetPaperRun } from './api/client'

const loading = ref(true)
const error = ref('')
const index = ref(null)
const live = ref(null)
const detail = ref(null)
const selectedKey = ref('')
const filter = ref('all') // all | win | loss
let pollTimer = null

const isLive = computed(() => {
  if (live.value?.running) return true
  if (index.value?.mode === 'live_paper') return true
  const u = live.value?.updatedAt || index.value?.live?.updatedAt
  if (!u) return false
  const ts = Date.parse(u)
  return Number.isFinite(ts) && Date.now() - ts < 60000
})

const runs = computed(() => index.value?.runs || [])

const selectedRun = computed(() => {
  const key = selectedKey.value
  return runs.value.find((r) => `${r.symbol}|${r.date}` === key) || runs.value[0] || null
})

const winners = computed(() => {
  if (isLive.value && live.value?.winners) return live.value.winners
  return detail.value?.winners || []
})
const losers = computed(() => {
  if (isLive.value && live.value?.losers) return live.value.losers
  return detail.value?.losers || []
})
const summary = computed(() => {
  if (isLive.value && live.value?.summary) return live.value.summary
  return detail.value?.summary || null
})
const openPositions = computed(() => live.value?.openPositions || [])

const visibleWinners = computed(() => (filter.value === 'loss' ? [] : winners.value))
const visibleLosers = computed(() => (filter.value === 'win' ? [] : losers.value))

const totals = computed(() => {
  if (isLive.value && live.value?.summary) {
    const s = live.value.summary
    return {
      symbols: live.value.symbolsTracked,
      trades: s.trades,
      wins: s.wins,
      losses: s.losses,
      winRate: s.winRate,
      pnlUsd: s.pnlUsd,
      endEquityPool: null,
      openCount: s.openCount
    }
  }
  return index.value?.totals || null
})

function fmtPx(v) {
  const n = Number(v)
  if (!Number.isFinite(n)) return '—'
  if (n >= 100) return n.toFixed(2)
  if (n >= 1) return n.toFixed(4)
  return n.toFixed(6)
}

function fmtUsd(v) {
  const n = Number(v)
  if (!Number.isFinite(n)) return '—'
  const sign = n > 0 ? '+' : ''
  return `${sign}${n.toFixed(2)}`
}

function fmtTime(t) {
  if (!t) return '—'
  return String(t).replace('T', ' ').replace('Z', '').slice(0, 19)
}

function sideLabel(side) {
  return side === 'long' ? 'شراء' : side === 'short' ? 'بيع' : side
}

async function loadLive() {
  try {
    live.value = await fetchMagnetLive()
    error.value = ''
  } catch {
    live.value = null
  }
}

async function loadIndex() {
  loading.value = true
  error.value = ''
  try {
    await loadLive()
    index.value = await fetchMagnetPaperIndex()
    if (!selectedKey.value && runs.value.length) {
      selectedKey.value = `${runs.value[0].symbol}|${runs.value[0].date}`
    }
  } catch (e) {
    error.value = e?.message || String(e)
    index.value = null
  } finally {
    loading.value = false
  }
}

async function loadDetail() {
  if (isLive.value) {
    detail.value = {
      winners: live.value?.winners || [],
      losers: live.value?.losers || [],
      summary: live.value?.summary || null
    }
    return
  }
  const run = selectedRun.value
  if (!run) {
    detail.value = null
    return
  }
  try {
    detail.value = await fetchMagnetPaperRun(run.symbol, run.date)
  } catch (e) {
    error.value = e?.message || String(e)
    detail.value = null
  }
}

watch(selectedKey, () => {
  loadDetail()
})

watch(isLive, () => {
  loadDetail()
})

onMounted(async () => {
  await loadIndex()
  await loadDetail()
  pollTimer = setInterval(async () => {
    await loadLive()
    if (isLive.value) {
      try {
        index.value = await fetchMagnetPaperIndex()
      } catch {
        /* keep last */
      }
      await loadDetail()
    }
  }, 3000)
})

onUnmounted(() => {
  if (pollTimer) clearInterval(pollTimer)
})
</script>

<template>
  <div class="mp">
    <div class="mp-banner" :class="{ live: isLive }" role="status">
      <strong>{{ isLive ? 'LIVE PAPER · يعمل الآن' : 'محاكاة فقط · PAPER' }}</strong>
      <span>
        strategy_01_dtb_H4H1
        · {{ live?.strategyNameAr || 'دبل توب وبوتوم H4+H1' }}
        · بدون أوامر حقيقية
        <template v-if="isLive"> · تحديث كل {{ live?.pollSec || 2 }}ث</template>
        <template v-if="live?.equity != null"> · رأس المال ${{ Number(live.equity).toFixed(0) }}</template>
      </span>
    </div>

    <p v-if="loading" class="mp-status">جارٍ التحميل…</p>
    <p v-else-if="error && !live" class="mp-status err">{{ error }}</p>

    <template v-else-if="index || live">
      <div class="mp-totals" v-if="totals">
        <div class="mp-stat" v-if="totals.symbols != null">
          <span class="k">عقود متتبَّعة</span>
          <span class="v">{{ totals.symbols }}</span>
        </div>
        <div class="mp-stat" v-if="totals.openCount != null">
          <span class="k">مفتوحة الآن</span>
          <span class="v">{{ totals.openCount }}</span>
        </div>
        <div class="mp-stat">
          <span class="k">صفقات اليوم</span>
          <span class="v">{{ totals.trades }}</span>
        </div>
        <div class="mp-stat win">
          <span class="k">رابحة</span>
          <span class="v">{{ totals.wins }}</span>
        </div>
        <div class="mp-stat loss">
          <span class="k">خاسرة</span>
          <span class="v">{{ totals.losses }}</span>
        </div>
        <div class="mp-stat">
          <span class="k">WR</span>
          <span class="v">{{ Number(totals.winRate || 0).toFixed(1) }}%</span>
        </div>
        <div class="mp-stat" :class="(totals.pnlUsd || 0) >= 0 ? 'win' : 'loss'">
          <span class="k">PnL</span>
          <span class="v">{{ fmtUsd(totals.pnlUsd) }}$</span>
        </div>
      </div>

      <div class="mp-open" v-if="openPositions.length">
        <h3>صفقات ورقية مفتوحة</h3>
        <ul>
          <li v-for="p in openPositions" :key="p.id">
            <span class="side" :class="p.side">{{ sideLabel(p.side) }}</span>
            <strong>{{ p.symbol }}</strong>
            <span v-if="p.tf" class="muted">{{ p.tf }}</span>
            <span>دخول {{ fmtPx(p.entry) }}</span>
            <span>TP {{ fmtPx(p.take) }}</span>
            <span>SL {{ fmtPx(p.stop) }}</span>
            <span class="muted">{{ fmtTime(p.openedAt) }}</span>
          </li>
        </ul>
      </div>

      <div class="mp-toolbar">
        <label v-if="!isLive">
          العملة / اليوم
          <select v-model="selectedKey">
            <option v-for="r in runs" :key="`${r.symbol}|${r.date}`" :value="`${r.symbol}|${r.date}`">
              {{ r.symbol }} · {{ r.date }} · WR {{ Number(r.winRate).toFixed(0) }}% · {{ fmtUsd(r.pnlUsd) }}$
            </option>
          </select>
        </label>
        <div class="mp-filters" role="group" aria-label="Filter">
          <button :class="{ on: filter === 'all' }" @click="filter = 'all'">الكل</button>
          <button :class="{ on: filter === 'win' }" @click="filter = 'win'">الرابحة فقط</button>
          <button :class="{ on: filter === 'loss' }" @click="filter = 'loss'">الخاسرة فقط</button>
        </div>
        <button class="mp-refresh" type="button" @click="loadIndex().then(loadDetail)">تحديث</button>
      </div>

      <div class="mp-run-summary" v-if="summary">
        <h2>{{ isLive ? 'LIVE · كل العقود المتتبَّعة' : `${selectedRun?.symbol} · ${selectedRun?.date}` }}</h2>
        <p>
          {{ summary.trades }} صفقة ·
          <span class="win-t">{{ summary.wins }} رابحة</span> ·
          <span class="loss-t">{{ summary.losses }} خاسرة</span> ·
          WR {{ Number(summary.winRate).toFixed(1) }}% ·
          PnL {{ fmtUsd(summary.pnlUsd) }}$
          <template v-if="isLive && live?.updatedAt"> · آخر تحديث {{ fmtTime(live.updatedAt) }}</template>
        </p>
      </div>

      <div class="mp-split">
        <section class="mp-col win-col">
          <header>
            <h3>صفقات رابحة</h3>
            <span>{{ visibleWinners.length }}</span>
          </header>
          <ul v-if="visibleWinners.length">
            <li v-for="(t, i) in visibleWinners" :key="'w' + i">
              <div class="row1">
                <span class="side" :class="t.side">{{ sideLabel(t.side) }}</span>
                <strong v-if="t.symbol" class="sym">{{ t.symbol }}</strong>
                <span class="pnl win-t">{{ fmtUsd(t.pnl_usd) }}$</span>
                <span class="out">{{ t.outcome }}</span>
              </div>
              <div class="row2">
                دخول {{ fmtPx(t.entry) }} → خروج {{ fmtPx(t.exit_price) }}
              </div>
              <div class="row3">
                {{ fmtTime(t.openedAt || t.entryTime) }} → {{ fmtTime(t.closedAt || t.exitTime) }}
                <span class="r">R {{ Number(t.pnl_r).toFixed(2) }}</span>
              </div>
            </li>
          </ul>
          <p v-else class="empty">لا صفقات رابحة بعد — البوت يراقب الآن</p>
        </section>

        <section class="mp-col loss-col">
          <header>
            <h3>صفقات خاسرة</h3>
            <span>{{ visibleLosers.length }}</span>
          </header>
          <ul v-if="visibleLosers.length">
            <li v-for="(t, i) in visibleLosers" :key="'l' + i">
              <div class="row1">
                <span class="side" :class="t.side">{{ sideLabel(t.side) }}</span>
                <strong v-if="t.symbol" class="sym">{{ t.symbol }}</strong>
                <span class="pnl loss-t">{{ fmtUsd(t.pnl_usd) }}$</span>
                <span class="out">{{ t.outcome }}</span>
              </div>
              <div class="row2">
                دخول {{ fmtPx(t.entry) }} → خروج {{ fmtPx(t.exit_price) }}
              </div>
              <div class="row3">
                {{ fmtTime(t.openedAt || t.entryTime) }} → {{ fmtTime(t.closedAt || t.exitTime) }}
                <span class="r">R {{ Number(t.pnl_r).toFixed(2) }}</span>
              </div>
            </li>
          </ul>
          <p v-else class="empty">لا صفقات خاسرة بعد</p>
        </section>
      </div>
    </template>
  </div>
</template>

<style scoped>
.mp {
  direction: rtl;
  color: #d7e2ec;
  padding: 4px 2px 24px;
}

.mp-banner {
  display: flex;
  flex-wrap: wrap;
  gap: 8px 16px;
  align-items: baseline;
  padding: 12px 16px;
  border-radius: 10px;
  background: linear-gradient(120deg, rgba(232, 168, 56, 0.18), rgba(40, 52, 64, 0.9));
  border: 1px solid rgba(232, 168, 56, 0.45);
  margin-bottom: 16px;
}

.mp-banner.live {
  background: linear-gradient(120deg, rgba(74, 224, 168, 0.16), rgba(40, 52, 64, 0.92));
  border-color: rgba(74, 224, 168, 0.45);
}

.mp-banner.live strong {
  color: #4ae0a8;
}

.mp-banner strong {
  color: #f0c674;
  letter-spacing: 0.02em;
}

.mp-banner span {
  color: #9aafc0;
  font-size: 0.92rem;
}

.mp-status {
  color: #8aa0b5;
}

.mp-status.err {
  color: #ff8a70;
}

.mp-totals {
  display: grid;
  grid-template-columns: repeat(auto-fit, minmax(110px, 1fr));
  gap: 10px;
  margin-bottom: 16px;
}

.mp-stat {
  background: rgba(18, 28, 38, 0.85);
  border: 1px solid rgba(90, 110, 130, 0.35);
  border-radius: 10px;
  padding: 10px 12px;
  display: flex;
  flex-direction: column;
  gap: 4px;
}

.mp-stat .k {
  font-size: 11px;
  color: #7f94a8;
}

.mp-stat .v {
  font-size: 1.15rem;
  font-weight: 700;
  font-variant-numeric: tabular-nums;
}

.mp-stat.win {
  border-color: rgba(74, 224, 168, 0.35);
}

.mp-stat.loss {
  border-color: rgba(255, 138, 112, 0.35);
}

.mp-open {
  margin-bottom: 14px;
  padding: 12px 14px;
  border-radius: 10px;
  border: 1px solid rgba(90, 140, 180, 0.35);
  background: rgba(20, 32, 44, 0.85);
}

.mp-open h3 {
  margin: 0 0 8px;
  font-size: 0.95rem;
}

.mp-open ul {
  list-style: none;
  margin: 0;
  padding: 0;
  display: flex;
  flex-direction: column;
  gap: 8px;
}

.mp-open li {
  display: flex;
  flex-wrap: wrap;
  gap: 10px 14px;
  align-items: center;
  font-size: 13px;
  font-variant-numeric: tabular-nums;
}

.mp-open .muted {
  color: #6d8296;
  margin-inline-start: auto;
}

.mp-toolbar {
  display: flex;
  flex-wrap: wrap;
  gap: 12px;
  align-items: end;
  margin-bottom: 14px;
}

.mp-toolbar label {
  display: flex;
  flex-direction: column;
  gap: 4px;
  font-size: 12px;
  color: #8aa0b5;
}

.mp-toolbar select {
  min-width: 280px;
  background: #121c26;
  color: #e8f0f6;
  border: 1px solid #3a4d60;
  border-radius: 8px;
  padding: 8px 10px;
}

.mp-filters {
  display: flex;
  gap: 6px;
}

.mp-filters button,
.mp-refresh {
  background: #182430;
  color: #c5d5e4;
  border: 1px solid #3a4d60;
  border-radius: 8px;
  padding: 8px 12px;
  cursor: pointer;
  font-size: 13px;
}

.mp-filters button.on {
  background: #243646;
  border-color: #5a8fb8;
  color: #fff;
}

.mp-run-summary {
  margin-bottom: 14px;
}

.mp-run-summary h2 {
  margin: 0 0 4px;
  font-size: 1.15rem;
  font-weight: 700;
}

.mp-run-summary p {
  margin: 0;
  color: #8aa0b5;
  font-size: 0.92rem;
}

.mp-split {
  display: grid;
  grid-template-columns: 1fr 1fr;
  gap: 14px;
  margin-bottom: 20px;
}

@media (max-width: 900px) {
  .mp-split {
    grid-template-columns: 1fr;
  }
}

.mp-col {
  background: rgba(14, 22, 30, 0.92);
  border-radius: 12px;
  border: 1px solid rgba(80, 100, 120, 0.35);
  overflow: hidden;
  min-height: 220px;
}

.mp-col.win-col {
  border-color: rgba(74, 224, 168, 0.28);
}

.mp-col.loss-col {
  border-color: rgba(255, 138, 112, 0.28);
}

.mp-col header {
  display: flex;
  justify-content: space-between;
  align-items: center;
  padding: 10px 14px;
  border-bottom: 1px solid rgba(80, 100, 120, 0.3);
  background: rgba(255, 255, 255, 0.02);
}

.mp-col header h3 {
  margin: 0;
  font-size: 0.95rem;
}

.mp-col header span {
  font-weight: 700;
  font-variant-numeric: tabular-nums;
  color: #9eb2c4;
}

.mp-col ul {
  list-style: none;
  margin: 0;
  padding: 0;
  max-height: 420px;
  overflow: auto;
}

.mp-col li {
  padding: 10px 14px;
  border-bottom: 1px solid rgba(60, 78, 96, 0.35);
}

.row1 {
  display: flex;
  gap: 10px;
  align-items: center;
  margin-bottom: 4px;
}

.row2,
.row3 {
  font-size: 12px;
  color: #8aa0b5;
  font-variant-numeric: tabular-nums;
}

.row3 {
  display: flex;
  justify-content: space-between;
  gap: 8px;
  margin-top: 2px;
}

.side {
  font-weight: 700;
  font-size: 12px;
  padding: 2px 8px;
  border-radius: 6px;
  background: rgba(255, 255, 255, 0.06);
}

.side.long {
  color: #4ae0a8;
}

.side.short {
  color: #ff8a70;
}

.sym {
  font-size: 12px;
  color: #c5d5e4;
}

.pnl {
  font-weight: 700;
  font-variant-numeric: tabular-nums;
  margin-inline-start: auto;
}

.out {
  font-size: 11px;
  color: #6d8296;
}

.win-t {
  color: #4ae0a8;
}

.loss-t {
  color: #ff8a70;
}

.r {
  color: #6d8296;
}

.empty {
  padding: 20px 14px;
  color: #6d8296;
  font-size: 13px;
  margin: 0;
}
</style>

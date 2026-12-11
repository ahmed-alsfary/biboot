<script setup>
import { ref } from 'vue'
import BookmapView from './BookmapView.vue'
import MagnetPaper from './MagnetPaper.vue'

const page = ref('magnet')
</script>

<template>
  <div class="shell" :class="{ wide: page === 'bookmap' }">
    <header class="hero">
      <div class="hero-top">
        <div>
          <p class="eyebrow">Binance USDT-M · strategy_01_dtb_H4H1</p>
          <h1>Strategy 01 · DT/DB + Bookmap</h1>
        </div>
        <nav class="tabs" aria-label="Main">
          <button :class="{ active: page === 'magnet' }" @click="page = 'magnet'">
            Strategy 01 Paper
          </button>
          <button :class="{ active: page === 'bookmap' }" @click="page = 'bookmap'">
            Bookmap
          </button>
        </nav>
      </div>
      <p class="lede">
        {{
          page === 'bookmap'
            ? 'Bookmap — خريطة عمق ودفتر أوامر لدعم قراءة السيولة حول إشارات Strategy 01.'
            : 'الاستراتيجية الأولى strategy_01_dtb_H4H1 — دبل توب/بوتوم على H4+H1 · VOL≥1.3 · AGPro≥60 · Daily WITH · D3A-10-09 · Paper بدون أوامر حقيقية.'
        }}
      </p>
      <p class="worker-line">
        {{ page === 'bookmap' ? 'Bookmap · قراءة السيولة' : 'strategy_01_dtb_H4H1 · LIVE PAPER' }}
      </p>
    </header>

    <section v-if="page === 'bookmap'" class="board">
      <BookmapView />
    </section>
    <section v-else class="board">
      <MagnetPaper />
    </section>
  </div>
</template>

<style scoped>
.shell {
  max-width: 1200px;
  margin: 0 auto;
}

.shell.wide {
  max-width: none;
  width: 100%;
}

.hero {
  margin-bottom: 22px;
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
  font-size: clamp(1.8rem, 4vw, 2.8rem);
  font-weight: 700;
}

.lede {
  max-width: 46rem;
  color: var(--muted);
  margin: 10px 0 0;
}

.worker-line {
  margin: 12px 0 0;
  color: var(--long);
  font-size: 0.92rem;
}

.tabs {
  display: flex;
  gap: 8px;
}

.tabs button {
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

.board {
  min-height: 40vh;
}

@keyframes rise {
  from {
    opacity: 0;
    transform: translateY(8px);
  }
  to {
    opacity: 1;
    transform: none;
  }
}
</style>

const STORAGE_KEY = 'biboot.alertSoundEnabled'

let audioCtx = null
let unlocked = false
let lastPlayedAt = 0

export function isAlertSoundEnabled() {
  const raw = localStorage.getItem(STORAGE_KEY)
  if (raw === null) return true
  return raw !== 'false'
}

export function setAlertSoundEnabled(enabled) {
  localStorage.setItem(STORAGE_KEY, enabled ? 'true' : 'false')
}

function getContext() {
  if (typeof window === 'undefined') return null
  const Ctx = window.AudioContext || window.webkitAudioContext
  if (!Ctx) return null
  if (!audioCtx) {
    audioCtx = new Ctx()
  }
  return audioCtx
}

export async function unlockAlertSound() {
  const ctx = getContext()
  if (!ctx) return false
  try {
    if (ctx.state === 'suspended') {
      await ctx.resume()
    }
    unlocked = ctx.state === 'running'
    return unlocked
  } catch {
    return false
  }
}

function tone(ctx, frequency, start, duration, gainValue = 0.08) {
  const osc = ctx.createOscillator()
  const gain = ctx.createGain()
  osc.type = 'sine'
  osc.frequency.value = frequency
  gain.gain.setValueAtTime(0.0001, start)
  gain.gain.exponentialRampToValueAtTime(gainValue, start + 0.02)
  gain.gain.exponentialRampToValueAtTime(0.0001, start + duration)
  osc.connect(gain)
  gain.connect(ctx.destination)
  osc.start(start)
  osc.stop(start + duration + 0.02)
}

/** Short two-note chime for new radar alerts. */
export async function playAlertSound() {
  if (!isAlertSoundEnabled()) return false
  const nowMs = Date.now()
  if (nowMs - lastPlayedAt < 1500) return false

  const ctx = getContext()
  if (!ctx) return false
  if (ctx.state === 'suspended') {
    try {
      await ctx.resume()
    } catch {
      return false
    }
  }
  if (ctx.state !== 'running') return false

  const t = ctx.currentTime
  tone(ctx, 880, t, 0.12, 0.09)
  tone(ctx, 1175, t + 0.14, 0.18, 0.07)
  lastPlayedAt = nowMs
  unlocked = true
  return true
}

export function isAlertSoundUnlocked() {
  return unlocked
}

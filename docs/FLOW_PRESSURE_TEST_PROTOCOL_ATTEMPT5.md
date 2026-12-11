# Flow Pressure — Test Protocol (Attempt 5 / Scalp Family)

**Written before any run.** Attempt counter: **5** on the scalp-family strategies.

## Strategy under test (must match live)

- Side: **Short only**
- Inputs: **closed candles only** (1m / 5m / 15m). No forming-bar leakage.
- Gates: flow + activity + structure break + 24h squeeze/funding filters.
- **Not gates:** score (report only), OI (log only — never gate live if absent in BT).
- Structure break: **always required** (no PreferBreakout toggle).
- Chase guard: skip if fill price moved **> 0.3R** from signal close.
- Stop: `max(1.5 × ATR(5m closed), 6 × C)`  
  - `C = 8 bps fees + slippage` → **18 bps** (high liq) or **28 bps** (other)
- Target: **1.5R** · Time stop: **60m** · **No breakeven move**
- Portfolio: max **2** opens · **1** per correlation group · daily halt at **−1% equity**
- Kill: BTC **+1% / 5m (closed)** → close all + block new entries

## What is tested = what is run

OI is **not** an entry gate. Live and backtest share the same gate set.

## Baseline (required)

Short after any closed-1m drop in **[0.42%, 1.70%]** with the **same** stop/target/execution/portfolio rules, **without** flow/activity/structure gates.

If the gated signal does **not** beat baseline on acceptance metrics → gates have no value.

## Windows

- Not used for parameter tuning.
- Fixed capital at the **start of each window**.
- Dead symbols remain in the universe (no look-ahead drop).

Suggested split on the 30d cache (non-overlapping):

| Window | Bars (5m) approx |
|--------|------------------|
| W1 | first 1/3 |
| W2 | middle 1/3 |
| W3 | last 1/3 |

## Slippage

Run at **10 bps** and **20 bps**. Acceptance requires the **higher (20 bps)** case to pass.

Fees fixed at **8 bps** round-trip (4+4).

## Acceptance

| Rule | Threshold |
|------|-----------|
| Aggregate profit factor | **PF > 1.3** |
| Each window PF | **≥ 0.8** |
| Minimum signals | **≥ 50** |
| Else | **INCONCLUSIVE** |

## After acceptance

- Live **alerts-only** for **8 weeks**
- Log every signal at issuance time (price, gates, score for report, planned SL/TP)
- No size increase until the 8-week log is reviewed

## Runs to execute (in order)

1. Baseline · slip 20 bps · full 30d cache  
2. Signal (gated) · slip 20 bps · full 30d cache + window PFs  
3. Signal · slip 10 bps · full 30d cache (sensitivity)  
4. Compare signal vs baseline; apply acceptance table

## Results (executed 2026-12-06, $1000, 75-symbol cache, 5m, 30d, lev 6, risk 2.5%)

| Run | Trades | WR | PF | Windows PF | Growth | Acceptance |
|-----|--------|----|----|------------|--------|------------|
| Baseline slip20 | 177 | 38.4% | **0.52** | 0.44 / 0.54 / 0.62 | −67% | INCONCLUSIVE |
| Signal slip20 | 50 | 34% | **0.46** | 0.91 / 0.32 / 0.19 | −28% | INCONCLUSIVE |
| Signal slip10 | 50 | 38% | **0.61** | 0.96 / 0.69 / 0.21 | −24% | INCONCLUSIVE |

### Verdict

- **INCONCLUSIVE / FAIL vs protocol.** Aggregate PF never > 1.3; W2/W3 often < 0.8.
- Gated signal does **not** beat baseline on PF (0.46 < 0.52 at 20 bps) → **gates add no value** under this cost model.

### Status — CLOSED

**CLOSED 2026-12-06 — قواعد غير ناجحة.**

- عائلة السكالب (محاولة 5) **مغلقة وملغاة للتشغيل**.
- `FlowPressure.Enabled = false` في Api و Worker.
- لا تنبيهات حية، لا حجم، لا متابعة 8 أسابيع تحت هذه القواعد.
- أي استراتيجية لاحقة = عائلة/محاولة جديدة خارج نموذج التكلفة 1.5R / 60م هذا.

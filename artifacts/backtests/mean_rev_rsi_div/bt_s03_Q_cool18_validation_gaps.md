# S03 — رد على ثغرات الفحص (بدون إعادة ضبط)

توليد: 2026-12-12T06:18:39.383471Z
**الحكم الصارم: CONDITIONAL_STRICT_EDGE_OK_CRISIS_FRAGILE** · 8/11

## 1) بوابات أقوى من WR>50%

| فحص | نتيجة |
|---|---|
| `PASS` | year_pf_gt_1.2_rt28_fixed |
| `PASS` | year_expectancy_gt_0_rt28_fixed |
| `PASS` | year_avgPnlPerUsd_gt_0_rt28 |
| `PASS` | oos_pf_gt_1.2_rt28_compound |
| `PASS` | oos_expectancy_gt_0_rt28_compound |
| `FAIL` | pre2026_pf_gt_1.2_rt28_fixed |
| `PASS` | pre2026_expectancy_gt_0_rt28_fixed |
| `PASS` | year_slip05_expectancy_gt_0_rt14 |
| `FAIL` | year_slip10_expectancy_gt_0_rt14 |
| `FAIL` | year_slip10_pf_gt_1_rt14 |
| `PASS` | exp100_pnl_gt_0_rt14 |

### مقاييس بعد التكلفة (ثابت $300 ما لم يُذكر)

| Block | N | WR% | PF | Expectancy $/صفقة | PnL $ |
|---|---:|---:|---:|---:|---:|
| سنة @14bps | 2490 | 60.04 | 1.561 | 0.8575 | 2135.25 |
| سنة @28bps | 2490 | 52.73 | 1.256 | 0.4375 | 1089.45 |
| OOS @14bps | 783 | 59.0 | 1.685 | 1.248 | 977.22 |
| OOS @28bps | 783 | 52.62 | 1.412 | 0.828 | 648.36 |
| Pre2026 @14bps | 2850 | 60.07 | 1.445 | 0.7534 | 2147.12 |
| Pre2026 @28bps | 2850 | 53.96 | 1.178 | 0.3334 | 950.12 |
| سنة مركّب @28bps | 2490 | 52.73 | 1.265 | 0.508 | 1264.9 |
| OOS مركّب @28bps | 783 | 52.62 | 1.437 | 0.8936 | 699.68 |

- متوسط العائد بعد تكلفة 28bps (سنة ثابت): **0.001458** لكل $1 حجم
- OOS مركّب PF@14 **1.736** vs IS **1.477** — نمط OOS>IS؛ راجع التحفظات.

## 2) تحفظات المنهج

- Walk-forward: Stability-only with frozen params; not independent discovery evidence.
- OOS>IS: OOS compound PF@14=1.736 vs IS PF@14=1.477. Likely Sep–Dec 2026 regime-favorable; pre-2026 holdout mitigates but does not erase selection on 2026.
- نافذة الاختيار: All tune/quality/final grids used ~2026 candle cache only; 2025 was validation-only.
- تعرّض S01: S01 ops layer is maxGrossExposureFrac=3.0 (300%), not 100%. Tested both 100% and 300% for S03.
- ارتباط MR: MR fades stretch; crypto dump can hit many SLs together — modeled via stop slip + all-stops shock.

## 3) سقف التعرّض (ثابت $300 @14bps)

13 صفقة × $300 = **$3900.0** ≈ **130.0%** من رأس المال — فوق 100%.

| إعداد | صفقات | WR% | PF | PnL $ | Max concurrent | Skipped exposure |
|---|---:|---:|---:|---:|---:|---:|
| بلا سقف فعلي | 2490 | 60.04 | 1.561 | 2135.25 | 17 | {} |
| **تعرّض 100%** | 2466 | 59.85 | 1.546 | 2062.57 | 15 | {'maxExposure': 24} |
| تعرّض 300%+conc15 (مثل S01 ops) | 2487 | 60.03 | 1.559 | 2125.45 | 15 | {'maxConcurrent': 3} |

**S03 لم يكن عليه سقف تعرّض في أدلة Q_cool18 الأصلية.** يُوصى بفرض سقف (100% محافظ أو 300% مثل S01) قبل paper.

## 4) وقف + انزلاق أزمة (0.5% / 1% من الحجم على مخارج SL)

| سيناريو | N | WR% | PF | Expectancy $ | PnL $ |
|---|---:|---:|---:|---:|---:|
| سنة SL+0.5% @14bps | 2490 | 60.04 | 1.175 | 0.3557 | 885.75 |
| سنة SL+1.0% @14bps | 2490 | 60.04 | 0.942 | -0.1461 | -363.75 |
| سنة مركّب SL+1.0% | 2490 | 60.04 | 0.93 | -0.1537 | -382.71 |
| Pre2026 SL+0.5% | 2850 | 60.07 | 1.109 | 0.2407 | 686.12 |
| Pre2026 SL+1.0% | 2850 | 60.07 | 0.9 | -0.2719 | -774.88 |

### All-stops shock مع فجوة

- بدون فجوة: صدمة **$135.49** · DD **$222.65**
- +0.5% فجوة/انزلاق على كل مفتوح: صدمة **$154.99** · DD **$227.15**
- +1.0% فجوة/انزلاق: صدمة **$174.49** · DD **$233.7**

## 5) توصية محدّثة

الحافة بعد 28bps و0.5% فجوة تمرّ، لكن **+1% انزلاق وقف يقلب التوقع سالبًا** (و/أو pre2026 PF@28 < 1.2). أبقِ soft-lock بدون SELECTED؛ افرض سقف تعرّض؛ لا تعتمد على all-stops بدون فجوة.

انظر أيضًا: `s03_param_lock_provenance.md`


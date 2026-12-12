# Strategy 03 — Mean Reversion + RSI Divergence

**الحالة:** `CANDIDATE_SOFT_LOCK` · معلمات مجمّدة (`paramsFrozen`) · ليست SELECTED كاملة

## الفكرة
عملات ابتعدت عن المتوسط (Z-score) + ضعف زخم بتباعد RSI → دخول باتجاه العودة للمتوسط.

## المرشح المجمّد (دقة / Q_cool18)
| عنصر | قيمة |
|------|------|
| إطار | H1 |
| SMA | **50** |
| Z دخول | **1.5** + تباعد RSI |
| RSI | ≤**35** شراء / ≥**65** بيع |
| وقف | **1.0×ATR** (سقف 3.5%) |
| خروج | **D3A-08-08** + هدف المتوسط |
| Cool | **18** ساعة |
| حجم | مركّب **10%** من equity |

## تحقق (بدون إعادة ضبط) — 7/7 PASS
| فحص | نتيجة |
|------|------|
| OOS 8/4 @14bps | WR **59.0%** · PF **1.74** · N 783 |
| Walk-forward 6/2 | **3/3** طيات WR>50 |
| سنة @14bps | WR **60.0%** · نهاية **$6040** |
| Pre-2026 (2025 Jan–Nov) @14bps | WR **60.1%** · PF **1.43** · N 2850 |
| All-stops ثابت $300 | DD **$223** · أسوأ صدمة $135 / 13 مفتوحة |

تقرير: `artifacts/backtests/mean_rev_rsi_div/bt_s03_Q_cool18_validation.md`

**التالي قبل SELECTED:** طبقة مخاطر + paper freeze (مثل S01).

## تشغيل
```bash
python3 scripts/mean_rev_rsi_div_bt.py --days 365 --z-entry 1.5 --mean-period 50 \
  --rsi-long-max 35 --rsi-short-min 65 --stop-atr 1.0 --mode D3A-08-08 --cool 18 \
  --tag Q_cool18
python3 scripts/s03_validation_suite.py
```

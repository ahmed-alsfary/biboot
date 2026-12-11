# MA7 Bounce Long Bakeoff

Generated: 2026-12-09T09:11:01.1625680+00:00
Universe: cached 5m→1h · last 30d · slip 20 bps · capital 1000
Rule: **Δ24h ≥ +20%** · prior **3× green 1h** · **enter immediately on MA7 touch** (same pullback hour, no next-candle wait) · min stop 0.8% · **TP = 1.8R** · **SL = touch 5m low − 1.5%** · no TIME.

| Variant | Trades | Wins | Stops | TP | WR% | PF | Growth% | MaxDD% | End$ | Acceptance |
|---------|--------|------|-------|----|-----|----|---------|--------|------|------------|
| M Ma7Bounce · +20%·3G · enter on MA7 touch · TP 1.8R · SL touch low−1.5% | 35 | 8 | 27 | 8 | 22.9 | 0.44 | -34.2 | 34.2 | 658 | INCONCLUSIVE |

## Rule detail
- Pump filter: prior closed **24h % ≥ +20%** and price above MA25/MA7 at hour open
- Prior **3 consecutive green 1h**, then pullback hour starts above MA7
- **Entry = first 5m that touches MA7** (fill at MA7) while forming candle is red vs hour open — no wait for next hour
- TP: **1.8R** · SL: touch 5m low − 1.5% · stop dist ≥0.8% · no TIME

## Winner
**Variant M Ma7Bounce · +20%·3G · enter on MA7 touch · TP 1.8R · SL touch low−1.5%** (INCONCLUSIVE) — PF 0.44, trades 35, DD 34.2%.

- ناجحة (ربح): **8** · ستوب: **27** · TP: **8** · خروج آخر (TIME/EOD/…): **0**

Did **not** meet PASS. Do not enable live.

Live strategies remain **Enabled=false** until explicit approval.

## Monthly breakdown (by exit month · start capital walk)
| Month | Trades | Wins | WR% | PF | PnL $ | Growth% | Equity start → end | TP | SL | EOD |
|-------|--------|------|-----|----|-------|---------|--------------------|----|----|-----|
| 2026-11 | 18 | 4 | 22.2 | 0.43 | -195.61 | -19.6 | 1000 → 804.39 | 4 | 14 | 0 |
| 2026-12 | 17 | 4 | 23.5 | 0.46 | -146.18 | -18.2 | 804.39 → 658.21 | 4 | 13 | 0 |

## Trades (hold until TP / SL / TIME / EOD)
| Symbol | Hold | Days | Exit | R | Entry UTC | Exit UTC |
|--------|------|------|------|---|-----------|----------|
| IDOLUSDT | 2.7h | 0.11d | SL | -1.13 | 2026-11-08 08:30 | 2026-11-08 11:10 |
| UAIUSDT | 0.7h | 0.03d | SL | -1.05 | 2026-11-14 07:10 | 2026-11-14 07:50 |
| AKEUSDT | 0.1h | 0.00d | SL | -1.01 | 2026-11-14 09:25 | 2026-11-14 09:30 |
| ASTERUSDT | 0.1h | 0.00d | SL | -1.03 | 2026-11-15 21:15 | 2026-11-15 21:20 |
| EVAAUSDT | 0.1h | 0.00d | TP1 | +1.70 | 2026-11-16 08:10 | 2026-11-16 08:15 |
| EVAAUSDT | 0.4h | 0.02d | TP1 | +1.69 | 2026-11-17 03:00 | 2026-11-17 03:25 |
| EVAAUSDT | 0.1h | 0.00d | SL | -1.08 | 2026-11-19 01:50 | 2026-11-19 01:55 |
| EVAAUSDT | 0.8h | 0.03d | SL | -1.09 | 2026-11-20 06:45 | 2026-11-20 07:30 |
| BLESSUSDT | 0.1h | 0.00d | SL | -1.08 | 2026-11-22 17:55 | 2026-11-22 18:00 |
| BULLAUSDT | 0.2h | 0.01d | SL | -1.07 | 2026-11-23 00:25 | 2026-11-23 00:35 |
| EVAAUSDT | 0.1h | 0.00d | SL | -1.16 | 2026-11-25 20:30 | 2026-11-25 20:35 |
| BIGTIMEUSDT | 0.6h | 0.02d | SL | -1.13 | 2026-11-25 23:00 | 2026-11-25 23:35 |
| VVVUSDT | 0.1h | 0.00d | SL | -1.09 | 2026-11-26 02:45 | 2026-11-26 02:50 |
| EVAAUSDT | 2.3h | 0.09d | TP1 | +1.73 | 2026-11-26 04:00 | 2026-11-26 06:15 |
| PIEVERSEUSDT | 0.1h | 0.00d | SL | -1.13 | 2026-11-26 08:00 | 2026-11-26 08:05 |
| EVAAUSDT | 0.1h | 0.00d | TP1 | +1.71 | 2026-11-28 22:30 | 2026-11-28 22:35 |
| AVAAIUSDT | 65.9h | 2.75d | SL | -1.04 | 2026-11-29 21:20 | 2026-12-02 15:15 |
| EVAAUSDT | 0.7h | 0.03d | SL | -1.03 | 2026-11-30 07:20 | 2026-11-30 08:00 |
| IDOLUSDT | 0.3h | 0.01d | SL | -1.10 | 2026-11-30 12:10 | 2026-11-30 12:30 |
| RIVERUSDT | 0.1h | 0.00d | TP1 | +1.65 | 2026-12-01 07:05 | 2026-12-01 07:10 |
| BLESSUSDT | 0.3h | 0.01d | TP1 | +1.69 | 2026-12-02 11:50 | 2026-12-02 12:10 |
| EVAAUSDT | 0.3h | 0.01d | SL | -1.11 | 2026-12-02 12:55 | 2026-12-02 13:10 |
| MEMEUSDT | 0.8h | 0.03d | SL | -1.14 | 2026-12-03 04:20 | 2026-12-03 05:05 |
| RIVERUSDT | 0.1h | 0.00d | SL | -1.11 | 2026-12-03 13:00 | 2026-12-03 13:05 |
| STRKUSDT | 0.8h | 0.03d | SL | -1.16 | 2026-12-03 16:25 | 2026-12-03 17:10 |
| ALGOUSDT | 0.7h | 0.03d | SL | -1.15 | 2026-12-04 02:30 | 2026-12-04 03:10 |
| IDOLUSDT | 0.8h | 0.03d | SL | -1.07 | 2026-12-04 11:30 | 2026-12-04 12:20 |
| ACTUSDT | 0.2h | 0.01d | SL | -1.10 | 2026-12-04 22:35 | 2026-12-04 22:45 |
| STRKUSDT | 0.1h | 0.00d | SL | -1.14 | 2026-12-06 02:10 | 2026-12-06 02:15 |
| IDOLUSDT | 4.3h | 0.18d | SL | -1.10 | 2026-12-06 02:20 | 2026-12-06 06:35 |
| STRKUSDT | 0.1h | 0.00d | TP1 | +1.67 | 2026-12-06 08:30 | 2026-12-06 08:35 |
| ZKUSDT | 0.2h | 0.01d | SL | -1.13 | 2026-12-06 14:00 | 2026-12-06 14:10 |
| AVAAIUSDT | 4.4h | 0.18d | TP1 | +1.63 | 2026-12-06 14:05 | 2026-12-06 18:30 |
| AKEUSDT | 1.4h | 0.06d | SL | -1.14 | 2026-12-06 17:05 | 2026-12-06 18:30 |
| AVAAIUSDT | 0.1h | 0.00d | SL | -1.01 | 2026-12-06 23:30 | 2026-12-06 23:35 |

## Acceptance rule
PASS if trades ≥ 50, PF > 1.3, each window PF ≥ 0.8 at 20 bps.

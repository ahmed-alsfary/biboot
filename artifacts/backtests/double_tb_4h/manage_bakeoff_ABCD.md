# Manage bakeoff A/B/C/D (same BEST entries)

Entries from `bt_365d_BEST_fills.jsonl` · ticket $300 · start $3000

| Mode | Idea | Trades | WR% | PF | PnL $ | End $ | Exp $/trade | avgR | MaxDD $ |
|---|---|---:|---:|---:|---:|---:|---:|---:|---:|
| **A** | A Baseline BE@1.2 → entry, TP pattern×2.5 | 2302 | 23.0 | 1.79 | +8,495.94 | 11,495.94 | +3.69 | +0.35 | 1,232.28 |
| **B** | B Fixed TP full close @1.2R | 2302 | 56.3 | 1.55 | +5,912.96 | 8,912.96 | +2.57 | +0.24 | 357.14 |
| **C** | C Partial 50%@1.2R + runner @2.5R | 2302 | 56.3 | 1.58 | +6,297.30 | 9,297.30 | +2.74 | +0.26 | 536.56 |
| **D** | D Trail after 1.2R (peak−0.8R), hard TP×2.5 | 2302 | 56.3 | 1.71 | +7,644.50 | 10,644.50 | +3.32 | +0.31 | 416.35 |

**Best PnL:** A · **Best PF:** A · **Lowest DD:** B

Notes:
- A = current BEST management
- B/C use risk-multiples (1.2R / 2.5R), not pattern height
- D trails by 0.8R from peak after arming at 1.2R; still exits at pattern TP×2.5 if hit

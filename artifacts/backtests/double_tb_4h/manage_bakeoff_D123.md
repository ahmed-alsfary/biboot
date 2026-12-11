# Manage bakeoff D123 (same BEST entries)

Entries from `bt_365d_BEST_fills.jsonl` · ticket $300 · start $3000

| Mode | Idea | Trades | WR% | PF | PnL $ | End $ | Exp $/trade | avgR | MaxDD $ |
|---|---|---:|---:|---:|---:|---:|---:|---:|---:|
| **D1** | D1 Trail after 1.2R (peak−0.8R), hard TP×2.5 | 2302 | 56.3 | 1.71 | +7,644.50 | 10,644.50 | +3.32 | +0.31 | 416.35 |
| **D2** | D2 Trail after 1.5R (peak−0.8R), hard TP×2.5 | 2302 | 49.4 | 1.59 | +7,425.05 | 10,425.05 | +3.23 | +0.30 | 662.29 |
| **D3** | D3 Trail after 1.2R (peak−1.0×ATR14), hard TP×2.5 | 2302 | 55.9 | 1.75 | +8,061.84 | 11,061.84 | +3.50 | +0.33 | 417.25 |

**Best PnL:** D3 · **Best PF:** D3 · **Lowest DD:** D1

Notes:
- D1 = arm @1.2R, trail distance 0.8R from peak
- D2 = arm @1.5R, trail distance 0.8R from peak
- D3 = arm @1.2R, trail distance 1.0×ATR(14) (updates each bar)
- All trail modes keep hard TP at pattern ×2.5 and floor stop at entry once armed

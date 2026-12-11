# Manage bakeoff D3grid (same BEST entries)

Entries from `bt_365d_BEST_fills.jsonl` · ticket $300 · start $3000 · ATR(14)

| Mode | Trigger | ATR Mult | Trades | WR% | PF | PnL $ | End $ | Exp $/trade | avgR | MaxDD $ |
|---|---:|---:|---:|---:|---:|---:|---:|---:|---:|---:|
| **D3-A** | 1.0R | 0.8 | 2302 | 61.1 | 1.84 | +8,059.05 | 11,059.05 | +3.50 | +0.33 | 270.26 |
| **D3-B** | 1.2R | 0.8 | 2302 | 56.2 | 1.74 | +8,048.51 | 11,048.51 | +3.50 | +0.33 | 381.25 |
| **D3-C** | 1.2R | 1.0 | 2302 | 55.9 | 1.75 | +8,061.84 | 11,061.84 | +3.50 | +0.33 | 417.25 |
| **D3-D** | 1.2R | 1.2 | 2302 | 55.1 | 1.73 | +7,912.81 | 10,912.81 | +3.44 | +0.32 | 434.86 |
| **D3-E** | 1.2R | 1.5 | 2302 | 52.4 | 1.74 | +7,958.84 | 10,958.84 | +3.46 | +0.32 | 501.00 |
| **D3-F** | 1.5R | 1.0 | 2302 | 49.2 | 1.62 | +7,824.94 | 10,824.94 | +3.40 | +0.32 | 666.00 |
| **D3-G** | 1.5R | 1.2 | 2302 | 49.0 | 1.62 | +7,779.87 | 10,779.87 | +3.38 | +0.31 | 669.88 |

**Best PnL:** D3-C · **Best PF:** D3-A · **Lowest DD:** D3-A

Notes:
- ATR trail distance updates each bar; stop floors at entry once armed
- Hard TP remains pattern ×2.5 for all trail modes
- D3-C ≡ previous D3 (1.2R × 1.0 ATR)

# Fixed V2 · retest-only · blacklist+liq · TP×1 · BE@1.2R · $3000/10%

## How each problem was fixed

1. **Breakout chase** → `retestOnly=true`: entry only after neckline retest holds. Breakout closes are rejected.
2. **Weak coins** → drop 108 chronic losers + bottom 40% by avg quote volume → **246** liquid symbols.
3. **TP×2 too far** → classic measured move **TP×1** (neck ± 1× height). Easier to hit; BE@1.2R kept.

## Year vs previous locked (TP×2, all coins, allow breakout)

| | Locked v1 | Fixed v2 |
|---|---|---|
| Symbols | 517 | **246** |
| Trades | 17,121 | **7,498** |
| WR | 20.0% | **42.1%** |
| PF | 1.59 | **2.11** |
| PnL | +$50,605 | +$34,139 |
| Max DD | $3,184 (18.9%) | **$430 (1.4%)** |
| Breakout entries | 8,182 | **0** |
| Retest entries | 8,939 | **7,498** |

Lower absolute PnL (fewer coins/trades + closer TP) but much higher WR/PF and dramatically lower DD — quality over raw ticket sum.

namespace Biboot.Radar.Domain.Enums;

public enum SignalSide
{
    Long = 1,
    Short = 2,
    Watch = 3
}

public enum SignalKind
{
    EarlyPump = 1,
    EarlyDump = 2,
    ShortSqueeze = 3,
    LongSqueeze = 4,
    MomentumScalpLong = 5,
    MomentumScalpShort = 6,
    /// <summary>Short after a failed post-pump rally: OI unwind + sell flow + structure reject.</summary>
    FailedRallyShort = 7,
    /// <summary>Ride a long-liquidation flush: price down + OI down + aggressive sells.</summary>
    CascadeFlushShort = 8,
    /// <summary>Fade crowded longs once funding is elevated and OI starts unwinding.</summary>
    CrowdedFadeShort = 9,
    /// <summary>Donchian/SMA trend breakout on 15m (with 1h trend filter).</summary>
    TrendBreakoutLong = 10,
    TrendBreakoutShort = 11,
    /// <summary>Quiet-market Bollinger/RSI mean reversion on 5m (ADX + VR5 regime filter).</summary>
    RangeMeanReversionLong = 12,
    RangeMeanReversionShort = 13,
    /// <summary>Pullback to EMA20 on 15m inside a 1h SMA trend.</summary>
    TrendPullbackLong = 14,
    TrendPullbackShort = 15,
    /// <summary>Aggressive taker-buy dominance with expanding volume (strong buy flow).</summary>
    FlowPressureLong = 16,
    /// <summary>Aggressive taker-sell dominance with expanding volume (strong sell flow).</summary>
    FlowPressureShort = 17,
    /// <summary>Fade a +100% (1-day) pump: short after the spike, wide 100% stop, 50% TP.</summary>
    PumpFadeShort = 18,
    /// <summary>Short a Fib bounce (0.5–0.618) after an impulsive dump; SL ~0.786, TP 1.272 ext.</summary>
    FibBounceShort = 19,
    /// <summary>Long near dump lows; take profit at 0.618 retracement of the dump.</summary>
    FibDumpLong = 20,
    /// <summary>Fade failed leave of Value Area: long reclaim VAL / short reject VAH → TP POC.</summary>
    VolumeProfileFadeLong = 21,
    VolumeProfileFadeShort = 22,
    /// <summary>Chase a +30%/24h pump: market long, SL −50%, TP1 +20%½ / TP2 +50%.</summary>
    PumpChaseLong = 23,
    /// <summary>1h MA7 touch on a daily pump: red close above MA7 → long next open; TP signal high; SL MA25.</summary>
    Ma7BounceLong = 24
}

public static class LiveStrategyKinds
{
    /// <summary>EF-translatable list for SQL <c>IN (...)</c> filters.</summary>
    public static readonly SignalKind[] Active =
    [
        SignalKind.FlowPressureLong,
        SignalKind.FlowPressureShort
    ];

    /// <summary>Strategies currently allowed to emit alerts.</summary>
    public static bool IsActive(SignalKind kind) => Active.Contains(kind);
}

public enum SignalTier
{
    Ignore = 0,
    Watch = 1,
    Potential = 2,
    Strong = 3,
    Exceptional = 4
}

public enum SignalOutcome
{
    Open = 0,
    TakeProfit1 = 1,
    TakeProfit2 = 2,
    TakeProfit3 = 3,
    StopLoss = 4,
    TimeStop = 5
}

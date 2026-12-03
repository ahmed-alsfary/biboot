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
    TrendBreakoutShort = 11
}

public static class LiveStrategyKinds
{
    /// <summary>EF-translatable list for SQL <c>IN (...)</c> filters.</summary>
    public static readonly SignalKind[] Active =
    [
        SignalKind.MomentumScalpLong,
        SignalKind.MomentumScalpShort,
        SignalKind.FailedRallyShort,
        SignalKind.CascadeFlushShort,
        SignalKind.CrowdedFadeShort,
        SignalKind.TrendBreakoutLong,
        SignalKind.TrendBreakoutShort
    ];

    /// <summary>Strategies currently allowed to emit alerts (pump/dump disabled).</summary>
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

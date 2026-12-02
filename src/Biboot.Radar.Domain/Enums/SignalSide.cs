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
    LongSqueeze = 4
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

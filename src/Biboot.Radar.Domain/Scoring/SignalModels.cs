using Biboot.Radar.Domain.Enums;

namespace Biboot.Radar.Domain.Scoring;

public sealed class MarketSnapshot
{
    public string Symbol { get; init; } = string.Empty;
    public decimal LastPrice { get; init; }
    public decimal SpreadPercent { get; init; }
    public decimal QuoteVolume24h { get; init; }
    public decimal VolumeRatio1m { get; init; }
    public decimal VolumeRatio5m { get; init; }
    public decimal TakerBuyRatio { get; init; }
    public decimal PriceChange1mPercent { get; init; }
    public decimal PriceChange5mPercent { get; init; }
    public decimal OpenInterestChange5mPercent { get; init; }
    public decimal TradeCountRatio { get; init; }
    public decimal FundingRate { get; init; }
    public decimal BtcChange1mPercent { get; init; }
    public decimal Atr { get; init; }
    public decimal SwingHigh { get; init; }
    public decimal SwingLow { get; init; }
    public bool BrokeLocalResistance { get; init; }
    public bool BrokeLocalSupport { get; init; }
    public bool HasGaplessHistory { get; init; }

    // Positioning / crowding (0 when unknown)
    public decimal GlobalLongAccount { get; init; }
    public decimal GlobalLongShortRatio { get; init; }
    public decimal TopTraderLongShortRatio { get; init; }
    public decimal TopTraderPositionRatio { get; init; }
    public decimal TakerBuySellRatio { get; init; }
    public bool HasPositioning { get; init; }

    /// <summary>External intel boost 0..10 for longs (e.g. BeforePump overlap).</summary>
    public int ExternalLongConviction { get; init; }

    /// <summary>External intel boost 0..10 for shorts.</summary>
    public int ExternalShortConviction { get; init; }

    public string ExternalNote { get; init; } = string.Empty;
}

public sealed class ScoreBreakdown
{
    public int VolumeAnomaly { get; set; }
    public int TakerPressure { get; set; }
    public int OpenInterest { get; set; }
    public int PriceStructure { get; set; }
    public int MarketConfirmation { get; set; }
    public int Liquidity { get; set; }

    public int Total =>
        VolumeAnomaly + TakerPressure + OpenInterest + PriceStructure + MarketConfirmation + Liquidity;
}

public sealed class EvaluatedSignal
{
    public string Symbol { get; init; } = string.Empty;
    public SignalSide Side { get; init; }
    public SignalKind Kind { get; init; }
    public SignalTier Tier { get; init; }
    public ScoreBreakdown Score { get; init; } = new();
    public MarketSnapshot Snapshot { get; init; } = new();
    public decimal Entry { get; init; }
    public decimal StopLoss { get; init; }
    public decimal TakeProfit1 { get; init; }
    public decimal TakeProfit2 { get; init; }
    public decimal TakeProfit3 { get; init; }
    public int TimeStopMinutes { get; init; }
    public string Reason { get; init; } = string.Empty;
}

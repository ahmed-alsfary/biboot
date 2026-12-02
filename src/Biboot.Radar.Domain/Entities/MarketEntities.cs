using Biboot.Radar.Domain.Enums;

namespace Biboot.Radar.Domain.Entities;

public sealed class SymbolUniverseEntry
{
    public string Symbol { get; set; } = string.Empty;
    public string BaseAsset { get; set; } = string.Empty;
    public string QuoteAsset { get; set; } = string.Empty;
    public string ContractType { get; set; } = "PERPETUAL";
    public string Status { get; set; } = "TRADING";
    public decimal QuoteVolume24h { get; set; }
    public decimal LastPrice { get; set; }
    public decimal SpreadPercent { get; set; }
    public decimal Volume1mUsd { get; set; }
    public bool IsTradable { get; set; }
    public DateTimeOffset UpdatedAt { get; set; }
}

public sealed class CandleBar
{
    public long Id { get; set; }
    public string Symbol { get; set; } = string.Empty;
    public string Interval { get; set; } = "1m";
    public DateTimeOffset OpenTime { get; set; }
    public DateTimeOffset CloseTime { get; set; }
    public decimal Open { get; set; }
    public decimal High { get; set; }
    public decimal Low { get; set; }
    public decimal Close { get; set; }
    public decimal Volume { get; set; }
    public decimal QuoteVolume { get; set; }
    public int TradeCount { get; set; }
    public decimal TakerBuyVolume { get; set; }
    public decimal TakerBuyQuoteVolume { get; set; }
    public bool IsClosed { get; set; }
}

public sealed class OpenInterestSnapshot
{
    public long Id { get; set; }
    public string Symbol { get; set; } = string.Empty;
    public decimal OpenInterest { get; set; }
    public DateTimeOffset CapturedAt { get; set; }
}

public sealed class FundingRateSnapshot
{
    public long Id { get; set; }
    public string Symbol { get; set; } = string.Empty;
    public decimal FundingRate { get; set; }
    public DateTimeOffset FundingTime { get; set; }
    public DateTimeOffset CapturedAt { get; set; }
}

/// <summary>Binance futures positioning / crowding snapshot (retail + top traders + taker).</summary>
public sealed class PositioningSnapshot
{
    public long Id { get; set; }
    public string Symbol { get; set; } = string.Empty;
    public decimal GlobalLongAccount { get; set; }
    public decimal GlobalShortAccount { get; set; }
    public decimal GlobalLongShortRatio { get; set; }
    public decimal TopTraderLongShortRatio { get; set; }
    public decimal TopTraderPositionRatio { get; set; }
    public decimal TakerBuySellRatio { get; set; }
    public DateTimeOffset CapturedAt { get; set; }
}

public sealed class RadarSignal
{
    public long Id { get; set; }
    public string Symbol { get; set; } = string.Empty;
    public SignalSide Side { get; set; }
    public SignalKind Kind { get; set; }
    public SignalTier Tier { get; set; }
    public int Score { get; set; }
    public int VolumeAnomalyScore { get; set; }
    public int TakerPressureScore { get; set; }
    public int OpenInterestScore { get; set; }
    public int PriceStructureScore { get; set; }
    public int MarketConfirmationScore { get; set; }
    public int LiquidityScore { get; set; }
    public decimal VolumeRatio1m { get; set; }
    public decimal VolumeRatio5m { get; set; }
    public decimal TakerBuyRatio { get; set; }
    public decimal PriceChange1mPercent { get; set; }
    public decimal OpenInterestChange5mPercent { get; set; }
    public decimal TradeCountRatio { get; set; }
    public decimal FundingRate { get; set; }
    public decimal Entry { get; set; }
    public decimal StopLoss { get; set; }
    public decimal TakeProfit1 { get; set; }
    public decimal TakeProfit2 { get; set; }
    public decimal TakeProfit3 { get; set; }
    public int TimeStopMinutes { get; set; }
    public string Reason { get; set; } = string.Empty;
    public bool AlertCreated { get; set; }
    public SignalOutcome Outcome { get; set; } = SignalOutcome.Open;
    public decimal? ExitPrice { get; set; }
    public DateTimeOffset? ResolvedAt { get; set; }
    public bool OutcomeNotified { get; set; }
    public DateTimeOffset CreatedAt { get; set; }
}

public sealed class AlertNotification
{
    public long Id { get; set; }
    public long? SignalId { get; set; }
    public string Symbol { get; set; } = string.Empty;
    public SignalSide Side { get; set; }
    public SignalKind Kind { get; set; }
    public SignalTier Tier { get; set; }
    public int Score { get; set; }
    public string Title { get; set; } = string.Empty;
    public string Body { get; set; } = string.Empty;
    public decimal Entry { get; set; }
    public decimal StopLoss { get; set; }
    public decimal TakeProfit1 { get; set; }
    public decimal TakeProfit2 { get; set; }
    public decimal TakeProfit3 { get; set; }
    public SignalOutcome Outcome { get; set; } = SignalOutcome.Open;
    public decimal? ExitPrice { get; set; }
    public DateTimeOffset? ResolvedAt { get; set; }
    public bool IsResult { get; set; }
    public bool IsRead { get; set; }
    public DateTimeOffset CreatedAt { get; set; }
}

public sealed class ActivityLogEntry
{
    public long Id { get; set; }
    public DateTimeOffset CreatedAt { get; set; }
    public string Level { get; set; } = "info";
    public string Source { get; set; } = string.Empty;
    public string Message { get; set; } = string.Empty;
}

public sealed class RadarSetting
{
    public string Key { get; set; } = string.Empty;
    public string Value { get; set; } = string.Empty;
    public DateTimeOffset UpdatedAt { get; set; }
}

/// <summary>Trades opened by this radar (auto or manual) — used for History page.</summary>
public sealed class RadarBotTrade
{
    public long Id { get; set; }
    public long? NotificationId { get; set; }
    public long? SignalId { get; set; }
    public string Symbol { get; set; } = string.Empty;
    public string Side { get; set; } = string.Empty;
    public decimal Quantity { get; set; }
    public decimal Entry { get; set; }
    public decimal StopLoss { get; set; }
    /// <summary>Active take-profit level (TP1 first, then TP2 after scale-out).</summary>
    public decimal TakeProfit { get; set; }
    public decimal TakeProfit1 { get; set; }
    public decimal TakeProfit2 { get; set; }
    public int Leverage { get; set; }
    public decimal NotionalUsdt { get; set; }
    public string? EntryOrderId { get; set; }
    public string? StopOrderId { get; set; }
    public string? TakeProfitOrderId { get; set; }
    public bool IsAuto { get; set; }
    public bool ProtectionOk { get; set; }
    /// <summary>TP1 = waiting half-exit; BE_TP2 = SL at breakeven + TP2 on remainder; DONE = flat.</summary>
    public string ScaleStage { get; set; } = "TP1";
    /// <summary>Signal strategy key, e.g. MomentumScalpShort.</summary>
    public string StrategyKind { get; set; } = "Unknown";
    /// <summary>Signal entry used for sizing (slippage = fill vs planned when available).</summary>
    public decimal PlannedEntry { get; set; }
    public string Status { get; set; } = "OPEN";
    public decimal? RealizedPnl { get; set; }
    /// <summary>Estimated commission USDT (negative) when resolved from Binance income.</summary>
    public decimal? CommissionUsdt { get; set; }
    public DateTimeOffset OpenedAt { get; set; }
    public DateTimeOffset? ClosedAt { get; set; }
}

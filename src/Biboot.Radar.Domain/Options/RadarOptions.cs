namespace Biboot.Radar.Domain.Options;

public sealed class RadarOptions
{
    public const string SectionName = "Radar";

    public UniverseFilterOptions Universe { get; set; } = new();
    public PumpDumpOptions Detection { get; set; } = new();
    public ScalpMomentumOptions ScalpMomentum { get; set; } = new();
    public FailedRallyShortOptions FailedRallyShort { get; set; } = new();
    public CascadeFlushShortOptions CascadeFlushShort { get; set; } = new();
    public CrowdedFadeShortOptions CrowdedFadeShort { get; set; } = new();
    public TrendBreakoutOptions TrendBreakout { get; set; } = new();
    public ScoringOptions Scoring { get; set; } = new();
    public RiskOptions Risk { get; set; } = new();
    public AlertOptions Alerts { get; set; } = new();
}

public sealed class UniverseFilterOptions
{
    /// <summary>When true, watch every TRADING USDT-M perpetual (ignores volume/spread caps).</summary>
    public bool IncludeAllUsdtPerpetuals { get; set; } = true;

    /// <summary>Lower bound so dead/illiquid coins stay out (used only when IncludeAllUsdtPerpetuals=false).</summary>
    public decimal MinQuoteVolume24hUsd { get; set; } = 0m;

    /// <summary>Upper bound (0 = no cap). Used only when IncludeAllUsdtPerpetuals=false.</summary>
    public decimal MaxQuoteVolume24hUsd { get; set; } = 0m;

    public decimal MinVolume1mUsd { get; set; } = 0m;
    public decimal MaxSpreadPercent { get; set; } = 2.0m;

    /// <summary>0 = no cap (watch all matching symbols).</summary>
    public int MaxWatchSymbols { get; set; } = 0;

    public string QuoteAsset { get; set; } = "USDT";
    public string ContractType { get; set; } = "PERPETUAL";
    public string TradingStatus { get; set; } = "TRADING";

    /// <summary>Optional hard excludes. Empty = include all matching contracts.</summary>
    public string[] ExcludeSymbols { get; set; } = [];
}

public sealed class PumpDumpOptions
{
    /// <summary>Early pump long setups.</summary>
    public bool EnablePump { get; set; } = false;

    /// <summary>Early dump short setups.</summary>
    public bool EnableDump { get; set; } = false;

    /// <summary>Funding squeeze long/short setups.</summary>
    public bool EnableSqueeze { get; set; } = false;

    public decimal VolumeRatio1mMin { get; set; } = 3m;
    public decimal VolumeRatio5mMin { get; set; } = 2m;
    public decimal TakerBuyRatioLongMin { get; set; } = 60m;
    public decimal TakerBuyRatioShortMax { get; set; } = 40m;
    public decimal PriceChange1mMinAbs { get; set; } = 0.1m;
    public decimal PriceChange1mMaxAbs { get; set; } = 2.0m;
    public decimal OpenInterestChange5mMin { get; set; } = 1.0m;
    public bool RequireOiIncreaseForDump { get; set; } = false;
    public decimal TradeCountRatioMin { get; set; } = 2m;
    public decimal ExtremeFundingAbs { get; set; } = 0.001m;
    public decimal BtcCrash1mPercent { get; set; } = -1.5m;
    public decimal BtcSpike1mPercent { get; set; } = 1.5m;
    public decimal SqueezeOiChange5mMin { get; set; } = 3.0m;
    public int IndicatorSmaPeriod { get; set; } = 20;

    /// <summary>Prefer dump when OI is falling (liquidation / liquidity event).</summary>
    public bool PreferOiDropForDump { get; set; } = true;

    /// <summary>Require crowded retail longs for SHORT (global long account share).</summary>
    public bool RequireCrowdedLongsForShort { get; set; } = false;

    /// <summary>Min retail long-account share (0-1) to treat book as crowded long.</summary>
    public decimal MinGlobalLongAccountForShort { get; set; } = 0.55m;

    /// <summary>Boost SHORT when top traders are less long than retail (ratio &lt; 1).</summary>
    public bool BoostWhenTopTradersFadeLongs { get; set; } = true;

    /// <summary>Min positive funding to treat as crowded-long for SHORT bias.</summary>
    public decimal CrowdedLongFundingMin { get; set; } = 0.0003m;

    /// <summary>Enable BeforePump track-record scrape as external conviction.</summary>
    public bool EnableExternalIntelScrape { get; set; } = true;
}

/// <summary>Selective momentum scalp: fewer alerts, closer TP1, stricter flow/structure gates.</summary>
public sealed class ScalpMomentumOptions
{
    public bool Enabled { get; set; } = true;

    public decimal VolumeRatio1mMin { get; set; } = 3.2m;
    public decimal VolumeRatio5mMin { get; set; } = 2.2m;
    public decimal TakerBuyRatioLongMin { get; set; } = 64m;
    public decimal TakerBuyRatioShortMax { get; set; } = 36m;
    public decimal TradeCountRatioMin { get; set; } = 2.4m;

    /// <summary>VR1m must be at least this multiple of VR5m (impulse expanding).</summary>
    public decimal VolumeAccelerationMin { get; set; } = 1.25m;

    /// <summary>Minimum absolute 1m move to prove momentum started.</summary>
    public decimal PriceChange1mMinAbs { get; set; } = 0.28m;

    /// <summary>Maximum absolute 1m move so we are not chasing late.</summary>
    public decimal PriceChange1mMaxAbs { get; set; } = 0.85m;

    /// <summary>5m move must align with scalp direction and clear this abs floor.</summary>
    public decimal PriceChange5mMinAbs { get; set; } = 0.35m;

    public decimal BtcCrash1mPercent { get; set; } = -0.55m;
    public decimal BtcSpike1mPercent { get; set; } = 0.55m;

    /// <summary>OI confirmation for fresh participation.</summary>
    public decimal OpenInterestChange5mMin { get; set; } = 0.55m;
    public bool RequireOiConfirm { get; set; } = true;

    /// <summary>Require breakout/breakdown of recent local range.</summary>
    public bool PreferBreakout { get; set; } = true;

    /// <summary>Skip scalp when a classic pump/dump/squeeze already qualifies.</summary>
    public bool OnlyWhenNoClassicSignal { get; set; } = true;

    /// <summary>Reject wide spreads (percent). 0 = ignore.</summary>
    public decimal MaxSpreadPercent { get; set; } = 0.10m;

    /// <summary>Minimum 24h quote volume. 0 = ignore.</summary>
    public decimal MinQuoteVolume24h { get; set; } = 8_000_000m;

    /// <summary>When positioning exists, require supportive taker buy/sell ratio.</summary>
    public bool RequirePositioningConfirm { get; set; } = true;

    public int TimeStopMinutes { get; set; } = 8;
    public decimal StopPercent { get; set; } = 0.42m;
    public decimal AtrStopMultiplier { get; set; } = 0.55m;
    /// <summary>Closer TP1 reduces TIME exits on real momentum.</summary>
    public decimal Tp1RMultiple { get; set; } = 0.75m;
    public decimal Tp2RMultiple { get; set; } = 1.25m;
    public decimal Tp3RMultiple { get; set; } = 1.8m;

    /// <summary>Minimum score (uses same scoring engine) to emit scalp alert.</summary>
    public int MinScore { get; set; } = 74;

    /// <summary>Extra alert cooldown for scalp symbols (minutes).</summary>
    public int CooldownMinutes { get; set; } = 25;
}

/// <summary>
/// Short after a failed rally: recent 5m pump footprint, then OI unwind + sell aggression + reject of highs.
/// </summary>
public sealed class FailedRallyShortOptions
{
    public bool Enabled { get; set; } = true;

    /// <summary>Minimum prior 5m upside that defines the rally footprint.</summary>
    public decimal RallyMove5mMin { get; set; } = 0.70m;

    /// <summary>1m change must be rolling over (≤ this, typically ≤ 0).</summary>
    public decimal FadeMove1mMax { get; set; } = -0.05m;

    public decimal VolumeRatio5mMin { get; set; } = 2.0m;
    public decimal TradeCountRatioMin { get; set; } = 1.8m;
    public decimal TakerBuyRatioMax { get; set; } = 42m;

    /// <summary>OI must fall at least this much over ~5m (percent, negative).</summary>
    public decimal OiDrop5mMin { get; set; } = 0.80m;

    /// <summary>Price must be off the local swing high by at least this %.</summary>
    public decimal RetraceFromHighMinPercent { get; set; } = 0.15m;

    /// <summary>Too far from high = late chase, skip.</summary>
    public decimal RetraceFromHighMaxPercent { get; set; } = 1.40m;

    public bool RequireStructureBreak { get; set; } = true;
    public decimal BtcSpike1mPercent { get; set; } = 0.60m;

    /// <summary>Soft crowded-long filter via funding (0 = ignore).</summary>
    public decimal MinFundingRate { get; set; } = 0m;

    public decimal MaxSpreadPercent { get; set; } = 0.10m;
    public decimal MinQuoteVolume24h { get; set; } = 8_000_000m;

    public int TimeStopMinutes { get; set; } = 10;
    public decimal StopPercent { get; set; } = 0.55m;
    public decimal AtrStopMultiplier { get; set; } = 0.65m;
    public decimal Tp1RMultiple { get; set; } = 0.85m;
    public decimal Tp2RMultiple { get; set; } = 1.40m;
    public decimal Tp3RMultiple { get; set; } = 2.00m;

    public int MinScore { get; set; } = 72;
    public int CooldownMinutes { get; set; } = 30;
}

/// <summary>Short into a long-liquidation cascade (price↓ + OI↓ + sell aggression).</summary>
public sealed class CascadeFlushShortOptions
{
    public bool Enabled { get; set; } = true;

    public decimal PriceChange1mMax { get; set; } = -0.35m;
    public decimal PriceChange5mMax { get; set; } = -0.55m;
    /// <summary>Skip if already crashed too far on 1m (late chase).</summary>
    public decimal PriceChange1mFloor { get; set; } = -2.20m;

    public decimal VolumeRatio1mMin { get; set; } = 3.0m;
    public decimal VolumeRatio5mMin { get; set; } = 2.0m;
    public decimal TradeCountRatioMin { get; set; } = 2.2m;
    public decimal TakerBuyRatioMax { get; set; } = 38m;
    public decimal OiDrop5mMin { get; set; } = 1.00m;
    public bool RequireSupportBreak { get; set; } = true;
    public decimal BtcSpike1mPercent { get; set; } = 0.45m;

    public decimal MaxSpreadPercent { get; set; } = 0.10m;
    public decimal MinQuoteVolume24h { get; set; } = 8_000_000m;

    public int TimeStopMinutes { get; set; } = 7;
    public decimal StopPercent { get; set; } = 0.48m;
    public decimal AtrStopMultiplier { get; set; } = 0.55m;
    public decimal Tp1RMultiple { get; set; } = 0.80m;
    public decimal Tp2RMultiple { get; set; } = 1.30m;
    public decimal Tp3RMultiple { get; set; } = 1.90m;

    public int MinScore { get; set; } = 73;
    public int CooldownMinutes { get; set; } = 28;
}

/// <summary>Fade elevated funding only after OI unwind + sell control confirms (not funding-alone).</summary>
public sealed class CrowdedFadeShortOptions
{
    public bool Enabled { get; set; } = true;

    public decimal MinFundingRate { get; set; } = 0.00025m;
    public decimal OiDrop5mMin { get; set; } = 0.60m;
    public decimal TakerBuyRatioMax { get; set; } = 44m;
    public decimal VolumeRatio5mMin { get; set; } = 1.7m;
    public decimal TradeCountRatioMin { get; set; } = 1.6m;

    public decimal FadeMove1mMax { get; set; } = 0.00m;
    public decimal RallyMove5mMax { get; set; } = 0.90m;
    public decimal DumpMove5mFloor { get; set; } = -0.85m;

    public decimal RetraceFromHighMinPercent { get; set; } = 0.12m;
    public decimal RetraceFromHighMaxPercent { get; set; } = 1.25m;

    public bool PreferCrowdedRetail { get; set; } = true;
    public decimal MinGlobalLongAccount { get; set; } = 0.55m;
    public decimal BtcSpike1mPercent { get; set; } = 0.55m;

    public decimal MaxSpreadPercent { get; set; } = 0.10m;
    public decimal MinQuoteVolume24h { get; set; } = 8_000_000m;

    public int TimeStopMinutes { get; set; } = 12;
    public decimal StopPercent { get; set; } = 0.58m;
    public decimal AtrStopMultiplier { get; set; } = 0.70m;
    public decimal Tp1RMultiple { get; set; } = 0.90m;
    public decimal Tp2RMultiple { get; set; } = 1.45m;
    public decimal Tp3RMultiple { get; set; } = 2.10m;

    public int MinScore { get; set; } = 71;
    public int CooldownMinutes { get; set; } = 30;
}

/// <summary>
/// Medium-horizon Donchian breakout on 15m bars, filtered by 15m/1h SMA trend.
/// Wider stops and multi-hour time stop vs scalp strategies.
/// </summary>
public sealed class TrendBreakoutOptions
{
    public bool Enabled { get; set; } = true;
    public bool EnableLong { get; set; } = true;
    public bool EnableShort { get; set; } = true;

    /// <summary>Primary signal interval (Donchian + volume).</summary>
    public string SignalInterval { get; set; } = "15m";

    /// <summary>Donchian lookback bars on the signal interval (20×15m ≈ 5h).</summary>
    public int DonchianPeriod { get; set; } = 20;

    /// <summary>SMA period on signal interval for trend filter.</summary>
    public int TrendSmaPeriod { get; set; } = 50;

    /// <summary>Optional slower SMA on 1h (0 = disable 1h filter).</summary>
    public int TrendSma1hPeriod { get; set; } = 20;

    /// <summary>Require breakout bar 15m volume ≥ this × average.</summary>
    public decimal MinVolumeRatio15m { get; set; } = 1.25m;

    public decimal MaxSpreadPercent { get; set; } = 0.25m;
    public decimal MinQuoteVolume24h { get; set; } = 5_000_000m;

    /// <summary>Block longs when BTC 1m change is below this (crash filter).</summary>
    public decimal BtcCrash1mPercent { get; set; } = -1.2m;

    /// <summary>Block shorts when BTC 1m change is above this (spike filter).</summary>
    public decimal BtcSpike1mPercent { get; set; } = 1.2m;

    public bool RequireTrendFilter { get; set; } = true;

    /// <summary>How close live price must stay to the breakout close (percent).</summary>
    public decimal MaxExtensionFromBreakoutPercent { get; set; } = 1.2m;

    public int TimeStopMinutes { get; set; } = 240;
    public decimal StopPercent { get; set; } = 1.8m;
    public decimal AtrStopMultiplier { get; set; } = 1.6m;
    public decimal Tp1RMultiple { get; set; } = 1.0m;
    public decimal Tp2RMultiple { get; set; } = 2.0m;
    public decimal Tp3RMultiple { get; set; } = 3.0m;

    public int MinScore { get; set; } = 68;
    public int CooldownMinutes { get; set; } = 90;
}

public sealed class ScoringOptions
{
    public int VolumeAnomalyMax { get; set; } = 25;
    public int TakerPressureMax { get; set; } = 20;
    public int OpenInterestMax { get; set; } = 20;
    public int PriceStructureMax { get; set; } = 15;
    public int MarketConfirmationMax { get; set; } = 10;
    public int LiquidityMax { get; set; } = 10;
    public int WatchMin { get; set; } = 50;
    public int PotentialMin { get; set; } = 65;
    public int StrongMin { get; set; } = 75;
    public int ExceptionalMin { get; set; } = 85;
}

public sealed class RiskOptions
{
    public decimal DefaultAtrMultiplier { get; set; } = 1.2m;
    public int SwingLookbackBars { get; set; } = 10;
    public int TimeStopMinutes { get; set; } = 15;
    public decimal RiskPercentPerTrade { get; set; } = 0.5m;
    public decimal DefaultLeverage { get; set; } = 3m;
}

public sealed class AlertOptions
{
    public int MinScoreToAlert { get; set; } = 65;
    public int MinScoreToWatchlist { get; set; } = 50;
    public int CooldownMinutesPerSymbol { get; set; } = 15;
}

public sealed class BinanceOptions
{
    public const string SectionName = "Binance";

    public string RestBaseUrl { get; set; } = "https://fapi.binance.com";
    public string WsBaseUrl { get; set; } = "wss://fstream.binance.com";
    public string? ApiKey { get; set; }
    public string? ApiSecret { get; set; }
    public int KlineLimit { get; set; } = 120;
    public int DepthLimit { get; set; } = 5;
    public int UniverseRefreshMinutes { get; set; } = 5;
    public int CandlePollSeconds { get; set; } = 20;
    public int OpenInterestPollSeconds { get; set; } = 30;
    public int FundingPollMinutes { get; set; } = 5;
    public int PositioningPollSeconds { get; set; } = 90;
    public int PositioningTopSymbols { get; set; } = 120;
    public int SignalScanSeconds { get; set; } = 10;
    public int MaxConcurrentRest { get; set; } = 8;
}

public sealed class RedisOptions
{
    public const string SectionName = "Redis";

    public string ConnectionString { get; set; } = "localhost:6379";
}

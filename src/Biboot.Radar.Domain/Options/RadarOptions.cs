namespace Biboot.Radar.Domain.Options;

public sealed class RadarOptions
{
    public const string SectionName = "Radar";

    public UniverseFilterOptions Universe { get; set; } = new();
    public PumpDumpOptions Detection { get; set; } = new();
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
    public int SignalScanSeconds { get; set; } = 15;
    public int MaxConcurrentRest { get; set; } = 8;
}

public sealed class RedisOptions
{
    public const string SectionName = "Redis";

    public string ConnectionString { get; set; } = "localhost:6379";
}

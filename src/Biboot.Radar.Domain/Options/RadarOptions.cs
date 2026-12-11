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
    public RangeMeanReversionOptions RangeMeanReversion { get; set; } = new();
    public TrendPullbackOptions TrendPullback { get; set; } = new();
    public FlowPressureOptions FlowPressure { get; set; } = new();
    public PumpFadeShortOptions PumpFadeShort { get; set; } = new();
    public PumpChaseLongOptions PumpChaseLong { get; set; } = new();
    public Ma7BounceLongOptions Ma7BounceLong { get; set; } = new();
    public FibBounceShortOptions FibBounceShort { get; set; } = new();
    public FibDumpLongOptions FibDumpLong { get; set; } = new();
    public VolumeProfileFadeOptions VolumeProfileFade { get; set; } = new();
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
    public bool Enabled { get; set; } = false;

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
    public bool Enabled { get; set; } = false;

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
    public bool Enabled { get; set; } = false;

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
    public bool Enabled { get; set; } = false;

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
    public bool Enabled { get; set; } = false;
    public bool EnableLong { get; set; } = true;
    public bool EnableShort { get; set; } = true;

    /// <summary>Primary signal interval (Donchian + volume).</summary>
    public string SignalInterval { get; set; } = "15m";

    /// <summary>
    /// Bar size in minutes for Donchian/SMA aggregation from a finer cache (e.g. 15 or 240 for 4h swing).
    /// </summary>
    public int SignalBarMinutes { get; set; } = 15;

    /// <summary>Donchian lookback bars on the signal interval (20×15m ≈ 5h; 20×4h ≈ 3.3d).</summary>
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

/// <summary>
/// Quiet-market mean reversion on 5m: buy lower Bollinger / sell upper when ADX and VR5 show no trend.
/// </summary>
public sealed class RangeMeanReversionOptions
{
    public bool Enabled { get; set; } = false;
    public bool EnableLong { get; set; } = true;
    public bool EnableShort { get; set; } = true;

    public int BbPeriod { get; set; } = 20;
    public decimal BbStdDev { get; set; } = 2m;
    public int RsiPeriod { get; set; } = 14;
    public int AdxPeriod { get; set; } = 14;

    /// <summary>Regime: only trade when ADX is at or below this (range, not trend).</summary>
    public decimal MaxAdx5m { get; set; } = 22m;

    /// <summary>Regime: only trade when 5m volume ratio is quiet (below this).</summary>
    public decimal MaxVolumeRatio5m { get; set; } = 1.2m;

    public decimal RsiLongMax { get; set; } = 30m;
    public decimal RsiShortMin { get; set; } = 70m;

    /// <summary>Price may sit this far inside the band and still count as a touch (percent of mid).</summary>
    public decimal BandTouchTolerancePercent { get; set; } = 0.15m;

    public decimal MaxSpreadPercent { get; set; } = 0.20m;
    public decimal MinQuoteVolume24h { get; set; } = 5_000_000m;

    public decimal BtcCrash1mPercent { get; set; } = -1.0m;
    public decimal BtcSpike1mPercent { get; set; } = 1.0m;

    public int TimeStopMinutes { get; set; } = 60;
    public decimal StopPercent { get; set; } = 1.2m;
    public decimal AtrStopMultiplier { get; set; } = 1.4m;
    /// <summary>Cap stop distance as percent of entry so a wide band does not blow risk.</summary>
    public decimal MaxStopPercent { get; set; } = 2.0m;
    public decimal Tp1RMultiple { get; set; } = 1.0m;
    public decimal Tp2RMultiple { get; set; } = 1.5m;
    public decimal Tp3RMultiple { get; set; } = 2.0m;

    public int MinScore { get; set; } = 66;
    public int CooldownMinutes { get; set; } = 45;
}

/// <summary>
/// Trend pullback: 1h SMA defines bias; enter on 15m EMA20 retrace with RSI recovery (not a fresh Donchian break).
/// </summary>
public sealed class TrendPullbackOptions
{
    public bool Enabled { get; set; } = false;
    public bool EnableLong { get; set; } = true;
    public bool EnableShort { get; set; } = true;

    public int Ema15mPeriod { get; set; } = 20;
    public int RsiPeriod { get; set; } = 14;

    /// <summary>Expected 1h SMA period (reuses snapshot TrendUp1h/TrendDown1h from TrendBreakout collect).</summary>
    public int TrendSma1hPeriod { get; set; } = 20;

    public bool Require1hTrend { get; set; } = true;

    /// <summary>Max |price-EMA|/EMA % to treat as a pullback touch.</summary>
    public decimal MaxDistanceToEmaPercent { get; set; } = 0.55m;

    /// <summary>Long: RSI must be at or above this after pullback (leaving oversold).</summary>
    public decimal RsiLongMin { get; set; } = 40m;

    /// <summary>Long: RSI should not already be euphoric.</summary>
    public decimal RsiLongMax { get; set; } = 62m;

    /// <summary>Short: RSI at or below this after bounce (leaving overbought).</summary>
    public decimal RsiShortMax { get; set; } = 60m;

    /// <summary>Short: RSI should not already be crushed.</summary>
    public decimal RsiShortMin { get; set; } = 38m;

    public decimal TakerBuyRatioLongMin { get; set; } = 48m;
    public decimal TakerBuyRatioShortMax { get; set; } = 52m;

    /// <summary>Reject if a fresh Donchian breakout is firing (leave that to TrendBreakout).</summary>
    public bool RejectDonchianBreakout { get; set; } = true;

    public decimal MaxSpreadPercent { get; set; } = 0.25m;
    public decimal MinQuoteVolume24h { get; set; } = 5_000_000m;

    public decimal BtcCrash1mPercent { get; set; } = -1.2m;
    public decimal BtcSpike1mPercent { get; set; } = 1.2m;

    public int TimeStopMinutes { get; set; } = 240;
    public decimal StopPercent { get; set; } = 1.5m;
    public decimal AtrStopMultiplier { get; set; } = 1.5m;
    public decimal Tp1RMultiple { get; set; } = 1.5m;
    public decimal Tp2RMultiple { get; set; } = 2.5m;
    public decimal Tp3RMultiple { get; set; } = 3.0m;

    public int MinScore { get; set; } = 67;
    public int CooldownMinutes { get; set; } = 75;
}

/// <summary>
/// Strong buy/sell flow: extreme taker aggression + expanding volume + aligned 1m/5m price.
/// Short-term impulse short (attempt 5). Closed bars only; score/OI are not gates.
/// </summary>
public sealed class FlowPressureOptions
{
    public bool Enabled { get; set; } = true;
    public bool EnableLong { get; set; } = false;
    public bool EnableShort { get; set; } = true;

    /// <summary>Unused while EnableLong is false — kept for symmetry.</summary>
    public decimal TakerBuyRatioLongMin { get; set; } = 73m;

    /// <summary>Maximum taker-buy % for strong sell flow.</summary>
    public decimal TakerBuyRatioShortMax { get; set; } = 26m;

    public decimal VolumeRatio1mMin { get; set; } = 4.2m;
    public decimal VolumeRatio5mMin { get; set; } = 2.6m;
    public decimal TradeCountRatioMin { get; set; } = 2.9m;

    /// <summary>VR1m / VR5m — impulse still expanding into the latest closed bar.</summary>
    public decimal VolumeAccelerationMin { get; set; } = 1.40m;

    public decimal PriceChange1mMinAbs { get; set; } = 0.42m;
    public decimal PriceChange1mMaxAbs { get; set; } = 1.70m;
    public decimal PriceChange5mMinAbs { get; set; } = 0.65m;

    /// <summary>Require 1m and 5m closed changes to share the same sign.</summary>
    public bool RequireAlignedWindows { get; set; } = true;

    /// <summary>Require closed 15m change same sign (reject if 15m closed context missing).</summary>
    public bool Require15mAlign { get; set; } = true;

    /// <summary>Always require local structure break (no optional toggle).</summary>
    public bool RequireStructureBreak { get; set; } = true;

    /// <summary>OI is logged only — never an entry gate (BT has no OI).</summary>
    public bool LogOiOnly { get; set; } = true;

    public decimal BtcSpike1mPercent { get; set; } = 0.55m;
    /// <summary>BTC +X% on closed 5m → kill switch for short-biased books.</summary>
    public decimal BtcKill5mPercent { get; set; } = 1.0m;
    /// <summary>BTC ≤ −X% on closed 5m → block new longs / flatten long book.</summary>
    public decimal BtcCrash5mPercent { get; set; } = 1.0m;

    /// <summary>When true, use wider swing stop band instead of scalp 1.1–1.7% clamp.</summary>
    public bool UseSwingStopBand { get; set; } = false;
    /// <summary>Swing stop floor as fraction of entry (e.g. 0.02 = 2%).</summary>
    public decimal SwingStopMinPct { get; set; } = 0.020m;
    /// <summary>Swing stop cap as fraction of entry (e.g. 0.035 = 3.5%).</summary>
    public decimal SwingStopMaxPct { get; set; } = 0.035m;

    public decimal MaxSpreadPercent { get; set; } = 0.14m;
    public decimal MinQuoteVolume24h { get; set; } = 9_000_000m;
    /// <summary>High-liquidity threshold for 10 bps slip vs 20 bps.</summary>
    public decimal HighLiquidityQuoteVolume24h { get; set; } = 50_000_000m;

    /// <summary>Avoid shorting squeezes: 24h rally above this %.</summary>
    public decimal MaxPriceChange24hPercentForShort { get; set; } = 40m;
    /// <summary>Avoid short when funding ≤ this (you pay to short).</summary>
    public decimal MinFundingRateForShort { get; set; } = -0.0005m;

    public int TimeStopMinutes { get; set; } = 60;
    /// <summary>ATR(5m closed) stop multiplier.</summary>
    public decimal AtrStopMultiplier { get; set; } = 1.5m;
    /// <summary>Round-trip fees in bps (e.g. 8 = 4+4).</summary>
    public decimal FeeBpsRoundTrip { get; set; } = 8m;
    public decimal SlippageBpsHighLiquidity { get; set; } = 10m;
    public decimal SlippageBpsLowLiquidity { get; set; } = 20m;
    /// <summary>Stop floor = CostMultiple × C so fees+slip ≤ ~1/CostMultiple R.</summary>
    public decimal StopCostMultiple { get; set; } = 6m;
    /// <summary>Primary target in R (no BE move).</summary>
    public decimal Tp1RMultiple { get; set; } = 1.5m;
    public decimal Tp2RMultiple { get; set; } = 1.5m;
    public decimal Tp3RMultiple { get; set; } = 1.5m;

    /// <summary>Skip fill if price moved more than this fraction of R from signal.</summary>
    public decimal MaxChaseR { get; set; } = 0.3m;

    public int MaxOpenPositions { get; set; } = 2;
    public decimal DailyLossLimitPct { get; set; } = 1.0m;

    /// <summary>Score is report-only — not an entry gate.</summary>
    public int MinScore { get; set; } = 0;
    public int CooldownMinutes { get; set; } = 70;
}

/// <summary>
/// Fade parabolic pumps: arm after Δ24h ≥ threshold, enter short only when buy pressure cools
/// (no new high + pullback / weak taker buy). Prefer no hard SL and no pyramid adds.
/// Live off until PASS.
/// </summary>
public sealed class PumpFadeShortOptions
{
    public bool Enabled { get; set; } = false;

    /// <summary>Arm radar when closed 24h % gain reaches this (100 = +100%).</summary>
    public decimal MinPump24hPercent { get; set; } = 100m;

    /// <summary>Enter only after pump exhaustion (no new highs + pullback), not during the spike.</summary>
    public bool RequirePumpExhaustion { get; set; } = true;

    /// <summary>How many consecutive 15m bars without a new high to call the pump stopped.</summary>
    public int ExhaustionBars15m { get; set; } = 4;

    /// <summary>Minimum pullback from the post-arm peak before entry (5 = −5% off peak).</summary>
    public decimal MinPullbackFromPeakPercent { get; set; } = 5m;

    /// <summary>Max 15m % change at entry (0 = flat/red). Confirms flow has stalled.</summary>
    public decimal MaxPullback15mPercent { get; set; } = 0m;

    /// <summary>Require this many consecutive bearish 15m closes (close &lt; open) before entry.</summary>
    public int MinConsecutiveBearish15m { get; set; } = 2;

    /// <summary>Also require 1h closed change ≤ this % (e.g. 0 = not still pumping on 1h).</summary>
    public decimal MaxChange1hPercent { get; set; } = 0m;

    /// <summary>
    /// Max taker-buy share of quote volume over the last ~1h at entry (48 = ≤48%). 0 = disable.
    /// Confirms long/buy aggression has cooled.
    /// </summary>
    public decimal MaxTakerBuyRatioPercent { get; set; } = 48m;

    /// <summary>
    /// Require recent ~45m quote volume ≤ this fraction of the prior ~45m (0.85 = −15% vol cool-off).
    /// 0 = disable.
    /// </summary>
    public decimal MaxRecentVolumeVsPrior { get; set; } = 0.85m;

    /// <summary>Disarm if still waiting this many 15m bars after arm without an entry.</summary>
    public int MaxArmedBars15m { get; set; } = 48;

    /// <summary>Require a bearish break of this MA on 15m (0 = disable MA gate).</summary>
    public int EntryMaPeriod15m { get; set; } = 0;

    /// <summary>When true, require a cross under MA (prev ≥ MA, close &lt; MA); else close &lt; MA is enough.</summary>
    public bool RequireMaCrossUnder { get; set; } = true;

    /// <summary>
    /// Risk unit as fraction of entry for sizing / R (0.20 = 20%). Not used as a live stop when
    /// <see cref="NoHardStop"/> is true.
    /// </summary>
    public decimal StopPctOfPrice { get; set; } = 0.20m;

    /// <summary>Take-profit distance as fraction of stall/entry price (0.70 = −70%).</summary>
    public decimal TakeProfitPctOfPrice { get; set; } = 0.70m;

    /// <summary>Never exit on stop — only TP / time / EOD. Preferred for this fade profile.</summary>
    public bool NoHardStop { get; set; } = true;

    /// <summary>
    /// When true (and <see cref="NoHardStop"/>), adverse +<see cref="StopPctOfPrice"/> opens a 2nd short.
    /// Keep false — no pyramid.
    /// </summary>
    public bool PyramidInsteadOfStop { get; set; } = false;

    /// <summary>Max extra shorts on adverse move (0 = no adds).</summary>
    public int MaxPyramidAdds { get; set; } = 0;

    /// <summary>
    /// After an SL exit (only when a hard stop is used), block re-entry until price rises this % above exit.
    /// </summary>
    public decimal ReentryMinRiseAfterStopPct { get; set; } = 0m;

    /// <summary>0 = no TIME exit (hold until TP / hard SL / EOD).</summary>
    public int TimeStopMinutes { get; set; } = 0;

    /// <summary>
    /// After this many minutes, close on any unrealized profit (even tiny). 0 = disable.
    /// Losing trades keep holding toward full TP.
    /// </summary>
    public int TakeAnyProfitAfterMinutes { get; set; } = 0;

    public int CooldownMinutes { get; set; } = 24 * 60;
    public int MinScore { get; set; } = 0;
    public decimal MaxSpreadPercent { get; set; } = 0.5m;
    public decimal MinQuoteVolume24h { get; set; } = 0m;
}

/// <summary>
/// Chase a +N% (24h) pump with a market long: hard SL + dual TP.
/// Default locked JC: +30–70% · liq≥$20M · cont(from SL/TP)+peak≤12% · SL −30% · TP1 +20%½ · TP2 +50%.
/// No TIME exit. Live off until PASS.
/// </summary>
public sealed class PumpChaseLongOptions
{
    public bool Enabled { get; set; } = false;

    /// <summary>Enter when closed 24h % gain reaches this (30 = +30%).</summary>
    public decimal MinPump24hPercent { get; set; } = 30m;

    /// <summary>Hard stop distance / risk unit for sizing (0.30 = −30% from entry).</summary>
    public decimal StopPctOfPrice { get; set; } = 0.30m;

    /// <summary>0 = hard SL. &gt;0 = adverse step size for scale-out (0.10 = every −10%).</summary>
    public decimal StopStepPercent { get; set; } = 0m;

    /// <summary>0 = hard SL. &gt;0 = fraction of initial size closed at each step.</summary>
    public decimal StopScaleOutFraction { get; set; } = 0m;

    /// <summary>First take-profit as fraction of entry (0.20 = +20%). Scale out here.</summary>
    public decimal TakeProfit1PctOfPrice { get; set; } = 0.20m;

    /// <summary>Second take-profit as fraction of entry (0.50 = +50%). Close remainder.</summary>
    public decimal TakeProfit2PctOfPrice { get; set; } = 0.50m;

    /// <summary>Fraction of size closed at TP1 (0.5 = half). Remainder runs to TP2/SL.</summary>
    public decimal Tp1ScaleOutFraction { get; set; } = 0.5m;

    /// <summary>0 = no TIME exit (hold until TP / SL / EOD).</summary>
    public int TimeStopMinutes { get; set; } = 0;

    public int CooldownMinutes { get; set; } = 24 * 60;
    public int MinScore { get; set; } = 0;
    public decimal MaxSpreadPercent { get; set; } = 0.5m;

    /// <summary>0 = off. Require sum of quote volume over last 24h ≥ this (USD). JC = 20M.</summary>
    public decimal MinQuoteVolume24h { get; set; } = 20_000_000m;

    /// <summary>0 = off. Reject if Δ24h exceeds this. JC = 70.</summary>
    public decimal MaxPump24hPercent { get; set; } = 70m;

    /// <summary>0 = off. Reject if close is more than this % below the 24h high. JC = 12.</summary>
    public decimal MaxPullbackFromPeakPercent { get; set; } = 12m;

    /// <summary>Require close ≥ max high of the prior continuation lookback window. JC = true.</summary>
    public bool RequireContinuation { get; set; } = true;

    /// <summary>
    /// Fixed minute lookback for continuation. 0 = auto: walk back until window high−low
    /// covers min(StopPct, Tp1Pct) of price (risk-based, not wall-clock).
    /// </summary>
    public int ContinuationLookbackMinutes { get; set; } = 0;

    /// <summary>0 = off. Require at least this many days of candle history before entry.</summary>
    public int MinHistoryDays { get; set; } = 0;
}

/// <summary>
/// 1h MA7 bounce on a daily pump: red 1h that touches MA7 but closes above it →
/// long next 1h open; TP = signal candle high; SL when a 15m candle closes below MA7(15m).
/// Live off until PASS.
/// </summary>
public sealed class Ma7BounceLongOptions
{
    public bool Enabled { get; set; } = false;

    /// <summary>Require Δ24h ≥ this (20 = +20%).</summary>
    public decimal MinPump24hPercent { get; set; } = 20m;

    /// <summary>Fast MA period on 1h (Binance yellow default) — entry touch.</summary>
    public int MaFastPeriod { get; set; } = 7;

    /// <summary>Slow MA on 1h — ongoing-pump filter (price above MA25).</summary>
    public int MaSlowPeriod { get; set; } = 25;

    /// <summary>Stop TF minutes (legacy MA-close stop; unused when using signal-low SL).</summary>
    public int StopCloseMinutes { get; set; } = 60;

    /// <summary>MA period for the stop-close rule (default MA7).</summary>
    public int StopMaPeriod { get; set; } = 7;

    /// <summary>
    /// Place hard SL this % below signal candle low (1.5 = 1.5% buffer under the low).
    /// </summary>
    public decimal StopBufferPercent { get; set; } = 1.5m;

    /// <summary>Take profit as R-multiple of (entry − stop). 1.8 = best 30d bakeoff.</summary>
    public decimal TpRMultiple { get; set; } = 1.8m;

    /// <summary>
    /// When unrealized profit reaches this R, move hard SL to entry (0 = disabled).
    /// </summary>
    public decimal BreakevenAtR { get; set; } = 0m;

    /// <summary>Skip if (entry − stop) / entry &lt; this % (0.8 = noise-tight stop).</summary>
    public decimal MinStopDistancePercent { get; set; } = 0.8m;

    /// <summary>
    /// Max how far signal low may pierce below MA7. 0 or large = disabled (candle must not be fully below MA7).
    /// </summary>
    public decimal MaxMa7PiercePercent { get; set; } = 0m;

    /// <summary>Require a green 1h candle immediately before the red MA7 signal bar.</summary>
    public bool RequirePriorGreenHour { get; set; } = true;

    /// <summary>How many consecutive green 1h bars required before the red signal (3 = GGG→red).</summary>
    public int PriorGreenHours { get; set; } = 3;

    /// <summary>Require next-hour open still ≥ signal MA7.</summary>
    public bool RequireEntryAboveMa7 { get; set; } = true;

    /// <summary>0 = no TIME exit (hold until TP / SL / EOD).</summary>
    public int TimeStopMinutes { get; set; } = 0;

    public int CooldownMinutes { get; set; } = 6 * 60;
    public int MinScore { get; set; } = 0;
    public decimal MaxSpreadPercent { get; set; } = 0.5m;
    public decimal MinQuoteVolume24h { get; set; } = 0m;
}

/// <summary>
/// Short the Fibonacci bounce after an impulsive dump: enter golden pocket,
/// stop at/above swing high, target prior low (or mild extension). Live off until PASS.
/// </summary>
public sealed class FibBounceShortOptions
{
    public bool Enabled { get; set; } = false;

    /// <summary>Minimum dump size of the impulse (18 = −18% from swing high to swing low).</summary>
    public decimal MinImpulsePercent { get; set; } = 18m;

    /// <summary>How many 15m bars to search for the impulse swing.</summary>
    public int SwingLookback15m { get; set; } = 64;

    /// <summary>Lower Fib retracement bound for entry (0.55).</summary>
    public decimal EntryFibMin { get; set; } = 0.55m;

    /// <summary>Upper Fib retracement bound for entry (0.65 ≈ golden pocket).</summary>
    public decimal EntryFibMax { get; set; } = 0.65m;

    /// <summary>Stop Fib level (1.0 = swing high of the dump).</summary>
    public decimal StopFibLevel { get; set; } = 1.0m;

    /// <summary>Extra stop buffer above Fib stop as % of price (0.5 = +0.5%).</summary>
    public decimal StopBufferPercent { get; set; } = 0.5m;

    /// <summary>Take-profit extension (1.0 = prior swing low; 1.272 = mild extension).</summary>
    public decimal TakeProfitExtension { get; set; } = 1.0m;

    /// <summary>Require a bearish 15m close (close &lt; open) in the Fib zone.</summary>
    public bool RequireBearishReject { get; set; } = true;

    /// <summary>Require upper-wick rejection (high in zone, close in lower half of bar).</summary>
    public bool RequireWickReject { get; set; } = true;

    /// <summary>Min 15m bars after the impulse low before entry is allowed.</summary>
    public int MinBarsAfterLow15m { get; set; } = 3;

    /// <summary>Max 15m bars after the impulse low (stale bounce discarded).</summary>
    public int MaxBarsAfterLow15m { get; set; } = 16;

    /// <summary>Max taker-buy share on the bounce window (48 = ≤48%). 0 = disable.</summary>
    public decimal MaxTakerBuyRatioPercent { get; set; } = 48m;

    /// <summary>Bounce quote-vol vs dump quote-vol max ratio (0.85 = cooler bounce). 0 = disable.</summary>
    public decimal MaxBounceVolumeVsDump { get; set; } = 0.85m;

    /// <summary>Disarm if bounce exceeds this Fib without a short fill.</summary>
    public decimal MaxBounceFib { get; set; } = 1.0m;

    /// <summary>
    /// Require the impulse high to sit on a prior pump of at least this % from a lookback low
    /// (100 = only fade bounces after a +100% pump). 0 = disable.
    /// </summary>
    public decimal RequirePriorPumpPercent { get; set; } = 0m;

    /// <summary>
    /// Failed-bounce trigger: close must fall back under this Fib of the dump (0.382 classic).
    /// Higher = easier fail (more trades).
    /// </summary>
    public decimal FailFibLevel { get; set; } = 0.382m;

    /// <summary>Minimum reward/risk vs extension TP at entry. Lower = more fills.</summary>
    public decimal MinRewardRisk { get; set; } = 2.0m;

    /// <summary>
    /// Min share of dump bars that must be bearish closes (0.5 = majority). Lower = more fills.
    /// </summary>
    public decimal MinDumpBearishRatio { get; set; } = 0.5m;

    public int TimeStopMinutes { get; set; } = 2 * 24 * 60;
    public int CooldownMinutes { get; set; } = 24 * 60;
    public int MinScore { get; set; } = 0;
    public decimal MaxSpreadPercent { get; set; } = 0.5m;
    public decimal MinQuoteVolume24h { get; set; } = 0m;
}

/// <summary>
/// Mean-reversion long after an impulsive dump: buy near the lows (0–0.236),
/// stop under the swing low, take profit at the 0.618 dump retracement.
/// Live off until PASS.
/// </summary>
public sealed class FibDumpLongOptions
{
    public bool Enabled { get; set; } = false;

    /// <summary>Minimum dump size (15 = −15% high→low).</summary>
    public decimal MinImpulsePercent { get; set; } = 15m;

    public int SwingLookback15m { get; set; } = 64;

    /// <summary>Buy zone from the low as Fib of the dump (0 = low, 0.236 = shallow bounce).</summary>
    public decimal EntryFibMax { get; set; } = 0.236m;

    /// <summary>Take-profit Fib of the dump (0.618 = classic bounce target).</summary>
    public decimal TakeProfitFib { get; set; } = 0.618m;

    /// <summary>Stop buffer below swing low as % of price.</summary>
    public decimal StopBufferPercent { get; set; } = 0.4m;

    /// <summary>Require bullish 15m close in the entry zone.</summary>
    public bool RequireBullishReject { get; set; } = true;

    /// <summary>Min/max 15m bars after the impulse low.</summary>
    public int MinBarsAfterLow15m { get; set; } = 1;
    public int MaxBarsAfterLow15m { get; set; } = 12;

    /// <summary>Max taker-buy share in the dump leg (exhaustion). 0 = disable.</summary>
    public decimal MaxDumpTakerBuyPercent { get; set; } = 45m;

    public int TimeStopMinutes { get; set; } = 2 * 24 * 60;
    public int CooldownMinutes { get; set; } = 18 * 60;
    public int MinScore { get; set; } = 0;
    public decimal MaxSpreadPercent { get; set; } = 0.5m;
    public decimal MinQuoteVolume24h { get; set; } = 0m;
}

/// <summary>
/// Fade failed Value-Area breaks using rolling Volume Profile:
/// long on VAL reclaim, short on VAH reject, target POC. Live off until PASS.
/// </summary>
public sealed class VolumeProfileFadeOptions
{
    public bool Enabled { get; set; } = false;

    /// <summary>Rolling profile lookback in hours (24 = session-ish).</summary>
    public int ProfileHours { get; set; } = 24;

    public int ProfileBins { get; set; } = 40;

    /// <summary>Stop buffer beyond VAL/VAH as % of price.</summary>
    public decimal StopBufferPercent { get; set; } = 0.8m;

    /// <summary>Skip when Value Area is too tight (noise).</summary>
    public decimal MinVaWidthPercent { get; set; } = 1.2m;

    /// <summary>Skip when Value Area is extremely wide (choppy).</summary>
    public decimal MaxVaWidthPercent { get; set; } = 22m;

    /// <summary>Require reclaim/reject candle in trade direction.</summary>
    public bool RequireRejectCandle { get; set; } = true;

    /// <summary>Minimum |entry−POC| / |entry−stop| reward:risk.</summary>
    public decimal MinRewardRisk { get; set; } = 0.9m;

    /// <summary>Soft EMA/RSI/MACD/ADX/Vol confluence (≥2 of EMA/RSI/MACD/DI; ADX+Vol required).</summary>
    public bool RequireIndicatorConfluence { get; set; } = true;

    /// <summary>
    /// Ablation / live mode for indicator gates:
    /// None | Adx | Vol | Ema | Rsi | Macd | Di | Soft.
    /// </summary>
    public string IndicatorGate { get; set; } = "Soft";

    /// <summary>ADX(14) minimum for trend strength.</summary>
    public decimal MinAdx { get; set; } = 18m;

    /// <summary>Volume must be at least this × Vol SMA20.</summary>
    public decimal MinVolumeVsMa { get; set; } = 0.9m;

    public int TimeStopMinutes { get; set; } = 24 * 60;
    public int CooldownMinutes { get; set; } = 8 * 60;
    public int MinScore { get; set; } = 0;
    public decimal MaxSpreadPercent { get; set; } = 0.5m;
    public decimal MinQuoteVolume24h { get; set; } = 0m;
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
    public decimal DefaultAtrMultiplier { get; set; } = 1.5m;
    public int SwingLookbackBars { get; set; } = 14;
    public int TimeStopMinutes { get; set; } = 60;
    public decimal RiskPercentPerTrade { get; set; } = 2.5m;
    public decimal DefaultLeverage { get; set; } = 6m;
}

public sealed class AlertOptions
{
    /// <summary>FlowPressure ignores score gates; kept for other strategies / watchlist UI.</summary>
    public int MinScoreToAlert { get; set; } = 0;
    public int MinScoreToWatchlist { get; set; } = 0;
    public int CooldownMinutesPerSymbol { get; set; } = 70;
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

using Biboot.Radar.Domain.Entities;
using Biboot.Radar.Domain.Enums;
using Biboot.Radar.Domain.Indicators;
using Biboot.Radar.Domain.Options;
using Biboot.Radar.Domain.Scoring;
using Biboot.Radar.Domain.Services;
using Biboot.Radar.Infrastructure.Binance;
using Biboot.Radar.Infrastructure.Persistence;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;

namespace Biboot.Radar.Infrastructure.Services;

public sealed class SymbolAnalysisResult
{
    public string Symbol { get; init; } = string.Empty;
    public string Recommendation { get; init; } = "WAIT";
    public string Regime { get; init; } = "NEUTRAL";
    public string Confidence { get; init; } = "Low";
    public string Summary { get; init; } = string.Empty;
    public int LongScore { get; init; }
    public int ShortScore { get; init; }
    public string? ActiveSide { get; init; }
    public string? ActiveKind { get; init; }
    public int? ActiveScore { get; init; }
    public string? ActiveTier { get; init; }
    public decimal? Entry { get; init; }
    public decimal? StopLoss { get; init; }
    public decimal? TakeProfit1 { get; init; }
    public decimal? TakeProfit2 { get; init; }
    public decimal? TakeProfit3 { get; init; }
    public MarketSnapshot? Snapshot { get; init; }
    public IReadOnlyList<object> RecentSignals { get; init; } = [];
    public string? DataWarning { get; init; }
}

public interface ISymbolAnalysisService
{
    Task<SymbolAnalysisResult?> AnalyzeAsync(string symbol, CancellationToken ct = default);
}

public sealed class SymbolAnalysisService : ISymbolAnalysisService
{
    private readonly IServiceScopeFactory _scopeFactory;
    private readonly IBinanceAggTradeHub _aggTrades;
    private readonly IExternalSignalIntelService _externalIntel;
    private readonly RadarOptions _radar;
    private readonly SignalDetectionService _detection = new();
    private readonly ScoringEngine _scoring = new();

    public SymbolAnalysisService(
        IServiceScopeFactory scopeFactory,
        IBinanceAggTradeHub aggTrades,
        IExternalSignalIntelService externalIntel,
        IOptions<RadarOptions> radar)
    {
        _scopeFactory = scopeFactory;
        _aggTrades = aggTrades;
        _externalIntel = externalIntel;
        _radar = radar.Value;
    }

    public async Task<SymbolAnalysisResult?> AnalyzeAsync(string symbol, CancellationToken ct = default)
    {
        symbol = symbol.Trim().ToUpperInvariant();
        using var scope = _scopeFactory.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<RadarDbContext>();

        var btcChange = await GetBtcChange1mAsync(db, ct);
        var snapshot = await BuildSnapshotAsync(db, symbol, btcChange, _radar.Detection.IndicatorSmaPeriod, ct);
        if (snapshot is null)
        {
            return new SymbolAnalysisResult
            {
                Symbol = symbol,
                Recommendation = "WAIT",
                Regime = "INSUFFICIENT_DATA",
                Confidence = "Low",
                Summary = "Not enough candle/OI history yet for this symbol.",
                DataWarning = "Collecting market data…"
            };
        }

        // Scalp-only analysis: ignore classic pump/dump/squeeze entirely.
        var hardSignals = _detection.Evaluate(snapshot, _radar)
            .Where(s => LiveStrategyKinds.IsActive(s.Kind))
            .ToList();
        var longScore = _scoring.ScoreLong(snapshot, _radar).Total;
        var shortScore = _scoring.ScoreShort(snapshot, _radar).Total;
        var soft = SoftBias(snapshot, longScore, shortScore);

        string recommendation;
        string regime;
        string confidence;
        string summary;
        EvaluatedSignal? active = hardSignals.FirstOrDefault();

        if (active is not null)
        {
            recommendation = active.Side == SignalSide.Short ? "SELL" :
                active.Side == SignalSide.Long ? "BUY" : "WATCH";
            regime = active.Kind switch
            {
                SignalKind.MomentumScalpLong => "MOMENTUM_SCALP_LONG",
                SignalKind.MomentumScalpShort => "MOMENTUM_SCALP_SHORT",
                SignalKind.FailedRallyShort => "FAILED_RALLY_SHORT",
                SignalKind.CascadeFlushShort => "CASCADE_FLUSH_SHORT",
                SignalKind.CrowdedFadeShort => "CROWDED_FADE_SHORT",
                SignalKind.TrendBreakoutLong => "TREND_BREAKOUT_LONG",
                SignalKind.TrendBreakoutShort => "TREND_BREAKOUT_SHORT",
                SignalKind.RangeMeanReversionLong => "RANGE_MEAN_REVERSION_LONG",
                SignalKind.RangeMeanReversionShort => "RANGE_MEAN_REVERSION_SHORT",
                SignalKind.TrendPullbackLong => "TREND_PULLBACK_LONG",
                SignalKind.TrendPullbackShort => "TREND_PULLBACK_SHORT",
                SignalKind.FlowPressureLong => "FLOW_PRESSURE_BUY",
                SignalKind.FlowPressureShort => "FLOW_PRESSURE_SELL",
                _ => soft.Regime
            };
            confidence = active.Tier.ToString();
            summary = active.Reason;
        }
        else
        {
            recommendation = soft.Recommendation;
            regime = soft.Regime;
            confidence = soft.Confidence;
            summary = soft.Summary;
        }

        var recent = await db.Signals
            .AsNoTracking()
            .Where(s => s.Symbol == symbol &&
                        (s.Kind == SignalKind.MomentumScalpLong ||
                         s.Kind == SignalKind.MomentumScalpShort ||
                         s.Kind == SignalKind.FailedRallyShort ||
                         s.Kind == SignalKind.CascadeFlushShort ||
                         s.Kind == SignalKind.CrowdedFadeShort ||
                         s.Kind == SignalKind.TrendBreakoutLong ||
                         s.Kind == SignalKind.TrendBreakoutShort ||
                         s.Kind == SignalKind.RangeMeanReversionLong ||
                         s.Kind == SignalKind.RangeMeanReversionShort ||
                         s.Kind == SignalKind.TrendPullbackLong ||
                         s.Kind == SignalKind.TrendPullbackShort ||
                         s.Kind == SignalKind.FlowPressureLong ||
                         s.Kind == SignalKind.FlowPressureShort))
            .OrderByDescending(s => s.CreatedAt)
            .Take(8)
            .Select(s => new
            {
                side = s.Side.ToString().ToUpperInvariant(),
                kind = s.Kind.ToString(),
                tier = s.Tier.ToString(),
                s.Score,
                createdAt = s.CreatedAt,
                entry = s.Entry,
                stopLoss = s.StopLoss
            })
            .ToListAsync(ct);

        if (recent.Count > 0)
        {
            var latest = recent[0];
            summary = $"{summary} | History: last {latest.kind} {latest.createdAt:HH:mm} UTC score {latest.Score}";
        }

        return new SymbolAnalysisResult
        {
            Symbol = symbol,
            Recommendation = recommendation,
            Regime = regime,
            Confidence = confidence,
            Summary = summary,
            LongScore = longScore,
            ShortScore = shortScore,
            ActiveSide = active?.Side.ToString().ToUpperInvariant(),
            ActiveKind = active?.Kind.ToString(),
            ActiveScore = active?.Score.Total,
            ActiveTier = active?.Tier.ToString(),
            Entry = active?.Entry,
            StopLoss = active?.StopLoss,
            TakeProfit1 = active?.TakeProfit1,
            TakeProfit2 = active?.TakeProfit2,
            TakeProfit3 = active?.TakeProfit3,
            Snapshot = snapshot,
            RecentSignals = recent
        };
    }

    private static (string Recommendation, string Regime, string Confidence, string Summary) SoftBias(
        MarketSnapshot s,
        int longScore,
        int shortScore)
    {
        var buyPressure = s.TakerBuyRatio >= 58m && s.PriceChange1mPercent > 0 && s.VolumeRatio1m >= 1.6m;
        var sellPressure = s.TakerBuyRatio <= 42m && s.PriceChange1mPercent < 0 && s.VolumeRatio1m >= 1.6m;

        if (buyPressure && longScore >= shortScore)
        {
            var conf = longScore >= 65 ? "Strong" : longScore >= 50 ? "Medium" : "Low";
            return ("BUY", "MOMENTUM_LONG_BIAS", conf,
                $"Buy bias: taker buy {s.TakerBuyRatio:0.0}%, vol {s.VolumeRatio1m:0.0}×, Δ1m {s.PriceChange1mPercent:0.00}%.");
        }

        if (sellPressure && shortScore >= longScore)
        {
            var conf = shortScore >= 65 ? "Strong" : shortScore >= 50 ? "Medium" : "Low";
            return ("SELL", "MOMENTUM_SHORT_BIAS", conf,
                $"Sell bias: taker buy {s.TakerBuyRatio:0.0}%, vol {s.VolumeRatio1m:0.0}×, Δ1m {s.PriceChange1mPercent:0.00}%.");
        }

        if (longScore >= shortScore + 10 && longScore >= 48)
        {
            return ("WATCH", "LONG_WATCH", "Low",
                $"Lean long (score {longScore} vs {shortScore}) but scalp filters not fully confirmed.");
        }

        if (shortScore >= longScore + 10 && shortScore >= 48)
        {
            return ("WATCH", "SHORT_WATCH", "Low",
                $"Lean short (score {shortScore} vs {longScore}) but scalp filters not fully confirmed.");
        }

        return ("WAIT", "NEUTRAL", "Low",
            $"No clear momentum-scalp edge right now (long {longScore} / short {shortScore}).");
    }

    private async Task<MarketSnapshot?> BuildSnapshotAsync(
        RadarDbContext db,
        string symbol,
        decimal btcChange1m,
        int period,
        CancellationToken ct)
    {
        var candles1m = await db.Candles
            .Where(c => c.Symbol == symbol && c.Interval == "1m")
            .OrderByDescending(c => c.OpenTime)
            .Take(Math.Max(60, period + 10))
            .AsNoTracking()
            .ToListAsync(ct);

        if (candles1m.Count < period + 5)
        {
            return null;
        }

        candles1m.Reverse();
        var closedOrLatest = candles1m.Where(c => c.IsClosed).ToList();
        if (closedOrLatest.Count < period)
        {
            closedOrLatest = candles1m;
        }

        var latest = closedOrLatest[^1];
        var oi = await db.OpenInterestSnapshots
            .Where(x => x.Symbol == symbol)
            .OrderByDescending(x => x.CapturedAt)
            .Take(40)
            .AsNoTracking()
            .ToListAsync(ct);
        oi.Reverse();

        var funding = await db.FundingRates
            .Where(x => x.Symbol == symbol)
            .OrderByDescending(x => x.FundingTime)
            .Select(x => x.FundingRate)
            .FirstOrDefaultAsync(ct);

        var positioning = await db.PositioningSnapshots
            .Where(x => x.Symbol == symbol)
            .OrderByDescending(x => x.CapturedAt)
            .AsNoTracking()
            .FirstOrDefaultAsync(ct);

        var universe = await db.SymbolUniverse.AsNoTracking().FirstOrDefaultAsync(x => x.Symbol == symbol, ct);
        var (swingHigh, swingLow) = IndicatorCalculator.RecentSwing(closedOrLatest, _radar.Risk.SwingLookbackBars);
        var atr = IndicatorCalculator.Atr(closedOrLatest, 14);

        var lastPrice = _aggTrades.TryGetLastPrice(symbol, out var livePrice) ? livePrice : latest.Close;
        var priorHigh = closedOrLatest.Count > 2
            ? closedOrLatest.Take(closedOrLatest.Count - 1).TakeLast(5).Max(c => c.High)
            : latest.High;
        var priorLow = closedOrLatest.Count > 2
            ? closedOrLatest.Take(closedOrLatest.Count - 1).TakeLast(5).Min(c => c.Low)
            : latest.Low;

        var (longConv, longNote) = _externalIntel.GetConviction(symbol, SignalSide.Long);
        var (shortConv, shortNote) = _externalIntel.GetConviction(symbol, SignalSide.Short);

        var trendCfg = _radar.TrendBreakout;
        var rangeCfg = _radar.RangeMeanReversion;
        var pullbackCfg = _radar.TrendPullback;
        var donchianPeriod = Math.Max(5, trendCfg.DonchianPeriod);
        var sma15Period = Math.Max(5, trendCfg.TrendSmaPeriod);
        var ema15Period = Math.Max(5, pullbackCfg.Ema15mPeriod);
        var sma1hPeriod = Math.Max(
            Math.Max(0, trendCfg.TrendSma1hPeriod),
            Math.Max(0, pullbackCfg.TrendSma1hPeriod));
        var need15m = Math.Max(Math.Max(donchianPeriod + 2, sma15Period + 2), ema15Period + 2);
        var candles15m = await db.Candles
            .Where(c => c.Symbol == symbol && c.Interval == "15m" && c.IsClosed)
            .OrderByDescending(c => c.OpenTime)
            .Take(Math.Max(need15m + 5, 60))
            .AsNoTracking()
            .ToListAsync(ct);
        candles15m.Reverse();

        decimal donchianHigh = 0m, donchianLow = 0m, sma15 = 0m, atr15 = 0m, vol15 = 0m, chg15 = 0m;
        decimal ema15 = 0m, rsi15 = 50m;
        var brokeHigh = false;
        var brokeLow = false;
        var trendUp15 = false;
        var trendDown15 = false;
        var hasTrendCtx = false;
        var hasPullbackCtx = false;
        if (candles15m.Count >= need15m)
        {
            var closes15 = candles15m.Select(c => c.Close).ToList();
            var (dh, dl) = IndicatorCalculator.DonchianPrior(candles15m, donchianPeriod, excludeLast: true);
            donchianHigh = dh;
            donchianLow = dl;
            sma15 = IndicatorCalculator.Sma(closes15, sma15Period);
            ema15 = IndicatorCalculator.EmaLast(closes15, ema15Period);
            rsi15 = IndicatorCalculator.Rsi(closes15, Math.Max(2, pullbackCfg.RsiPeriod));
            atr15 = IndicatorCalculator.Atr(candles15m, 14);
            vol15 = IndicatorCalculator.VolumeRatio(candles15m, Math.Min(20, candles15m.Count - 1));
            chg15 = IndicatorCalculator.PriceChangePercent(candles15m[^1]);
            var breakClose = candles15m[^1].Close;
            brokeHigh = donchianHigh > 0 && breakClose > donchianHigh;
            brokeLow = donchianLow > 0 && breakClose < donchianLow;
            trendUp15 = sma15 > 0 && lastPrice > sma15;
            trendDown15 = sma15 > 0 && lastPrice < sma15;
            hasTrendCtx = true;
            hasPullbackCtx = ema15 > 0;
        }

        var bbPeriod = Math.Max(5, rangeCfg.BbPeriod);
        var adxPeriod = Math.Max(5, rangeCfg.AdxPeriod);
        var need5m = Math.Max(bbPeriod + 2, adxPeriod * 2 + 2);
        var candles5m = await db.Candles
            .Where(c => c.Symbol == symbol && c.Interval == "5m" && c.IsClosed)
            .OrderByDescending(c => c.OpenTime)
            .Take(Math.Max(need5m + 5, 80))
            .AsNoTracking()
            .ToListAsync(ct);
        candles5m.Reverse();

        decimal bbUpper = 0m, bbLower = 0m, bbMid = 0m, rsi5 = 50m, adx5 = 0m, atr5 = 0m;
        var hasRangeCtx = false;
        if (candles5m.Count >= need5m)
        {
            var closes5 = candles5m.Select(c => c.Close).ToList();
            (bbMid, bbUpper, bbLower) = IndicatorCalculator.Bollinger(closes5, bbPeriod, rangeCfg.BbStdDev);
            rsi5 = IndicatorCalculator.Rsi(closes5, Math.Max(2, rangeCfg.RsiPeriod));
            adx5 = IndicatorCalculator.Adx(candles5m, adxPeriod);
            atr5 = IndicatorCalculator.Atr(candles5m, 14);
            hasRangeCtx = bbMid > 0 && bbUpper > bbLower;
        }

        decimal sma1h = 0m;
        var trendUp1h = true;
        var trendDown1h = true;
        if (sma1hPeriod > 0)
        {
            var candles1h = await db.Candles
                .Where(c => c.Symbol == symbol && c.Interval == "1h" && c.IsClosed)
                .OrderByDescending(c => c.OpenTime)
                .Take(Math.Max(sma1hPeriod + 5, 40))
                .AsNoTracking()
                .ToListAsync(ct);
            candles1h.Reverse();
            if (candles1h.Count >= sma1hPeriod)
            {
                sma1h = IndicatorCalculator.Sma(candles1h.Select(c => c.Close).ToList(), sma1hPeriod);
                trendUp1h = sma1h > 0 && lastPrice > sma1h;
                trendDown1h = sma1h > 0 && lastPrice < sma1h;
            }
        }

        return new MarketSnapshot
        {
            Symbol = symbol,
            LastPrice = lastPrice,
            SpreadPercent = universe?.SpreadPercent ?? 0m,
            QuoteVolume24h = universe?.QuoteVolume24h ?? 0m,
            VolumeRatio1m = IndicatorCalculator.VolumeRatio(closedOrLatest, period),
            VolumeRatio5m = IndicatorCalculator.VolumeRatioWindow(closedOrLatest, 5, period),
            TakerBuyRatio = IndicatorCalculator.TakerBuyRatio(latest),
            PriceChange1mPercent = IndicatorCalculator.PriceChangePercent(latest),
            PriceChange5mPercent = IndicatorCalculator.PriceChangeWindowPercent(closedOrLatest, 5),
            OpenInterestChange5mPercent = IndicatorCalculator.OpenInterestChangePercent(oi, TimeSpan.FromMinutes(5)),
            TradeCountRatio = IndicatorCalculator.TradeCountRatio(closedOrLatest, period),
            FundingRate = funding,
            BtcChange1mPercent = btcChange1m,
            Atr = atr,
            SwingHigh = swingHigh,
            SwingLow = swingLow,
            BrokeLocalResistance = lastPrice > priorHigh,
            BrokeLocalSupport = lastPrice < priorLow,
            HasGaplessHistory = !IndicatorCalculator.HasMissingClosedCandles(
                closedOrLatest,
                Math.Min(30, closedOrLatest.Count),
                TimeSpan.FromMinutes(1)),
            DonchianHigh15m = donchianHigh,
            DonchianLow15m = donchianLow,
            Sma15m = sma15,
            Sma1h = sma1h,
            Atr15m = atr15,
            VolumeRatio15m = vol15,
            PriceChange15mPercent = chg15,
            BrokeDonchianHigh15m = brokeHigh,
            BrokeDonchianLow15m = brokeLow,
            TrendUp15m = trendUp15,
            TrendDown15m = trendDown15,
            TrendUp1h = trendUp1h,
            TrendDown1h = trendDown1h,
            HasTrendBreakoutContext = hasTrendCtx,
            BbUpper5m = bbUpper,
            BbLower5m = bbLower,
            BbMid5m = bbMid,
            Rsi5m = rsi5,
            Adx5m = adx5,
            Atr5m = atr5,
            HasRangeMeanReversionContext = hasRangeCtx,
            Ema20_15m = ema15,
            Rsi15m = rsi15,
            HasTrendPullbackContext = hasPullbackCtx,
            GlobalLongAccount = positioning?.GlobalLongAccount ?? 0m,
            GlobalLongShortRatio = positioning?.GlobalLongShortRatio ?? 0m,
            TopTraderLongShortRatio = positioning?.TopTraderLongShortRatio ?? 0m,
            TopTraderPositionRatio = positioning?.TopTraderPositionRatio ?? 0m,
            TakerBuySellRatio = positioning?.TakerBuySellRatio ?? 0m,
            HasPositioning = positioning is not null,
            ExternalLongConviction = longConv,
            ExternalShortConviction = shortConv,
            ExternalNote = string.IsNullOrWhiteSpace(shortNote) ? longNote : shortNote
        };
    }

    private static async Task<decimal> GetBtcChange1mAsync(RadarDbContext db, CancellationToken ct)
    {
        var btc = await db.Candles
            .Where(c => c.Symbol == "BTCUSDT" && c.Interval == "1m" && c.IsClosed)
            .OrderByDescending(c => c.OpenTime)
            .Take(1)
            .AsNoTracking()
            .FirstOrDefaultAsync(ct);

        return btc is null ? 0m : IndicatorCalculator.PriceChangePercent(btc);
    }
}

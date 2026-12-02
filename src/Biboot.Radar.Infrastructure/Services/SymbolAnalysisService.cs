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

        var hardSignals = _detection.Evaluate(snapshot, _radar);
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
                SignalKind.EarlyPump => "PUMP",
                SignalKind.EarlyDump => "DUMP",
                SignalKind.ShortSqueeze => "SHORT_SQUEEZE",
                SignalKind.LongSqueeze => "LONG_SQUEEZE",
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
            .Where(s => s.Symbol == symbol)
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

        var lastPump = recent.FirstOrDefault(r =>
            string.Equals(r.kind, nameof(SignalKind.EarlyPump), StringComparison.OrdinalIgnoreCase) ||
            string.Equals(r.kind, nameof(SignalKind.ShortSqueeze), StringComparison.OrdinalIgnoreCase));
        var lastDump = recent.FirstOrDefault(r =>
            string.Equals(r.kind, nameof(SignalKind.EarlyDump), StringComparison.OrdinalIgnoreCase) ||
            string.Equals(r.kind, nameof(SignalKind.LongSqueeze), StringComparison.OrdinalIgnoreCase));

        if (recent.Count > 0)
        {
            var historyBits = new List<string>();
            if (lastPump is not null)
            {
                historyBits.Add($"last pump-like {lastPump.createdAt:HH:mm} UTC score {lastPump.Score}");
            }

            if (lastDump is not null)
            {
                historyBits.Add($"last dump-like {lastDump.createdAt:HH:mm} UTC score {lastDump.Score}");
            }

            if (historyBits.Count > 0)
            {
                summary = $"{summary} | History: {string.Join("; ", historyBits)}";
            }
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
            return ("BUY", "EARLY_PUMP_BIAS", conf,
                $"Buy bias: taker buy {s.TakerBuyRatio:0.0}%, vol {s.VolumeRatio1m:0.0}×, Δ1m {s.PriceChange1mPercent:0.00}%.");
        }

        if (sellPressure && shortScore >= longScore)
        {
            var conf = shortScore >= 65 ? "Strong" : shortScore >= 50 ? "Medium" : "Low";
            return ("SELL", "EARLY_DUMP_BIAS", conf,
                $"Sell bias: taker buy {s.TakerBuyRatio:0.0}%, vol {s.VolumeRatio1m:0.0}×, Δ1m {s.PriceChange1mPercent:0.00}%.");
        }

        if (longScore >= shortScore + 10 && longScore >= 48)
        {
            return ("WATCH", "PUMP_WATCH", "Low",
                $"Lean long (score {longScore} vs {shortScore}) but filters not fully confirmed.");
        }

        if (shortScore >= longScore + 10 && shortScore >= 48)
        {
            return ("WATCH", "DUMP_WATCH", "Low",
                $"Lean short (score {shortScore} vs {longScore}) but filters not fully confirmed.");
        }

        return ("WAIT", "NEUTRAL", "Low",
            $"No clear pump/dump edge right now (long {longScore} / short {shortScore}).");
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

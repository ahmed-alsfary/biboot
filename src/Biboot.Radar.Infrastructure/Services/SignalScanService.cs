using Biboot.Radar.Domain.Entities;
using Biboot.Radar.Domain.Enums;
using Biboot.Radar.Domain.Indicators;
using Biboot.Radar.Domain.Options;
using Biboot.Radar.Domain.Scoring;
using Biboot.Radar.Domain.Services;
using Biboot.Radar.Infrastructure.Binance;
using Biboot.Radar.Infrastructure.Persistence;
using Biboot.Radar.Infrastructure.Redis;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace Biboot.Radar.Infrastructure.Services;

public interface ISignalScanService
{
    Task<IReadOnlyList<EvaluatedSignal>> ScanAsync(IReadOnlyList<string> symbols, CancellationToken ct);
}

public sealed class SignalScanService : ISignalScanService
{
    private readonly IServiceScopeFactory _scopeFactory;
    private readonly IBinanceAggTradeHub _aggTrades;
    private readonly IRadarCache _cache;
    private readonly IRadarActivityService _activity;
    private readonly IExternalSignalIntelService _externalIntel;
    private readonly SignalDetectionService _detection = new();
    private readonly RadarOptions _radar;
    private readonly ILogger<SignalScanService> _logger;

    public SignalScanService(
        IServiceScopeFactory scopeFactory,
        IBinanceAggTradeHub aggTrades,
        IRadarCache cache,
        IRadarActivityService activity,
        IExternalSignalIntelService externalIntel,
        IOptions<RadarOptions> radar,
        ILogger<SignalScanService> logger)
    {
        _scopeFactory = scopeFactory;
        _aggTrades = aggTrades;
        _cache = cache;
        _activity = activity;
        _externalIntel = externalIntel;
        _radar = radar.Value;
        _logger = logger;
    }

    public async Task<IReadOnlyList<EvaluatedSignal>> ScanAsync(IReadOnlyList<string> symbols, CancellationToken ct)
    {
        using var scope = _scopeFactory.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<RadarDbContext>();

        var btcChange = await GetBtcChange1mAsync(db, ct);
        var evaluated = new List<EvaluatedSignal>();
        var period = _radar.Detection.IndicatorSmaPeriod;

        foreach (var symbol in symbols)
        {
            ct.ThrowIfCancellationRequested();
            try
            {
                var snapshot = await BuildSnapshotAsync(db, symbol, btcChange, period, ct);
                if (snapshot is null)
                {
                    continue;
                }

                var signals = _detection.Evaluate(snapshot, _radar);
                evaluated.AddRange(signals);
            }
            catch (Exception ex)
            {
                _logger.LogDebug(ex, "Signal scan failed for {Symbol}", symbol);
            }
        }

        // Keep highest score per symbol (conflict already resolved per-symbol in detector).
        var ranked = evaluated
            .GroupBy(s => s.Symbol, StringComparer.OrdinalIgnoreCase)
            .Select(g => g.OrderByDescending(x => x.Score.Total).First())
            .OrderByDescending(s => s.Score.Total)
            .ToList();

        await PersistAndNotifyAsync(db, ranked, ct);
        return ranked;
    }

    private async Task PersistAndNotifyAsync(
        RadarDbContext db,
        List<EvaluatedSignal> ranked,
        CancellationToken ct)
    {
        var now = DateTimeOffset.UtcNow;
        var entities = new List<RadarSignal>();
        var alertQueue = new List<(RadarSignal Entity, EvaluatedSignal Signal)>();

        foreach (var signal in ranked.Where(s => s.Score.Total >= _radar.Alerts.MinScoreToWatchlist))
        {
            var entity = new RadarSignal
            {
                Symbol = signal.Symbol,
                Side = signal.Side,
                Kind = signal.Kind,
                Tier = signal.Tier,
                Score = signal.Score.Total,
                VolumeAnomalyScore = signal.Score.VolumeAnomaly,
                TakerPressureScore = signal.Score.TakerPressure,
                OpenInterestScore = signal.Score.OpenInterest,
                PriceStructureScore = signal.Score.PriceStructure,
                MarketConfirmationScore = signal.Score.MarketConfirmation,
                LiquidityScore = signal.Score.Liquidity,
                VolumeRatio1m = signal.Snapshot.VolumeRatio1m,
                VolumeRatio5m = signal.Snapshot.VolumeRatio5m,
                TakerBuyRatio = signal.Snapshot.TakerBuyRatio,
                PriceChange1mPercent = signal.Snapshot.PriceChange1mPercent,
                OpenInterestChange5mPercent = signal.Snapshot.OpenInterestChange5mPercent,
                TradeCountRatio = signal.Snapshot.TradeCountRatio,
                FundingRate = signal.Snapshot.FundingRate,
                Entry = signal.Entry,
                StopLoss = signal.StopLoss,
                TakeProfit1 = signal.TakeProfit1,
                TakeProfit2 = signal.TakeProfit2,
                TakeProfit3 = signal.TakeProfit3,
                TimeStopMinutes = signal.TimeStopMinutes,
                Reason = signal.Reason,
                CreatedAt = now
            };

            if (signal.Score.Total >= _radar.Alerts.MinScoreToAlert &&
                signal.Side is SignalSide.Long or SignalSide.Short)
            {
                var acquired = await _cache.TryAcquireAlertCooldownAsync(
                    signal.Symbol,
                    TimeSpan.FromMinutes(_radar.Alerts.CooldownMinutesPerSymbol),
                    ct);
                if (acquired)
                {
                    entity.AlertCreated = true;
                    alertQueue.Add((entity, signal));
                }
            }

            entities.Add(entity);
            await _cache.PublishSignalAsync(signal, ct);
        }

        if (entities.Count > 0)
        {
            db.Signals.AddRange(entities);
            await db.SaveChangesAsync(ct);
        }

        if (alertQueue.Count > 0)
        {
            foreach (var (entity, signal) in alertQueue)
            {
                db.Notifications.Add(new AlertNotification
                {
                    SignalId = entity.Id,
                    Symbol = signal.Symbol,
                    Side = signal.Side,
                    Kind = signal.Kind,
                    Tier = signal.Tier,
                    Score = signal.Score.Total,
                    Title = $"{signal.Side.ToString().ToUpperInvariant()} · {signal.Symbol}",
                    Body =
                        $"{signal.Kind} · Score {signal.Score.Total}/100 · Vol {signal.Snapshot.VolumeRatio1m:0.0}× · " +
                        $"TBR {signal.Snapshot.TakerBuyRatio:0.0}% · OI5m {signal.Snapshot.OpenInterestChange5mPercent:0.00}% · " +
                        signal.Reason,
                    Entry = signal.Entry,
                    StopLoss = signal.StopLoss,
                    TakeProfit1 = signal.TakeProfit1,
                    TakeProfit2 = signal.TakeProfit2,
                    TakeProfit3 = signal.TakeProfit3,
                    Outcome = SignalOutcome.Open,
                    IsResult = false,
                    IsRead = false,
                    CreatedAt = now
                });
            }

            await db.SaveChangesAsync(ct);
        }

        var live = await db.Signals
            .OrderByDescending(s => s.CreatedAt)
            .Take(100)
            .AsNoTracking()
            .ToListAsync(ct);
        await _cache.SetLiveSignalsAsync(live, ct);

        _logger.LogInformation(
            "Signal scan complete: {Candidates} candidates, {Persisted} persisted, {Alerts} in-app alerts",
            ranked.Count,
            entities.Count,
            alertQueue.Count);

        await _activity.UpdateStatusAsync(s =>
        {
            s.LastScanPersisted = entities.Count;
            s.LastScanAlerts = alertQueue.Count;
            s.LastScanCandidates = ranked.Count;
        }, ct);

        await _activity.InfoAsync(
            "scanner",
            $"Persisted {entities.Count} watch/signals, created {alertQueue.Count} alerts",
            ct);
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

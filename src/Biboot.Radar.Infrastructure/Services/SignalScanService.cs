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
    private readonly ITradeExecutionService _trading;
    private readonly SignalDetectionService _detection = new();
    private readonly RadarOptions _radar;
    private readonly TradingOptions _tradingOptions;
    private readonly ILogger<SignalScanService> _logger;

    public SignalScanService(
        IServiceScopeFactory scopeFactory,
        IBinanceAggTradeHub aggTrades,
        IRadarCache cache,
        IRadarActivityService activity,
        IExternalSignalIntelService externalIntel,
        ITradeExecutionService trading,
        IOptions<RadarOptions> radar,
        IOptions<TradingOptions> tradingOptions,
        ILogger<SignalScanService> logger)
    {
        _scopeFactory = scopeFactory;
        _aggTrades = aggTrades;
        _cache = cache;
        _activity = activity;
        _externalIntel = externalIntel;
        _trading = trading;
        _radar = radar.Value;
        _tradingOptions = tradingOptions.Value;
        _logger = logger;
    }

    public async Task<IReadOnlyList<EvaluatedSignal>> ScanAsync(IReadOnlyList<string> symbols, CancellationToken ct)
    {
        using var scope = _scopeFactory.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<RadarDbContext>();

        var btcChange = await GetBtcChange1mAsync(db, ct);
        var evaluated = new List<EvaluatedSignal>();
        var period = _radar.Detection.IndicatorSmaPeriod;
        var snapshotOk = 0;
        var snapshotSkip = 0;
        var scanErrors = 0;

        foreach (var symbol in symbols)
        {
            ct.ThrowIfCancellationRequested();
            try
            {
                var snapshot = await BuildSnapshotAsync(db, symbol, btcChange, period, ct);
                if (snapshot is null)
                {
                    snapshotSkip++;
                    continue;
                }

                snapshotOk++;
                var signals = _detection.Evaluate(snapshot, _radar)
                    // Active strategies only (pump/dump/squeeze remain disabled).
                    .Where(s => LiveStrategyKinds.IsActive(s.Kind));
                evaluated.AddRange(signals);
            }
            catch (Exception ex)
            {
                scanErrors++;
                _logger.LogDebug(ex, "Signal scan failed for {Symbol}", symbol);
            }
        }

        // Keep highest score per symbol (conflict already resolved per-symbol in detector).
        var ranked = evaluated
            .GroupBy(s => s.Symbol, StringComparer.OrdinalIgnoreCase)
            .Select(g => g.OrderByDescending(x => x.Score.Total).First())
            .OrderByDescending(s => s.Score.Total)
            .ToList();

        await PersistAndNotifyAsync(db, ranked, symbols.Count, snapshotOk, snapshotSkip, scanErrors, ct);
        return ranked;
    }

    private async Task PersistAndNotifyAsync(
        RadarDbContext db,
        List<EvaluatedSignal> ranked,
        int symbolCount,
        int snapshotOk,
        int snapshotSkip,
        int scanErrors,
        CancellationToken ct)
    {
        var now = DateTimeOffset.UtcNow;
        var entities = new List<RadarSignal>();
        var alertQueue = new List<(RadarSignal Entity, EvaluatedSignal Signal)>();
        var cooldownBlocked = 0;
        var belowAlert = 0;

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
                var cooldownMinutes = signal.Kind switch
                {
                    SignalKind.MomentumScalpLong or SignalKind.MomentumScalpShort =>
                        Math.Max(_radar.Alerts.CooldownMinutesPerSymbol, _radar.ScalpMomentum.CooldownMinutes),
                    SignalKind.FailedRallyShort =>
                        Math.Max(_radar.Alerts.CooldownMinutesPerSymbol, _radar.FailedRallyShort.CooldownMinutes),
                    SignalKind.CascadeFlushShort =>
                        Math.Max(_radar.Alerts.CooldownMinutesPerSymbol, _radar.CascadeFlushShort.CooldownMinutes),
                    SignalKind.CrowdedFadeShort =>
                        Math.Max(_radar.Alerts.CooldownMinutesPerSymbol, _radar.CrowdedFadeShort.CooldownMinutes),
                    SignalKind.TrendBreakoutLong or SignalKind.TrendBreakoutShort =>
                        Math.Max(_radar.Alerts.CooldownMinutesPerSymbol, _radar.TrendBreakout.CooldownMinutes),
                    _ => _radar.Alerts.CooldownMinutesPerSymbol
                };
                var acquired = await _cache.TryAcquireAlertCooldownAsync(
                    signal.Symbol,
                    TimeSpan.FromMinutes(cooldownMinutes),
                    ct);
                if (acquired)
                {
                    entity.AlertCreated = true;
                    alertQueue.Add((entity, signal));
                }
                else
                {
                    cooldownBlocked++;
                }
            }
            else if (signal.Side is SignalSide.Long or SignalSide.Short)
            {
                belowAlert++;
            }

            entities.Add(entity);
            await _cache.PublishSignalAsync(signal, ct);
        }

        if (entities.Count > 0)
        {
            db.Signals.AddRange(entities);
            await db.SaveChangesAsync(ct);
        }

        var createdAlerts = new List<AlertNotification>();
        if (alertQueue.Count > 0)
        {
            foreach (var (entity, signal) in alertQueue)
            {
                var notification = new AlertNotification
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
                };
                db.Notifications.Add(notification);
                createdAlerts.Add(notification);
            }

            await db.SaveChangesAsync(ct);
        }

        var live = await db.Signals
            .OrderByDescending(s => s.CreatedAt)
            .Take(100)
            .AsNoTracking()
            .ToListAsync(ct);
        await _cache.SetLiveSignalsAsync(live, ct);

        var byKind = ranked
            .GroupBy(s => s.Kind)
            .OrderByDescending(g => g.Count())
            .Select(g => $"{ShortKind(g.Key)}×{g.Count()}")
            .ToList();
        var kindPart = byKind.Count > 0 ? string.Join(" ", byKind) : "none";
        var topPart = ranked.Count == 0
            ? "no filter hits"
            : string.Join(
                " · ",
                ranked.Take(3).Select(s =>
                    $"{s.Symbol} {ShortKind(s.Kind)} {s.Score.Total}/100"));

        var summary =
            $"OK {snapshotOk}/{symbolCount} data · setups {ranked.Count} ({kindPart}) · " +
            $"alerts {alertQueue.Count} · cooldown {cooldownBlocked} · below≥{_radar.Alerts.MinScoreToAlert} {belowAlert}" +
            (snapshotSkip > 0 ? $" · no-data {snapshotSkip}" : string.Empty) +
            (scanErrors > 0 ? $" · errors {scanErrors}" : string.Empty);

        _logger.LogInformation(
            "Signal scan: {Summary} | top: {Top}",
            summary,
            topPart);

        await _activity.UpdateStatusAsync(s =>
        {
            s.LastScanSymbols = symbolCount;
            s.LastScanSnapshots = snapshotOk;
            s.LastScanPersisted = entities.Count;
            s.LastScanAlerts = alertQueue.Count;
            s.LastScanCandidates = ranked.Count;
            s.LastScanCooldownBlocked = cooldownBlocked;
            s.LastScanSummary = summary;
            s.LastScanAt = now;
            s.Detail = alertQueue.Count > 0
                ? $"ALERT {alertQueue.Count}: {string.Join(", ", alertQueue.Take(3).Select(a => a.Signal.Symbol))}"
                : ranked.Count > 0
                    ? $"Watching · {topPart}"
                    : $"Searching · scanned {snapshotOk}/{symbolCount} · 0 setups (filters tight)";
        }, ct);

        // Always write a heartbeat line so Live Log proves the scanner is alive.
        await _activity.InfoAsync("scanner", $"Heartbeat · {summary}", ct);
        await _activity.InfoAsync("scanner", $"Top · {topPart}", ct);

        if (alertQueue.Count > 0)
        {
            foreach (var (_, signal) in alertQueue.Take(5))
            {
                await _activity.InfoAsync(
                    "alert",
                    $"NEW {signal.Side.ToString().ToUpperInvariant()} {signal.Symbol} · {ShortKind(signal.Kind)} · score {signal.Score.Total}",
                    ct);
            }

            await TryAutoTradeAlertsAsync(createdAlerts, ct);
        }
        else if (cooldownBlocked > 0)
        {
            await _activity.WarnAsync(
                "scanner",
                $"{cooldownBlocked} setup(s) ready but blocked by alert cooldown",
                ct);
        }
    }

    private async Task TryAutoTradeAlertsAsync(List<AlertNotification> alerts, CancellationToken ct)
    {
        if (alerts.Count == 0)
        {
            return;
        }

        var autoOn = await _trading.IsAutoTradeActiveAsync(ct);
        if (!autoOn)
        {
            return;
        }

        var max = Math.Clamp(_tradingOptions.MaxAutoTradesPerScan, 1, 10);
        var batch = alerts.Take(max).ToList();
        await _activity.WarnAsync(
            "trading",
            $"AUTO-TRADE firing on {batch.Count} alert(s)",
            ct);

        foreach (var alert in batch)
        {
            ct.ThrowIfCancellationRequested();
            try
            {
                var result = await _trading.OpenFromAlertAsync(
                    new OpenTradeRequest
                    {
                        NotificationId = alert.Id,
                        Confirm = true,
                        AutoTriggered = true
                    },
                    ct);

                if (result.Ok)
                {
                    await _activity.InfoAsync(
                        "trading",
                        $"AUTO opened {result.Side} {result.Symbol} · entry#{result.EntryOrderId} SL#{result.StopOrderId} TP#{result.TakeProfitOrderId}",
                        ct);
                }
                else
                {
                    await _activity.ErrorAsync(
                        "trading",
                        $"AUTO open incomplete {alert.Symbol}: {result.Message}",
                        ct);
                }
            }
            catch (Exception ex)
            {
                _logger.LogError(ex, "Auto-trade failed for alert {AlertId} {Symbol}", alert.Id, alert.Symbol);
                await _activity.ErrorAsync(
                    "trading",
                    $"AUTO open failed {alert.Symbol}: {ex.Message}",
                    ct);
            }

            await Task.Delay(500, ct);
        }
    }

    private static string ShortKind(SignalKind kind) => kind switch
    {
        SignalKind.MomentumScalpLong => "ScalpL",
        SignalKind.MomentumScalpShort => "ScalpS",
        SignalKind.FailedRallyShort => "FailedRally",
        SignalKind.CascadeFlushShort => "Cascade",
        SignalKind.CrowdedFadeShort => "Crowded",
        SignalKind.TrendBreakoutLong => "TrendL",
        SignalKind.TrendBreakoutShort => "TrendS",
        _ => kind.ToString()
    };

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
        var donchianPeriod = Math.Max(5, trendCfg.DonchianPeriod);
        var sma15Period = Math.Max(5, trendCfg.TrendSmaPeriod);
        var sma1hPeriod = Math.Max(0, trendCfg.TrendSma1hPeriod);
        var need15m = Math.Max(donchianPeriod + 2, sma15Period + 2);
        var candles15m = await db.Candles
            .Where(c => c.Symbol == symbol && c.Interval == "15m" && c.IsClosed)
            .OrderByDescending(c => c.OpenTime)
            .Take(Math.Max(need15m + 5, 60))
            .AsNoTracking()
            .ToListAsync(ct);
        candles15m.Reverse();

        decimal donchianHigh = 0m, donchianLow = 0m, sma15 = 0m, atr15 = 0m, vol15 = 0m, chg15 = 0m;
        var brokeHigh = false;
        var brokeLow = false;
        var trendUp15 = false;
        var trendDown15 = false;
        var hasTrendCtx = false;
        if (candles15m.Count >= need15m)
        {
            var (dh, dl) = IndicatorCalculator.DonchianPrior(candles15m, donchianPeriod, excludeLast: true);
            donchianHigh = dh;
            donchianLow = dl;
            sma15 = IndicatorCalculator.Sma(candles15m.Select(c => c.Close).ToList(), sma15Period);
            atr15 = IndicatorCalculator.Atr(candles15m, 14);
            vol15 = IndicatorCalculator.VolumeRatio(candles15m, Math.Min(20, candles15m.Count - 1));
            chg15 = IndicatorCalculator.PriceChangePercent(candles15m[^1]);
            var breakClose = candles15m[^1].Close;
            brokeHigh = donchianHigh > 0 && breakClose > donchianHigh;
            brokeLow = donchianLow > 0 && breakClose < donchianLow;
            trendUp15 = sma15 > 0 && lastPrice > sma15;
            trendDown15 = sma15 > 0 && lastPrice < sma15;
            hasTrendCtx = true;
        }

        decimal sma1h = 0m;
        var trendUp1h = false;
        var trendDown1h = false;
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
            else
            {
                // Soft-fail 1h filter until history fills: treat as neutral pass.
                trendUp1h = true;
                trendDown1h = true;
            }
        }
        else
        {
            trendUp1h = true;
            trendDown1h = true;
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

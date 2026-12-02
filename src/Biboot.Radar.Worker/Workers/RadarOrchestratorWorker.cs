using Biboot.Radar.Domain.Options;
using Biboot.Radar.Infrastructure.Binance;
using Biboot.Radar.Infrastructure.Services;
using Microsoft.Extensions.Options;

namespace Biboot.Radar.Worker.Workers;

public sealed class RadarOrchestratorWorker : BackgroundService
{
    private readonly IServiceScopeFactory _scopeFactory;
    private readonly IMarketDataCollectorService _collector;
    private readonly ISignalScanService _signalScan;
    private readonly ISignalOutcomeService _outcomes;
    private readonly IExternalSignalIntelService _externalIntel;
    private readonly IBinanceAggTradeHub _aggTradeHub;
    private readonly IRadarActivityService _activity;
    private readonly BinanceOptions _binance;
    private readonly ILogger<RadarOrchestratorWorker> _logger;

    public RadarOrchestratorWorker(
        IServiceScopeFactory scopeFactory,
        IMarketDataCollectorService collector,
        ISignalScanService signalScan,
        ISignalOutcomeService outcomes,
        IExternalSignalIntelService externalIntel,
        IBinanceAggTradeHub aggTradeHub,
        IRadarActivityService activity,
        IOptions<BinanceOptions> binance,
        ILogger<RadarOrchestratorWorker> logger)
    {
        _scopeFactory = scopeFactory;
        _collector = collector;
        _signalScan = signalScan;
        _outcomes = outcomes;
        _externalIntel = externalIntel;
        _aggTradeHub = aggTradeHub;
        _activity = activity;
        _binance = binance.Value;
        _logger = logger;
    }

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        var nextUniverse = DateTimeOffset.MinValue;
        var nextCandles = DateTimeOffset.MinValue;
        var nextOi = DateTimeOffset.MinValue;
        var nextFunding = DateTimeOffset.MinValue;
        var nextScan = DateTimeOffset.MinValue;
        var nextOutcomes = DateTimeOffset.MinValue;
        var nextPositioning = DateTimeOffset.MinValue;
        var nextExternalIntel = DateTimeOffset.MinValue;
        IReadOnlyList<string> symbols = [];

        await _activity.InfoAsync("worker", "Radar worker started", stoppingToken);
        await _activity.UpdateStatusAsync(s =>
        {
            s.Phase = "starting";
            s.Detail = "Bootstrapping market scanner";
        }, stoppingToken);

        while (!stoppingToken.IsCancellationRequested)
        {
            var now = DateTimeOffset.UtcNow;
            try
            {
                await _activity.UpdateStatusAsync(s =>
                {
                    s.Phase = symbols.Count == 0 ? "waiting_universe" : "running";
                    s.TradableSymbols = symbols.Count;
                }, stoppingToken);

                if (now >= nextUniverse)
                {
                    await _activity.InfoAsync("universe", "Refreshing tradable universe…", stoppingToken);
                    using var scope = _scopeFactory.CreateScope();
                    var universe = scope.ServiceProvider.GetRequiredService<IUniverseFilterService>();
                    var entries = await universe.RefreshAsync(stoppingToken);
                    symbols = entries.Select(e => e.Symbol).ToList();

                    // Collect BTC for market filter only; do not treat it as a pump/dump watch symbol.
                    var collectSymbols = symbols
                        .Append("BTCUSDT")
                        .Distinct(StringComparer.OrdinalIgnoreCase)
                        .ToList();

                    await _aggTradeHub.SyncSubscriptionsAsync(collectSymbols, stoppingToken);
                    nextUniverse = now.AddMinutes(_binance.UniverseRefreshMinutes);

                    await _activity.InfoAsync(
                        "universe",
                        $"Small/mid universe ready: {symbols.Count} watched (+BTC for market filter)",
                        stoppingToken);
                    await _activity.UpdateStatusAsync(s =>
                    {
                        s.Phase = "universe_ready";
                        s.LastUniverseAt = DateTimeOffset.UtcNow;
                        s.UniverseCandidates = entries.Count;
                        s.TradableSymbols = symbols.Count;
                        s.Detail = string.Join(", ", symbols.Take(10)) + (symbols.Count > 10 ? "…" : string.Empty);
                    }, stoppingToken);
                }

                if (symbols.Count == 0)
                {
                    await _activity.WarnAsync("universe", "No tradable symbols yet; retrying…", stoppingToken);
                    await Task.Delay(TimeSpan.FromSeconds(5), stoppingToken);
                    continue;
                }

                // Resolve TP/SL/TIME early so heavy candle polls cannot starve result alerts.
                if (now >= nextOutcomes)
                {
                    var closed = await _outcomes.ResolveOpenSignalsAsync(stoppingToken);
                    nextOutcomes = now.AddSeconds(20);
                    if (closed > 0)
                    {
                        await _activity.UpdateStatusAsync(s =>
                        {
                            s.Detail = $"Posted {closed} trade result alert(s)";
                        }, stoppingToken);
                    }
                }

                var dataSymbols = symbols
                    .Append("BTCUSDT")
                    .Distinct(StringComparer.OrdinalIgnoreCase)
                    .ToList();

                if (now >= nextCandles)
                {
                    await _activity.InfoAsync("collector", $"Collecting candles for {dataSymbols.Count} symbols…", stoppingToken);
                    await _collector.CollectCandlesAsync(dataSymbols, stoppingToken);
                    nextCandles = now.AddSeconds(_binance.CandlePollSeconds);
                    await _activity.UpdateStatusAsync(s =>
                    {
                        s.Phase = "collecting_candles";
                        s.LastCandleCollectAt = DateTimeOffset.UtcNow;
                        s.Detail = $"Candles polled for {dataSymbols.Count} symbols";
                    }, stoppingToken);
                    await _activity.InfoAsync("collector", "Candle collection complete", stoppingToken);
                }

                if (now >= nextOi)
                {
                    await _activity.InfoAsync("collector", $"Collecting open interest for {dataSymbols.Count} symbols…", stoppingToken);
                    await _collector.CollectOpenInterestAsync(dataSymbols, stoppingToken);
                    nextOi = now.AddSeconds(_binance.OpenInterestPollSeconds);
                    await _activity.UpdateStatusAsync(s =>
                    {
                        s.Phase = "collecting_oi";
                        s.LastOpenInterestAt = DateTimeOffset.UtcNow;
                    }, stoppingToken);
                    await _activity.InfoAsync("collector", "Open interest collection complete", stoppingToken);
                }

                if (now >= nextFunding)
                {
                    await _activity.InfoAsync("collector", $"Collecting funding rates for {dataSymbols.Count} symbols…", stoppingToken);
                    await _collector.CollectFundingAsync(dataSymbols, stoppingToken);
                    nextFunding = now.AddMinutes(_binance.FundingPollMinutes);
                    await _activity.UpdateStatusAsync(s =>
                    {
                        s.Phase = "collecting_funding";
                        s.LastFundingAt = DateTimeOffset.UtcNow;
                    }, stoppingToken);
                    await _activity.InfoAsync("collector", "Funding collection complete", stoppingToken);
                }

                if (now >= nextPositioning)
                {
                    // Prioritize highest 24h volume names for crowding metrics.
                    using var scope = _scopeFactory.CreateScope();
                    var db = scope.ServiceProvider.GetRequiredService<Biboot.Radar.Infrastructure.Persistence.RadarDbContext>();
                    var top = await Microsoft.EntityFrameworkCore.EntityFrameworkQueryableExtensions.ToListAsync(
                        db.SymbolUniverse.AsNoTracking()
                            .Where(x => x.IsTradable)
                            .OrderByDescending(x => x.QuoteVolume24h)
                            .Select(x => x.Symbol)
                            .Take(Math.Clamp(_binance.PositioningTopSymbols, 20, 200)),
                        stoppingToken);
                    if (top.Count == 0)
                    {
                        top = dataSymbols.Take(_binance.PositioningTopSymbols).ToList();
                    }

                    await _activity.InfoAsync("collector", $"Collecting positioning for {top.Count} symbols…", stoppingToken);
                    await _collector.CollectPositioningAsync(top, stoppingToken);
                    nextPositioning = now.AddSeconds(Math.Max(60, _binance.PositioningPollSeconds));
                    await _activity.InfoAsync("collector", "Positioning collection complete", stoppingToken);
                }

                if (now >= nextExternalIntel)
                {
                    await _externalIntel.RefreshAsync(stoppingToken);
                    nextExternalIntel = now.AddMinutes(30);
                }

                if (now >= nextScan)
                {
                    await _activity.InfoAsync("scanner", $"Scanning {symbols.Count} symbols for pump/dump/squeeze…", stoppingToken);
                    await _activity.UpdateStatusAsync(s =>
                    {
                        s.Phase = "scanning";
                        s.LastScanSymbols = symbols.Count;
                        s.Detail = "Signal engine running";
                    }, stoppingToken);

                    var ranked = await _signalScan.ScanAsync(symbols, stoppingToken);
                    nextScan = now.AddSeconds(_binance.SignalScanSeconds);

                    await _activity.InfoAsync(
                        "scanner",
                        $"Scan finished: {ranked.Count} candidates from {symbols.Count} symbols",
                        stoppingToken);
                    await _activity.UpdateStatusAsync(s =>
                    {
                        s.Phase = "idle";
                        s.LastScanAt = DateTimeOffset.UtcNow;
                        s.LastScanSymbols = symbols.Count;
                        s.LastScanCandidates = ranked.Count;
                        s.Detail = ranked.Count == 0
                            ? "No setups matched filters (system is searching)"
                            : $"Top: {ranked[0].Symbol} {ranked[0].Side} score {ranked[0].Score.Total}";
                    }, stoppingToken);
                }

            }
            catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
            {
                break;
            }
            catch (Exception ex)
            {
                _logger.LogError(ex, "Radar orchestrator iteration failed");
                await _activity.ErrorAsync("worker", $"Loop error: {ex.Message}", stoppingToken);
                await _activity.UpdateStatusAsync(s =>
                {
                    s.Phase = "error";
                    s.Detail = ex.Message;
                }, stoppingToken);
            }

            await Task.Delay(TimeSpan.FromSeconds(2), stoppingToken);
        }

        await _activity.WarnAsync("worker", "Radar worker stopped", CancellationToken.None);
    }
}

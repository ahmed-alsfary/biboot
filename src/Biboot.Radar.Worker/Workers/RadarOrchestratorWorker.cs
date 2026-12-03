using Biboot.Radar.Domain.Options;
using Biboot.Radar.Infrastructure.Binance;
using Biboot.Radar.Infrastructure.Persistence;
using Biboot.Radar.Infrastructure.Services;
using Microsoft.EntityFrameworkCore;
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
    private readonly ITradeExecutionService _trading;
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
        ITradeExecutionService trading,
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
        _trading = trading;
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
        var nextScaleOut = DateTimeOffset.MinValue;
        var nextPositioning = DateTimeOffset.MinValue;
        var nextExternalIntel = DateTimeOffset.MinValue;
        IReadOnlyList<string> symbols = [];

        await _activity.InfoAsync("worker", "Radar worker started", stoppingToken);
        await _activity.UpdateStatusAsync(s =>
        {
            s.Phase = "starting";
            s.Detail = "Bootstrapping market scanner";
            s.EngineEnabled = true;
        }, stoppingToken);

        var enginePaused = false;

        while (!stoppingToken.IsCancellationRequested)
        {
            var now = DateTimeOffset.UtcNow;
            try
            {
                var engineEnabled = await _activity.GetEngineEnabledAsync(stoppingToken);
                if (!engineEnabled)
                {
                    if (!enginePaused)
                    {
                        enginePaused = true;
                        await _aggTradeHub.SyncSubscriptionsAsync([], stoppingToken);
                        await _activity.InfoAsync(
                            "engine",
                            "Pump/dump engine paused — collection & scan idle",
                            stoppingToken);
                    }

                    await _activity.UpdateStatusAsync(s =>
                    {
                        s.Phase = "paused";
                        s.EngineEnabled = false;
                        s.TradableSymbols = symbols.Count;
                        s.Detail = "Engine stopped — press Start to resume";
                    }, stoppingToken);

                    if (now >= nextOutcomes)
                    {
                        await _outcomes.ResolveOpenSignalsAsync(stoppingToken);
                        nextOutcomes = now.AddSeconds(30);
                    }

                    await Task.Delay(TimeSpan.FromSeconds(5), stoppingToken);
                    continue;
                }

                if (enginePaused)
                {
                    enginePaused = false;
                    nextUniverse = DateTimeOffset.MinValue;
                    nextCandles = DateTimeOffset.MinValue;
                    nextOi = DateTimeOffset.MinValue;
                    nextFunding = DateTimeOffset.MinValue;
                    nextScan = DateTimeOffset.MinValue;
                    nextPositioning = DateTimeOffset.MinValue;
                    await _activity.InfoAsync("engine", "Pump/dump engine resumed", stoppingToken);
                }

                await _activity.UpdateStatusAsync(s =>
                {
                    s.Phase = symbols.Count == 0 ? "waiting_universe" : "running";
                    s.EngineEnabled = true;
                    s.TradableSymbols = symbols.Count;
                }, stoppingToken);

                if (now >= nextUniverse)
                {
                    var ok = await RunWhileEnabledAsync(async ct =>
                    {
                        await _activity.InfoAsync("universe", "Refreshing tradable universe…", ct);
                        using var scope = _scopeFactory.CreateScope();
                        var universe = scope.ServiceProvider.GetRequiredService<IUniverseFilterService>();
                        var entries = await universe.RefreshAsync(ct);
                        symbols = entries.Select(e => e.Symbol).ToList();

                        var collectSymbols = symbols
                            .Append("BTCUSDT")
                            .Distinct(StringComparer.OrdinalIgnoreCase)
                            .ToList();

                        await _aggTradeHub.SyncSubscriptionsAsync(collectSymbols, ct);
                        nextUniverse = DateTimeOffset.UtcNow.AddMinutes(_binance.UniverseRefreshMinutes);

                        await _activity.InfoAsync(
                            "universe",
                            $"Small/mid universe ready: {symbols.Count} watched (+BTC for market filter)",
                            ct);
                        await _activity.UpdateStatusAsync(s =>
                        {
                            s.Phase = "universe_ready";
                            s.LastUniverseAt = DateTimeOffset.UtcNow;
                            s.UniverseCandidates = entries.Count;
                            s.TradableSymbols = symbols.Count;
                            s.Detail = string.Join(", ", symbols.Take(10)) + (symbols.Count > 10 ? "…" : string.Empty);
                        }, ct);
                    }, stoppingToken);

                    if (!ok)
                    {
                        continue;
                    }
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

                // TP1 half-exit → move SL to ~breakeven and arm TP2 on remainder.
                if (now >= nextScaleOut)
                {
                    try
                    {
                        await _trading.ManageScaleOutsAsync(stoppingToken);
                    }
                    catch (Exception ex)
                    {
                        _logger.LogDebug(ex, "ManageScaleOuts skipped");
                    }

                    nextScaleOut = now.AddSeconds(12);
                }

                if (now >= nextExternalIntel)
                {
                    var ok = await RunWhileEnabledAsync(async ct =>
                    {
                        await _externalIntel.RefreshAsync(ct);
                        nextExternalIntel = DateTimeOffset.UtcNow.AddMinutes(30);
                    }, stoppingToken);
                    if (!ok)
                    {
                        continue;
                    }
                }

                if (now >= nextPositioning)
                {
                    var ok = await RunWhileEnabledAsync(async ct =>
                    {
                        using var posScope = _scopeFactory.CreateScope();
                        var posDb = posScope.ServiceProvider.GetRequiredService<RadarDbContext>();
                        var top = await posDb.SymbolUniverse.AsNoTracking()
                            .Where(x => x.IsTradable)
                            .OrderByDescending(x => x.QuoteVolume24h)
                            .Select(x => x.Symbol)
                            .Take(Math.Clamp(_binance.PositioningTopSymbols, 20, 200))
                            .ToListAsync(ct);
                        if (top.Count == 0)
                        {
                            top = symbols.Take(_binance.PositioningTopSymbols).ToList();
                        }

                        await _activity.InfoAsync("collector", $"Collecting positioning for {top.Count} symbols…", ct);
                        await _collector.CollectPositioningAsync(top, ct);
                        nextPositioning = DateTimeOffset.UtcNow.AddSeconds(Math.Max(60, _binance.PositioningPollSeconds));
                        await _activity.InfoAsync("collector", "Positioning collection complete", ct);
                    }, stoppingToken);
                    if (!ok)
                    {
                        continue;
                    }
                }

                var dataSymbols = symbols
                    .Append("BTCUSDT")
                    .Distinct(StringComparer.OrdinalIgnoreCase)
                    .ToList();

                if (now >= nextCandles)
                {
                    var ok = await RunWhileEnabledAsync(async ct =>
                    {
                        await _activity.InfoAsync("collector", $"Collecting candles for {dataSymbols.Count} symbols…", ct);
                        await _activity.UpdateStatusAsync(s =>
                        {
                            s.Phase = "collecting_candles";
                            s.Detail = $"Collecting candles ({dataSymbols.Count})";
                        }, ct);
                        await _collector.CollectCandlesAsync(dataSymbols, ct);
                        nextCandles = DateTimeOffset.UtcNow.AddSeconds(_binance.CandlePollSeconds);
                        await _activity.UpdateStatusAsync(s =>
                        {
                            s.Phase = "collecting_candles";
                            s.LastCandleCollectAt = DateTimeOffset.UtcNow;
                            s.Detail = $"Candles polled for {dataSymbols.Count} symbols";
                        }, ct);
                        await _activity.InfoAsync("collector", "Candle collection complete", ct);
                    }, stoppingToken);
                    if (!ok)
                    {
                        continue;
                    }
                }

                if (now >= nextOi)
                {
                    var ok = await RunWhileEnabledAsync(async ct =>
                    {
                        await _activity.InfoAsync("collector", $"Collecting open interest for {dataSymbols.Count} symbols…", ct);
                        await _collector.CollectOpenInterestAsync(dataSymbols, ct);
                        nextOi = DateTimeOffset.UtcNow.AddSeconds(_binance.OpenInterestPollSeconds);
                        await _activity.UpdateStatusAsync(s =>
                        {
                            s.Phase = "collecting_oi";
                            s.LastOpenInterestAt = DateTimeOffset.UtcNow;
                        }, ct);
                        await _activity.InfoAsync("collector", "Open interest collection complete", ct);
                    }, stoppingToken);
                    if (!ok)
                    {
                        continue;
                    }
                }

                if (now >= nextFunding)
                {
                    var ok = await RunWhileEnabledAsync(async ct =>
                    {
                        await _activity.InfoAsync("collector", $"Collecting funding rates for {dataSymbols.Count} symbols…", ct);
                        await _collector.CollectFundingAsync(dataSymbols, ct);
                        nextFunding = DateTimeOffset.UtcNow.AddMinutes(_binance.FundingPollMinutes);
                        await _activity.UpdateStatusAsync(s =>
                        {
                            s.Phase = "collecting_funding";
                            s.LastFundingAt = DateTimeOffset.UtcNow;
                        }, ct);
                        await _activity.InfoAsync("collector", "Funding collection complete", ct);
                    }, stoppingToken);
                    if (!ok)
                    {
                        continue;
                    }
                }

                if (now >= nextScan)
                {
                    var ok = await RunWhileEnabledAsync(async ct =>
                    {
                        await _activity.InfoAsync("scanner", $"Scanning {symbols.Count} symbols (scalp / failed-rally / cascade / crowded-fade / trend-breakout)…", ct);
                        await _activity.UpdateStatusAsync(s =>
                        {
                            s.Phase = "scanning";
                            s.LastScanSymbols = symbols.Count;
                            s.Detail = "Signal engine running";
                        }, ct);

                        var ranked = await _signalScan.ScanAsync(symbols, ct);
                        nextScan = DateTimeOffset.UtcNow.AddSeconds(_binance.SignalScanSeconds);

                        await _activity.UpdateStatusAsync(s =>
                        {
                            s.Phase = "idle";
                            s.LastScanAt = DateTimeOffset.UtcNow;
                            s.LastScanSymbols = symbols.Count;
                            s.LastScanCandidates = ranked.Count;
                            // Detail / LastScanSummary already set inside SignalScanService.
                            if (string.IsNullOrWhiteSpace(s.Detail))
                            {
                                s.Detail = ranked.Count == 0
                                    ? $"Searching · {symbols.Count} symbols · 0 setups"
                                    : $"Top: {ranked[0].Symbol} {ranked[0].Side} score {ranked[0].Score.Total}";
                            }
                        }, ct);
                    }, stoppingToken);
                    if (!ok)
                    {
                        continue;
                    }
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

    /// <summary>
    /// Runs work under a linked token that cancels within ~1.5s when the UI stops the engine.
    /// Returns false if paused mid-work so the outer loop can enter the idle pause branch.
    /// </summary>
    private async Task<bool> RunWhileEnabledAsync(Func<CancellationToken, Task> work, CancellationToken stoppingToken)
    {
        using var linked = CancellationTokenSource.CreateLinkedTokenSource(stoppingToken);
        var watch = WatchForPauseAsync(linked, stoppingToken);
        try
        {
            await work(linked.Token);
            return true;
        }
        catch (OperationCanceledException) when (!stoppingToken.IsCancellationRequested)
        {
            await _activity.InfoAsync(
                "engine",
                "Heavy work cancelled — engine stop requested",
                stoppingToken);
            return false;
        }
        finally
        {
            if (!linked.IsCancellationRequested)
            {
                linked.Cancel();
            }

            try
            {
                await watch;
            }
            catch
            {
                // ignore watcher teardown
            }
        }
    }

    private async Task WatchForPauseAsync(CancellationTokenSource linked, CancellationToken stoppingToken)
    {
        while (!linked.IsCancellationRequested && !stoppingToken.IsCancellationRequested)
        {
            if (!await _activity.GetEngineEnabledAsync(CancellationToken.None))
            {
                linked.Cancel();
                return;
            }

            try
            {
                await Task.Delay(TimeSpan.FromMilliseconds(1500), linked.Token);
            }
            catch (OperationCanceledException)
            {
                return;
            }
        }
    }

}

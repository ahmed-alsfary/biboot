using Biboot.Radar.Domain.Entities;
using Biboot.Radar.Domain.Options;
using Biboot.Radar.Infrastructure.Binance;
using Biboot.Radar.Infrastructure.Persistence;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace Biboot.Radar.Infrastructure.Services;

public interface IMarketDataCollectorService
{
    Task CollectCandlesAsync(IReadOnlyList<string> symbols, CancellationToken ct);
    Task CollectOpenInterestAsync(IReadOnlyList<string> symbols, CancellationToken ct);
    Task CollectFundingAsync(IReadOnlyList<string> symbols, CancellationToken ct);
    Task CollectPositioningAsync(IReadOnlyList<string> symbols, CancellationToken ct);
}

public sealed class MarketDataCollectorService : IMarketDataCollectorService
{
    private readonly IServiceScopeFactory _scopeFactory;
    private readonly IBinanceRestClient _binance;
    private readonly BinanceOptions _options;
    private readonly ILogger<MarketDataCollectorService> _logger;

    public MarketDataCollectorService(
        IServiceScopeFactory scopeFactory,
        IBinanceRestClient binance,
        IOptions<BinanceOptions> options,
        ILogger<MarketDataCollectorService> logger)
    {
        _scopeFactory = scopeFactory;
        _binance = binance;
        _options = options.Value;
        _logger = logger;
    }

    public async Task CollectCandlesAsync(IReadOnlyList<string> symbols, CancellationToken ct)
    {
        foreach (var interval in new[] { "1m", "5m", "15m", "1h" })
        {
            await Parallel.ForEachAsync(symbols, new ParallelOptions
            {
                MaxDegreeOfParallelism = _options.MaxConcurrentRest,
                CancellationToken = ct
            }, async (symbol, token) =>
            {
                try
                {
                    var bars = await _binance.GetKlinesAsync(symbol, interval, _options.KlineLimit, token);
                    await UpsertCandlesAsync(bars, token);
                }
                catch (Exception ex)
                {
                    _logger.LogDebug(ex, "Candle collect failed {Symbol} {Interval}", symbol, interval);
                }
            });
        }
    }

    public async Task CollectOpenInterestAsync(IReadOnlyList<string> symbols, CancellationToken ct)
    {
        await Parallel.ForEachAsync(symbols, new ParallelOptions
        {
            MaxDegreeOfParallelism = _options.MaxConcurrentRest,
            CancellationToken = ct
        }, async (symbol, token) =>
        {
            try
            {
                var oi = await _binance.GetOpenInterestAsync(symbol, token);
                if (oi is null)
                {
                    return;
                }

                using var scope = _scopeFactory.CreateScope();
                var db = scope.ServiceProvider.GetRequiredService<RadarDbContext>();
                db.OpenInterestSnapshots.Add(oi);
                await db.SaveChangesAsync(token);
            }
            catch (Exception ex)
            {
                _logger.LogDebug(ex, "OI collect failed {Symbol}", symbol);
            }
        });
    }

    public async Task CollectFundingAsync(IReadOnlyList<string> symbols, CancellationToken ct)
    {
        await Parallel.ForEachAsync(symbols, new ParallelOptions
        {
            MaxDegreeOfParallelism = _options.MaxConcurrentRest,
            CancellationToken = ct
        }, async (symbol, token) =>
        {
            try
            {
                var funding = await _binance.GetLatestFundingAsync(symbol, token);
                if (funding is null)
                {
                    return;
                }

                using var scope = _scopeFactory.CreateScope();
                var db = scope.ServiceProvider.GetRequiredService<RadarDbContext>();
                var exists = await db.FundingRates.AnyAsync(
                    x => x.Symbol == funding.Symbol && x.FundingTime == funding.FundingTime,
                    token);
                if (!exists)
                {
                    db.FundingRates.Add(funding);
                    await db.SaveChangesAsync(token);
                }
            }
            catch (Exception ex)
            {
                _logger.LogDebug(ex, "Funding collect failed {Symbol}", symbol);
            }
        });
    }

    public async Task CollectPositioningAsync(IReadOnlyList<string> symbols, CancellationToken ct)
    {
        var take = Math.Clamp(_options.PositioningTopSymbols, 20, 200);
        var prioritized = symbols.Take(take).ToList();
        await Parallel.ForEachAsync(prioritized, new ParallelOptions
        {
            MaxDegreeOfParallelism = Math.Min(4, _options.MaxConcurrentRest),
            CancellationToken = ct
        }, async (symbol, token) =>
        {
            try
            {
                var snap = await _binance.GetPositioningAsync(symbol, token);
                if (snap is null)
                {
                    return;
                }

                using var scope = _scopeFactory.CreateScope();
                var db = scope.ServiceProvider.GetRequiredService<RadarDbContext>();
                db.PositioningSnapshots.Add(snap);
                await db.SaveChangesAsync(token);
            }
            catch (Exception ex)
            {
                _logger.LogDebug(ex, "Positioning collect failed {Symbol}", symbol);
            }
        });
    }

    private async Task UpsertCandlesAsync(IReadOnlyList<CandleBar> bars, CancellationToken ct)
    {
        if (bars.Count == 0)
        {
            return;
        }

        using var scope = _scopeFactory.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<RadarDbContext>();
        var symbol = bars[0].Symbol;
        var interval = bars[0].Interval;
        var times = bars.Select(b => b.OpenTime).ToList();

        var existing = await db.Candles
            .Where(c => c.Symbol == symbol && c.Interval == interval && times.Contains(c.OpenTime))
            .ToDictionaryAsync(c => c.OpenTime, ct);

        foreach (var bar in bars)
        {
            if (existing.TryGetValue(bar.OpenTime, out var row))
            {
                row.CloseTime = bar.CloseTime;
                row.Open = bar.Open;
                row.High = bar.High;
                row.Low = bar.Low;
                row.Close = bar.Close;
                row.Volume = bar.Volume;
                row.QuoteVolume = bar.QuoteVolume;
                row.TradeCount = bar.TradeCount;
                row.TakerBuyVolume = bar.TakerBuyVolume;
                row.TakerBuyQuoteVolume = bar.TakerBuyQuoteVolume;
                row.IsClosed = bar.IsClosed;
            }
            else
            {
                db.Candles.Add(bar);
            }
        }

        await db.SaveChangesAsync(ct);
    }
}

using System.Globalization;
using Biboot.Radar.Domain.Entities;
using Biboot.Radar.Domain.Options;
using Biboot.Radar.Infrastructure.Binance;
using Biboot.Radar.Infrastructure.Persistence;
using Biboot.Radar.Infrastructure.Redis;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace Biboot.Radar.Infrastructure.Services;

public interface IUniverseFilterService
{
    Task<IReadOnlyList<SymbolUniverseEntry>> RefreshAsync(CancellationToken ct);
}

public sealed class UniverseFilterService : IUniverseFilterService
{
    private readonly IBinanceRestClient _binance;
    private readonly RadarDbContext _db;
    private readonly IRadarCache _cache;
    private readonly RadarOptions _radar;
    private readonly BinanceOptions _binanceOptions;
    private readonly ILogger<UniverseFilterService> _logger;

    public UniverseFilterService(
        IBinanceRestClient binance,
        RadarDbContext db,
        IRadarCache cache,
        IOptions<RadarOptions> radar,
        IOptions<BinanceOptions> binanceOptions,
        ILogger<UniverseFilterService> logger)
    {
        _binance = binance;
        _db = db;
        _cache = cache;
        _radar = radar.Value;
        _binanceOptions = binanceOptions.Value;
        _logger = logger;
    }

    public async Task<IReadOnlyList<SymbolUniverseEntry>> RefreshAsync(CancellationToken ct)
    {
        var filter = _radar.Universe;
        var symbols = await _binance.GetUsdtPerpetualsAsync(ct);
        var tickers = (await _binance.Get24hTickersAsync(ct))
            .ToDictionary(t => t.Symbol, StringComparer.OrdinalIgnoreCase);

        var excluded = new HashSet<string>(
            filter.ExcludeSymbols ?? [],
            StringComparer.OrdinalIgnoreCase);

        var candidates = symbols
            .Where(s =>
                string.Equals(s.QuoteAsset, filter.QuoteAsset, StringComparison.OrdinalIgnoreCase) &&
                string.Equals(s.ContractType, filter.ContractType, StringComparison.OrdinalIgnoreCase) &&
                string.Equals(s.Status, filter.TradingStatus, StringComparison.OrdinalIgnoreCase))
            .Where(s => !excluded.Contains(s.Symbol))
            .Where(s =>
            {
                if (filter.IncludeAllUsdtPerpetuals)
                {
                    return true;
                }

                if (!tickers.TryGetValue(s.Symbol, out var ticker))
                {
                    return false;
                }

                var vol24h = Parse(ticker.QuoteVolume);
                if (vol24h < filter.MinQuoteVolume24hUsd)
                {
                    return false;
                }

                if (filter.MaxQuoteVolume24hUsd > 0 && vol24h > filter.MaxQuoteVolume24hUsd)
                {
                    return false;
                }

                return true;
            })
            .OrderByDescending(s => tickers.TryGetValue(s.Symbol, out var t) ? Parse(t.QuoteVolume) : 0m)
            .ToList();

        List<SymbolUniverseEntry> entries;
        if (filter.IncludeAllUsdtPerpetuals)
        {
            // Fast path: no per-symbol depth calls — include every TRADING USDT perpetual.
            entries = candidates.Select(exchange =>
            {
                tickers.TryGetValue(exchange.Symbol, out var ticker);
                return new SymbolUniverseEntry
                {
                    Symbol = exchange.Symbol,
                    BaseAsset = exchange.BaseAsset,
                    QuoteAsset = exchange.QuoteAsset,
                    ContractType = exchange.ContractType,
                    Status = exchange.Status,
                    QuoteVolume24h = ticker is null ? 0m : Parse(ticker.QuoteVolume),
                    LastPrice = ticker is null ? 0m : Parse(ticker.LastPrice),
                    SpreadPercent = 0m,
                    Volume1mUsd = 0m,
                    IsTradable = true,
                    UpdatedAt = DateTimeOffset.UtcNow
                };
            }).ToList();
        }
        else
        {
            entries = await BuildFilteredEntriesAsync(candidates, symbols, tickers, filter, ct);
        }

        var maxWatch = filter.MaxWatchSymbols <= 0 ? int.MaxValue : Math.Max(10, filter.MaxWatchSymbols);
        var ordered = entries
            .OrderByDescending(e => e.IsTradable)
            .ThenByDescending(e => e.QuoteVolume24h)
            .ToList();

        var watchSet = ordered
            .Where(e => e.IsTradable)
            .Take(maxWatch)
            .Select(e => e.Symbol)
            .ToHashSet(StringComparer.OrdinalIgnoreCase);

        foreach (var entry in ordered)
        {
            if (entry.IsTradable && !watchSet.Contains(entry.Symbol))
            {
                entry.IsTradable = false;
            }
        }

        await UpsertUniverseAsync(ordered, ct);
        var watched = ordered.Where(e => e.IsTradable).ToList();
        await _cache.SetUniverseAsync(watched, ct);

        _logger.LogInformation(
            "Universe refreshed: {Total} checked, {Tradable} watched (includeAll={IncludeAll})",
            ordered.Count,
            watched.Count,
            filter.IncludeAllUsdtPerpetuals);

        return watched;
    }

    private async Task<List<SymbolUniverseEntry>> BuildFilteredEntriesAsync(
        List<ExchangeSymbol> candidates,
        IReadOnlyList<ExchangeSymbol> symbols,
        Dictionary<string, Ticker24h> tickers,
        UniverseFilterOptions filter,
        CancellationToken ct)
    {
        var gate = new SemaphoreSlim(_binanceOptions.MaxConcurrentRest);
        var entries = new List<SymbolUniverseEntry>();
        var exchangeBySymbol = symbols.ToDictionary(x => x.Symbol, StringComparer.OrdinalIgnoreCase);

        await Parallel.ForEachAsync(candidates.Select(c => c.Symbol), new ParallelOptions
        {
            MaxDegreeOfParallelism = _binanceOptions.MaxConcurrentRest,
            CancellationToken = ct
        }, async (symbol, token) =>
        {
            await gate.WaitAsync(token);
            try
            {
                if (!tickers.TryGetValue(symbol, out var ticker) ||
                    !exchangeBySymbol.TryGetValue(symbol, out var exchange))
                {
                    return;
                }

                var depth = await _binance.GetDepthAsync(symbol, token);
                var klines = await _binance.GetKlinesAsync(symbol, "1m", 2, token);
                var last1m = klines.LastOrDefault();
                var spread = ComputeSpreadPercent(depth);
                var volume1m = last1m?.QuoteVolume ?? 0m;
                var tradable =
                    spread <= filter.MaxSpreadPercent &&
                    volume1m >= filter.MinVolume1mUsd;

                var entry = new SymbolUniverseEntry
                {
                    Symbol = symbol,
                    BaseAsset = exchange.BaseAsset,
                    QuoteAsset = exchange.QuoteAsset,
                    ContractType = exchange.ContractType,
                    Status = exchange.Status,
                    QuoteVolume24h = Parse(ticker.QuoteVolume),
                    LastPrice = Parse(ticker.LastPrice),
                    SpreadPercent = spread,
                    Volume1mUsd = volume1m,
                    IsTradable = tradable,
                    UpdatedAt = DateTimeOffset.UtcNow
                };

                lock (entries)
                {
                    entries.Add(entry);
                }
            }
            finally
            {
                gate.Release();
            }
        });

        return entries;
    }

    private async Task UpsertUniverseAsync(List<SymbolUniverseEntry> entries, CancellationToken ct)
    {
        var existing = await _db.SymbolUniverse.ToDictionaryAsync(x => x.Symbol, ct);
        foreach (var entry in entries)
        {
            if (existing.TryGetValue(entry.Symbol, out var row))
            {
                row.BaseAsset = entry.BaseAsset;
                row.QuoteAsset = entry.QuoteAsset;
                row.ContractType = entry.ContractType;
                row.Status = entry.Status;
                row.QuoteVolume24h = entry.QuoteVolume24h;
                row.LastPrice = entry.LastPrice;
                row.SpreadPercent = entry.SpreadPercent;
                row.Volume1mUsd = entry.Volume1mUsd;
                row.IsTradable = entry.IsTradable;
                row.UpdatedAt = entry.UpdatedAt;
            }
            else
            {
                _db.SymbolUniverse.Add(entry);
            }
        }

        var keep = entries.Select(e => e.Symbol).ToHashSet(StringComparer.OrdinalIgnoreCase);
        foreach (var row in existing.Values.Where(r => !keep.Contains(r.Symbol)))
        {
            row.IsTradable = false;
            row.UpdatedAt = DateTimeOffset.UtcNow;
        }

        await _db.SaveChangesAsync(ct);
    }

    private static decimal ComputeSpreadPercent(OrderBookDepth? depth)
    {
        if (depth?.Bids is not { Count: > 0 } || depth.Asks is not { Count: > 0 })
        {
            return 999m;
        }

        var bid = Parse(depth.Bids[0][0]);
        var ask = Parse(depth.Asks[0][0]);
        if (bid <= 0 || ask <= 0)
        {
            return 999m;
        }

        var mid = (bid + ask) / 2m;
        return (ask - bid) / mid * 100m;
    }

    private static decimal Parse(string value) =>
        decimal.Parse(string.IsNullOrWhiteSpace(value) ? "0" : value, CultureInfo.InvariantCulture);
}

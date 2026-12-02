using System.Globalization;
using System.Net.Http.Json;
using System.Text.Json;
using Biboot.Radar.Domain.Entities;
using Biboot.Radar.Domain.Options;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace Biboot.Radar.Infrastructure.Binance;

public interface IBinanceRestClient
{
    Task<IReadOnlyList<ExchangeSymbol>> GetUsdtPerpetualsAsync(CancellationToken ct);
    Task<IReadOnlyList<Ticker24h>> Get24hTickersAsync(CancellationToken ct);
    Task<OrderBookDepth?> GetDepthAsync(string symbol, CancellationToken ct);
    Task<IReadOnlyList<CandleBar>> GetKlinesAsync(string symbol, string interval, int limit, CancellationToken ct);
    Task<IReadOnlyList<CandleBar>> GetKlinesRangeAsync(
        string symbol,
        string interval,
        DateTimeOffset start,
        DateTimeOffset end,
        CancellationToken ct);
    Task<IReadOnlyList<OpenInterestSnapshot>> GetOpenInterestHistoryAsync(
        string symbol,
        string period,
        DateTimeOffset start,
        DateTimeOffset end,
        CancellationToken ct);
    Task<OpenInterestSnapshot?> GetOpenInterestAsync(string symbol, CancellationToken ct);
    Task<FundingRateSnapshot?> GetLatestFundingAsync(string symbol, CancellationToken ct);
    Task<PositioningSnapshot?> GetPositioningAsync(string symbol, CancellationToken ct);
}

public sealed class BinanceRestClient : IBinanceRestClient
{
    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        PropertyNameCaseInsensitive = true
    };

    private readonly HttpClient _http;
    private readonly BinanceOptions _options;
    private readonly ILogger<BinanceRestClient> _logger;

    public BinanceRestClient(HttpClient http, IOptions<BinanceOptions> options, ILogger<BinanceRestClient> logger)
    {
        _http = http;
        _options = options.Value;
        _logger = logger;
        _http.BaseAddress = new Uri(_options.RestBaseUrl.TrimEnd('/') + "/");
        if (!string.IsNullOrWhiteSpace(_options.ApiKey))
        {
            _http.DefaultRequestHeaders.TryAddWithoutValidation("X-MBX-APIKEY", _options.ApiKey);
        }
    }

    public async Task<IReadOnlyList<ExchangeSymbol>> GetUsdtPerpetualsAsync(CancellationToken ct)
    {
        var info = await _http.GetFromJsonAsync<ExchangeInfoResponse>("fapi/v1/exchangeInfo", JsonOptions, ct)
                   ?? new ExchangeInfoResponse();

        return info.Symbols
            .Where(s =>
                string.Equals(s.QuoteAsset, "USDT", StringComparison.OrdinalIgnoreCase) &&
                string.Equals(s.ContractType, "PERPETUAL", StringComparison.OrdinalIgnoreCase) &&
                string.Equals(s.Status, "TRADING", StringComparison.OrdinalIgnoreCase))
            .ToList();
    }

    public async Task<IReadOnlyList<Ticker24h>> Get24hTickersAsync(CancellationToken ct)
    {
        var tickers = await _http.GetFromJsonAsync<List<Ticker24h>>("fapi/v1/ticker/24hr", JsonOptions, ct);
        return tickers ?? [];
    }

    public async Task<OrderBookDepth?> GetDepthAsync(string symbol, CancellationToken ct)
    {
        try
        {
            return await _http.GetFromJsonAsync<OrderBookDepth>(
                $"fapi/v1/depth?symbol={symbol}&limit={_options.DepthLimit}",
                JsonOptions,
                ct);
        }
        catch (Exception ex)
        {
            _logger.LogDebug(ex, "Depth fetch failed for {Symbol}", symbol);
            return null;
        }
    }

    public async Task<IReadOnlyList<CandleBar>> GetKlinesAsync(string symbol, string interval, int limit, CancellationToken ct)
    {
        using var response = await _http.GetAsync($"fapi/v1/klines?symbol={symbol}&interval={interval}&limit={limit}", ct);
        response.EnsureSuccessStatusCode();
        return await ParseKlinesAsync(symbol, interval, response, ct);
    }

    public async Task<IReadOnlyList<CandleBar>> GetKlinesRangeAsync(
        string symbol,
        string interval,
        DateTimeOffset start,
        DateTimeOffset end,
        CancellationToken ct)
    {
        var stepMs = IntervalToMs(interval);
        var cursor = start.ToUnixTimeMilliseconds();
        var endMs = end.ToUnixTimeMilliseconds();
        var all = new List<CandleBar>();

        while (cursor < endMs)
        {
            ct.ThrowIfCancellationRequested();
            using var response = await _http.GetAsync(
                $"fapi/v1/klines?symbol={symbol}&interval={interval}&startTime={cursor}&endTime={endMs}&limit=1500",
                ct);
            if ((int)response.StatusCode is 418 or 429)
            {
                await Task.Delay(TimeSpan.FromSeconds(8), ct);
                continue;
            }

            if (!response.IsSuccessStatusCode)
            {
                break;
            }

            var chunk = await ParseKlinesAsync(symbol, interval, response, ct);
            if (chunk.Count == 0)
            {
                break;
            }

            all.AddRange(chunk);
            var last = chunk[^1].OpenTime.ToUnixTimeMilliseconds();
            var next = last + stepMs;
            if (next <= cursor)
            {
                break;
            }

            cursor = next;
            if (chunk.Count < 1500)
            {
                break;
            }

            await Task.Delay(120, ct);
        }

        return all
            .GroupBy(c => c.OpenTime)
            .Select(g => g.First())
            .OrderBy(c => c.OpenTime)
            .ToList();
    }

    public async Task<IReadOnlyList<OpenInterestSnapshot>> GetOpenInterestHistoryAsync(
        string symbol,
        string period,
        DateTimeOffset start,
        DateTimeOffset end,
        CancellationToken ct)
    {
        var periodMs = IntervalToMs(period);
        var minStart = end - TimeSpan.FromDays(29);
        var cursor = Math.Max(start.ToUnixTimeMilliseconds(), minStart.ToUnixTimeMilliseconds());
        var endMs = end.ToUnixTimeMilliseconds();
        var all = new List<OpenInterestSnapshot>();

        while (cursor < endMs)
        {
            ct.ThrowIfCancellationRequested();
            var chunkEnd = Math.Min(cursor + periodMs * 480, endMs);
            using var response = await _http.GetAsync(
                $"futures/data/openInterestHist?symbol={symbol}&period={period}&startTime={cursor}&endTime={chunkEnd}&limit=500",
                ct);
            if ((int)response.StatusCode is 400 or 404)
            {
                cursor = chunkEnd + periodMs;
                continue;
            }

            if ((int)response.StatusCode is 418 or 429)
            {
                await Task.Delay(TimeSpan.FromSeconds(8), ct);
                continue;
            }

            if (!response.IsSuccessStatusCode)
            {
                break;
            }

            var rows = await response.Content.ReadFromJsonAsync<List<OpenInterestHistResponse>>(JsonOptions, ct)
                       ?? [];
            if (rows.Count == 0)
            {
                cursor = chunkEnd + periodMs;
                await Task.Delay(100, ct);
                continue;
            }

            foreach (var row in rows)
            {
                all.Add(new OpenInterestSnapshot
                {
                    Symbol = symbol,
                    OpenInterest = Parse(row.SumOpenInterest),
                    CapturedAt = DateTimeOffset.FromUnixTimeMilliseconds(row.Timestamp)
                });
            }

            var last = rows[^1].Timestamp;
            var next = last + periodMs;
            if (next <= cursor)
            {
                break;
            }

            cursor = next;
            if (rows.Count < 500 && chunkEnd >= endMs)
            {
                break;
            }

            await Task.Delay(100, ct);
        }

        return all
            .GroupBy(x => x.CapturedAt)
            .Select(g => g.First())
            .OrderBy(x => x.CapturedAt)
            .ToList();
    }

    private async Task<List<CandleBar>> ParseKlinesAsync(
        string symbol,
        string interval,
        HttpResponseMessage response,
        CancellationToken ct)
    {
        await using var stream = await response.Content.ReadAsStreamAsync(ct);
        var raw = await JsonSerializer.DeserializeAsync<List<List<JsonElement>>>(stream, JsonOptions, ct) ?? [];
        var now = DateTimeOffset.UtcNow;
        var bars = new List<CandleBar>(raw.Count);
        foreach (var row in raw)
        {
            if (row.Count < 11)
            {
                continue;
            }

            var openTime = DateTimeOffset.FromUnixTimeMilliseconds(row[0].GetInt64());
            var closeTime = DateTimeOffset.FromUnixTimeMilliseconds(row[6].GetInt64());
            bars.Add(new CandleBar
            {
                Symbol = symbol,
                Interval = interval,
                OpenTime = openTime,
                CloseTime = closeTime,
                Open = Parse(row[1]),
                High = Parse(row[2]),
                Low = Parse(row[3]),
                Close = Parse(row[4]),
                Volume = Parse(row[5]),
                QuoteVolume = Parse(row[7]),
                TradeCount = row[8].GetInt32(),
                TakerBuyVolume = Parse(row[9]),
                TakerBuyQuoteVolume = Parse(row[10]),
                IsClosed = closeTime < now
            });
        }

        return bars;
    }

    public async Task<PositioningSnapshot?> GetPositioningAsync(string symbol, CancellationToken ct)
    {
        try
        {
            var globalTask = _http.GetFromJsonAsync<List<LongShortRatioResponse>>(
                $"futures/data/globalLongShortAccountRatio?symbol={symbol}&period=5m&limit=1",
                JsonOptions,
                ct);
            var topAccTask = _http.GetFromJsonAsync<List<LongShortRatioResponse>>(
                $"futures/data/topLongShortAccountRatio?symbol={symbol}&period=5m&limit=1",
                JsonOptions,
                ct);
            var topPosTask = _http.GetFromJsonAsync<List<LongShortRatioResponse>>(
                $"futures/data/topLongShortPositionRatio?symbol={symbol}&period=5m&limit=1",
                JsonOptions,
                ct);
            var takerTask = _http.GetFromJsonAsync<List<TakerLongShortRatioResponse>>(
                $"futures/data/takerlongshortRatio?symbol={symbol}&period=5m&limit=1",
                JsonOptions,
                ct);

            await Task.WhenAll(globalTask, topAccTask, topPosTask, takerTask);

            var global = (await globalTask)?.LastOrDefault();
            var topAcc = (await topAccTask)?.LastOrDefault();
            var topPos = (await topPosTask)?.LastOrDefault();
            var taker = (await takerTask)?.LastOrDefault();
            if (global is null && topAcc is null && topPos is null && taker is null)
            {
                return null;
            }

            return new PositioningSnapshot
            {
                Symbol = symbol,
                GlobalLongAccount = Parse(global?.LongAccount ?? "0"),
                GlobalShortAccount = Parse(global?.ShortAccount ?? "0"),
                GlobalLongShortRatio = Parse(global?.LongShortRatio ?? "0"),
                TopTraderLongShortRatio = Parse(topAcc?.LongShortRatio ?? "0"),
                TopTraderPositionRatio = Parse(topPos?.LongShortRatio ?? "0"),
                TakerBuySellRatio = Parse(taker?.BuySellRatio ?? "0"),
                CapturedAt = DateTimeOffset.UtcNow
            };
        }
        catch (Exception ex)
        {
            _logger.LogDebug(ex, "Positioning fetch failed for {Symbol}", symbol);
            return null;
        }
    }

    private static long IntervalToMs(string interval) => interval switch
    {
        "1m" => 60_000,
        "3m" => 180_000,
        "5m" => 300_000,
        "15m" => 900_000,
        "1h" => 3_600_000,
        _ => 300_000
    };

    public async Task<OpenInterestSnapshot?> GetOpenInterestAsync(string symbol, CancellationToken ct)
    {
        try
        {
            var oi = await _http.GetFromJsonAsync<OpenInterestResponse>(
                $"fapi/v1/openInterest?symbol={symbol}",
                JsonOptions,
                ct);
            if (oi is null)
            {
                return null;
            }

            return new OpenInterestSnapshot
            {
                Symbol = symbol,
                OpenInterest = Parse(oi.OpenInterest),
                CapturedAt = oi.Time > 0
                    ? DateTimeOffset.FromUnixTimeMilliseconds(oi.Time)
                    : DateTimeOffset.UtcNow
            };
        }
        catch (Exception ex)
        {
            _logger.LogDebug(ex, "OI fetch failed for {Symbol}", symbol);
            return null;
        }
    }

    public async Task<FundingRateSnapshot?> GetLatestFundingAsync(string symbol, CancellationToken ct)
    {
        try
        {
            var list = await _http.GetFromJsonAsync<List<FundingRateResponse>>(
                $"fapi/v1/fundingRate?symbol={symbol}&limit=1",
                JsonOptions,
                ct);
            var item = list?.LastOrDefault();
            if (item is null)
            {
                return null;
            }

            return new FundingRateSnapshot
            {
                Symbol = symbol,
                FundingRate = Parse(item.FundingRate),
                FundingTime = DateTimeOffset.FromUnixTimeMilliseconds(item.FundingTime),
                CapturedAt = DateTimeOffset.UtcNow
            };
        }
        catch (Exception ex)
        {
            _logger.LogDebug(ex, "Funding fetch failed for {Symbol}", symbol);
            return null;
        }
    }

    private static decimal Parse(JsonElement element) =>
        decimal.Parse(element.GetString() ?? "0", CultureInfo.InvariantCulture);

    private static decimal Parse(string value) =>
        decimal.Parse(string.IsNullOrWhiteSpace(value) ? "0" : value, CultureInfo.InvariantCulture);
}

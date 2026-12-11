using System.Globalization;
using System.Net.Http.Json;
using System.Text.Json;
using Biboot.Radar.Domain.Entities;
using Biboot.Radar.Domain.Indicators;
using Biboot.Radar.Infrastructure.Binance;
using Microsoft.Extensions.Logging;

namespace Biboot.Radar.Infrastructure.Services;

public sealed class CoinLabReport
{
    public string Symbol { get; init; } = "";
    public DateTimeOffset AnalyzedAt { get; init; }
    public string? Error { get; init; }
    public CoinLabOverview? Overview { get; init; }
    public CoinLabVolumeProfile? VolumeProfile24h { get; init; }
    public CoinLabVolumeProfile? VolumeProfile72h { get; init; }
    public CoinLabMaBundle? MovingAverages { get; init; }
    public CoinLabScenarios? Scenarios { get; init; }
    public CoinLabLiquidity? Liquidity { get; init; }
    public CoinLabMomentum? Momentum { get; init; }
    public CoinLabFlow? Flow { get; init; }
    public CoinLabStrategyGates? StrategyGates { get; init; }
    public IReadOnlyList<string> Reading { get; init; } = [];
    public IReadOnlyList<CoinLabBarPoint> Sparkline { get; init; } = [];
    public IReadOnlyList<CoinLabCandle> Candles15m { get; init; } = [];
    public IReadOnlyList<CoinLabCandle> Candles1h { get; init; } = [];
}

public sealed class CoinLabOverview
{
    public decimal LastPrice { get; init; }
    public decimal Change24hPercent { get; init; }
    public decimal High24h { get; init; }
    public decimal Low24h { get; init; }
    public decimal QuoteVolume24h { get; init; }
    public long Trades24h { get; init; }
    public decimal? MarkPrice { get; init; }
    public decimal? IndexPrice { get; init; }
    public decimal? LastFundingRate { get; init; }
    public decimal? OpenInterest { get; init; }
}

public sealed class CoinLabVolumeProfile
{
    public string Label { get; init; } = "";
    public decimal Poc { get; init; }
    public decimal Val { get; init; }
    public decimal Vah { get; init; }
    public decimal RangeLow { get; init; }
    public decimal RangeHigh { get; init; }
    public decimal VaWidthPercent { get; init; }
    public decimal PriceVsPocPercent { get; init; }
    public string Location { get; init; } = "";
    public decimal TakerBuyPercent { get; init; }
    public IReadOnlyList<CoinLabVolNode> TopNodes { get; init; } = [];
    public IReadOnlyList<CoinLabProfileBin> Bins { get; init; } = [];
}

public sealed class CoinLabVolNode
{
    public decimal Price { get; init; }
    public decimal VolumePercent { get; init; }
    public decimal TakerBuyPercent { get; init; }
}

public sealed class CoinLabProfileBin
{
    public decimal Price { get; init; }
    public decimal VolumePercent { get; init; }
    public decimal TakerBuyPercent { get; init; }
    public bool InValueArea { get; init; }
    public bool IsPoc { get; init; }
    public bool IsVal { get; init; }
    public bool IsVah { get; init; }
    public bool IsNow { get; init; }
}

public sealed class CoinLabMaBundle
{
    public decimal Price { get; init; }
    public decimal? Ema20_15m { get; init; }
    public decimal? Ema50_15m { get; init; }
    public decimal? Ema200_15m { get; init; }
    public decimal? Ema20_1h { get; init; }
    public decimal? Ema50_1h { get; init; }
    public decimal? Ema200_1h { get; init; }
    public decimal? Rsi14_15m { get; init; }
    public decimal? Rsi14_1h { get; init; }
    public decimal? Macd_15m { get; init; }
    public decimal? MacdSignal_15m { get; init; }
    public decimal? MacdHist_15m { get; init; }
    public decimal? Macd_1h { get; init; }
    public decimal? MacdSignal_1h { get; init; }
    public decimal? MacdHist_1h { get; init; }
    public decimal? Adx14_15m { get; init; }
    public decimal? PlusDi_15m { get; init; }
    public decimal? MinusDi_15m { get; init; }
    public decimal? Adx14_1h { get; init; }
    public decimal? PlusDi_1h { get; init; }
    public decimal? MinusDi_1h { get; init; }
    public bool? MacdBullCross_15m { get; init; }
    public bool? MacdBearCross_15m { get; init; }
    public bool? MacdBullCross_1h { get; init; }
    public bool? MacdBearCross_1h { get; init; }
    public bool? BuyVolumeRising_15m { get; init; }
    public bool? SellVolumeRising_15m { get; init; }
    public bool? BuyVolumeRising_1h { get; init; }
    public bool? SellVolumeRising_1h { get; init; }
    public decimal? Volume_15m { get; init; }
    public decimal? VolumeMa20_15m { get; init; }
    public decimal? VolumeRatio_15m { get; init; }
    public decimal? Volume_1h { get; init; }
    public decimal? VolumeMa20_1h { get; init; }
    public decimal? VolumeRatio_1h { get; init; }
    public string Trend15m { get; init; } = "neutral";
    public string Trend1h { get; init; } = "neutral";
    public string Rsi15mLabel { get; init; } = "n/a";
    public string Rsi1hLabel { get; init; } = "n/a";
    public string Macd15mLabel { get; init; } = "n/a";
    public string Macd1hLabel { get; init; } = "n/a";
    public string Adx15mLabel { get; init; } = "n/a";
    public string Adx1hLabel { get; init; } = "n/a";
    public string Volume15mLabel { get; init; } = "n/a";
    public string Volume1hLabel { get; init; } = "n/a";
    public IReadOnlyList<string> Notes { get; init; } = [];
}

public sealed class CoinLabLiquidity
{
    public decimal SpreadPercent { get; init; }
    public decimal BidNotional { get; init; }
    public decimal AskNotional { get; init; }
    public decimal ImbalancePercent { get; init; }
    public string Quality { get; init; } = "unknown";
    public decimal QuoteVolume24h { get; init; }
    public string VolumeTier { get; init; } = "unknown";
}

public sealed class CoinLabMomentum
{
    public decimal Change1hPercent { get; init; }
    public decimal Change4hPercent { get; init; }
    public decimal Change24hPercent { get; init; }
    public decimal Change72hPercent { get; init; }
    public decimal PumpToPeak24hPercent { get; init; }
    public decimal FromPeakPercent { get; init; }
    public decimal PeakPrice { get; init; }
    public DateTimeOffset? PeakAt { get; init; }
    public decimal TroughPrice { get; init; }
    public DateTimeOffset? TroughAt { get; init; }
}

public sealed class CoinLabFlow
{
    public decimal TakerBuyPercent4h { get; init; }
    public decimal VolumeRatio4hVsPrior { get; init; }
    public decimal QuoteVolume4h { get; init; }
}

public sealed class CoinLabStrategyGates
{
    public bool PumpFadeArmed { get; init; }
    public string PumpFadeNote { get; init; } = "";
    public bool NearPeak { get; init; }
    public string FibFadeNote { get; init; } = "";
}

public sealed class CoinLabScenarioCheck
{
    public string Id { get; init; } = "";
    public string Label { get; init; } = "";
    public bool Pass { get; init; }
    public string Detail { get; init; } = "";
}

public sealed class CoinLabScenarioSide
{
    public string Bias { get; init; } = "";
    public string Timeframe { get; init; } = "";
    public int Score { get; init; }
    public int MaxScore { get; init; } = 5;
    public bool Confluence { get; init; }
    public string Verdict { get; init; } = "";
    public IReadOnlyList<CoinLabScenarioCheck> Checks { get; init; } = [];
}

public sealed class CoinLabScenarios
{
    public CoinLabScenarioSide Long15m { get; init; } = new() { Bias = "long", Timeframe = "15m" };
    public CoinLabScenarioSide Short15m { get; init; } = new() { Bias = "short", Timeframe = "15m" };
    public CoinLabScenarioSide Long1h { get; init; } = new() { Bias = "long", Timeframe = "1h" };
    public CoinLabScenarioSide Short1h { get; init; } = new() { Bias = "short", Timeframe = "1h" };
    public string PrimaryBias { get; init; } = "neutral";
    public string PrimaryNote { get; init; } = "";
}

public sealed class CoinLabBarPoint
{
    public long T { get; init; }
    public decimal C { get; init; }
}

public sealed class CoinLabCandle
{
    public long T { get; init; }
    public decimal O { get; init; }
    public decimal H { get; init; }
    public decimal L { get; init; }
    public decimal C { get; init; }
    public decimal V { get; init; }
}

public interface ICoinLabAnalysisService
{
    Task<CoinLabReport> AnalyzeAsync(string symbol, CancellationToken ct = default);
    Task<(string Symbol, string Interval, IReadOnlyList<CoinLabCandle> Candles, string? Error)> GetCandlesAsync(
        string symbol,
        string interval,
        int limit = 160,
        CancellationToken ct = default);
}

public sealed class CoinLabAnalysisService : ICoinLabAnalysisService
{
    private static readonly JsonSerializerOptions JsonOptions = new() { PropertyNameCaseInsensitive = true };
    private readonly IBinanceRestClient _binance;
    private readonly IHttpClientFactory _httpFactory;
    private readonly ILogger<CoinLabAnalysisService> _logger;

    public CoinLabAnalysisService(
        IBinanceRestClient binance,
        IHttpClientFactory httpFactory,
        ILogger<CoinLabAnalysisService> logger)
    {
        _binance = binance;
        _httpFactory = httpFactory;
        _logger = logger;
    }

    public async Task<(string Symbol, string Interval, IReadOnlyList<CoinLabCandle> Candles, string? Error)> GetCandlesAsync(
        string symbol,
        string interval,
        int limit = 160,
        CancellationToken ct = default)
    {
        var sym = NormalizeSymbol(symbol);
        if (string.IsNullOrWhiteSpace(sym))
        {
            return (symbol, interval, [], "Invalid symbol");
        }

        var iv = interval is "1h" or "5m" or "1m" ? interval : "15m";
        var n = Math.Clamp(limit, 20, 500);
        try
        {
            var bars = await _binance.GetKlinesAsync(sym, iv, n, ct);
            return (sym, iv, MapCandles(bars), null);
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Coin lab candles failed for {Symbol} {Interval}", sym, iv);
            return (sym, iv, [], ex.Message);
        }
    }

    public async Task<CoinLabReport> AnalyzeAsync(string symbol, CancellationToken ct = default)
    {
        var sym = NormalizeSymbol(symbol);
        if (string.IsNullOrWhiteSpace(sym))
        {
            return new CoinLabReport { Symbol = symbol, AnalyzedAt = DateTimeOffset.UtcNow, Error = "Invalid symbol" };
        }

        try
        {
            var http = _httpFactory.CreateClient(nameof(CoinLabAnalysisService));

            var tickerTask = http.GetFromJsonAsync<JsonElement>($"fapi/v1/ticker/24hr?symbol={sym}", JsonOptions, ct);
            var premTask = http.GetFromJsonAsync<JsonElement>($"fapi/v1/premiumIndex?symbol={sym}", JsonOptions, ct);
            var depthTask = http.GetFromJsonAsync<JsonElement>($"fapi/v1/depth?symbol={sym}&limit=50", JsonOptions, ct);
            var k5Task = _binance.GetKlinesAsync(sym, "5m", 900, ct);
            var k15Task = _binance.GetKlinesAsync(sym, "15m", 500, ct); // enough for EMA200
            var k1hTask = _binance.GetKlinesAsync(sym, "1h", 300, ct);
            var oiTask = _binance.GetOpenInterestAsync(sym, ct);
            var fundTask = _binance.GetLatestFundingAsync(sym, ct);

            await Task.WhenAll(tickerTask, premTask, depthTask, k5Task, k15Task, k1hTask, oiTask, fundTask);

            var ticker = await tickerTask;
            var prem = await premTask;
            var depth = await depthTask;
            var k5 = await k5Task;
            var k15 = await k15Task;
            var k1h = await k1hTask;
            var oi = await oiTask;
            var fund = await fundTask;

            if (k5.Count < 50)
            {
                return new CoinLabReport
                {
                    Symbol = sym,
                    AnalyzedAt = DateTimeOffset.UtcNow,
                    Error = "Not enough candle data (symbol missing or delisted?)"
                };
            }

            var last = k5[^1];
            var price = Dec(ticker, "lastPrice", last.Close);
            var overview = new CoinLabOverview
            {
                LastPrice = price,
                Change24hPercent = Dec(ticker, "priceChangePercent"),
                High24h = Dec(ticker, "highPrice"),
                Low24h = Dec(ticker, "lowPrice"),
                QuoteVolume24h = Dec(ticker, "quoteVolume"),
                Trades24h = (long)Dec(ticker, "count"),
                MarkPrice = DecOpt(prem, "markPrice"),
                IndexPrice = DecOpt(prem, "indexPrice"),
                LastFundingRate = fund?.FundingRate ?? DecOpt(prem, "lastFundingRate"),
                OpenInterest = oi?.OpenInterest
            };

            var w24 = TakeLast(k5, 288);
            var w72 = TakeLast(k5, 864);
            var vp24 = BuildProfile("24h", w24, price);
            var vp72 = BuildProfile("72h", w72, price);
            var mas = BuildMas(price, k15, k1h);
            var scenarios = BuildScenarios(mas);
            var liq = BuildLiquidity(overview.QuoteVolume24h, depth, price);
            var mom = BuildMomentum(k5, overview.Change24hPercent);
            var flow = BuildFlow(k5);
            var gates = BuildGates(mom, vp24);
            var reading = BuildReading(overview, vp24, mas, scenarios, liq, mom, flow, gates);
            var spark = k1h.TakeLast(72).Select(c => new CoinLabBarPoint
            {
                T = c.OpenTime.ToUnixTimeMilliseconds(),
                C = c.Close
            }).ToList();
            var candles15 = MapCandles(k15.TakeLast(160));
            var candles1h = MapCandles(k1h.TakeLast(160));

            return new CoinLabReport
            {
                Symbol = sym,
                AnalyzedAt = DateTimeOffset.UtcNow,
                Overview = overview,
                VolumeProfile24h = vp24,
                VolumeProfile72h = vp72,
                MovingAverages = mas,
                Scenarios = scenarios,
                Liquidity = liq,
                Momentum = mom,
                Flow = flow,
                StrategyGates = gates,
                Reading = reading,
                Sparkline = spark,
                Candles15m = candles15,
                Candles1h = candles1h
            };
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Coin lab failed for {Symbol}", sym);
            return new CoinLabReport
            {
                Symbol = sym,
                AnalyzedAt = DateTimeOffset.UtcNow,
                Error = ex.Message
            };
        }
    }

    private static string NormalizeSymbol(string raw)
    {
        var s = (raw ?? "").Trim().ToUpperInvariant().Replace("-", "").Replace("/", "").Replace(" ", "");
        if (string.IsNullOrWhiteSpace(s))
        {
            return "";
        }

        if (!s.EndsWith("USDT", StringComparison.Ordinal))
        {
            s += "USDT";
        }

        return s;
    }

    private static List<CandleBar> TakeLast(IReadOnlyList<CandleBar> bars, int n) =>
        bars.Count <= n ? bars.ToList() : bars.Skip(bars.Count - n).ToList();

    private static List<CoinLabCandle> MapCandles(IEnumerable<CandleBar> bars) =>
        bars.Select(c => new CoinLabCandle
        {
            T = c.OpenTime.ToUnixTimeMilliseconds(),
            O = c.Open,
            H = c.High,
            L = c.Low,
            C = c.Close,
            V = c.QuoteVolume
        }).ToList();

    private static decimal Dec(JsonElement el, string name, decimal fallback = 0m)
    {
        if (el.ValueKind != JsonValueKind.Object || !el.TryGetProperty(name, out var p))
        {
            return fallback;
        }

        if (p.ValueKind == JsonValueKind.Number && p.TryGetDecimal(out var d))
        {
            return d;
        }

        if (p.ValueKind == JsonValueKind.String &&
            decimal.TryParse(p.GetString(), NumberStyles.Float, CultureInfo.InvariantCulture, out var s))
        {
            return s;
        }

        return fallback;
    }

    private static decimal? DecOpt(JsonElement el, string name)
    {
        var v = Dec(el, name, decimal.MinValue);
        return v == decimal.MinValue ? null : v;
    }

    private static CoinLabVolumeProfile? BuildProfile(string label, IReadOnlyList<CandleBar> window, decimal price)
    {
        if (window.Count < 10)
        {
            return null;
        }

        var lo = window.Min(b => b.Low);
        var hi = window.Max(b => b.High);
        if (hi <= lo)
        {
            return null;
        }

        const int bins = 48;
        var step = (hi - lo) / bins;
        var vol = new decimal[bins];
        var buy = new decimal[bins];
        foreach (var b in window)
        {
            var q = b.QuoteVolume;
            var tb = b.TakerBuyQuoteVolume;
            if (q <= 0)
            {
                continue;
            }

            if (b.High <= b.Low)
            {
                var idx = Math.Clamp((int)((b.Close - lo) / step), 0, bins - 1);
                vol[idx] += q;
                buy[idx] += tb;
                continue;
            }

            var br = b.High - b.Low;
            for (var i = 0; i < bins; i++)
            {
                var a = lo + i * step;
                var e = a + step;
                var overlap = Math.Max(0m, Math.Min(b.High, e) - Math.Max(b.Low, a));
                if (overlap <= 0)
                {
                    continue;
                }

                var frac = overlap / br;
                vol[i] += q * frac;
                buy[i] += tb * frac;
            }
        }

        var total = vol.Sum();
        if (total <= 0)
        {
            return null;
        }

        var pocI = 0;
        for (var i = 1; i < bins; i++)
        {
            if (vol[i] > vol[pocI])
            {
                pocI = i;
            }
        }

        var need = 0.70m * total;
        var left = pocI;
        var right = pocI;
        var acc = vol[pocI];
        while (acc < need && (left > 0 || right < bins - 1))
        {
            var addL = left > 0 ? vol[left - 1] : -1m;
            var addR = right < bins - 1 ? vol[right + 1] : -1m;
            if (addR >= addL)
            {
                right++;
                acc += vol[right];
            }
            else
            {
                left--;
                acc += vol[left];
            }
        }

        var poc = lo + (pocI + 0.5m) * step;
        var val = lo + left * step;
        var vah = lo + (right + 1) * step;
        var mid = (lo + hi) / 2m;
        string loc;
        if (price > vah)
        {
            loc = "above_vah";
        }
        else if (price < val)
        {
            loc = "below_val";
        }
        else
        {
            loc = "inside_va";
        }

        var nodes = Enumerable.Range(0, bins)
            .OrderByDescending(i => vol[i])
            .Take(8)
            .Select(i => new CoinLabVolNode
            {
                Price = Math.Round(lo + (i + 0.5m) * step, 6),
                VolumePercent = Math.Round(vol[i] / total * 100m, 2),
                TakerBuyPercent = vol[i] > 0 ? Math.Round(buy[i] / vol[i] * 100m, 1) : 0m
            })
            .ToList();

        var profileBins = new List<CoinLabProfileBin>(bins);
        for (var i = 0; i < bins; i++)
        {
            var midP = lo + (i + 0.5m) * step;
            var buyPct = vol[i] > 0 ? Math.Round(buy[i] / vol[i] * 100m, 1) : 50m;
            profileBins.Add(new CoinLabProfileBin
            {
                Price = Math.Round(midP, 6),
                VolumePercent = Math.Round(vol[i] / total * 100m, 2),
                TakerBuyPercent = buyPct,
                InValueArea = i >= left && i <= right,
                IsPoc = i == pocI,
                IsVal = i == left,
                IsVah = i == right,
                IsNow = Math.Abs(midP - price) <= step * 0.6m
            });
        }

        return new CoinLabVolumeProfile
        {
            Label = label,
            Poc = Math.Round(poc, 6),
            Val = Math.Round(val, 6),
            Vah = Math.Round(vah, 6),
            RangeLow = Math.Round(lo, 6),
            RangeHigh = Math.Round(hi, 6),
            VaWidthPercent = mid > 0 ? Math.Round((vah - val) / mid * 100m, 2) : 0m,
            PriceVsPocPercent = poc > 0 ? Math.Round((price / poc - 1m) * 100m, 2) : 0m,
            Location = loc,
            TakerBuyPercent = Math.Round(buy.Sum() / total * 100m, 1),
            TopNodes = nodes,
            Bins = profileBins
        };
    }

    private static CoinLabMaBundle BuildMas(decimal price, IReadOnlyList<CandleBar> k15, IReadOnlyList<CandleBar> k1h)
    {
        var c15 = k15.Select(x => x.Close).ToList();
        var c1h = k1h.Select(x => x.Close).ToList();
        decimal? Ema(List<decimal> c, int p) =>
            c.Count >= p ? IndicatorCalculator.EmaLast(c, p) : null;

        var e20_15 = Ema(c15, 20);
        var e50_15 = Ema(c15, 50);
        var e200_15 = Ema(c15, 200);
        var e20_1h = Ema(c1h, 20);
        var e50_1h = Ema(c1h, 50);
        var e200_1h = Ema(c1h, 200);
        decimal? Rsi14(List<decimal> c) =>
            c.Count > 14 ? Math.Round(IndicatorCalculator.Rsi(c, 14), 1) : null;
        var rsi15 = Rsi14(c15);
        var rsi1h = Rsi14(c1h);

        static (decimal? Macd, decimal? Signal, decimal? Hist, bool? BullCross, bool? BearCross) Macd129(
            List<decimal> c)
        {
            var p = IndicatorCalculator.MacdLast(c, 12, 26, 9);
            if (p is null)
            {
                return (null, null, null, null, null);
            }

            var bullCross = p.Value.PrevMacd <= p.Value.PrevSignal && p.Value.Macd > p.Value.Signal;
            var bearCross = p.Value.PrevMacd >= p.Value.PrevSignal && p.Value.Macd < p.Value.Signal;
            // Accept held cross state (above/below signal) as scenario alignment.
            var bullOk = bullCross || p.Value.Macd > p.Value.Signal;
            var bearOk = bearCross || p.Value.Macd < p.Value.Signal;
            return (
                Math.Round(p.Value.Macd, 8),
                Math.Round(p.Value.Signal, 8),
                Math.Round(p.Value.Histogram, 8),
                bullOk,
                bearOk);
        }

        var (macd15, macdSig15, macdHist15, macdBull15, macdBear15) = Macd129(c15);
        var (macd1h, macdSig1h, macdHist1h, macdBull1h, macdBear1h) = Macd129(c1h);

        static (decimal? Adx, decimal? PlusDi, decimal? MinusDi) Adx14(IReadOnlyList<CandleBar> k)
        {
            var b = IndicatorCalculator.AdxLast(k, 14);
            if (b is null)
            {
                return (null, null, null);
            }

            return (Math.Round(b.Value.Adx, 1), b.Value.PlusDi, b.Value.MinusDi);
        }

        var (adx15, plusDi15, minusDi15) = Adx14(k15);
        var (adx1h, plusDi1h, minusDi1h) = Adx14(k1h);

        static (bool? BuyRising, bool? SellRising) SideVolumeTrend(IReadOnlyList<CandleBar> k, int window = 4)
        {
            if (k.Count < window * 2)
            {
                return (null, null);
            }

            decimal Buy(CandleBar c) => c.TakerBuyQuoteVolume;
            decimal Sell(CandleBar c) => Math.Max(0m, c.QuoteVolume - c.TakerBuyQuoteVolume);
            var recent = k.TakeLast(window).ToList();
            var prior = k.Skip(Math.Max(0, k.Count - window * 2)).Take(window).ToList();
            var buyRecent = recent.Sum(Buy);
            var buyPrior = prior.Sum(Buy);
            var sellRecent = recent.Sum(Sell);
            var sellPrior = prior.Sum(Sell);
            return (buyRecent > buyPrior, sellRecent > sellPrior);
        }

        var (buyRise15, sellRise15) = SideVolumeTrend(k15);
        var (buyRise1h, sellRise1h) = SideVolumeTrend(k1h);

        static (decimal? Vol, decimal? Ma, decimal? Ratio) VolumeMa20(IReadOnlyList<CandleBar> k)
        {
            if (k.Count == 0)
            {
                return (null, null, null);
            }

            var vols = k.Select(x => x.QuoteVolume).ToList();
            var vol = Math.Round(vols[^1], 2);
            if (vols.Count < 20)
            {
                return (vol, null, null);
            }

            var ma = Math.Round(IndicatorCalculator.Sma(vols, 20), 2);
            var ratio = ma > 0 ? Math.Round(vol / ma, 2) : (decimal?)null;
            return (vol, ma, ratio);
        }

        var (vol15, volMa15, volRatio15) = VolumeMa20(k15);
        var (vol1h, volMa1h, volRatio1h) = VolumeMa20(k1h);

        static string RsiLabel(decimal? rsi) => rsi switch
        {
            null => "n/a",
            >= 70m => "overbought",
            <= 30m => "oversold",
            _ => "neutral"
        };

        static string MacdLabel(decimal? hist) => hist switch
        {
            null => "n/a",
            > 0m => "bullish",
            < 0m => "bearish",
            _ => "flat"
        };

        static string AdxLabel(decimal? adx) => adx switch
        {
            null => "n/a",
            >= 40m => "strong",
            >= 20m => "trending",
            _ => "weak"
        };

        static string VolumeLabel(decimal? ratio) => ratio switch
        {
            null => "n/a",
            >= 2m => "spike",
            > 1m => "above",
            < 1m => "below",
            _ => "flat"
        };

        static string StackTrend(decimal price, decimal? e20, decimal? e50, decimal? e200)
        {
            if (e20 is not { } a || e50 is not { } b)
            {
                return "neutral";
            }

            var bull = price > a && a > b && (e200 is null || b > e200);
            var bear = price < a && a < b && (e200 is null || b < e200);
            return bull ? "bullish" : bear ? "bearish" : "neutral";
        }

        var trend15 = StackTrend(price, e20_15, e50_15, e200_15);
        var trend1h = StackTrend(price, e20_1h, e50_1h, e200_1h);

        var notes = new List<string>();
        void Note(string tf, decimal? e20, decimal? e50, decimal? e200)
        {
            if (e20 is { } v20)
            {
                notes.Add(price >= v20
                    ? $"Price above EMA20 {tf} ({v20.ToString("0.######", CultureInfo.InvariantCulture)})"
                    : $"Price below EMA20 {tf} ({v20.ToString("0.######", CultureInfo.InvariantCulture)})");
            }

            if (e50 is { } v50)
            {
                notes.Add(price >= v50
                    ? $"Price above EMA50 {tf} ({v50.ToString("0.######", CultureInfo.InvariantCulture)})"
                    : $"Price below EMA50 {tf} ({v50.ToString("0.######", CultureInfo.InvariantCulture)})");
            }

            if (e200 is { } v200)
            {
                notes.Add(price >= v200
                    ? $"Price above EMA200 {tf} ({v200.ToString("0.######", CultureInfo.InvariantCulture)})"
                    : $"Price below EMA200 {tf} ({v200.ToString("0.######", CultureInfo.InvariantCulture)})");
            }
        }

        Note("15m", e20_15, e50_15, e200_15);
        Note("1h", e20_1h, e50_1h, e200_1h);
        if (rsi15 is { } r15)
        {
            notes.Add($"RSI(14) 15m = {r15.ToString("0.0", CultureInfo.InvariantCulture)} ({RsiLabel(rsi15)})");
        }

        if (rsi1h is { } r1h)
        {
            notes.Add($"RSI(14) 1h = {r1h.ToString("0.0", CultureInfo.InvariantCulture)} ({RsiLabel(rsi1h)})");
        }

        void NoteMacd(string tf, decimal? macd, decimal? sig, decimal? hist)
        {
            if (macd is not { } m || sig is not { } s || hist is not { } h)
            {
                return;
            }

            notes.Add(
                $"MACD(12,26,9) {tf} = {m.ToString("0.########", CultureInfo.InvariantCulture)} / " +
                $"{s.ToString("0.########", CultureInfo.InvariantCulture)} / " +
                $"hist {h.ToString("0.########", CultureInfo.InvariantCulture)} ({MacdLabel(hist)})");
        }

        NoteMacd("15m", macd15, macdSig15, macdHist15);
        NoteMacd("1h", macd1h, macdSig1h, macdHist1h);

        if (adx15 is { } a15)
        {
            notes.Add(
                $"ADX(14) 15m = {a15.ToString("0.0", CultureInfo.InvariantCulture)} " +
                $"(+DI {plusDi15?.ToString("0.0", CultureInfo.InvariantCulture) ?? "—"} / " +
                $"-DI {minusDi15?.ToString("0.0", CultureInfo.InvariantCulture) ?? "—"} · {AdxLabel(adx15)})");
        }

        if (adx1h is { } a1h)
        {
            notes.Add(
                $"ADX(14) 1h = {a1h.ToString("0.0", CultureInfo.InvariantCulture)} " +
                $"(+DI {plusDi1h?.ToString("0.0", CultureInfo.InvariantCulture) ?? "—"} / " +
                $"-DI {minusDi1h?.ToString("0.0", CultureInfo.InvariantCulture) ?? "—"} · {AdxLabel(adx1h)})");
        }

        if (vol15 is { } v15 && volMa15 is { } vm15 && volRatio15 is { } vr15)
        {
            notes.Add(
                $"Vol+MA20 15m = {v15.ToString("0.##", CultureInfo.InvariantCulture)} / " +
                $"MA {vm15.ToString("0.##", CultureInfo.InvariantCulture)} " +
                $"({vr15.ToString("0.00", CultureInfo.InvariantCulture)}× · {VolumeLabel(volRatio15)})");
        }
        else if (vol15 is { } v15Only)
        {
            notes.Add($"Vol 15m = {v15Only.ToString("0.##", CultureInfo.InvariantCulture)}");
        }

        if (vol1h is { } v1h && volMa1h is { } vm1h && volRatio1h is { } vr1h)
        {
            notes.Add(
                $"Vol+MA20 1h = {v1h.ToString("0.##", CultureInfo.InvariantCulture)} / " +
                $"MA {vm1h.ToString("0.##", CultureInfo.InvariantCulture)} " +
                $"({vr1h.ToString("0.00", CultureInfo.InvariantCulture)}× · {VolumeLabel(volRatio1h)})");
        }
        else if (vol1h is { } v1hOnly)
        {
            notes.Add($"Vol 1h = {v1hOnly.ToString("0.##", CultureInfo.InvariantCulture)}");
        }

        return new CoinLabMaBundle
        {
            Price = price,
            Ema20_15m = e20_15,
            Ema50_15m = e50_15,
            Ema200_15m = e200_15,
            Ema20_1h = e20_1h,
            Ema50_1h = e50_1h,
            Ema200_1h = e200_1h,
            Rsi14_15m = rsi15,
            Rsi14_1h = rsi1h,
            Macd_15m = macd15,
            MacdSignal_15m = macdSig15,
            MacdHist_15m = macdHist15,
            Macd_1h = macd1h,
            MacdSignal_1h = macdSig1h,
            MacdHist_1h = macdHist1h,
            Adx14_15m = adx15,
            PlusDi_15m = plusDi15,
            MinusDi_15m = minusDi15,
            Adx14_1h = adx1h,
            PlusDi_1h = plusDi1h,
            MinusDi_1h = minusDi1h,
            MacdBullCross_15m = macdBull15,
            MacdBearCross_15m = macdBear15,
            MacdBullCross_1h = macdBull1h,
            MacdBearCross_1h = macdBear1h,
            BuyVolumeRising_15m = buyRise15,
            SellVolumeRising_15m = sellRise15,
            BuyVolumeRising_1h = buyRise1h,
            SellVolumeRising_1h = sellRise1h,
            Volume_15m = vol15,
            VolumeMa20_15m = volMa15,
            VolumeRatio_15m = volRatio15,
            Volume_1h = vol1h,
            VolumeMa20_1h = volMa1h,
            VolumeRatio_1h = volRatio1h,
            Trend15m = trend15,
            Trend1h = trend1h,
            Rsi15mLabel = RsiLabel(rsi15),
            Rsi1hLabel = RsiLabel(rsi1h),
            Macd15mLabel = MacdLabel(macdHist15),
            Macd1hLabel = MacdLabel(macdHist1h),
            Adx15mLabel = AdxLabel(adx15),
            Adx1hLabel = AdxLabel(adx1h),
            Volume15mLabel = VolumeLabel(volRatio15),
            Volume1hLabel = VolumeLabel(volRatio1h),
            Notes = notes
        };
    }

    private static CoinLabLiquidity BuildLiquidity(decimal qv24, JsonElement depth, decimal price)
    {
        decimal bid = 0, ask = 0;
        if (depth.ValueKind == JsonValueKind.Object)
        {
            if (depth.TryGetProperty("bids", out var bids) && bids.ValueKind == JsonValueKind.Array)
            {
                foreach (var row in bids.EnumerateArray())
                {
                    if (row.GetArrayLength() < 2)
                    {
                        continue;
                    }

                    var px = ParseDec(row[0]);
                    var qty = ParseDec(row[1]);
                    bid += px * qty;
                }
            }

            if (depth.TryGetProperty("asks", out var asks) && asks.ValueKind == JsonValueKind.Array)
            {
                foreach (var row in asks.EnumerateArray())
                {
                    if (row.GetArrayLength() < 2)
                    {
                        continue;
                    }

                    var px = ParseDec(row[0]);
                    var qty = ParseDec(row[1]);
                    ask += px * qty;
                }
            }
        }

        var bestBid = 0m;
        var bestAsk = 0m;
        if (depth.ValueKind == JsonValueKind.Object)
        {
            if (depth.TryGetProperty("bids", out var b0) && b0.ValueKind == JsonValueKind.Array && b0.GetArrayLength() > 0)
            {
                bestBid = ParseDec(b0[0][0]);
            }

            if (depth.TryGetProperty("asks", out var a0) && a0.ValueKind == JsonValueKind.Array && a0.GetArrayLength() > 0)
            {
                bestAsk = ParseDec(a0[0][0]);
            }
        }

        var mid = bestBid > 0 && bestAsk > 0 ? (bestBid + bestAsk) / 2m : price;
        var spread = mid > 0 && bestAsk > bestBid ? (bestAsk - bestBid) / mid * 100m : 0m;
        var tot = bid + ask;
        var imb = tot > 0 ? (bid - ask) / tot * 100m : 0m;
        var quality = spread <= 0.05m ? "tight" : spread <= 0.15m ? "ok" : "wide";
        var tier = qv24 >= 100_000_000m ? "high" : qv24 >= 20_000_000m ? "medium" : "thin";

        return new CoinLabLiquidity
        {
            SpreadPercent = Math.Round(spread, 4),
            BidNotional = Math.Round(bid, 0),
            AskNotional = Math.Round(ask, 0),
            ImbalancePercent = Math.Round(imb, 1),
            Quality = quality,
            QuoteVolume24h = Math.Round(qv24, 0),
            VolumeTier = tier
        };
    }

    private static decimal ParseDec(JsonElement el)
    {
        if (el.ValueKind == JsonValueKind.Number && el.TryGetDecimal(out var d))
        {
            return d;
        }

        if (el.ValueKind == JsonValueKind.String &&
            decimal.TryParse(el.GetString(), NumberStyles.Float, CultureInfo.InvariantCulture, out var s))
        {
            return s;
        }

        return 0m;
    }

    private static CoinLabMomentum BuildMomentum(IReadOnlyList<CandleBar> k5, decimal chg24Ticker)
    {
        decimal Chg(int bars)
        {
            if (k5.Count <= bars)
            {
                return 0m;
            }

            var a = k5[^(bars + 1)].Open;
            var b = k5[^1].Close;
            return a > 0 ? (b / a - 1m) * 100m : 0m;
        }

        var w24 = TakeLast(k5, 288);
        var peakBar = w24.MaxBy(x => x.High)!;
        var troughBar = w24.MinBy(x => x.Low)!;
        var priorLow = w24.Where(x => x.OpenTime <= peakBar.OpenTime).Min(x => x.Low);
        var pump = priorLow > 0 ? (peakBar.High / priorLow - 1m) * 100m : 0m;
        var fromPeak = peakBar.High > 0 ? (k5[^1].Close / peakBar.High - 1m) * 100m : 0m;

        return new CoinLabMomentum
        {
            Change1hPercent = Math.Round(Chg(12), 2),
            Change4hPercent = Math.Round(Chg(48), 2),
            Change24hPercent = Math.Round(chg24Ticker != 0 ? chg24Ticker : Chg(288), 2),
            Change72hPercent = Math.Round(Chg(Math.Min(864, k5.Count - 1)), 2),
            PumpToPeak24hPercent = Math.Round(pump, 2),
            FromPeakPercent = Math.Round(fromPeak, 2),
            PeakPrice = peakBar.High,
            PeakAt = peakBar.OpenTime,
            TroughPrice = troughBar.Low,
            TroughAt = troughBar.OpenTime
        };
    }

    private static CoinLabFlow BuildFlow(IReadOnlyList<CandleBar> k5)
    {
        var n = 48;
        if (k5.Count < n * 2)
        {
            return new CoinLabFlow();
        }

        var recent = k5.TakeLast(n).ToList();
        var prior = k5.Skip(k5.Count - n * 2).Take(n).ToList();
        var rq = recent.Sum(x => x.QuoteVolume);
        var pq = prior.Sum(x => x.QuoteVolume);
        var tb = recent.Sum(x => x.TakerBuyQuoteVolume);
        return new CoinLabFlow
        {
            TakerBuyPercent4h = rq > 0 ? Math.Round(tb / rq * 100m, 1) : 0m,
            VolumeRatio4hVsPrior = pq > 0 ? Math.Round(rq / pq, 2) : 0m,
            QuoteVolume4h = Math.Round(rq, 0)
        };
    }

    private static CoinLabStrategyGates BuildGates(CoinLabMomentum mom, CoinLabVolumeProfile? vp)
    {
        var armed = mom.Change24hPercent >= 100m || mom.PumpToPeak24hPercent >= 100m;
        var nearPeak = mom.FromPeakPercent > -5m;
        var pumpNote = armed
            ? $"PumpFade gate met (24h {mom.Change24hPercent:0.#}% / peak pump {mom.PumpToPeak24hPercent:0.#}%)."
            : $"PumpFade needs ≥+100%/24h (now {mom.Change24hPercent:0.#}%, peak-leg {mom.PumpToPeak24hPercent:0.#}%).";
        var fibNote = vp is null
            ? "No VP context."
            : vp.Location switch
            {
                "above_vah" => "Price above VAH — extension; fade needs failed reclaim.",
                "below_val" => "Price below VAL — weakness vs session value.",
                _ => "Price inside value area — balanced around POC; no clear failed-bounce fade."
            };

        return new CoinLabStrategyGates
        {
            PumpFadeArmed = armed,
            PumpFadeNote = pumpNote,
            NearPeak = nearPeak,
            FibFadeNote = fibNote
        };
    }

    private static CoinLabScenarios BuildScenarios(CoinLabMaBundle ma)
    {
        var long15 = BuildSide(
            "long",
            "15m",
            priceAbove: ma.Ema20_15m is { } e20 && ma.Ema50_15m is { } e50 && ma.Price > e20 && ma.Price > e50,
            priceDetail: FormatEmaSide(ma.Price, ma.Ema20_15m, ma.Ema50_15m, above: true),
            rsiOk: ma.Rsi14_15m is { } rsi && rsi > 50m,
            rsiDetail: ma.Rsi14_15m is { } r ? $"RSI {r:0.0}" : "RSI n/a",
            macdOk: ma.MacdBullCross_15m == true,
            macdDetail: MacdSideDetail(ma.Macd_15m, ma.MacdSignal_15m, ma.MacdHist_15m, bull: true),
            adxOk: ma.Adx14_15m is { } adx && adx > 25m &&
                   ma.PlusDi_15m is { } pdi && ma.MinusDi_15m is { } mdi && pdi > mdi,
            adxDetail: FormatDi(ma.Adx14_15m, ma.PlusDi_15m, ma.MinusDi_15m, wantPlus: true),
            volOk: ma.BuyVolumeRising_15m == true,
            volDetail: ma.BuyVolumeRising_15m is { } b
                ? (b ? "Buy volume rising (4 bars vs prior)" : "Buy volume not rising")
                : "Buy volume n/a",
            confluenceLabel: "توافق إشارات صاعدة");

        var short15 = BuildSide(
            "short",
            "15m",
            priceAbove: ma.Ema20_15m is { } e20s && ma.Ema50_15m is { } e50s && ma.Price < e20s && ma.Price < e50s,
            priceDetail: FormatEmaSide(ma.Price, ma.Ema20_15m, ma.Ema50_15m, above: false),
            rsiOk: ma.Rsi14_15m is { } rsiS && rsiS < 50m,
            rsiDetail: ma.Rsi14_15m is { } rS ? $"RSI {rS:0.0}" : "RSI n/a",
            macdOk: ma.MacdBearCross_15m == true,
            macdDetail: MacdSideDetail(ma.Macd_15m, ma.MacdSignal_15m, ma.MacdHist_15m, bull: false),
            adxOk: ma.Adx14_15m is { } adxS && adxS > 25m &&
                   ma.PlusDi_15m is { } pdiS && ma.MinusDi_15m is { } mdiS && mdiS > pdiS,
            adxDetail: FormatDi(ma.Adx14_15m, ma.PlusDi_15m, ma.MinusDi_15m, wantPlus: false),
            volOk: ma.SellVolumeRising_15m == true,
            volDetail: ma.SellVolumeRising_15m is { } s
                ? (s ? "Sell volume rising (4 bars vs prior)" : "Sell volume not rising")
                : "Sell volume n/a",
            confluenceLabel: "توافق إشارات هابطة");

        var long1h = BuildSide(
            "long",
            "1h",
            priceAbove: ma.Ema20_1h is { } e20h && ma.Ema50_1h is { } e50h && ma.Price > e20h && ma.Price > e50h,
            priceDetail: FormatEmaSide(ma.Price, ma.Ema20_1h, ma.Ema50_1h, above: true),
            rsiOk: ma.Rsi14_1h is { } rsiH && rsiH > 50m,
            rsiDetail: ma.Rsi14_1h is { } rH ? $"RSI {rH:0.0}" : "RSI n/a",
            macdOk: ma.MacdBullCross_1h == true,
            macdDetail: MacdSideDetail(ma.Macd_1h, ma.MacdSignal_1h, ma.MacdHist_1h, bull: true),
            adxOk: ma.Adx14_1h is { } adxH && adxH > 25m &&
                   ma.PlusDi_1h is { } pdiH && ma.MinusDi_1h is { } mdiH && pdiH > mdiH,
            adxDetail: FormatDi(ma.Adx14_1h, ma.PlusDi_1h, ma.MinusDi_1h, wantPlus: true),
            volOk: ma.BuyVolumeRising_1h == true,
            volDetail: ma.BuyVolumeRising_1h is { } bH
                ? (bH ? "Buy volume rising (4 bars vs prior)" : "Buy volume not rising")
                : "Buy volume n/a",
            confluenceLabel: "توافق إشارات صاعدة");

        var short1h = BuildSide(
            "short",
            "1h",
            priceAbove: ma.Ema20_1h is { } e20hs && ma.Ema50_1h is { } e50hs && ma.Price < e20hs && ma.Price < e50hs,
            priceDetail: FormatEmaSide(ma.Price, ma.Ema20_1h, ma.Ema50_1h, above: false),
            rsiOk: ma.Rsi14_1h is { } rsiHs && rsiHs < 50m,
            rsiDetail: ma.Rsi14_1h is { } rHs ? $"RSI {rHs:0.0}" : "RSI n/a",
            macdOk: ma.MacdBearCross_1h == true,
            macdDetail: MacdSideDetail(ma.Macd_1h, ma.MacdSignal_1h, ma.MacdHist_1h, bull: false),
            adxOk: ma.Adx14_1h is { } adxHs && adxHs > 25m &&
                   ma.PlusDi_1h is { } pdiHs && ma.MinusDi_1h is { } mdiHs && mdiHs > pdiHs,
            adxDetail: FormatDi(ma.Adx14_1h, ma.PlusDi_1h, ma.MinusDi_1h, wantPlus: false),
            volOk: ma.SellVolumeRising_1h == true,
            volDetail: ma.SellVolumeRising_1h is { } sH
                ? (sH ? "Sell volume rising (4 bars vs prior)" : "Sell volume not rising")
                : "Sell volume n/a",
            confluenceLabel: "توافق إشارات هابطة");

        var primaryBias = "neutral";
        var primaryNote = "لا توافق كامل حالياً";
        if (long15.Confluence || long1h.Confluence)
        {
            primaryBias = "long";
            primaryNote = long15.Confluence && long1h.Confluence
                ? "توافق إشارات صاعدة · 15م + 1س"
                : long15.Confluence
                    ? "توافق إشارات صاعدة · 15م"
                    : "توافق إشارات صاعدة · 1س";
        }
        else if (short15.Confluence || short1h.Confluence)
        {
            primaryBias = "short";
            primaryNote = short15.Confluence && short1h.Confluence
                ? "توافق إشارات هابطة · 15م + 1س"
                : short15.Confluence
                    ? "توافق إشارات هابطة · 15م"
                    : "توافق إشارات هابطة · 1س";
        }
        else
        {
            var bestLong = Math.Max(long15.Score, long1h.Score);
            var bestShort = Math.Max(short15.Score, short1h.Score);
            if (bestLong > bestShort && bestLong >= 3)
            {
                primaryBias = "long-lean";
                primaryNote = $"قرب صعود {bestLong}/5";
            }
            else if (bestShort > bestLong && bestShort >= 3)
            {
                primaryBias = "short-lean";
                primaryNote = $"قرب هبوط {bestShort}/5";
            }
        }

        return new CoinLabScenarios
        {
            Long15m = long15,
            Short15m = short15,
            Long1h = long1h,
            Short1h = short1h,
            PrimaryBias = primaryBias,
            PrimaryNote = primaryNote
        };

        static CoinLabScenarioSide BuildSide(
            string bias,
            string tf,
            bool priceAbove,
            string priceDetail,
            bool rsiOk,
            string rsiDetail,
            bool macdOk,
            string macdDetail,
            bool adxOk,
            string adxDetail,
            bool volOk,
            string volDetail,
            string confluenceLabel)
        {
            var checks = new List<CoinLabScenarioCheck>
            {
                new()
                {
                    Id = "ema",
                    Label = bias == "long" ? "السعر فوق EMA20 و EMA50" : "السعر تحت EMA20 و EMA50",
                    Pass = priceAbove,
                    Detail = priceDetail
                },
                new()
                {
                    Id = "rsi",
                    Label = bias == "long" ? "RSI أعلى من 50" : "RSI أقل من 50",
                    Pass = rsiOk,
                    Detail = rsiDetail
                },
                new()
                {
                    Id = "macd",
                    Label = bias == "long" ? "MACD تقاطع إيجابي" : "MACD تقاطع سلبي",
                    Pass = macdOk,
                    Detail = macdDetail
                },
                new()
                {
                    Id = "adx",
                    Label = bias == "long"
                        ? "ADX > 25 و +DI فوق -DI"
                        : "ADX > 25 و -DI فوق +DI",
                    Pass = adxOk,
                    Detail = adxDetail
                },
                new()
                {
                    Id = "volume",
                    Label = bias == "long" ? "حجم الشراء يتزايد" : "حجم البيع يتزايد",
                    Pass = volOk,
                    Detail = volDetail
                }
            };

            var score = checks.Count(c => c.Pass);
            var confluence = score == checks.Count;
            var verdict = confluence
                ? confluenceLabel
                : score >= 4
                    ? $"قرب التوافق · {score}/5"
                    : $"{score}/5 شروط";

            return new CoinLabScenarioSide
            {
                Bias = bias,
                Timeframe = tf,
                Score = score,
                MaxScore = checks.Count,
                Confluence = confluence,
                Verdict = verdict,
                Checks = checks
            };
        }

        static string FormatEmaSide(decimal price, decimal? e20, decimal? e50, bool above)
        {
            if (e20 is null || e50 is null)
            {
                return "EMA n/a";
            }

            var rel20 = price >= e20 ? "above" : "below";
            var rel50 = price >= e50 ? "above" : "below";
            return $"Price {rel20} EMA20 · {rel50} EMA50 (need {(above ? "above both" : "below both")})";
        }

        static string MacdSideDetail(decimal? macd, decimal? sig, decimal? hist, bool bull)
        {
            if (macd is null || sig is null)
            {
                return "MACD n/a";
            }

            var side = macd > sig ? "above signal" : macd < sig ? "below signal" : "flat vs signal";
            return $"MACD {macd:0.########} / sig {sig:0.########} · hist {hist:0.########} ({side}; need {(bull ? "bullish" : "bearish")})";
        }

        static string FormatDi(decimal? adx, decimal? plus, decimal? minus, bool wantPlus)
        {
            if (adx is null || plus is null || minus is null)
            {
                return "ADX/DI n/a";
            }

            return $"ADX {adx:0.0} · +DI {plus:0.0} · -DI {minus:0.0} (need ADX>25 & {(wantPlus ? "+DI>-DI" : "-DI>+DI")})";
        }
    }

    private static List<string> BuildReading(
        CoinLabOverview o,
        CoinLabVolumeProfile? vp,
        CoinLabMaBundle ma,
        CoinLabScenarios scenarios,
        CoinLabLiquidity liq,
        CoinLabMomentum mom,
        CoinLabFlow flow,
        CoinLabStrategyGates gates)
    {
        var lines = new List<string>
        {
            $"{o.LastPrice.ToString("0.######", CultureInfo.InvariantCulture)} · 24h {o.Change24hPercent:+0.0;-0.0}% · vol ${o.QuoteVolume24h:0}"
        };

        if (vp is not null)
        {
            lines.Add(
                $"VP24: POC {vp.Poc.ToString("0.######", CultureInfo.InvariantCulture)} · VA {vp.Val.ToString("0.######", CultureInfo.InvariantCulture)}–{vp.Vah.ToString("0.######", CultureInfo.InvariantCulture)} · {vp.Location} ({vp.PriceVsPocPercent:+0.0;-0.0}% vs POC)");
        }

        lines.Add($"MA: 15m {ma.Trend15m} · 1h {ma.Trend1h}");
        lines.Add($"سيناريو: {scenarios.PrimaryNote} ({scenarios.PrimaryBias})");
        lines.Add(
            $"LONG 15م {scenarios.Long15m.Score}/5 · SHORT 15م {scenarios.Short15m.Score}/5 · LONG 1س {scenarios.Long1h.Score}/5 · SHORT 1س {scenarios.Short1h.Score}/5");
        lines.Add(
            $"Liquidity: spread {liq.SpreadPercent:0.###}% ({liq.Quality}) · book imbalance {liq.ImbalancePercent:+0.0;-0.0}% · 24h tier {liq.VolumeTier}");
        lines.Add(
            $"Flow 4h: taker buy {flow.TakerBuyPercent4h:0.0}% · vol vs prior ×{flow.VolumeRatio4hVsPrior:0.00}");
        lines.Add(gates.PumpFadeNote);
        lines.Add(gates.FibFadeNote);
        if (mom.FromPeakPercent > -3m && mom.PumpToPeak24hPercent >= 50m)
        {
            lines.Add("Still near local highs after a strong pump — chasing shorts is late without rejection.");
        }

        return lines;
    }
}

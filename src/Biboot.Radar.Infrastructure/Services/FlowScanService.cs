using Biboot.Radar.Domain.Entities;
using Biboot.Radar.Domain.Indicators;
using Biboot.Radar.Domain.Options;
using Biboot.Radar.Infrastructure.Persistence;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace Biboot.Radar.Infrastructure.Services;

public sealed class FlowPointsDto
{
    public int Tbr1m { get; init; }
    public int Tbr5m { get; init; }
    public int Tbr15m { get; init; }
    public int Volume { get; init; }
    public int Acceleration { get; init; }
    public int PriceAlign { get; init; }
    public int Structure { get; init; }
    public int OpenInterest { get; init; }
    public int Penalties { get; init; }
    public int Total { get; init; }
}

public sealed class FlowRowDto
{
    public string Symbol { get; init; } = string.Empty;
    public string Side { get; init; } = string.Empty;
    public decimal Score { get; init; }
    public string Quality { get; init; } = "WEAK";
    public decimal LastPrice { get; init; }
    public decimal QuoteVolume24h { get; init; }
    public decimal SpreadPercent { get; init; }
    public decimal TakerBuyRatio { get; init; }
    public decimal TakerBuyRatio5m { get; init; }
    public decimal TakerBuyRatio15m { get; init; }
    public decimal VolumeRatio1m { get; init; }
    public decimal VolumeRatio5m { get; init; }
    public decimal VolumeAcceleration { get; init; }
    public decimal TradeCountRatio { get; init; }
    public decimal PriceChange1mPercent { get; init; }
    public decimal PriceChange5mPercent { get; init; }
    public decimal PriceChange15mPercent { get; init; }
    public decimal OpenInterestChange5mPercent { get; init; }
    public decimal DistanceFromLocalHighPct { get; init; }
    public decimal DistanceFromLocalLowPct { get; init; }
    public bool BrokeLocalResistance { get; init; }
    public bool BrokeLocalSupport { get; init; }
    public bool PersistentFlow { get; init; }
    public bool DirectionAligned { get; init; }
    public bool PassesStrategy { get; init; }
    public FlowPointsDto Points { get; init; } = new();
    public IReadOnlyList<string> Checks { get; init; } = [];
    public string Note { get; init; } = string.Empty;
}

public sealed class FlowScanResultDto
{
    public DateTimeOffset ScannedAt { get; init; }
    public int SymbolsScanned { get; init; }
    public int Candidates { get; init; }
    public int Limit { get; init; }
    public IReadOnlyList<FlowRowDto> StrongBuy { get; init; } = [];
    public IReadOnlyList<FlowRowDto> StrongSell { get; init; } = [];
}

public interface IFlowScanService
{
    Task<FlowScanResultDto> ScanAsync(int limit = 20, int universeTop = 100, CancellationToken ct = default);
}

public sealed class FlowScanService : IFlowScanService
{
    private readonly IServiceScopeFactory _scopeFactory;
    private readonly IOptionsMonitor<RadarOptions> _radar;
    private readonly ILogger<FlowScanService> _logger;

    public FlowScanService(
        IServiceScopeFactory scopeFactory,
        IOptionsMonitor<RadarOptions> radar,
        ILogger<FlowScanService> logger)
    {
        _scopeFactory = scopeFactory;
        _radar = radar;
        _logger = logger;
    }

    public async Task<FlowScanResultDto> ScanAsync(int limit = 20, int universeTop = 100, CancellationToken ct = default)
    {
        limit = Math.Clamp(limit, 5, 40);
        // 0 / very large = scan entire tradable universe.
        universeTop = universeTop <= 0 ? int.MaxValue : Math.Clamp(universeTop, 20, 5000);
        var cfg = _radar.CurrentValue.FlowPressure;
        var period = Math.Max(10, _radar.CurrentValue.Detection.IndicatorSmaPeriod);

        using var scope = _scopeFactory.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<RadarDbContext>();

        var symbols = await db.SymbolUniverse
            .AsNoTracking()
            .Where(x => x.IsTradable)
            .OrderByDescending(x => x.QuoteVolume24h)
            .Take(universeTop)
            .Select(x => new { x.Symbol, x.QuoteVolume24h, x.SpreadPercent, x.LastPrice })
            .ToListAsync(ct);

        var btcChange = await GetBtcChange1mAsync(db, ct);
        var rows = new List<FlowRowDto>(symbols.Count);

        foreach (var sym in symbols)
        {
            ct.ThrowIfCancellationRequested();
            try
            {
                var row = await BuildRowAsync(
                    db, sym.Symbol, sym.QuoteVolume24h, sym.SpreadPercent, sym.LastPrice,
                    btcChange, period, cfg, ct);
                if (row is not null)
                {
                    rows.Add(row);
                }
            }
            catch (Exception ex)
            {
                _logger.LogDebug(ex, "Flow scan failed for {Symbol}", sym.Symbol);
            }
        }

        // Board only shows quality OK+ (score ≥ 55) with directional persistence.
        var board = rows.Where(r => r.Score >= 55m && r.PersistentFlow).ToList();

        var buys = board
            .Where(r => r.Side == "BUY")
            .OrderByDescending(r => r.Score)
            .ThenByDescending(r => r.TakerBuyRatio5m)
            .Take(limit)
            .ToList();

        var sells = board
            .Where(r => r.Side == "SELL")
            .OrderByDescending(r => r.Score)
            .ThenBy(r => r.TakerBuyRatio5m)
            .Take(limit)
            .ToList();

        return new FlowScanResultDto
        {
            ScannedAt = DateTimeOffset.UtcNow,
            SymbolsScanned = symbols.Count,
            Candidates = rows.Count,
            Limit = limit,
            StrongBuy = buys,
            StrongSell = sells
        };
    }

    private static async Task<FlowRowDto?> BuildRowAsync(
        RadarDbContext db,
        string symbol,
        decimal quoteVolume24h,
        decimal spreadPercent,
        decimal universeLast,
        decimal btcChange1m,
        int period,
        FlowPressureOptions cfg,
        CancellationToken ct)
    {
        var candles1m = await db.Candles
            .Where(c => c.Symbol == symbol && c.Interval == "1m")
            .OrderByDescending(c => c.OpenTime)
            .Take(Math.Max(80, period + 20))
            .AsNoTracking()
            .ToListAsync(ct);

        if (candles1m.Count < period + 15)
        {
            return null;
        }

        candles1m.Reverse();
        // Closed only — never use the forming bar.
        var closed = candles1m.Where(c => c.IsClosed).ToList();
        if (closed.Count < period + 15)
        {
            return null;
        }

        var latest = closed[^1];
        var lastPrice = latest.Close;
        var vr1 = IndicatorCalculator.VolumeRatio(closed, period);
        var vr5 = IndicatorCalculator.VolumeRatioWindow(closed, 5, period);
        var tbr1 = IndicatorCalculator.TakerBuyRatio(latest);
        var tbr5 = WindowTakerBuyRatio(closed, 5);
        var tbr15 = WindowTakerBuyRatio(closed, 15);
        var chg1 = IndicatorCalculator.PriceChangePercent(latest);
        var chg5 = IndicatorCalculator.PriceChangeWindowPercent(closed, 5);
        var chg15 = IndicatorCalculator.PriceChangeWindowPercent(closed, 15);
        var trades = IndicatorCalculator.TradeCountRatio(closed, period);
        var accel = vr5 <= 0 ? 0m : vr1 / vr5;

        var priorHigh = closed.Take(closed.Count - 1).TakeLast(5).Max(c => c.High);
        var priorLow = closed.Take(closed.Count - 1).TakeLast(5).Min(c => c.Low);
        var localHigh15 = closed.TakeLast(15).Max(c => c.High);
        var localLow15 = closed.TakeLast(15).Min(c => c.Low);
        var brokeRes = lastPrice > priorHigh;
        var brokeSup = lastPrice < priorLow;
        var distHigh = localHigh15 > 0 ? (lastPrice / localHigh15 - 1m) * 100m : 0m;
        var distLow = localLow15 > 0 ? (lastPrice / localLow15 - 1m) * 100m : 0m;

        var oi = await db.OpenInterestSnapshots
            .Where(x => x.Symbol == symbol)
            .OrderByDescending(x => x.CapturedAt)
            .Take(40)
            .AsNoTracking()
            .ToListAsync(ct);
        oi.Reverse();
        var oiChg = IndicatorCalculator.OpenInterestChangePercent(oi, TimeSpan.FromMinutes(5));

        // Hard prefilter: need real activity + directional tape, not a single noisy tick.
        if (quoteVolume24h > 0 && cfg.MinQuoteVolume24h > 0 && quoteVolume24h < cfg.MinQuoteVolume24h * 0.6m)
        {
            return null;
        }

        if (vr1 < 1.4m && Math.Abs(chg1) < 0.12m)
        {
            return null;
        }

        var buyPersist = tbr1 >= 62m && tbr5 >= 58m && tbr15 >= 54m;
        var sellPersist = tbr1 <= 38m && tbr5 <= 42m && tbr15 <= 46m;
        var buyAlign = chg1 > 0 && chg5 > 0;
        var sellAlign = chg1 < 0 && chg5 < 0;

        // Score both sides with explicit /100 rubric, then pick the clearer side.
        var buy = ScoreSide(
            isBuy: true,
            tbr1, tbr5, tbr15, vr1, accel, trades, chg1, chg5, chg15,
            brokeRes, brokeSup, oiChg, distHigh, distLow,
            spreadPercent, quoteVolume24h, btcChange1m, cfg, buyPersist, buyAlign);

        var sell = ScoreSide(
            isBuy: false,
            tbr1, tbr5, tbr15, vr1, accel, trades, chg1, chg5, chg15,
            brokeRes, brokeSup, oiChg, distHigh, distLow,
            spreadPercent, quoteVolume24h, btcChange1m, cfg, sellPersist, sellAlign);

        // Require clear dominance; reject mixed tape.
        FlowSideScore chosen;
        if (buy.Points.Total >= sell.Points.Total + 9 && (buyPersist || buyAlign))
        {
            chosen = buy;
        }
        else if (sell.Points.Total >= buy.Points.Total + 9 && (sellPersist || sellAlign))
        {
            chosen = sell;
        }
        else
        {
            return null;
        }

        if (chosen.Points.Total < 42)
        {
            return null;
        }

        // 15m closed align required (no soft-pass on zero). OI is log-only.
        var aligned15 = !cfg.Require15mAlign ||
            (chg15 != 0m && (chosen.IsBuy ? chg15 > 0 : chg15 < 0));
        if (cfg.Require15mAlign && chg15 == 0m)
        {
            aligned15 = false;
        }

        var abs1 = Math.Abs(chg1);
        var abs5 = Math.Abs(chg5);
        var passes =
            chosen.Persistent &&
            chosen.Aligned &&
            aligned15 &&
            !chosen.IsBuy && // short-only scan surface
            vr1 >= cfg.VolumeRatio1mMin &&
            vr5 >= cfg.VolumeRatio5mMin &&
            accel >= cfg.VolumeAccelerationMin &&
            trades >= cfg.TradeCountRatioMin &&
            abs1 >= cfg.PriceChange1mMinAbs &&
            abs1 <= cfg.PriceChange1mMaxAbs &&
            abs5 >= cfg.PriceChange5mMinAbs &&
            abs5 >= abs1 * 0.65m &&
            tbr1 <= cfg.TakerBuyRatioShortMax && tbr5 <= 40m && tbr15 <= 46m &&
            (!cfg.RequireStructureBreak || brokeSup);

        return new FlowRowDto
        {
            Symbol = symbol,
            Side = chosen.IsBuy ? "BUY" : "SELL",
            Score = chosen.Points.Total,
            Quality = QualityLabel(chosen.Points.Total, chosen.Persistent, chosen.Aligned),
            LastPrice = lastPrice,
            QuoteVolume24h = quoteVolume24h,
            SpreadPercent = spreadPercent,
            TakerBuyRatio = Math.Round(tbr1, 1),
            TakerBuyRatio5m = Math.Round(tbr5, 1),
            TakerBuyRatio15m = Math.Round(tbr15, 1),
            VolumeRatio1m = Math.Round(vr1, 2),
            VolumeRatio5m = Math.Round(vr5, 2),
            VolumeAcceleration = Math.Round(accel, 2),
            TradeCountRatio = Math.Round(trades, 2),
            PriceChange1mPercent = Math.Round(chg1, 3),
            PriceChange5mPercent = Math.Round(chg5, 3),
            PriceChange15mPercent = Math.Round(chg15, 3),
            OpenInterestChange5mPercent = Math.Round(oiChg, 3),
            DistanceFromLocalHighPct = Math.Round(distHigh, 3),
            DistanceFromLocalLowPct = Math.Round(distLow, 3),
            BrokeLocalResistance = brokeRes,
            BrokeLocalSupport = brokeSup,
            PersistentFlow = chosen.Persistent,
            DirectionAligned = chosen.Aligned,
            PassesStrategy = passes,
            Points = chosen.Points,
            Checks = chosen.Checks,
            Note = passes
                ? $"ALERT-ready · {chosen.Points.Total}/100 · persistent TBR"
                : $"{QualityLabel(chosen.Points.Total, chosen.Persistent, chosen.Aligned)} · {chosen.Points.Total}/100"
        };
    }

    private readonly record struct FlowSideScore(
        bool IsBuy,
        bool Persistent,
        bool Aligned,
        FlowPointsDto Points,
        IReadOnlyList<string> Checks);

    private static FlowSideScore ScoreSide(
        bool isBuy,
        decimal tbr1,
        decimal tbr5,
        decimal tbr15,
        decimal vr1,
        decimal accel,
        decimal trades,
        decimal chg1,
        decimal chg5,
        decimal chg15,
        bool brokeRes,
        bool brokeSup,
        decimal oiChg,
        decimal distHigh,
        decimal distLow,
        decimal spread,
        decimal qvol24,
        decimal btc1m,
        FlowPressureOptions cfg,
        bool persistent,
        bool aligned)
    {
        var checks = new List<string>();
        var edge1 = isBuy ? tbr1 - 50m : 50m - tbr1;
        var edge5 = isBuy ? tbr5 - 50m : 50m - tbr5;
        var edge15 = isBuy ? tbr15 - 50m : 50m - tbr15;

        // /100 rubric
        var pTbr1 = ClampPts(Scale(edge1, 8m, 30m) * 20m);          // 0..20
        var pTbr5 = ClampPts(Scale(edge5, 5m, 22m) * 20m);          // 0..20 persistence
        var pTbr15 = ClampPts(Scale(edge15, 2m, 15m) * 10m);        // 0..10
        var pVol = ClampPts(Scale(vr1, 1.5m, 5.5m) * 15m);         // 0..15
        var pAccel = ClampPts(Scale(accel, 1.05m, 1.8m) * 10m);    // 0..10
        var move1 = isBuy ? chg1 : -chg1;
        var move5 = isBuy ? chg5 : -chg5;
        var move15 = isBuy ? chg15 : -chg15;
        var pPrice = 0;
        if (move1 > 0) pPrice += ClampPts(Scale(move1, 0.15m, 1.2m) * 8m);
        if (move5 > 0) pPrice += ClampPts(Scale(move5, 0.25m, 2.0m) * 5m);
        if (aligned) pPrice = Math.Min(15, pPrice + 2);
        pPrice = Math.Min(15, pPrice);

        var structOk = isBuy ? brokeRes : brokeSup;
        var pStruct = structOk ? 5 : 0;
        var oiHelp = isBuy ? oiChg >= 0.25m : oiChg <= -0.25m || oiChg >= 0.35m;
        var pOi = oiHelp ? 5 : (Math.Abs(oiChg) < 0.1m ? 1 : 0);

        var penalties = 0;
        // Divergence: price with us but tape against, or tape with us but price fading.
        if (isBuy && tbr5 >= 55m && chg5 < 0) { penalties += 12; checks.Add("−12 price fading vs buy tape"); }
        if (!isBuy && tbr5 <= 45m && chg5 > 0) { penalties += 12; checks.Add("−12 price rising vs sell tape"); }
        if (isBuy && chg1 > 0 && tbr1 < 52m) { penalties += 10; checks.Add("−10 green bar without buy aggression"); }
        if (!isBuy && chg1 < 0 && tbr1 > 48m) { penalties += 10; checks.Add("−10 red bar without sell aggression"); }
        // Exhaustion near extreme without fresh volume.
        if (isBuy && distHigh > -0.15m && vr1 < 2.0m) { penalties += 8; checks.Add("−8 stalling at local high"); }
        if (!isBuy && distLow < 0.15m && vr1 < 2.0m) { penalties += 8; checks.Add("−8 stalling at local low"); }
        if (spread > cfg.MaxSpreadPercent && cfg.MaxSpreadPercent > 0) { penalties += 8; checks.Add("−8 wide spread"); }
        if (qvol24 > 0 && cfg.MinQuoteVolume24h > 0 && qvol24 < cfg.MinQuoteVolume24h) { penalties += 6; checks.Add("−6 thin 24h liquidity"); }
        if (!isBuy && btc1m >= cfg.BtcSpike1mPercent) { penalties += 10; checks.Add("−10 BTC spike vs short"); }
        if (trades < 1.3m) { penalties += 5; checks.Add("−5 weak trade count"); }
        if (!persistent) { penalties += 8; checks.Add("−8 flow not persistent across 1/5/15m"); }
        if (!aligned) { penalties += 6; checks.Add("−6 1m/5m price not aligned"); }

        var gross = pTbr1 + pTbr5 + pTbr15 + pVol + pAccel + pPrice + pStruct + pOi;
        var total = Math.Clamp(gross - penalties, 0, 100);

        if (pTbr1 >= 12) checks.Add($"+{pTbr1} TBR1m edge");
        if (pTbr5 >= 10) checks.Add($"+{pTbr5} TBR5m persistence");
        if (pTbr15 >= 5) checks.Add($"+{pTbr15} TBR15m bias");
        if (pVol >= 8) checks.Add($"+{pVol} volume spike");
        if (pAccel >= 5) checks.Add($"+{pAccel} acceleration");
        if (pPrice >= 6) checks.Add($"+{pPrice} price direction");
        if (pStruct > 0) checks.Add($"+{pStruct} structure break");
        if (pOi >= 4) checks.Add($"+{pOi} OI confirm");

        return new FlowSideScore(
            isBuy,
            persistent,
            aligned,
            new FlowPointsDto
            {
                Tbr1m = pTbr1,
                Tbr5m = pTbr5,
                Tbr15m = pTbr15,
                Volume = pVol,
                Acceleration = pAccel,
                PriceAlign = pPrice,
                Structure = pStruct,
                OpenInterest = pOi,
                Penalties = penalties,
                Total = total
            },
            checks);
    }

    private static string QualityLabel(int score, bool persistent, bool aligned) =>
        score >= 80 && persistent && aligned ? "ELITE" :
        score >= 70 && persistent ? "STRONG" :
        score >= 55 ? "OK" :
        "WEAK";

    private static decimal WindowTakerBuyRatio(IReadOnlyList<CandleBar> candles, int bars)
    {
        if (candles.Count == 0 || bars <= 0)
        {
            return 50m;
        }

        var slice = candles.TakeLast(Math.Min(bars, candles.Count)).ToList();
        var quote = slice.Sum(c => c.QuoteVolume);
        if (quote <= 0)
        {
            return 50m;
        }

        return slice.Sum(c => c.TakerBuyQuoteVolume) / quote * 100m;
    }

    private static decimal Scale(decimal value, decimal min, decimal max)
    {
        if (max <= min)
        {
            return 0m;
        }

        if (value <= min)
        {
            return 0m;
        }

        if (value >= max)
        {
            return 1m;
        }

        return (value - min) / (max - min);
    }

    private static int ClampPts(decimal value) =>
        (int)Math.Round(Math.Clamp(value, 0m, 100m), MidpointRounding.AwayFromZero);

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

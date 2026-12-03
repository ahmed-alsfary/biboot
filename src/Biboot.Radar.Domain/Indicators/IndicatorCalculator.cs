using Biboot.Radar.Domain.Entities;

namespace Biboot.Radar.Domain.Indicators;

public static class IndicatorCalculator
{
    public static decimal Sma(IReadOnlyList<decimal> values, int period)
    {
        if (values.Count == 0 || period <= 0)
        {
            return 0m;
        }

        var take = Math.Min(period, values.Count);
        decimal sum = 0m;
        for (var i = values.Count - take; i < values.Count; i++)
        {
            sum += values[i];
        }

        return sum / take;
    }

    public static decimal VolumeRatio(IReadOnlyList<CandleBar> candles1m, int period)
    {
        if (candles1m.Count == 0)
        {
            return 0m;
        }

        var volumes = candles1m.Select(c => c.QuoteVolume).ToList();
        var latest = volumes[^1];
        var history = volumes.Count > 1 ? volumes.Take(volumes.Count - 1).ToList() : volumes;
        var sma = Sma(history, period);
        return sma <= 0 ? 0m : latest / sma;
    }

    public static decimal VolumeRatioWindow(IReadOnlyList<CandleBar> candles1m, int bars, int period)
    {
        if (candles1m.Count < bars)
        {
            return 0m;
        }

        var window = candles1m.TakeLast(bars).Sum(c => c.QuoteVolume);
        var history = candles1m.Take(Math.Max(0, candles1m.Count - bars)).Select(c => c.QuoteVolume).ToList();
        if (history.Count == 0)
        {
            return 0m;
        }

        // Compare N-bar sum vs average N-bar sum over SMA windows.
        var rolling = new List<decimal>();
        for (var i = 0; i + bars <= history.Count; i++)
        {
            rolling.Add(history.Skip(i).Take(bars).Sum());
        }

        if (rolling.Count == 0)
        {
            var avgBar = Sma(history, period);
            return avgBar <= 0 ? 0m : window / (avgBar * bars);
        }

        var avgWindow = Sma(rolling, Math.Min(period, rolling.Count));
        return avgWindow <= 0 ? 0m : window / avgWindow;
    }

    public static decimal TakerBuyRatio(CandleBar candle)
    {
        if (candle.QuoteVolume <= 0)
        {
            return 50m;
        }

        return candle.TakerBuyQuoteVolume / candle.QuoteVolume * 100m;
    }

    public static decimal PriceChangePercent(CandleBar candle)
    {
        if (candle.Open <= 0)
        {
            return 0m;
        }

        return (candle.Close - candle.Open) / candle.Open * 100m;
    }

    /// <summary>Percent change from open of the bar N bars back to the latest close.</summary>
    public static decimal PriceChangeWindowPercent(IReadOnlyList<CandleBar> candles1m, int bars)
    {
        if (candles1m.Count == 0 || bars <= 0)
        {
            return 0m;
        }

        var take = Math.Min(bars, candles1m.Count);
        var start = candles1m[^take];
        var end = candles1m[^1];
        if (start.Open <= 0)
        {
            return 0m;
        }

        return (end.Close - start.Open) / start.Open * 100m;
    }

    public static decimal TradeCountRatio(IReadOnlyList<CandleBar> candles1m, int period)
    {
        if (candles1m.Count == 0)
        {
            return 0m;
        }

        var counts = candles1m.Select(c => (decimal)c.TradeCount).ToList();
        var latest = counts[^1];
        var history = counts.Count > 1 ? counts.Take(counts.Count - 1).ToList() : counts;
        var sma = Sma(history, period);
        return sma <= 0 ? 0m : latest / sma;
    }

    public static decimal OpenInterestChangePercent(
        IReadOnlyList<OpenInterestSnapshot> snapshots,
        TimeSpan lookback)
    {
        if (snapshots.Count < 2)
        {
            return 0m;
        }

        var newest = snapshots[^1];
        var target = newest.CapturedAt - lookback;
        var older = snapshots
            .Where(s => s.CapturedAt <= target)
            .OrderByDescending(s => s.CapturedAt)
            .FirstOrDefault()
            ?? snapshots[0];

        if (older.OpenInterest <= 0)
        {
            return 0m;
        }

        return (newest.OpenInterest - older.OpenInterest) / older.OpenInterest * 100m;
    }

    public static decimal Atr(IReadOnlyList<CandleBar> candles, int period = 14)
    {
        if (candles.Count < 2)
        {
            return candles.Count == 0 ? 0m : candles[^1].High - candles[^1].Low;
        }

        var trs = new List<decimal>();
        for (var i = 1; i < candles.Count; i++)
        {
            var cur = candles[i];
            var prev = candles[i - 1];
            var tr = Math.Max(
                cur.High - cur.Low,
                Math.Max(Math.Abs(cur.High - prev.Close), Math.Abs(cur.Low - prev.Close)));
            trs.Add(tr);
        }

        return Sma(trs, period);
    }

    public static (decimal SwingHigh, decimal SwingLow) RecentSwing(
        IReadOnlyList<CandleBar> candles,
        int lookback)
    {
        if (candles.Count == 0)
        {
            return (0m, 0m);
        }

        var window = candles.TakeLast(Math.Min(lookback, candles.Count)).ToList();
        return (window.Max(c => c.High), window.Min(c => c.Low));
    }

    public static bool HasMissingClosedCandles(IReadOnlyList<CandleBar> candles, int expectedCount, TimeSpan step)
    {
        if (candles.Count < expectedCount)
        {
            return true;
        }

        var closed = candles.Where(c => c.IsClosed).OrderBy(c => c.OpenTime).TakeLast(expectedCount).ToList();
        if (closed.Count < expectedCount)
        {
            return true;
        }

        for (var i = 1; i < closed.Count; i++)
        {
            var gap = closed[i].OpenTime - closed[i - 1].OpenTime;
            if (gap > step + TimeSpan.FromSeconds(5))
            {
                return true;
            }
        }

        return false;
    }

    /// <summary>
    /// Donchian channel over the prior <paramref name="period"/> bars (excludes the latest bar by default).
    /// </summary>
    public static (decimal High, decimal Low) DonchianPrior(
        IReadOnlyList<CandleBar> candles,
        int period,
        bool excludeLast = true)
    {
        if (candles.Count == 0 || period <= 0)
        {
            return (0m, 0m);
        }

        var source = excludeLast && candles.Count > 1
            ? candles.Take(candles.Count - 1).ToList()
            : candles.ToList();
        if (source.Count == 0)
        {
            return (0m, 0m);
        }

        var window = source.TakeLast(Math.Min(period, source.Count)).ToList();
        return (window.Max(c => c.High), window.Min(c => c.Low));
    }
}

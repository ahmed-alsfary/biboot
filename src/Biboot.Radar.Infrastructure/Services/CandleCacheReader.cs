using System.Globalization;
using System.Text.Json;
using Biboot.Radar.Domain.Entities;

namespace Biboot.Radar.Infrastructure.Services;

/// <summary>
/// Reads pre-downloaded OHLCV JSON produced by scripts/download_backtest_candles.py
/// (Binance Vision / Bybit / Bitget / Gate).
/// </summary>
public static class CandleCacheReader
{
    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        PropertyNameCaseInsensitive = true
    };

    public static string CacheRoot()
    {
        var root = Path.GetFullPath(Path.Combine(AppContext.BaseDirectory, "..", "..", "..", "..", ".."));
        return Path.Combine(root, "artifacts", "backtests", "candles");
    }

    public static IReadOnlyList<CandleBar>? TryLoad(
        string symbol,
        string interval,
        DateTimeOffset start,
        DateTimeOffset end)
    {
        try
        {
            var path = Path.Combine(CacheRoot(), interval, $"{symbol}.json");
            if (!File.Exists(path))
            {
                return null;
            }

            using var doc = JsonDocument.Parse(File.ReadAllText(path));
            if (!doc.RootElement.TryGetProperty("bars", out var barsEl) ||
                barsEl.ValueKind != JsonValueKind.Array)
            {
                return null;
            }

            var list = new List<CandleBar>(barsEl.GetArrayLength());
            foreach (var b in barsEl.EnumerateArray())
            {
                var openMs = GetLong(b, "t");
                if (openMs <= 0)
                {
                    continue;
                }

                var openTime = DateTimeOffset.FromUnixTimeMilliseconds(openMs);
                if (openTime < start || openTime > end)
                {
                    continue;
                }

                var closeMs = GetLong(b, "T");
                if (closeMs <= 0)
                {
                    closeMs = openMs + IntervalToMs(interval) - 1;
                }

                list.Add(new CandleBar
                {
                    Symbol = symbol,
                    Interval = interval,
                    OpenTime = openTime,
                    CloseTime = DateTimeOffset.FromUnixTimeMilliseconds(closeMs),
                    Open = GetDec(b, "o"),
                    High = GetDec(b, "h"),
                    Low = GetDec(b, "l"),
                    Close = GetDec(b, "c"),
                    Volume = GetDec(b, "v"),
                    QuoteVolume = GetDec(b, "qv"),
                    TradeCount = (int)GetLong(b, "n"),
                    TakerBuyVolume = GetDec(b, "tbv"),
                    TakerBuyQuoteVolume = GetDec(b, "tbq"),
                    IsClosed = true
                });
            }

            if (list.Count < 40)
            {
                return null;
            }

            return list.OrderBy(x => x.OpenTime).ToList();
        }
        catch
        {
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

    private static long GetLong(JsonElement el, string name)
    {
        if (!el.TryGetProperty(name, out var p))
        {
            return 0;
        }

        return p.ValueKind switch
        {
            JsonValueKind.Number => p.TryGetInt64(out var n) ? n : (long)p.GetDouble(),
            JsonValueKind.String => long.TryParse(p.GetString(), NumberStyles.Any, CultureInfo.InvariantCulture, out var s) ? s : 0,
            _ => 0
        };
    }

    private static decimal GetDec(JsonElement el, string name)
    {
        if (!el.TryGetProperty(name, out var p))
        {
            return 0m;
        }

        return p.ValueKind switch
        {
            JsonValueKind.Number => p.TryGetDecimal(out var d) ? d : (decimal)p.GetDouble(),
            JsonValueKind.String => decimal.TryParse(p.GetString(), NumberStyles.Any, CultureInfo.InvariantCulture, out var s) ? s : 0m,
            _ => 0m
        };
    }
}

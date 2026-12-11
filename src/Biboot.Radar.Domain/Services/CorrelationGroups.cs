namespace Biboot.Radar.Domain.Services;

/// <summary>
/// Coarse correlation buckets — at most one open position per group.
/// </summary>
public static class CorrelationGroups
{
    private static readonly HashSet<string> Memes = new(StringComparer.OrdinalIgnoreCase)
    {
        "1000PEPE", "1000SHIB", "1000BONK", "1000FLOKI", "1000SATS", "DOGE", "WIF", "MEME",
        "PNUT", "ACT", "GOAT", "NEIRO", "HIPPO", "MOODENG", "POPCAT", "MEW", "BRETT", "BANANA"
    };

    private static readonly HashSet<string> Ai = new(StringComparer.OrdinalIgnoreCase)
    {
        "RENDER", "FET", "TAO", "AI16Z", "AIXBT", "GRIFFAIN", "ARKM", "WLD", "IO"
    };

    private static readonly HashSet<string> L1 = new(StringComparer.OrdinalIgnoreCase)
    {
        "SOL", "AVAX", "NEAR", "APT", "SUI", "SEI", "TON", "ADA", "DOT", "ATOM", "TRX", "XRP", "LTC", "BCH"
    };

    public static string Of(string symbol)
    {
        var baseSym = symbol.ToUpperInvariant()
            .Replace("USDT", "", StringComparison.Ordinal)
            .Replace("USDC", "", StringComparison.Ordinal);

        if (baseSym is "BTC" or "BTCDOM")
        {
            return "BTC";
        }

        if (baseSym is "ETH" or "STETH" or "RETH")
        {
            return "ETH";
        }

        if (Memes.Contains(baseSym) || baseSym.StartsWith("1000", StringComparison.Ordinal))
        {
            return "MEME";
        }

        if (Ai.Contains(baseSym))
        {
            return "AI";
        }

        if (L1.Contains(baseSym))
        {
            return "L1";
        }

        // Default: own bucket (still enforces one-per-symbol via group uniqueness).
        return "SOLO:" + baseSym;
    }
}

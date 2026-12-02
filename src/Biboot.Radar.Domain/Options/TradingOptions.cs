namespace Biboot.Radar.Domain.Options;

public sealed class TradingOptions
{
    public const string SectionName = "Trading";

    /// <summary>Master switch — even with keys saved, disabled blocks live orders.</summary>
    public bool Enabled { get; set; } = true;

    /// <summary>Use Binance Futures testnet when true.</summary>
    public bool UseTestnet { get; set; } = false;

    public string RestBaseUrl { get; set; } = "https://fapi.binance.com";
    public string TestnetRestBaseUrl { get; set; } = "https://testnet.binancefuture.com";

    public int DefaultLeverage { get; set; } = 6;
    public decimal RiskPercentPerTrade { get; set; } = 0.5m;
    public decimal MaxNotionalUsdt { get; set; } = 250m;
    public bool PreferIsolatedMargin { get; set; } = true;

    /// <summary>Place TP1 as TAKE_PROFIT_MARKET closePosition (first exit target).</summary>
    public bool PlaceTakeProfit { get; set; } = true;

    /// <summary>Place STOP_MARKET closePosition for stop loss.</summary>
    public bool PlaceStopLoss { get; set; } = true;

    /// <summary>Master allow for auto-opening trades when a new Alert is created.</summary>
    public bool AllowAutoTrade { get; set; } = true;

    /// <summary>Max alerts auto-traded in one scan cycle.</summary>
    public int MaxAutoTradesPerScan { get; set; } = 10;

    /// <summary>
    /// After TP1: move SL into profit by this % of entry (covers open+close fees, slippage, funding).
    /// Default 0.20% ≈ ~0.08% round-trip taker + buffer.
    /// </summary>
    public decimal BreakevenFeeBufferPct { get; set; } = 0.20m;

    /// <summary>Extra ticks beyond the fee buffer so BE stop is not rejected as immediate-trigger.</summary>
    public int BreakevenExtraTicks { get; set; } = 3;
}

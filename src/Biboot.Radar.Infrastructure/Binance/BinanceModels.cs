using System.Text.Json.Serialization;

namespace Biboot.Radar.Infrastructure.Binance;

public sealed class ExchangeInfoResponse
{
    [JsonPropertyName("symbols")]
    public List<ExchangeSymbol> Symbols { get; set; } = [];
}

public sealed class ExchangeSymbol
{
    [JsonPropertyName("symbol")]
    public string Symbol { get; set; } = string.Empty;

    [JsonPropertyName("pair")]
    public string Pair { get; set; } = string.Empty;

    [JsonPropertyName("contractType")]
    public string ContractType { get; set; } = string.Empty;

    [JsonPropertyName("status")]
    public string Status { get; set; } = string.Empty;

    [JsonPropertyName("baseAsset")]
    public string BaseAsset { get; set; } = string.Empty;

    [JsonPropertyName("quoteAsset")]
    public string QuoteAsset { get; set; } = string.Empty;
}

public sealed class Ticker24h
{
    [JsonPropertyName("symbol")]
    public string Symbol { get; set; } = string.Empty;

    [JsonPropertyName("lastPrice")]
    public string LastPrice { get; set; } = "0";

    [JsonPropertyName("quoteVolume")]
    public string QuoteVolume { get; set; } = "0";
}

public sealed class OrderBookDepth
{
    [JsonPropertyName("bids")]
    public List<List<string>> Bids { get; set; } = [];

    [JsonPropertyName("asks")]
    public List<List<string>> Asks { get; set; } = [];
}

public sealed class OpenInterestResponse
{
    [JsonPropertyName("symbol")]
    public string Symbol { get; set; } = string.Empty;

    [JsonPropertyName("openInterest")]
    public string OpenInterest { get; set; } = "0";

    [JsonPropertyName("time")]
    public long Time { get; set; }
}

public sealed class FundingRateResponse
{
    [JsonPropertyName("symbol")]
    public string Symbol { get; set; } = string.Empty;

    [JsonPropertyName("fundingRate")]
    public string FundingRate { get; set; } = "0";

    [JsonPropertyName("fundingTime")]
    public long FundingTime { get; set; }
}

public sealed class LongShortRatioResponse
{
    [JsonPropertyName("symbol")]
    public string Symbol { get; set; } = string.Empty;

    [JsonPropertyName("longShortRatio")]
    public string LongShortRatio { get; set; } = "0";

    [JsonPropertyName("longAccount")]
    public string LongAccount { get; set; } = "0";

    [JsonPropertyName("shortAccount")]
    public string ShortAccount { get; set; } = "0";

    [JsonPropertyName("timestamp")]
    public long Timestamp { get; set; }
}

public sealed class TakerLongShortRatioResponse
{
    [JsonPropertyName("buySellRatio")]
    public string BuySellRatio { get; set; } = "0";

    [JsonPropertyName("buyVol")]
    public string BuyVol { get; set; } = "0";

    [JsonPropertyName("sellVol")]
    public string SellVol { get; set; } = "0";

    [JsonPropertyName("timestamp")]
    public long Timestamp { get; set; }
}

public sealed class OpenInterestHistResponse
{
    [JsonPropertyName("symbol")]
    public string Symbol { get; set; } = string.Empty;

    [JsonPropertyName("sumOpenInterest")]
    public string SumOpenInterest { get; set; } = "0";

    [JsonPropertyName("timestamp")]
    public long Timestamp { get; set; }
}

public sealed class AggTradeEvent
{
    [JsonPropertyName("e")]
    public string EventType { get; set; } = string.Empty;

    [JsonPropertyName("s")]
    public string Symbol { get; set; } = string.Empty;

    [JsonPropertyName("p")]
    public string Price { get; set; } = "0";

    [JsonPropertyName("q")]
    public string Quantity { get; set; } = "0";

    [JsonPropertyName("T")]
    public long TradeTime { get; set; }

    [JsonPropertyName("m")]
    public bool IsBuyerMaker { get; set; }
}

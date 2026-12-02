using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Biboot.Radar.Domain.Options;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace Biboot.Radar.Infrastructure.Binance;

public sealed class SymbolLotFilters
{
    public string Symbol { get; init; } = string.Empty;
    public decimal StepSize { get; init; }
    public decimal MinQty { get; init; }
    public decimal TickSize { get; init; }
    public decimal MinNotional { get; init; }
}

public sealed class FuturesOrderResult
{
    public bool Ok { get; init; }
    public string? OrderId { get; init; }
    public string? ClientOrderId { get; init; }
    public string? Status { get; init; }
    public string? Raw { get; init; }
    public string? Error { get; init; }
}

public sealed class FuturesOpenPosition
{
    public string Symbol { get; init; } = string.Empty;
    public string Side { get; init; } = string.Empty;
    public string PositionSide { get; init; } = "BOTH";
    public decimal PositionAmt { get; init; }
    public decimal EntryPrice { get; init; }
    public decimal MarkPrice { get; init; }
    public decimal UnrealizedPnl { get; init; }
    public decimal LiquidationPrice { get; init; }
    public int Leverage { get; init; }
    public string MarginType { get; init; } = string.Empty;
    public decimal IsolatedMargin { get; init; }
    public decimal Notional { get; init; }
    public decimal RoePercent { get; init; }
    public long UpdateTime { get; init; }
}

public sealed class FuturesIncomeRow
{
    public string Symbol { get; init; } = string.Empty;
    public string IncomeType { get; init; } = string.Empty;
    public decimal Income { get; init; }
    public string Asset { get; init; } = "USDT";
    public string Info { get; init; } = string.Empty;
    public long TranId { get; init; }
    public string TradeId { get; init; } = string.Empty;
    public DateTimeOffset Time { get; init; }
}

public interface IBinanceFuturesTradeClient
{
    Task<(bool Ok, string Message, decimal AvailableUsdt)> PingAsync(
        string apiKey,
        string apiSecret,
        bool useTestnet,
        CancellationToken ct);

    Task<IReadOnlyList<FuturesOpenPosition>> GetOpenPositionsAsync(
        string apiKey,
        string apiSecret,
        bool useTestnet,
        CancellationToken ct);

    Task<IReadOnlyList<FuturesIncomeRow>> GetIncomeHistoryAsync(
        string apiKey,
        string apiSecret,
        bool useTestnet,
        DateTimeOffset startTime,
        DateTimeOffset endTime,
        string? incomeType,
        int limit,
        CancellationToken ct);

    Task<SymbolLotFilters?> GetLotFiltersAsync(
        string apiKey,
        string apiSecret,
        bool useTestnet,
        string symbol,
        CancellationToken ct);

    Task<FuturesOrderResult> SetLeverageAsync(
        string apiKey,
        string apiSecret,
        bool useTestnet,
        string symbol,
        int leverage,
        CancellationToken ct);

    Task<FuturesOrderResult> SetMarginTypeAsync(
        string apiKey,
        string apiSecret,
        bool useTestnet,
        string symbol,
        string marginType,
        CancellationToken ct);

    Task<FuturesOrderResult> PlaceMarketOrderAsync(
        string apiKey,
        string apiSecret,
        bool useTestnet,
        string symbol,
        string side,
        decimal quantity,
        CancellationToken ct);

    Task<FuturesOrderResult> PlaceClosePositionStopAsync(
        string apiKey,
        string apiSecret,
        bool useTestnet,
        string symbol,
        string side,
        string type,
        decimal stopPrice,
        CancellationToken ct);

    /// <summary>Partial reduce-only conditional TP/SL (quantity, not closePosition).</summary>
    Task<FuturesOrderResult> PlaceReduceOnlyAlgoAsync(
        string apiKey,
        string apiSecret,
        bool useTestnet,
        string symbol,
        string side,
        string type,
        decimal stopPrice,
        decimal quantity,
        CancellationToken ct);

    Task<FuturesOrderResult> CancelAlgoOrderAsync(
        string apiKey,
        string apiSecret,
        bool useTestnet,
        string symbol,
        string algoId,
        CancellationToken ct);

    /// <summary>Public mark/index price from premiumIndex (no trading key required).</summary>
    Task<decimal?> GetMarkPriceAsync(bool useTestnet, string symbol, CancellationToken ct);
}

public sealed class BinanceFuturesTradeClient : IBinanceFuturesTradeClient
{
    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        PropertyNameCaseInsensitive = true
    };

    private readonly IHttpClientFactory _httpFactory;
    private readonly TradingOptions _options;
    private readonly ILogger<BinanceFuturesTradeClient> _logger;
    private readonly Dictionary<string, SymbolLotFilters> _lotCache = new(StringComparer.OrdinalIgnoreCase);
    private readonly object _lotGate = new();

    public BinanceFuturesTradeClient(
        IHttpClientFactory httpFactory,
        IOptions<TradingOptions> options,
        ILogger<BinanceFuturesTradeClient> logger)
    {
        _httpFactory = httpFactory;
        _options = options.Value;
        _logger = logger;
    }

    public async Task<(bool Ok, string Message, decimal AvailableUsdt)> PingAsync(
        string apiKey,
        string apiSecret,
        bool useTestnet,
        CancellationToken ct)
    {
        try
        {
            var json = await SignedGetAsync(apiKey, apiSecret, useTestnet, "fapi/v2/balance", [], ct);
            using var doc = JsonDocument.Parse(json);
            decimal available = 0m;
            if (doc.RootElement.ValueKind == JsonValueKind.Array)
            {
                foreach (var row in doc.RootElement.EnumerateArray())
                {
                    if (!string.Equals(row.GetProperty("asset").GetString(), "USDT", StringComparison.OrdinalIgnoreCase))
                    {
                        continue;
                    }

                    if (row.TryGetProperty("availableBalance", out var ab) &&
                        decimal.TryParse(ab.GetString(), NumberStyles.Float, CultureInfo.InvariantCulture, out var bal))
                    {
                        available = bal;
                    }
                }
            }

            return (true, "Binance Futures credentials OK", available);
        }
        catch (Exception ex)
        {
            return (false, ex.Message, 0m);
        }
    }

    public async Task<IReadOnlyList<FuturesOpenPosition>> GetOpenPositionsAsync(
        string apiKey,
        string apiSecret,
        bool useTestnet,
        CancellationToken ct)
    {
        var json = await SignedGetAsync(apiKey, apiSecret, useTestnet, "fapi/v2/positionRisk", [], ct);
        using var doc = JsonDocument.Parse(json);
        if (doc.RootElement.ValueKind != JsonValueKind.Array)
        {
            return [];
        }

        var list = new List<FuturesOpenPosition>();
        foreach (var row in doc.RootElement.EnumerateArray())
        {
            var amt = ParseDecProp(row, "positionAmt");
            if (amt == 0m)
            {
                continue;
            }

            var entry = ParseDecProp(row, "entryPrice");
            var mark = ParseDecProp(row, "markPrice");
            var pnl = ParseDecProp(row, "unRealizedProfit");
            var notional = Math.Abs(ParseDecProp(row, "notional"));
            if (notional <= 0m && mark > 0m)
            {
                notional = Math.Abs(amt) * mark;
            }

            var isolated = ParseDecProp(row, "isolatedMargin");
            var leverage = (int)ParseDecProp(row, "leverage");
            if (leverage <= 0)
            {
                leverage = 1;
            }

            // Approximate margin for ROE: isolated wallet, else notional/leverage.
            var margin = isolated > 0m ? isolated : notional / leverage;
            var roe = margin > 0m ? pnl / margin * 100m : 0m;

            list.Add(new FuturesOpenPosition
            {
                Symbol = row.TryGetProperty("symbol", out var sym) ? sym.GetString() ?? "" : "",
                Side = amt > 0m ? "LONG" : "SHORT",
                PositionSide = row.TryGetProperty("positionSide", out var ps) ? ps.GetString() ?? "BOTH" : "BOTH",
                PositionAmt = amt,
                EntryPrice = entry,
                MarkPrice = mark,
                UnrealizedPnl = pnl,
                LiquidationPrice = ParseDecProp(row, "liquidationPrice"),
                Leverage = leverage,
                MarginType = row.TryGetProperty("marginType", out var mt) ? mt.GetString() ?? "" : "",
                IsolatedMargin = isolated,
                Notional = notional,
                RoePercent = roe,
                UpdateTime = row.TryGetProperty("updateTime", out var ut) && ut.TryGetInt64(out var ms) ? ms : 0
            });
        }

        return list
            .OrderByDescending(p => Math.Abs(p.UnrealizedPnl))
            .ToList();
    }

    public async Task<IReadOnlyList<FuturesIncomeRow>> GetIncomeHistoryAsync(
        string apiKey,
        string apiSecret,
        bool useTestnet,
        DateTimeOffset startTime,
        DateTimeOffset endTime,
        string? incomeType,
        int limit,
        CancellationToken ct)
    {
        var parameters = new Dictionary<string, string>
        {
            ["startTime"] = startTime.ToUnixTimeMilliseconds().ToString(CultureInfo.InvariantCulture),
            ["endTime"] = endTime.ToUnixTimeMilliseconds().ToString(CultureInfo.InvariantCulture),
            ["limit"] = Math.Clamp(limit, 1, 1000).ToString(CultureInfo.InvariantCulture)
        };
        if (!string.IsNullOrWhiteSpace(incomeType))
        {
            parameters["incomeType"] = incomeType.Trim().ToUpperInvariant();
        }

        var json = await SignedGetAsync(apiKey, apiSecret, useTestnet, "fapi/v1/income", parameters, ct);
        using var doc = JsonDocument.Parse(json);
        if (doc.RootElement.ValueKind != JsonValueKind.Array)
        {
            return [];
        }

        var list = new List<FuturesIncomeRow>();
        foreach (var row in doc.RootElement.EnumerateArray())
        {
            long timeMs = 0;
            if (row.TryGetProperty("time", out var t))
            {
                if (t.ValueKind == JsonValueKind.Number)
                {
                    t.TryGetInt64(out timeMs);
                }
                else
                {
                    long.TryParse(t.GetString(), NumberStyles.Integer, CultureInfo.InvariantCulture, out timeMs);
                }
            }

            long tranId = 0;
            if (row.TryGetProperty("tranId", out var tid))
            {
                if (tid.ValueKind == JsonValueKind.Number)
                {
                    tid.TryGetInt64(out tranId);
                }
                else
                {
                    long.TryParse(tid.GetString(), NumberStyles.Integer, CultureInfo.InvariantCulture, out tranId);
                }
            }

            list.Add(new FuturesIncomeRow
            {
                Symbol = row.TryGetProperty("symbol", out var sym) ? sym.GetString() ?? "" : "",
                IncomeType = row.TryGetProperty("incomeType", out var it) ? it.GetString() ?? "" : "",
                Income = ParseDecProp(row, "income"),
                Asset = row.TryGetProperty("asset", out var asset) ? asset.GetString() ?? "USDT" : "USDT",
                Info = row.TryGetProperty("info", out var info) ? info.GetString() ?? "" : "",
                TranId = tranId,
                TradeId = row.TryGetProperty("tradeId", out var tradeId) ? tradeId.ToString() : "",
                Time = timeMs > 0
                    ? DateTimeOffset.FromUnixTimeMilliseconds(timeMs)
                    : DateTimeOffset.UtcNow
            });
        }

        return list.OrderByDescending(x => x.Time).ToList();
    }

    private static decimal ParseDecProp(JsonElement row, string name)
    {
        if (!row.TryGetProperty(name, out var prop))
        {
            return 0m;
        }

        if (prop.ValueKind == JsonValueKind.Number && prop.TryGetDecimal(out var num))
        {
            return num;
        }

        return decimal.TryParse(prop.GetString(), NumberStyles.Float, CultureInfo.InvariantCulture, out var parsed)
            ? parsed
            : 0m;
    }

    public async Task<SymbolLotFilters?> GetLotFiltersAsync(
        string apiKey,
        string apiSecret,
        bool useTestnet,
        string symbol,
        CancellationToken ct)
    {
        lock (_lotGate)
        {
            if (_lotCache.TryGetValue(symbol, out var cached))
            {
                return cached;
            }
        }

        // exchangeInfo is public — no signature required.
        var http = _httpFactory.CreateClient(nameof(BinanceFuturesTradeClient));
        using var response = await http.GetAsync(new Uri(new Uri(BaseUrl(useTestnet).TrimEnd('/') + "/"), "fapi/v1/exchangeInfo"), ct);
        var body = await response.Content.ReadAsStringAsync(ct);
        if (!response.IsSuccessStatusCode)
        {
            throw new InvalidOperationException($"exchangeInfo failed: {TrimError(body)}");
        }

        using var doc = JsonDocument.Parse(body);
        foreach (var sym in doc.RootElement.GetProperty("symbols").EnumerateArray())
        {
            var name = sym.GetProperty("symbol").GetString() ?? "";
            if (!string.Equals(name, symbol, StringComparison.OrdinalIgnoreCase))
            {
                continue;
            }

            decimal step = 0.001m, minQty = 0.001m, tick = 0.01m, minNotional = 5m;
            foreach (var filter in sym.GetProperty("filters").EnumerateArray())
            {
                var type = filter.GetProperty("filterType").GetString();
                if (type is "LOT_SIZE" or "MARKET_LOT_SIZE")
                {
                    step = ParseDec(filter, "stepSize", step);
                    minQty = ParseDec(filter, "minQty", minQty);
                }
                else if (type == "PRICE_FILTER")
                {
                    tick = ParseDec(filter, "tickSize", tick);
                }
                else if (type is "MIN_NOTIONAL" or "NOTIONAL")
                {
                    minNotional = ParseDec(filter, "notional", ParseDec(filter, "minNotional", minNotional));
                }
            }

            var filters = new SymbolLotFilters
            {
                Symbol = name,
                StepSize = step,
                MinQty = minQty,
                TickSize = tick,
                MinNotional = minNotional
            };
            lock (_lotGate)
            {
                _lotCache[name] = filters;
            }

            return filters;
        }

        return null;
    }

    public Task<FuturesOrderResult> SetLeverageAsync(
        string apiKey,
        string apiSecret,
        bool useTestnet,
        string symbol,
        int leverage,
        CancellationToken ct) =>
        SignedTradeAsync(apiKey, apiSecret, useTestnet, "fapi/v1/leverage", new Dictionary<string, string>
        {
            ["symbol"] = symbol.ToUpperInvariant(),
            ["leverage"] = leverage.ToString(CultureInfo.InvariantCulture)
        }, ct);

    public async Task<FuturesOrderResult> SetMarginTypeAsync(
        string apiKey,
        string apiSecret,
        bool useTestnet,
        string symbol,
        string marginType,
        CancellationToken ct)
    {
        var result = await SignedTradeAsync(apiKey, apiSecret, useTestnet, "fapi/v1/marginType", new Dictionary<string, string>
        {
            ["symbol"] = symbol.ToUpperInvariant(),
            ["marginType"] = marginType.ToUpperInvariant()
        }, ct);

        if (!result.Ok &&
            result.Error is not null &&
            (result.Error.Contains("-4046", StringComparison.Ordinal) ||
             result.Error.Contains("No need to change", StringComparison.OrdinalIgnoreCase)))
        {
            return new FuturesOrderResult { Ok = true, Status = "UNCHANGED", Raw = result.Error };
        }

        return result;
    }

    public Task<FuturesOrderResult> PlaceMarketOrderAsync(
        string apiKey,
        string apiSecret,
        bool useTestnet,
        string symbol,
        string side,
        decimal quantity,
        CancellationToken ct) =>
        SignedTradeAsync(apiKey, apiSecret, useTestnet, "fapi/v1/order", new Dictionary<string, string>
        {
            ["symbol"] = symbol.ToUpperInvariant(),
            ["side"] = side.ToUpperInvariant(),
            ["type"] = "MARKET",
            ["quantity"] = FormatDecimal(quantity),
            ["newOrderRespType"] = "RESULT"
        }, ct);

    public Task<FuturesOrderResult> PlaceClosePositionStopAsync(
        string apiKey,
        string apiSecret,
        bool useTestnet,
        string symbol,
        string side,
        string type,
        decimal stopPrice,
        CancellationToken ct) =>
        // Binance moved STOP_MARKET / TAKE_PROFIT_MARKET off /fapi/v1/order onto Algo Order API.
        SignedTradeAsync(apiKey, apiSecret, useTestnet, "fapi/v1/algoOrder", new Dictionary<string, string>
        {
            ["algoType"] = "CONDITIONAL",
            ["symbol"] = symbol.ToUpperInvariant(),
            ["side"] = side.ToUpperInvariant(),
            ["type"] = type.ToUpperInvariant(),
            ["triggerPrice"] = FormatDecimal(stopPrice),
            ["closePosition"] = "true",
            ["workingType"] = "MARK_PRICE",
            ["priceProtect"] = "TRUE"
        }, ct);

    public Task<FuturesOrderResult> PlaceReduceOnlyAlgoAsync(
        string apiKey,
        string apiSecret,
        bool useTestnet,
        string symbol,
        string side,
        string type,
        decimal stopPrice,
        decimal quantity,
        CancellationToken ct) =>
        SignedTradeAsync(apiKey, apiSecret, useTestnet, "fapi/v1/algoOrder", new Dictionary<string, string>
        {
            ["algoType"] = "CONDITIONAL",
            ["symbol"] = symbol.ToUpperInvariant(),
            ["side"] = side.ToUpperInvariant(),
            ["type"] = type.ToUpperInvariant(),
            ["triggerPrice"] = FormatDecimal(stopPrice),
            ["quantity"] = FormatDecimal(quantity),
            ["reduceOnly"] = "true",
            ["workingType"] = "MARK_PRICE",
            ["priceProtect"] = "TRUE"
        }, ct);

    public async Task<FuturesOrderResult> CancelAlgoOrderAsync(
        string apiKey,
        string apiSecret,
        bool useTestnet,
        string symbol,
        string algoId,
        CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(algoId) ||
            string.Equals(algoId, "existing", StringComparison.OrdinalIgnoreCase))
        {
            return new FuturesOrderResult { Ok = true, Status = "SKIPPED" };
        }

        try
        {
            var json = await SignedDeleteAsync(
                apiKey,
                apiSecret,
                useTestnet,
                "fapi/v1/algoOrder",
                new Dictionary<string, string>
                {
                    ["symbol"] = symbol.ToUpperInvariant(),
                    ["algoId"] = algoId
                },
                ct);
            return new FuturesOrderResult { Ok = true, OrderId = algoId, Status = "CANCELED", Raw = json };
        }
        catch (Exception ex)
        {
            // Already filled/canceled is fine for scale-out.
            if (ex.Message.Contains("Unknown order", StringComparison.OrdinalIgnoreCase) ||
                ex.Message.Contains("does not exist", StringComparison.OrdinalIgnoreCase) ||
                ex.Message.Contains("-2011", StringComparison.Ordinal))
            {
                return new FuturesOrderResult { Ok = true, OrderId = algoId, Status = "GONE", Error = ex.Message };
            }

            _logger.LogWarning(ex, "Cancel algo order failed {Symbol} {AlgoId}", symbol, algoId);
            return new FuturesOrderResult { Ok = false, Error = ex.Message };
        }
    }

    public async Task<decimal?> GetMarkPriceAsync(bool useTestnet, string symbol, CancellationToken ct)
    {
        try
        {
            var http = _httpFactory.CreateClient(nameof(BinanceFuturesTradeClient));
            var url =
                $"{BaseUrl(useTestnet).TrimEnd('/')}/fapi/v1/premiumIndex?symbol={Uri.EscapeDataString(symbol.ToUpperInvariant())}";
            using var response = await http.GetAsync(url, ct);
            var body = await response.Content.ReadAsStringAsync(ct);
            if (!response.IsSuccessStatusCode)
            {
                _logger.LogDebug("premiumIndex failed for {Symbol}: {Body}", symbol, TrimError(body));
                return null;
            }

            using var doc = JsonDocument.Parse(body);
            if (doc.RootElement.TryGetProperty("markPrice", out var mp) &&
                decimal.TryParse(mp.GetString(), NumberStyles.Float, CultureInfo.InvariantCulture, out var mark) &&
                mark > 0m)
            {
                return mark;
            }

            return null;
        }
        catch (Exception ex)
        {
            _logger.LogDebug(ex, "GetMarkPriceAsync failed for {Symbol}", symbol);
            return null;
        }
    }

    private async Task<FuturesOrderResult> SignedTradeAsync(
        string apiKey,
        string apiSecret,
        bool useTestnet,
        string path,
        Dictionary<string, string> parameters,
        CancellationToken ct)
    {
        try
        {
            var json = await SignedPostAsync(apiKey, apiSecret, useTestnet, path, parameters, ct);
            using var doc = JsonDocument.Parse(json);
            var root = doc.RootElement;
            string? orderId = null;
            if (root.TryGetProperty("orderId", out var id))
            {
                orderId = id.ToString();
            }
            else if (root.TryGetProperty("algoId", out var algoId))
            {
                orderId = algoId.ToString();
            }

            string? clientOrderId = null;
            if (root.TryGetProperty("clientOrderId", out var cid))
            {
                clientOrderId = cid.GetString();
            }
            else if (root.TryGetProperty("clientAlgoId", out var caid))
            {
                clientOrderId = caid.GetString();
            }

            string? status = null;
            if (root.TryGetProperty("status", out var st))
            {
                status = st.GetString();
            }
            else if (root.TryGetProperty("algoStatus", out var ast))
            {
                status = ast.GetString();
            }

            return new FuturesOrderResult
            {
                Ok = true,
                OrderId = orderId,
                ClientOrderId = clientOrderId,
                Status = status ?? "OK",
                Raw = json
            };
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Binance trade call failed {Path}", path);
            return new FuturesOrderResult { Ok = false, Error = ex.Message };
        }
    }

    private async Task<string> SignedGetAsync(
        string apiKey,
        string apiSecret,
        bool useTestnet,
        string path,
        Dictionary<string, string> parameters,
        CancellationToken ct)
    {
        parameters["timestamp"] = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds().ToString(CultureInfo.InvariantCulture);
        parameters["recvWindow"] = "5000";
        var query = BuildQuery(parameters);
        var signature = Sign(query, apiSecret);
        var url = $"{path}?{query}&signature={signature}";

        var http = _httpFactory.CreateClient(nameof(BinanceFuturesTradeClient));
        using var request = new HttpRequestMessage(HttpMethod.Get, new Uri(new Uri(BaseUrl(useTestnet).TrimEnd('/') + "/"), url));
        request.Headers.TryAddWithoutValidation("X-MBX-APIKEY", apiKey);
        using var response = await http.SendAsync(request, ct);
        var body = await response.Content.ReadAsStringAsync(ct);
        if (!response.IsSuccessStatusCode)
        {
            throw new InvalidOperationException(TrimError(body));
        }

        return body;
    }

    private async Task<string> SignedPostAsync(
        string apiKey,
        string apiSecret,
        bool useTestnet,
        string path,
        Dictionary<string, string> parameters,
        CancellationToken ct)
    {
        parameters["timestamp"] = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds().ToString(CultureInfo.InvariantCulture);
        parameters["recvWindow"] = "5000";
        var query = BuildQuery(parameters);
        var signature = Sign(query, apiSecret);
        var url = $"{path}?{query}&signature={signature}";

        var http = _httpFactory.CreateClient(nameof(BinanceFuturesTradeClient));
        using var request = new HttpRequestMessage(HttpMethod.Post, new Uri(new Uri(BaseUrl(useTestnet).TrimEnd('/') + "/"), url));
        request.Headers.TryAddWithoutValidation("X-MBX-APIKEY", apiKey);
        using var response = await http.SendAsync(request, ct);
        var body = await response.Content.ReadAsStringAsync(ct);
        if (!response.IsSuccessStatusCode)
        {
            throw new InvalidOperationException(TrimError(body));
        }

        return body;
    }

    private async Task<string> SignedDeleteAsync(
        string apiKey,
        string apiSecret,
        bool useTestnet,
        string path,
        Dictionary<string, string> parameters,
        CancellationToken ct)
    {
        parameters["timestamp"] = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds().ToString(CultureInfo.InvariantCulture);
        parameters["recvWindow"] = "5000";
        var query = BuildQuery(parameters);
        var signature = Sign(query, apiSecret);
        var url = $"{path}?{query}&signature={signature}";

        var http = _httpFactory.CreateClient(nameof(BinanceFuturesTradeClient));
        using var request = new HttpRequestMessage(HttpMethod.Delete, new Uri(new Uri(BaseUrl(useTestnet).TrimEnd('/') + "/"), url));
        request.Headers.TryAddWithoutValidation("X-MBX-APIKEY", apiKey);
        using var response = await http.SendAsync(request, ct);
        var body = await response.Content.ReadAsStringAsync(ct);
        if (!response.IsSuccessStatusCode)
        {
            throw new InvalidOperationException(TrimError(body));
        }

        return body;
    }

    private string BaseUrl(bool useTestnet) =>
        useTestnet ? _options.TestnetRestBaseUrl : _options.RestBaseUrl;

    private static string BuildQuery(Dictionary<string, string> parameters) =>
        string.Join("&", parameters.Select(kv => $"{kv.Key}={kv.Value}"));

    private static string Sign(string payload, string secret)
    {
        using var hmac = new HMACSHA256(Encoding.UTF8.GetBytes(secret));
        var hash = hmac.ComputeHash(Encoding.UTF8.GetBytes(payload));
        return Convert.ToHexString(hash).ToLowerInvariant();
    }

    private static string FormatDecimal(decimal value)
    {
        var text = value.ToString(CultureInfo.InvariantCulture);
        if (text.Contains('E') || text.Contains('e'))
        {
            text = value.ToString("0.############################", CultureInfo.InvariantCulture);
        }

        return text;
    }

    private static decimal ParseDec(JsonElement filter, string name, decimal fallback)
    {
        if (filter.TryGetProperty(name, out var prop) &&
            decimal.TryParse(prop.GetString(), NumberStyles.Float, CultureInfo.InvariantCulture, out var value))
        {
            return value;
        }

        return fallback;
    }

    private static string TrimError(string body)
    {
        try
        {
            using var doc = JsonDocument.Parse(body);
            if (doc.RootElement.TryGetProperty("msg", out var msg))
            {
                return msg.GetString() ?? body;
            }
        }
        catch
        {
            // ignore
        }

        return body.Length > 300 ? body[..300] : body;
    }
}

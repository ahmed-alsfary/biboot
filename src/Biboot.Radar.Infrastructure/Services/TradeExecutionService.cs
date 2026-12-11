using System.Globalization;
using System.Text.Json;
using Biboot.Radar.Domain.Entities;
using Biboot.Radar.Domain.Enums;
using Biboot.Radar.Domain.Options;
using Biboot.Radar.Domain.Services;
using Biboot.Radar.Infrastructure.Binance;
using Biboot.Radar.Infrastructure.Persistence;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace Biboot.Radar.Infrastructure.Services;

public sealed class TradingCredentialsDto
{
    public string ApiKey { get; set; } = string.Empty;
    public string ApiSecret { get; set; } = string.Empty;
    public bool UseTestnet { get; set; }
    public bool Enabled { get; set; } = true;
    /// <summary>When true, every new Alert auto-opens Market + SL + TP1.</summary>
    public bool AutoTradeEnabled { get; set; }
    public int Leverage { get; set; }
    public decimal RiskPercentPerTrade { get; set; }
    public decimal MaxNotionalUsdt { get; set; }
}

public sealed record TradingStatusDto
{
    public bool Configured { get; init; }
    public bool Enabled { get; init; }
    public bool AutoTradeEnabled { get; init; }
    public bool UseTestnet { get; init; }
    public string ApiKeyMasked { get; init; } = string.Empty;
    public int Leverage { get; init; }
    public decimal RiskPercentPerTrade { get; init; }
    public decimal MaxNotionalUsdt { get; init; }
    public decimal? AvailableUsdt { get; init; }
    public string? LastError { get; init; }
}

public sealed class OpenTradeRequest
{
    public long? NotificationId { get; set; }
    public long? SignalId { get; set; }
    public bool Confirm { get; set; }
    /// <summary>True when opened by auto-trade scanner (not manual UI).</summary>
    public bool AutoTriggered { get; set; }
    public int? Leverage { get; set; }
    public decimal? RiskPercentPerTrade { get; set; }
    public decimal? MaxNotionalUsdt { get; set; }
}

public sealed class AutoTradeToggleRequest
{
    public bool Enabled { get; set; }
}

public sealed class OpenTradeResult
{
    public bool Ok { get; init; }
    public string Message { get; init; } = string.Empty;
    public string? Symbol { get; init; }
    public string? Side { get; init; }
    public decimal Quantity { get; init; }
    public decimal Entry { get; init; }
    public decimal StopLoss { get; init; }
    public decimal TakeProfit { get; init; }
    public string TakeProfitLabel { get; init; } = "TP1";
    public decimal NotionalUsdt { get; init; }
    public decimal RiskUsdt { get; init; }
    public int Leverage { get; init; }
    public string? EntryOrderId { get; init; }
    public string? StopOrderId { get; init; }
    public string? TakeProfitOrderId { get; init; }
}

public interface ITradeExecutionService
{
    Task<TradingStatusDto> GetStatusAsync(CancellationToken ct = default);
    Task<TradingStatusDto> SaveCredentialsAsync(TradingCredentialsDto dto, CancellationToken ct = default);
    Task ClearCredentialsAsync(CancellationToken ct = default);
    Task<(bool Ok, string Message, decimal AvailableUsdt)> TestConnectionAsync(CancellationToken ct = default);
    Task<TradingStatusDto> SetAutoTradeAsync(bool enabled, CancellationToken ct = default);
    Task<bool> IsAutoTradeActiveAsync(CancellationToken ct = default);
    Task<OpenPositionsSnapshot> GetOpenPositionsAsync(CancellationToken ct = default);
    Task<TradeHistorySnapshot> GetTradeHistoryAsync(int days = 7, CancellationToken ct = default);
    Task<OpenTradeResult> OpenFromAlertAsync(OpenTradeRequest request, CancellationToken ct = default);
    /// <summary>Place SL + TP1 only (for an already-open Binance position from this alert).</summary>
    Task<OpenTradeResult> ProtectFromAlertAsync(OpenTradeRequest request, CancellationToken ct = default);

    /// <summary>Re-place SL/TP for radar bot trades that opened without protection.</summary>
    Task<OpenTradeResult> ProtectUnprotectedBotTradesAsync(CancellationToken ct = default);

    /// <summary>
    /// After TP1 takes half: move SL to near breakeven and arm TP2 on the remainder.
    /// </summary>
    Task ManageScaleOutsAsync(CancellationToken ct = default);
}

public sealed class OpenPositionsSnapshot
{
    public bool Ok { get; init; }
    public string Message { get; init; } = string.Empty;
    public decimal AvailableUsdt { get; init; }
    public decimal TotalUnrealizedPnl { get; init; }
    public int OpenCount { get; init; }
    public IReadOnlyList<FuturesOpenPosition> Positions { get; init; } = [];
    public DateTimeOffset FetchedAt { get; init; } = DateTimeOffset.UtcNow;
}

public sealed class TradeHistorySnapshot
{
    public bool Ok { get; init; }
    public string Message { get; init; } = string.Empty;
    public int Days { get; init; }
    public DateTimeOffset PeriodStart { get; init; }
    public DateTimeOffset PeriodEnd { get; init; }
    public decimal RealizedPnl { get; init; }
    public decimal FloatingPnl { get; init; }
    public decimal NetPnl { get; init; }
    public int OpenCount { get; init; }
    public int ClosedCount { get; init; }
    public IReadOnlyList<BotTradeHistoryItem> Items { get; init; } = [];
    public DateTimeOffset FetchedAt { get; init; } = DateTimeOffset.UtcNow;
}

public sealed class BotTradeHistoryItem
{
    public long Id { get; init; }
    public string Symbol { get; init; } = string.Empty;
    public string Side { get; init; } = string.Empty;
    public decimal Quantity { get; init; }
    public decimal Entry { get; init; }
    public decimal StopLoss { get; init; }
    public decimal TakeProfit { get; init; }
    public int Leverage { get; init; }
    public decimal NotionalUsdt { get; init; }
    public string Status { get; init; } = "OPEN";
    public bool IsAuto { get; init; }
    public bool ProtectionOk { get; init; }
    public decimal? RealizedPnl { get; init; }
    public decimal? UnrealizedPnl { get; init; }
    public string? EntryOrderId { get; init; }
    public DateTimeOffset OpenedAt { get; init; }
    public DateTimeOffset? ClosedAt { get; init; }
}

public sealed class TradeExecutionService : ITradeExecutionService
{
    private const string CredentialsKey = "trading_credentials";

    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        PropertyNameCaseInsensitive = true
    };

    private readonly IServiceScopeFactory _scopeFactory;
    private readonly IBinanceFuturesTradeClient _client;
    private readonly TradingOptions _defaults;
    private readonly IRadarActivityService _activity;
    private readonly ILogger<TradeExecutionService> _logger;

    public TradeExecutionService(
        IServiceScopeFactory scopeFactory,
        IBinanceFuturesTradeClient client,
        IOptions<TradingOptions> defaults,
        IRadarActivityService activity,
        ILogger<TradeExecutionService> logger)
    {
        _scopeFactory = scopeFactory;
        _client = client;
        _defaults = defaults.Value;
        _activity = activity;
        _logger = logger;
    }

    public async Task<TradingStatusDto> GetStatusAsync(CancellationToken ct = default)
    {
        var creds = await LoadCredentialsAsync(ct);
        if (creds is null || string.IsNullOrWhiteSpace(creds.ApiKey))
        {
            return new TradingStatusDto
            {
                Configured = false,
                Enabled = _defaults.Enabled,
                UseTestnet = _defaults.UseTestnet,
                Leverage = _defaults.DefaultLeverage,
                RiskPercentPerTrade = _defaults.RiskPercentPerTrade,
                MaxNotionalUsdt = _defaults.MaxNotionalUsdt
            };
        }

        return new TradingStatusDto
        {
            Configured = true,
            Enabled = creds.Enabled && _defaults.Enabled,
            AutoTradeEnabled = creds.AutoTradeEnabled && creds.Enabled && _defaults.Enabled && _defaults.AllowAutoTrade,
            UseTestnet = creds.UseTestnet,
            ApiKeyMasked = MaskKey(creds.ApiKey),
            Leverage = EffectiveLeverage(creds),
            RiskPercentPerTrade = EffectiveRisk(creds),
            MaxNotionalUsdt = EffectiveMaxNotional(creds)
        };
    }

    public async Task<TradingStatusDto> SaveCredentialsAsync(TradingCredentialsDto dto, CancellationToken ct = default)
    {
        if (string.IsNullOrWhiteSpace(dto.ApiKey) || string.IsNullOrWhiteSpace(dto.ApiSecret))
        {
            throw new InvalidOperationException("API key and secret are required.");
        }

        var existing = await LoadCredentialsAsync(ct);
        var merged = new TradingCredentialsDto
        {
            ApiKey = dto.ApiKey.Trim(),
            ApiSecret = dto.ApiSecret.Trim() == "********" && existing is not null
                ? existing.ApiSecret
                : dto.ApiSecret.Trim(),
            UseTestnet = dto.UseTestnet,
            Enabled = dto.Enabled,
            AutoTradeEnabled = dto.AutoTradeEnabled,
            Leverage = dto.Leverage > 0 ? dto.Leverage : _defaults.DefaultLeverage,
            RiskPercentPerTrade = dto.RiskPercentPerTrade > 0
                ? dto.RiskPercentPerTrade
                : _defaults.RiskPercentPerTrade,
            MaxNotionalUsdt = dto.MaxNotionalUsdt > 0
                ? dto.MaxNotionalUsdt
                : _defaults.MaxNotionalUsdt
        };

        if (string.IsNullOrWhiteSpace(merged.ApiSecret))
        {
            throw new InvalidOperationException("API secret is required.");
        }

        // Validate before saving.
        var ping = await _client.PingAsync(merged.ApiKey, merged.ApiSecret, merged.UseTestnet, ct);
        if (!ping.Ok)
        {
            throw new InvalidOperationException($"Binance rejected credentials: {ping.Message}");
        }

        await UpsertSettingAsync(CredentialsKey, JsonSerializer.Serialize(merged, JsonOptions), ct);
        await _activity.InfoAsync(
            "trading",
            $"Binance Futures connected ({MaskKey(merged.ApiKey)}, bal≈{ping.AvailableUsdt:0.##} USDT" +
            (merged.AutoTradeEnabled ? ", AUTO-TRADE ON" : ", auto-trade off") + ")",
            ct);

        var status = await GetStatusAsync(ct);
        return status with { AvailableUsdt = ping.AvailableUsdt };
    }

    public async Task<TradingStatusDto> SetAutoTradeAsync(bool enabled, CancellationToken ct = default)
    {
        var creds = await RequireCredentialsAsync(ct);
        if (!_defaults.AllowAutoTrade && enabled)
        {
            throw new InvalidOperationException("Auto-trade is disabled in server config (Trading:AllowAutoTrade=false).");
        }

        if (!creds.Enabled && enabled)
        {
            throw new InvalidOperationException("Enable trading first, then turn on auto-trade.");
        }

        creds.AutoTradeEnabled = enabled;
        await UpsertSettingAsync(CredentialsKey, JsonSerializer.Serialize(creds, JsonOptions), ct);
        await _activity.WarnAsync(
            "trading",
            enabled
                ? "AUTO-TRADE ON — Market + SL + TP1 half, then BE + TP2"
                : "AUTO-TRADE OFF — manual Open Trade only",
            ct);
        return await GetStatusAsync(ct);
    }

    public async Task<bool> IsAutoTradeActiveAsync(CancellationToken ct = default)
    {
        if (!_defaults.Enabled || !_defaults.AllowAutoTrade)
        {
            return false;
        }

        var creds = await LoadCredentialsAsync(ct);
        return creds is not null &&
               creds.Enabled &&
               creds.AutoTradeEnabled &&
               !string.IsNullOrWhiteSpace(creds.ApiKey) &&
               !string.IsNullOrWhiteSpace(creds.ApiSecret);
    }

    public async Task ClearCredentialsAsync(CancellationToken ct = default)
    {
        using var scope = _scopeFactory.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<RadarDbContext>();
        var row = await db.Settings.FirstOrDefaultAsync(x => x.Key == CredentialsKey, ct);
        if (row is not null)
        {
            db.Settings.Remove(row);
            await db.SaveChangesAsync(ct);
        }

        await _activity.InfoAsync("trading", "Binance trading credentials cleared", ct);
    }

    public async Task<(bool Ok, string Message, decimal AvailableUsdt)> TestConnectionAsync(CancellationToken ct = default)
    {
        var creds = await RequireCredentialsAsync(ct);
        var ping = await _client.PingAsync(creds.ApiKey, creds.ApiSecret, creds.UseTestnet, ct);
        if (ping.Ok)
        {
            await _activity.InfoAsync(
                "trading",
                $"Credentials OK · available {ping.AvailableUsdt:0.##} USDT",
                ct);
        }

        return ping;
    }

    public async Task<OpenPositionsSnapshot> GetOpenPositionsAsync(CancellationToken ct = default)
    {
        try
        {
            var creds = await RequireCredentialsAsync(ct);
            var ping = await _client.PingAsync(creds.ApiKey, creds.ApiSecret, creds.UseTestnet, ct);
            var positions = await _client.GetOpenPositionsAsync(
                creds.ApiKey, creds.ApiSecret, creds.UseTestnet, ct);
            var totalPnl = positions.Sum(p => p.UnrealizedPnl);
            return new OpenPositionsSnapshot
            {
                Ok = true,
                Message = positions.Count == 0 ? "No open positions" : $"{positions.Count} open position(s)",
                AvailableUsdt = ping.AvailableUsdt,
                TotalUnrealizedPnl = totalPnl,
                OpenCount = positions.Count,
                Positions = positions,
                FetchedAt = DateTimeOffset.UtcNow
            };
        }
        catch (Exception ex)
        {
            return new OpenPositionsSnapshot
            {
                Ok = false,
                Message = ex.Message,
                FetchedAt = DateTimeOffset.UtcNow
            };
        }
    }

    public async Task<TradeHistorySnapshot> GetTradeHistoryAsync(int days = 7, CancellationToken ct = default)
    {
        var windowDays = Math.Clamp(days, 1, 90);
        var end = DateTimeOffset.UtcNow;
        var start = end.AddDays(-windowDays);

        try
        {
            using var scope = _scopeFactory.CreateScope();
            var db = scope.ServiceProvider.GetRequiredService<RadarDbContext>();

            // History = only auto trades opened by this radar.
            var trades = await db.BotTrades
                .Where(t => t.IsAuto && t.OpenedAt >= start && t.OpenedAt <= end)
                .OrderByDescending(t => t.OpenedAt)
                .Take(300)
                .ToListAsync(ct);

            IReadOnlyList<FuturesOpenPosition> livePositions = [];
            TradingCredentialsDto? creds = null;
            try
            {
                creds = await LoadCredentialsAsync(ct);
                if (creds is not null && !string.IsNullOrWhiteSpace(creds.ApiKey))
                {
                    // Heal unprotected open bot trades (e.g. SL rejected as immediate-trigger).
                    if (trades.Any(t => t.Status == "OPEN" && !t.ProtectionOk))
                    {
                        try
                        {
                            var heal = await ProtectUnprotectedBotTradesAsync(ct);
                            if (!string.IsNullOrWhiteSpace(heal.Message))
                            {
                                _logger.LogInformation("Auto-heal unprotected: {Message}", heal.Message);
                            }

                            // Reload after heal so response reflects new ProtectionOk / order ids.
                            db.ChangeTracker.Clear();
                            trades = await db.BotTrades
                                .Where(t => t.IsAuto && t.OpenedAt >= start && t.OpenedAt <= end)
                                .OrderByDescending(t => t.OpenedAt)
                                .Take(300)
                                .ToListAsync(ct);
                        }
                        catch (Exception healEx)
                        {
                            _logger.LogWarning(healEx, "Auto-heal unprotected bot trades failed");
                        }
                    }

                    livePositions = await _client.GetOpenPositionsAsync(
                        creds.ApiKey, creds.ApiSecret, creds.UseTestnet, ct);
                }
            }
            catch (Exception ex)
            {
                _logger.LogDebug(ex, "Live position enrich skipped for bot trade history");
            }

            var openBySymbol = livePositions
                .GroupBy(p => p.Symbol, StringComparer.OrdinalIgnoreCase)
                .ToDictionary(g => g.Key, g => g.First(), StringComparer.OrdinalIgnoreCase);

            var changed = false;
            foreach (var trade in trades.Where(t => t.Status == "OPEN"))
            {
                if (openBySymbol.ContainsKey(trade.Symbol))
                {
                    continue;
                }

                // Position gone — mark closed and estimate realized PnL from Binance income for this symbol.
                decimal? realized = null;
                if (creds is not null)
                {
                    try
                    {
                        var income = await _client.GetIncomeHistoryAsync(
                            creds.ApiKey,
                            creds.ApiSecret,
                            creds.UseTestnet,
                            trade.OpenedAt.AddMinutes(-1),
                            end,
                            "REALIZED_PNL",
                            200,
                            ct);
                        realized = income
                            .Where(i => string.Equals(i.Symbol, trade.Symbol, StringComparison.OrdinalIgnoreCase))
                            .Sum(i => i.Income);
                    }
                    catch (Exception ex)
                    {
                        _logger.LogDebug(ex, "Could not resolve realized PnL for {Symbol}", trade.Symbol);
                    }
                }

                trade.Status = "CLOSED";
                trade.ClosedAt = end;
                trade.RealizedPnl = realized;
                changed = true;
            }

            if (changed)
            {
                await db.SaveChangesAsync(ct);
            }

            var items = trades.Select(t =>
            {
                decimal? unrealized = null;
                if (t.Status == "OPEN" && openBySymbol.TryGetValue(t.Symbol, out var pos))
                {
                    unrealized = pos.UnrealizedPnl;
                }

                return new BotTradeHistoryItem
                {
                    Id = t.Id,
                    Symbol = t.Symbol,
                    Side = t.Side,
                    Quantity = t.Quantity,
                    Entry = t.Entry,
                    StopLoss = t.StopLoss,
                    TakeProfit = t.TakeProfit,
                    Leverage = t.Leverage,
                    NotionalUsdt = t.NotionalUsdt,
                    Status = t.Status,
                    IsAuto = t.IsAuto,
                    ProtectionOk = t.ProtectionOk,
                    RealizedPnl = t.RealizedPnl,
                    UnrealizedPnl = unrealized,
                    EntryOrderId = t.EntryOrderId,
                    OpenedAt = t.OpenedAt,
                    ClosedAt = t.ClosedAt
                };
            }).ToList();

            var realizedPnl = items.Where(i => i.Status == "CLOSED").Sum(i => i.RealizedPnl ?? 0m);
            var floatingPnl = items.Where(i => i.Status == "OPEN").Sum(i => i.UnrealizedPnl ?? 0m);
            var openCount = items.Count(i => i.Status == "OPEN");
            var closedCount = items.Count(i => i.Status == "CLOSED");

            return new TradeHistorySnapshot
            {
                Ok = true,
                Message = items.Count == 0
                    ? $"No radar auto-trades in last {windowDays}d"
                    : $"{items.Count} radar auto-trade(s) · {openCount} open · {closedCount} closed",
                Days = windowDays,
                PeriodStart = start,
                PeriodEnd = end,
                RealizedPnl = realizedPnl,
                FloatingPnl = floatingPnl,
                NetPnl = realizedPnl + floatingPnl,
                OpenCount = openCount,
                ClosedCount = closedCount,
                Items = items,
                FetchedAt = DateTimeOffset.UtcNow
            };
        }
        catch (Exception ex)
        {
            return new TradeHistorySnapshot
            {
                Ok = false,
                Message = ex.Message,
                Days = windowDays,
                PeriodStart = start,
                PeriodEnd = end,
                FetchedAt = DateTimeOffset.UtcNow
            };
        }
    }

    public async Task<OpenTradeResult> OpenFromAlertAsync(OpenTradeRequest request, CancellationToken ct = default)
    {
        if (!request.Confirm)
        {
            return Fail("Confirm must be true to place a live order.");
        }

        if (!_defaults.Enabled)
        {
            return Fail("Trading is disabled in server config (Trading:Enabled=false).");
        }

        var creds = await RequireCredentialsAsync(ct);
        if (!creds.Enabled)
        {
            return Fail("Trading credentials are saved but disabled. Enable them in Connect.");
        }

        using var scope = _scopeFactory.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<RadarDbContext>();

        RadarSignal? signal = null;
        AlertNotification? notification = null;

        if (request.NotificationId is long nid)
        {
            notification = await db.Notifications.AsNoTracking().FirstOrDefaultAsync(n => n.Id == nid, ct);
            if (notification is null)
            {
                return Fail($"Notification {nid} not found.");
            }

            if (notification.IsResult)
            {
                return Fail("Cannot open a trade from a result notification.");
            }

            if (notification.SignalId is long sid)
            {
                signal = await db.Signals.AsNoTracking().FirstOrDefaultAsync(s => s.Id == sid, ct);
            }
        }
        else if (request.SignalId is long sid)
        {
            signal = await db.Signals.AsNoTracking().FirstOrDefaultAsync(s => s.Id == sid, ct);
            if (signal is null)
            {
                return Fail($"Signal {sid} not found.");
            }
        }
        else
        {
            return Fail("notificationId or signalId is required.");
        }

        var symbol = (signal?.Symbol ?? notification?.Symbol ?? "").Trim().ToUpperInvariant();
        var sideEnum = signal?.Side ?? notification!.Side;
        if (sideEnum is not (SignalSide.Long or SignalSide.Short))
        {
            return Fail("Only Long/Short alerts can be traded.");
        }

        var alreadyOpen = await db.BotTrades.AsNoTracking()
            .AnyAsync(t => t.Status == "OPEN" && t.Symbol == symbol, ct);
        if (alreadyOpen)
        {
            return Fail($"{symbol} already has an open radar trade — skip duplicate.");
        }

        var entry = signal?.Entry ?? notification!.Entry;
        var stop = signal?.StopLoss ?? notification!.StopLoss;
        var tp1 = signal?.TakeProfit1 ?? notification!.TakeProfit1;
        var tp2 = signal?.TakeProfit2 ?? notification!.TakeProfit2;
        // Scale-out plan: close ~50% at TP1, then BE stop + TP2 on the rest.
        if (tp1 <= 0 && tp2 > 0)
        {
            tp1 = tp2;
        }

        if (tp2 <= 0 && tp1 > 0)
        {
            tp2 = tp1;
        }

        var takeProfit = tp1;
        var tpLabel = "TP1";
        if (entry <= 0 || stop <= 0 || takeProfit <= 0)
        {
            return Fail("Alert is missing entry / stop / TP1 levels.");
        }

        if (sideEnum == SignalSide.Long && (stop >= entry || takeProfit <= entry))
        {
            return Fail($"Invalid long levels (need stop < entry < {tpLabel}).");
        }

        if (sideEnum == SignalSide.Short && (stop <= entry || takeProfit >= entry))
        {
            return Fail($"Invalid short levels (need {tpLabel} < entry < stop).");
        }

        var leverage = request.Leverage is > 0 and <= 125
            ? request.Leverage.Value
            : EffectiveLeverage(creds);
        var riskPct = request.RiskPercentPerTrade is > 0
            ? request.RiskPercentPerTrade.Value
            : EffectiveRisk(creds);
        var maxNotional = request.MaxNotionalUsdt is > 0
            ? request.MaxNotionalUsdt.Value
            : EffectiveMaxNotional(creds);

        var ping = await _client.PingAsync(creds.ApiKey, creds.ApiSecret, creds.UseTestnet, ct);
        if (!ping.Ok)
        {
            return Fail($"Balance check failed: {ping.Message}");
        }

        if (ping.AvailableUsdt <= 0)
        {
            return Fail("No available USDT balance on Futures wallet.");
        }

        var filters = await _client.GetLotFiltersAsync(
            creds.ApiKey, creds.ApiSecret, creds.UseTestnet, symbol, ct);
        if (filters is null)
        {
            return Fail($"Symbol {symbol} not found on Binance Futures.");
        }

        var stopDistancePct = Math.Abs(entry - stop) / entry * 100m;
        if (stopDistancePct <= 0)
        {
            return Fail("Stop distance is zero.");
        }

        var notional = PositionSizing.NotionalSize(ping.AvailableUsdt, riskPct, stopDistancePct);
        if (notional > maxNotional)
        {
            notional = maxNotional;
        }

        // Cap by leverage / available margin (~80% of free balance).
        var maxByMargin = ping.AvailableUsdt * 0.8m * leverage;
        if (notional > maxByMargin)
        {
            notional = maxByMargin;
        }

        var qty = FloorToStep(notional / entry, filters.StepSize);
        if (qty < filters.MinQty)
        {
            return Fail($"Quantity {qty} below minQty {filters.MinQty}. Increase risk % or balance.");
        }

        var actualNotional = qty * entry;
        if (actualNotional < filters.MinNotional)
        {
            return Fail($"Notional {actualNotional:0.##} USDT below exchange minimum {filters.MinNotional}.");
        }

        var riskUsdt = actualNotional * (stopDistancePct / 100m);
        var entrySide = sideEnum == SignalSide.Long ? "BUY" : "SELL";
        var closeSide = sideEnum == SignalSide.Long ? "SELL" : "BUY";
        var stopPrice = stop;
        var tpPrice = takeProfit;

        if (_defaults.PreferIsolatedMargin)
        {
            var marginResult = await _client.SetMarginTypeAsync(
                creds.ApiKey, creds.ApiSecret, creds.UseTestnet, symbol, "ISOLATED", ct);
            if (!marginResult.Ok)
            {
                // Non-fatal when already isolated / permission noise — leverage/order will confirm auth.
                _logger.LogWarning("Set marginType skipped for {Symbol}: {Error}", symbol, marginResult.Error);
            }
        }

        var levResult = await _client.SetLeverageAsync(
            creds.ApiKey, creds.ApiSecret, creds.UseTestnet, symbol, leverage, ct);
        if (!levResult.Ok)
        {
            var leverageFail = ExplainBinanceAuthError($"Set leverage failed: {levResult.Error}", levResult.Error);
            await _activity.ErrorAsync("trading", leverageFail, ct);
            return Fail(leverageFail);
        }

        var entryResult = await _client.PlaceMarketOrderAsync(
            creds.ApiKey, creds.ApiSecret, creds.UseTestnet, symbol, entrySide, qty, ct);
        if (!entryResult.Ok)
        {
            var entryFail = ExplainBinanceAuthError($"Market entry failed: {entryResult.Error}", entryResult.Error);
            await _activity.ErrorAsync("trading", entryFail, ct);
            return Fail(entryFail);
        }

        // Brief pause so the position is visible before conditional SL/TP algo orders.
        await Task.Delay(400, ct);

        var halfQty = FloorToStep(qty / 2m, filters.StepSize);
        if (halfQty < filters.MinQty)
        {
            halfQty = 0m; // too small to scale — TP1 will close full position
        }

        var protect = await PlaceProtectionOrdersAsync(
            creds, symbol, sideEnum, entry, filters, stopPrice, tpPrice, tpLabel, ct,
            tpQuantity: halfQty > 0 ? halfQty : null);
        var stopOrderId = protect.StopOrderId;
        var tpOrderId = protect.TpOrderId;
        var protectErrors = protect.Errors;
        stopPrice = protect.StopPrice;
        tpPrice = protect.TpPrice;

        if (protectErrors.Count > 0 || stopOrderId is null)
        {
            await Task.Delay(700, ct);
            var retry = await PlaceProtectionOrdersAsync(
                creds, symbol, sideEnum, entry, filters, stopPrice, tpPrice, tpLabel, ct,
                forceWidenStop: true,
                tpQuantity: halfQty > 0 ? halfQty : null);
            if (retry.Errors.Count < protectErrors.Count ||
                (retry.StopOrderId is not null && stopOrderId is null) ||
                (retry.TpOrderId is not null && tpOrderId is null))
            {
                stopOrderId ??= retry.StopOrderId;
                tpOrderId ??= retry.TpOrderId;
                protectErrors = retry.Errors;
                stopPrice = retry.StopPrice;
                tpPrice = retry.TpPrice;
                if (stopOrderId is not null && tpOrderId is not null)
                {
                    protectErrors = [];
                }
            }
            else if (retry.Errors.Count == 0)
            {
                stopOrderId = retry.StopOrderId;
                tpOrderId = retry.TpOrderId;
                protectErrors = [];
                stopPrice = retry.StopPrice;
                tpPrice = retry.TpPrice;
            }
        }

        // SL is the required protection; TP may be skipped if mark already past target.
        var protectedOk = stopOrderId is not null;
        var scaleNote = halfQty > 0
            ? $"scale-out 50%@{tpLabel} then BE+TP2"
            : $"full exit @{tpLabel}";
        var msg = protectedOk
            ? tpOrderId is not null
                ? $"Opened {entrySide} {symbol} qty={qty.ToString(CultureInfo.InvariantCulture)} with SL + {tpLabel} ({scaleNote})"
                : $"Opened {entrySide} {symbol} qty={qty.ToString(CultureInfo.InvariantCulture)} with SL ( {tpLabel} pending: {string.Join("; ", protectErrors)} )"
            : $"Opened {entrySide} {symbol} qty={qty.ToString(CultureInfo.InvariantCulture)} but SL/{tpLabel} incomplete: {string.Join("; ", protectErrors)}";

        if (protectedOk)
        {
            await _activity.InfoAsync(
                "trading",
                $"{msg} · SL={stopPrice} {tpLabel}={tpPrice} halfQty={halfQty} · entry#{entryResult.OrderId} stop#{stopOrderId} tp#{tpOrderId}",
                ct);
        }
        else
        {
            await _activity.ErrorAsync(
                "trading",
                $"{msg} · entry#{entryResult.OrderId} — use Attach SL/TP1 immediately",
                ct);
        }

        _logger.LogInformation(
            "Live trade {Symbol} {Side} qty={Qty} entryOrder={OrderId} stop={Stop} tp={Tp} protected={Protected}",
            symbol, entrySide, qty, entryResult.OrderId, stopOrderId, tpOrderId, protectedOk);

        await PersistBotTradeAsync(
            new RadarBotTrade
            {
                NotificationId = request.NotificationId,
                SignalId = signal?.Id ?? request.SignalId,
                Symbol = symbol,
                Side = entrySide,
                Quantity = qty,
                Entry = entry,
                PlannedEntry = entry,
                StopLoss = stopPrice,
                TakeProfit = tpPrice,
                TakeProfit1 = tp1,
                TakeProfit2 = tp2 > 0 ? tp2 : tp1,
                Leverage = leverage,
                NotionalUsdt = actualNotional,
                EntryOrderId = entryResult.OrderId,
                StopOrderId = stopOrderId,
                TakeProfitOrderId = tpOrderId,
                IsAuto = request.AutoTriggered,
                ProtectionOk = protectedOk,
                ScaleStage = halfQty > 0 ? "TP1" : "BE_TP2",
                StrategyKind = (signal?.Kind ?? notification?.Kind)?.ToString() ?? "Unknown",
                Status = "OPEN",
                OpenedAt = DateTimeOffset.UtcNow
            },
            ct);

        return new OpenTradeResult
        {
            Ok = protectedOk,
            Message = msg,
            Symbol = symbol,
            Side = entrySide,
            Quantity = qty,
            Entry = entry,
            StopLoss = stopPrice,
            TakeProfit = tpPrice,
            TakeProfitLabel = tpLabel,
            NotionalUsdt = actualNotional,
            RiskUsdt = riskUsdt,
            Leverage = leverage,
            EntryOrderId = entryResult.OrderId,
            StopOrderId = stopOrderId,
            TakeProfitOrderId = tpOrderId
        };
    }

    private async Task PersistBotTradeAsync(RadarBotTrade trade, CancellationToken ct)
    {
        try
        {
            using var scope = _scopeFactory.CreateScope();
            var db = scope.ServiceProvider.GetRequiredService<RadarDbContext>();
            db.BotTrades.Add(trade);
            await db.SaveChangesAsync(ct);
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Failed persisting bot trade {Symbol}", trade.Symbol);
            await _activity.WarnAsync(
                "trading",
                $"Trade opened on Binance but local history save failed for {trade.Symbol}",
                ct);
        }
    }

    public async Task<OpenTradeResult> ProtectFromAlertAsync(OpenTradeRequest request, CancellationToken ct = default)
    {
        if (!request.Confirm)
        {
            return Fail("Confirm must be true to place protection orders.");
        }

        if (!_defaults.Enabled)
        {
            return Fail("Trading is disabled in server config (Trading:Enabled=false).");
        }

        var creds = await RequireCredentialsAsync(ct);
        if (!creds.Enabled)
        {
            return Fail("Trading credentials are saved but disabled. Enable them in Connect.");
        }

        using var scope = _scopeFactory.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<RadarDbContext>();

        RadarSignal? signal = null;
        AlertNotification? notification = null;

        if (request.NotificationId is long nid)
        {
            notification = await db.Notifications.AsNoTracking().FirstOrDefaultAsync(n => n.Id == nid, ct);
            if (notification is null)
            {
                return Fail($"Notification {nid} not found.");
            }

            if (notification.SignalId is long sid)
            {
                signal = await db.Signals.AsNoTracking().FirstOrDefaultAsync(s => s.Id == sid, ct);
            }
        }
        else if (request.SignalId is long sid)
        {
            signal = await db.Signals.AsNoTracking().FirstOrDefaultAsync(s => s.Id == sid, ct);
            if (signal is null)
            {
                return Fail($"Signal {sid} not found.");
            }
        }
        else
        {
            return Fail("notificationId or signalId is required.");
        }

        var symbol = (signal?.Symbol ?? notification?.Symbol ?? "").Trim().ToUpperInvariant();
        var sideEnum = signal?.Side ?? notification!.Side;
        if (sideEnum is not (SignalSide.Long or SignalSide.Short))
        {
            return Fail("Only Long/Short alerts can be protected.");
        }

        var entry = signal?.Entry ?? notification!.Entry;
        var stop = signal?.StopLoss ?? notification!.StopLoss;
        var tp1 = signal?.TakeProfit1 ?? notification!.TakeProfit1;
        var tp2 = signal?.TakeProfit2 ?? notification!.TakeProfit2;
        var takeProfit = tp1 > 0 ? tp1 : tp2;
        var tpLabel = tp1 > 0 ? "TP1" : "TP2";
        if (entry <= 0 || stop <= 0 || takeProfit <= 0)
        {
            return Fail("Alert is missing entry / stop / TP levels.");
        }

        var filters = await _client.GetLotFiltersAsync(
            creds.ApiKey, creds.ApiSecret, creds.UseTestnet, symbol, ct);
        if (filters is null)
        {
            return Fail($"Symbol {symbol} not found on Binance Futures.");
        }

        var protect = await PlaceProtectionOrdersAsync(
            creds, symbol, sideEnum, entry, filters, stop, takeProfit, tpLabel, ct,
            forceWidenStop: true);

        var ok = protect.StopOrderId is not null && protect.Errors.Count == 0;
        var msg = ok
            ? $"Attached SL/{tpLabel} on {symbol}"
            : $"Protection failed for {symbol}: {string.Join("; ", protect.Errors)}";

        if (ok)
        {
            await _activity.InfoAsync(
                "trading",
                $"{msg} · mark-aligned SL={protect.StopPrice} {tpLabel}={protect.TpPrice} · stop#{protect.StopOrderId} tp#{protect.TpOrderId}",
                ct);
            await MarkBotTradeProtectedAsync(
                symbol, protect.StopPrice, protect.TpPrice, protect.StopOrderId, protect.TpOrderId, ct);
        }
        else
        {
            await _activity.ErrorAsync("trading", msg, ct);
        }

        return new OpenTradeResult
        {
            Ok = ok,
            Message = msg,
            Symbol = symbol,
            Side = sideEnum == SignalSide.Long ? "SELL" : "BUY",
            Entry = entry,
            StopLoss = protect.StopPrice,
            TakeProfit = protect.TpPrice,
            TakeProfitLabel = tpLabel,
            StopOrderId = protect.StopOrderId,
            TakeProfitOrderId = protect.TpOrderId
        };
    }

    public async Task<OpenTradeResult> ProtectUnprotectedBotTradesAsync(CancellationToken ct = default)
    {
        if (!_defaults.Enabled)
        {
            return Fail("Trading is disabled in server config (Trading:Enabled=false).");
        }

        var creds = await RequireCredentialsAsync(ct);
        if (!creds.Enabled)
        {
            return Fail("Trading credentials are saved but disabled. Enable them in Connect.");
        }

        using var scope = _scopeFactory.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<RadarDbContext>();
        var unprotected = await db.BotTrades
            .Where(t => t.Status == "OPEN" && !t.ProtectionOk)
            .OrderBy(t => t.OpenedAt)
            .Take(20)
            .ToListAsync(ct);

        if (unprotected.Count == 0)
        {
            return new OpenTradeResult { Ok = true, Message = "No unprotected open bot trades." };
        }

        var healed = 0;
        var errors = new List<string>();
        foreach (var trade in unprotected)
        {
            ct.ThrowIfCancellationRequested();
            try
            {
                var sideEnum = string.Equals(trade.Side, "BUY", StringComparison.OrdinalIgnoreCase)
                    ? SignalSide.Long
                    : SignalSide.Short;
                var filters = await _client.GetLotFiltersAsync(
                    creds.ApiKey, creds.ApiSecret, creds.UseTestnet, trade.Symbol, ct);
                if (filters is null)
                {
                    errors.Add($"{trade.Symbol}: filters missing");
                    continue;
                }

                var protect = await PlaceProtectionOrdersAsync(
                    creds,
                    trade.Symbol,
                    sideEnum,
                    trade.Entry,
                    filters,
                    trade.StopLoss,
                    trade.TakeProfit,
                    "TP1",
                    ct,
                    forceWidenStop: true);

                if (protect.StopOrderId is null)
                {
                    errors.Add($"{trade.Symbol}: {string.Join("; ", protect.Errors)}");
                    continue;
                }

                trade.StopLoss = protect.StopPrice;
                trade.TakeProfit = protect.TpPrice;
                trade.StopOrderId = protect.StopOrderId;
                trade.TakeProfitOrderId = protect.TpOrderId;
                trade.ProtectionOk = protect.StopOrderId is not null;
                healed++;
                await _activity.WarnAsync(
                    "trading",
                    $"Healed SL on {trade.Symbol} · mark-aligned SL={protect.StopPrice} stop#{protect.StopOrderId} tp#{protect.TpOrderId}",
                    ct);
            }
            catch (Exception ex)
            {
                errors.Add($"{trade.Symbol}: {ex.Message}");
            }
        }

        await db.SaveChangesAsync(ct);
        var ok = healed > 0 && errors.Count == 0;
        return new OpenTradeResult
        {
            Ok = ok || healed > 0,
            Message = errors.Count == 0
                ? $"Protected {healed}/{unprotected.Count} unprotected trade(s)."
                : $"Protected {healed}/{unprotected.Count}. Errors: {string.Join(" | ", errors)}"
        };
    }

    public async Task ManageScaleOutsAsync(CancellationToken ct = default)
    {
        if (!_defaults.Enabled)
        {
            return;
        }

        TradingCredentialsDto? creds;
        try
        {
            creds = await LoadCredentialsAsync(ct);
        }
        catch
        {
            return;
        }

        if (creds is null || !creds.Enabled || string.IsNullOrWhiteSpace(creds.ApiKey))
        {
            return;
        }

        // Attempt 5 protocol: no breakeven / scale-out move after TP1.
        if (!_defaults.MoveStopToBreakevenAfterTp1)
        {
            return;
        }

        using var scope = _scopeFactory.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<RadarDbContext>();
        var open = await db.BotTrades
            .Where(t => t.Status == "OPEN" && t.ProtectionOk)
            .OrderBy(t => t.OpenedAt)
            .Take(40)
            .ToListAsync(ct);
        if (open.Count == 0)
        {
            return;
        }

        IReadOnlyList<FuturesOpenPosition> positions;
        try
        {
            positions = await _client.GetOpenPositionsAsync(
                creds.ApiKey, creds.ApiSecret, creds.UseTestnet, ct);
        }
        catch (Exception ex)
        {
            _logger.LogDebug(ex, "ManageScaleOuts: positions fetch failed");
            return;
        }

        var bySymbol = positions
            .GroupBy(p => p.Symbol, StringComparer.OrdinalIgnoreCase)
            .ToDictionary(g => g.Key, g => g.First(), StringComparer.OrdinalIgnoreCase);

        var changed = false;
        foreach (var trade in open)
        {
            ct.ThrowIfCancellationRequested();
            var stage = string.IsNullOrWhiteSpace(trade.ScaleStage) ? "TP1" : trade.ScaleStage;
            if (!bySymbol.TryGetValue(trade.Symbol, out var pos))
            {
                trade.Status = "CLOSED";
                trade.ClosedAt = DateTimeOffset.UtcNow;
                trade.ScaleStage = "DONE";
                changed = true;
                continue;
            }

            if (!string.Equals(stage, "TP1", StringComparison.OrdinalIgnoreCase))
            {
                continue;
            }

            var sideEnum = string.Equals(trade.Side, "BUY", StringComparison.OrdinalIgnoreCase)
                ? SignalSide.Long
                : SignalSide.Short;
            var liveQty = Math.Abs(pos.PositionAmt);
            var tp1 = trade.TakeProfit1 > 0 ? trade.TakeProfit1 : trade.TakeProfit;
            var tp2 = trade.TakeProfit2 > 0 ? trade.TakeProfit2 : tp1;
            var mark = pos.MarkPrice > 0 ? pos.MarkPrice : await _client.GetMarkPriceAsync(creds.UseTestnet, trade.Symbol, ct);
            if (mark is null or <= 0m)
            {
                continue;
            }

            var filters = await _client.GetLotFiltersAsync(
                creds.ApiKey, creds.ApiSecret, creds.UseTestnet, trade.Symbol, ct);
            if (filters is null)
            {
                continue;
            }

            var halfTarget = FloorToStep(trade.Quantity / 2m, filters.StepSize);
            var tp1HitByQty = halfTarget > 0 && liveQty <= trade.Quantity * 0.60m;
            var tp1HitByPrice = sideEnum == SignalSide.Long
                ? mark >= tp1
                : mark <= tp1;

            if (!tp1HitByQty && !(tp1HitByPrice && liveQty >= trade.Quantity * 0.85m))
            {
                continue;
            }

            // If price hit TP1 but size still full, market-close half first.
            if (!tp1HitByQty && tp1HitByPrice && halfTarget >= filters.MinQty)
            {
                var closeSide = sideEnum == SignalSide.Long ? "SELL" : "BUY";
                var cut = await _client.PlaceMarketOrderAsync(
                    creds.ApiKey, creds.ApiSecret, creds.UseTestnet,
                    trade.Symbol, closeSide, halfTarget, ct);
                if (!cut.Ok)
                {
                    await _activity.WarnAsync(
                        "trading",
                        $"TP1 half-close failed {trade.Symbol}: {cut.Error}",
                        ct);
                    continue;
                }

                await Task.Delay(400, ct);
                positions = await _client.GetOpenPositionsAsync(
                    creds.ApiKey, creds.ApiSecret, creds.UseTestnet, ct);
                bySymbol = positions
                    .GroupBy(p => p.Symbol, StringComparer.OrdinalIgnoreCase)
                    .ToDictionary(g => g.Key, g => g.First(), StringComparer.OrdinalIgnoreCase);
                if (!bySymbol.TryGetValue(trade.Symbol, out pos))
                {
                    trade.Status = "CLOSED";
                    trade.ClosedAt = DateTimeOffset.UtcNow;
                    trade.ScaleStage = "DONE";
                    changed = true;
                    continue;
                }

                liveQty = Math.Abs(pos.PositionAmt);
                mark = pos.MarkPrice > 0 ? pos.MarkPrice : mark;
            }

            // Cancel prior TP1 / SL so we can re-arm BE + TP2.
            if (!string.IsNullOrWhiteSpace(trade.TakeProfitOrderId))
            {
                await _client.CancelAlgoOrderAsync(
                    creds.ApiKey, creds.ApiSecret, creds.UseTestnet,
                    trade.Symbol, trade.TakeProfitOrderId!, ct);
            }

            if (!string.IsNullOrWhiteSpace(trade.StopOrderId))
            {
                await _client.CancelAlgoOrderAsync(
                    creds.ApiKey, creds.ApiSecret, creds.UseTestnet,
                    trade.Symbol, trade.StopOrderId!, ct);
            }

            await Task.Delay(250, ct);
            var beStop = ComputeBreakevenStop(sideEnum, trade.Entry, mark.Value, filters.TickSize);
            var aligned = AlignProtectionToMark(
                sideEnum, trade.Entry, beStop, tp2, mark, filters.TickSize, forceWidenStop: true);

            var closeSide2 = sideEnum == SignalSide.Long ? "SELL" : "BUY";
            var sl = await _client.PlaceClosePositionStopAsync(
                creds.ApiKey, creds.ApiSecret, creds.UseTestnet,
                trade.Symbol, closeSide2, "STOP_MARKET", aligned.Stop, ct);
            if (!sl.Ok && !IsAlreadyProtectedError(sl.Error))
            {
                await _activity.ErrorAsync(
                    "trading",
                    $"BE stop failed {trade.Symbol}: {sl.Error}",
                    ct);
                continue;
            }

            string? tpOrderId = null;
            var remQty = FloorToStep(liveQty, filters.StepSize);
            if (aligned.PlaceTp && remQty >= filters.MinQty)
            {
                var tp = await _client.PlaceReduceOnlyAlgoAsync(
                    creds.ApiKey, creds.ApiSecret, creds.UseTestnet,
                    trade.Symbol, closeSide2, "TAKE_PROFIT_MARKET", aligned.Tp, remQty, ct);
                if (tp.Ok)
                {
                    tpOrderId = tp.OrderId;
                }
                else if (IsAlreadyProtectedError(tp.Error))
                {
                    tpOrderId = "existing";
                }
                else
                {
                    // Fallback: closePosition TP2 on remainder.
                    var tpFull = await _client.PlaceClosePositionStopAsync(
                        creds.ApiKey, creds.ApiSecret, creds.UseTestnet,
                        trade.Symbol, closeSide2, "TAKE_PROFIT_MARKET", aligned.Tp, ct);
                    if (tpFull.Ok || IsAlreadyProtectedError(tpFull.Error))
                    {
                        tpOrderId = tpFull.OrderId ?? "existing";
                    }
                    else
                    {
                        await _activity.WarnAsync(
                            "trading",
                            $"TP2 arm failed {trade.Symbol}: {tpFull.Error}",
                            ct);
                    }
                }
            }

            trade.StopLoss = aligned.Stop;
            trade.TakeProfit = aligned.Tp;
            trade.StopOrderId = sl.Ok ? sl.OrderId : (trade.StopOrderId ?? "existing");
            trade.TakeProfitOrderId = tpOrderId;
            trade.ScaleStage = "BE_TP2";
            changed = true;

            await _activity.InfoAsync(
                "trading",
                $"Scale-out {trade.Symbol}: TP1 done → SL=BE+fees {aligned.Stop} + TP2 {aligned.Tp} on qty {remQty}",
                ct);
        }

        if (changed)
        {
            await db.SaveChangesAsync(ct);
        }
    }

    /// <summary>
    /// Break-even + fees buffer: never SL exactly at entry.
    /// Covers open/close fees, slippage, and a slice of funding by locking a small profit.
    /// SHORT → SL below entry; LONG → SL above entry (into profit).
    /// If mark has not moved enough yet, fall back to the closest safe side vs mark + ticks.
    /// </summary>
    private decimal ComputeBreakevenStop(
        SignalSide side,
        decimal entry,
        decimal mark,
        decimal tick)
    {
        if (tick <= 0m)
        {
            tick = 0.00000001m;
        }

        var feePct = _defaults.BreakevenFeeBufferPct > 0m ? _defaults.BreakevenFeeBufferPct : 0.20m;
        var extraTicks = Math.Max(1, _defaults.BreakevenExtraTicks);
        var feeDistance = entry * (feePct / 100m);
        var tickPad = tick * extraTicks;
        var cushion = Math.Max(feeDistance, tickPad);

        if (side == SignalSide.Short)
        {
            // Into profit for shorts = below entry.
            var be = RoundToTick(entry - cushion, tick, roundUp: true);
            // Must stay above mark or Binance rejects immediate trigger.
            var minSafe = RoundToTick(mark + tickPad, tick, roundUp: true);
            if (be <= mark)
            {
                be = minSafe;
            }

            // Still never place at/above entry (that would be flat or a loss BE).
            if (be >= entry)
            {
                be = RoundToTick(entry - tickPad, tick, roundUp: true);
                if (be <= mark)
                {
                    be = minSafe;
                }
            }

            return be;
        }

        // LONG: into profit = above entry.
        var longBe = RoundToTick(entry + cushion, tick, roundUp: false);
        var maxSafe = RoundToTick(mark - tickPad, tick, roundUp: false);
        if (longBe >= mark)
        {
            longBe = maxSafe;
        }

        if (longBe <= entry)
        {
            longBe = RoundToTick(entry + tickPad, tick, roundUp: false);
            if (longBe >= mark)
            {
                longBe = maxSafe;
            }
        }

        return longBe > 0m ? longBe : RoundToTick(entry + cushion, tick, roundUp: false);
    }

    private async Task MarkBotTradeProtectedAsync(
        string symbol,
        decimal stopPrice,
        decimal tpPrice,
        string? stopOrderId,
        string? tpOrderId,
        CancellationToken ct)
    {
        try
        {
            using var scope = _scopeFactory.CreateScope();
            var db = scope.ServiceProvider.GetRequiredService<RadarDbContext>();
            var trade = await db.BotTrades
                .Where(t => t.Status == "OPEN" && t.Symbol == symbol && !t.ProtectionOk)
                .OrderByDescending(t => t.OpenedAt)
                .FirstOrDefaultAsync(ct);
            if (trade is null)
            {
                return;
            }

            trade.StopLoss = stopPrice;
            trade.TakeProfit = tpPrice;
            trade.StopOrderId = stopOrderId;
            trade.TakeProfitOrderId = tpOrderId;
            trade.ProtectionOk = stopOrderId is not null;
            await db.SaveChangesAsync(ct);
        }
        catch (Exception ex)
        {
            _logger.LogDebug(ex, "Failed updating protection flags for {Symbol}", symbol);
        }
    }

    private async Task<(string? StopOrderId, string? TpOrderId, List<string> Errors, decimal StopPrice, decimal TpPrice)> PlaceProtectionOrdersAsync(
        TradingCredentialsDto creds,
        string symbol,
        SignalSide side,
        decimal entry,
        SymbolLotFilters filters,
        decimal plannedStop,
        decimal plannedTp,
        string tpLabel,
        CancellationToken ct,
        bool forceWidenStop = false,
        decimal? tpQuantity = null)
    {
        string? stopOrderId = null;
        string? tpOrderId = null;
        var protectErrors = new List<string>();
        var closeSide = side == SignalSide.Long ? "SELL" : "BUY";

        var mark = await _client.GetMarkPriceAsync(creds.UseTestnet, symbol, ct);
        if (mark is null or <= 0m)
        {
            // Fallback: positionRisk mark if premiumIndex unavailable.
            try
            {
                var positions = await _client.GetOpenPositionsAsync(
                    creds.ApiKey, creds.ApiSecret, creds.UseTestnet, ct);
                mark = positions
                    .FirstOrDefault(p => string.Equals(p.Symbol, symbol, StringComparison.OrdinalIgnoreCase))
                    ?.MarkPrice;
            }
            catch (Exception ex)
            {
                _logger.LogDebug(ex, "Mark price fallback failed for {Symbol}", symbol);
            }
        }

        var aligned = AlignProtectionToMark(
            side, entry, plannedStop, plannedTp, mark, filters.TickSize, forceWidenStop);
        var stopPrice = aligned.Stop;
        var tpPrice = aligned.Tp;
        if (!string.IsNullOrWhiteSpace(aligned.Note))
        {
            _logger.LogInformation(
                "Protection aligned for {Symbol}: {Note} · mark={Mark} SL {FromStop}->{ToStop} TP {FromTp}->{ToTp}",
                symbol, aligned.Note, mark, plannedStop, stopPrice, plannedTp, tpPrice);
        }

        if (_defaults.PlaceStopLoss)
        {
            var stopResult = await _client.PlaceClosePositionStopAsync(
                creds.ApiKey, creds.ApiSecret, creds.UseTestnet,
                symbol, closeSide, "STOP_MARKET", stopPrice, ct);
            if (stopResult.Ok)
            {
                stopOrderId = stopResult.OrderId;
            }
            else if (IsAlreadyProtectedError(stopResult.Error))
            {
                stopOrderId = stopOrderId ?? "existing";
                _logger.LogInformation("SL already exists on {Symbol} — treating as protected", symbol);
            }
            else if (IsImmediateTriggerError(stopResult.Error))
            {
                // Re-read mark and push SL beyond it by original risk cushion, then retry once.
                var mark2 = await _client.GetMarkPriceAsync(creds.UseTestnet, symbol, ct) ?? mark;
                var retryAligned = AlignProtectionToMark(
                    side, entry, stopPrice, tpPrice, mark2, filters.TickSize, forceWidenStop: true);
                stopPrice = retryAligned.Stop;
                tpPrice = retryAligned.Tp;
                await Task.Delay(250, ct);
                var retryStop = await _client.PlaceClosePositionStopAsync(
                    creds.ApiKey, creds.ApiSecret, creds.UseTestnet,
                    symbol, closeSide, "STOP_MARKET", stopPrice, ct);
                if (retryStop.Ok)
                {
                    stopOrderId = retryStop.OrderId;
                    await _activity.WarnAsync(
                        "trading",
                        $"SL re-aligned to mark for {symbol} → {stopPrice}",
                        ct);
                }
                else if (IsAlreadyProtectedError(retryStop.Error))
                {
                    stopOrderId = "existing";
                }
                else
                {
                    protectErrors.Add($"SL: {retryStop.Error}");
                }
            }
            else
            {
                protectErrors.Add($"SL: {stopResult.Error}");
            }
        }

        if (_defaults.PlaceTakeProfit && aligned.PlaceTp)
        {
            async Task<FuturesOrderResult> PlaceTpAsync(decimal price) =>
                tpQuantity is > 0
                    ? await _client.PlaceReduceOnlyAlgoAsync(
                        creds.ApiKey, creds.ApiSecret, creds.UseTestnet,
                        symbol, closeSide, "TAKE_PROFIT_MARKET", price, tpQuantity.Value, ct)
                    : await _client.PlaceClosePositionStopAsync(
                        creds.ApiKey, creds.ApiSecret, creds.UseTestnet,
                        symbol, closeSide, "TAKE_PROFIT_MARKET", price, ct);

            var tpResult = await PlaceTpAsync(tpPrice);
            if (tpResult.Ok)
            {
                tpOrderId = tpResult.OrderId;
            }
            else if (IsAlreadyProtectedError(tpResult.Error))
            {
                tpOrderId = tpOrderId ?? "existing";
                _logger.LogInformation("TP already exists on {Symbol} — treating as protected", symbol);
            }
            else if (IsImmediateTriggerError(tpResult.Error))
            {
                var mark2 = await _client.GetMarkPriceAsync(creds.UseTestnet, symbol, ct) ?? mark;
                var retryAligned = AlignProtectionToMark(
                    side, entry, stopPrice, tpPrice, mark2, filters.TickSize, forceWidenStop: true);
                if (retryAligned.PlaceTp)
                {
                    tpPrice = retryAligned.Tp;
                    await Task.Delay(250, ct);
                    var retryTp = await PlaceTpAsync(tpPrice);
                    if (retryTp.Ok)
                    {
                        tpOrderId = retryTp.OrderId;
                    }
                    else if (IsAlreadyProtectedError(retryTp.Error))
                    {
                        tpOrderId = "existing";
                    }
                    else
                    {
                        protectErrors.Add($"{tpLabel}: {retryTp.Error}");
                    }
                }
                else
                {
                    protectErrors.Add($"{tpLabel}: skipped — mark already past target");
                }
            }
            else
            {
                protectErrors.Add($"{tpLabel}: {tpResult.Error}");
            }
        }

        // SL placed but TP failed: still treat as partially protected; keep TP error for logs.
        if (stopOrderId is not null)
        {
            protectErrors.RemoveAll(e => e.StartsWith("SL:", StringComparison.OrdinalIgnoreCase));
        }

        return (stopOrderId, tpOrderId, protectErrors, stopPrice, tpPrice);
    }

    /// <summary>
    /// Align SL/TP to live Mark Price + tick size so STOP_MARKET / TAKE_PROFIT_MARKET
    /// are not rejected with "Order would immediately trigger".
    /// Cushion = max(5 ticks, 5% of original stop distance) — not a fixed % of price.
    /// </summary>
    private static (decimal Stop, decimal Tp, bool PlaceTp, string? Note) AlignProtectionToMark(
        SignalSide side,
        decimal entry,
        decimal plannedStop,
        decimal plannedTp,
        decimal? mark,
        decimal tick,
        bool forceWidenStop)
    {
        if (tick <= 0m)
        {
            tick = 0.00000001m;
        }

        var risk = Math.Abs(entry - plannedStop);
        if (risk <= 0m)
        {
            risk = Math.Abs(entry) * 0.002m;
        }

        var cushion = Math.Max(tick * 5m, risk * 0.05m);
        if (forceWidenStop)
        {
            cushion = Math.Max(cushion, Math.Max(tick * 10m, risk * 0.10m));
        }

        var noteParts = new List<string>();
        decimal stop = plannedStop;
        decimal tp = plannedTp;
        var placeTp = plannedTp > 0m;

        if (mark is null or <= 0m)
        {
            stop = RoundToTick(plannedStop, tick, roundUp: side == SignalSide.Short);
            tp = RoundToTick(plannedTp, tick, roundUp: side == SignalSide.Long);
            return (stop, tp, placeTp, "no mark — tick-rounded planned levels");
        }

        var m = mark.Value;
        if (side == SignalSide.Short)
        {
            // SHORT: SL above mark, TP below mark.
            var minStop = m + cushion;
            if (plannedStop <= minStop)
            {
                stop = minStop;
                noteParts.Add($"SL raised above mark+cushion ({m}+{cushion})");
            }
            else
            {
                stop = plannedStop;
            }

            stop = RoundToTick(stop, tick, roundUp: true);
            if (stop <= m)
            {
                stop = RoundToTick(m + cushion, tick, roundUp: true);
                noteParts.Add("SL forced above mark after tick round");
            }

            var maxTp = m - cushion;
            if (plannedTp >= maxTp)
            {
                tp = maxTp;
                noteParts.Add("TP lowered below mark-cushion");
            }

            tp = RoundToTick(tp, tick, roundUp: false);
            if (tp >= m || tp <= 0m)
            {
                placeTp = false;
                noteParts.Add("TP skipped — would trigger immediately vs mark");
            }
        }
        else
        {
            // LONG: SL below mark, TP above mark.
            var maxStop = m - cushion;
            if (plannedStop >= maxStop)
            {
                stop = maxStop;
                noteParts.Add($"SL lowered below mark-cushion ({m}-{cushion})");
            }
            else
            {
                stop = plannedStop;
            }

            stop = RoundToTick(stop, tick, roundUp: false);
            if (stop >= m || stop <= 0m)
            {
                stop = RoundToTick(m - cushion, tick, roundUp: false);
                noteParts.Add("SL forced below mark after tick round");
            }

            var minTp = m + cushion;
            if (plannedTp <= minTp)
            {
                tp = minTp;
                noteParts.Add("TP raised above mark+cushion");
            }

            tp = RoundToTick(tp, tick, roundUp: true);
            if (tp <= m)
            {
                placeTp = false;
                noteParts.Add("TP skipped — would trigger immediately vs mark");
            }
        }

        return (stop, tp, placeTp, noteParts.Count == 0 ? null : string.Join("; ", noteParts));
    }

    private static bool IsImmediateTriggerError(string? error) =>
        !string.IsNullOrWhiteSpace(error) &&
        error.Contains("immediately trigger", StringComparison.OrdinalIgnoreCase);

    /// <summary>Binance rejects a second closePosition STOP/TP as already existing — treat as protected.</summary>
    private static bool IsAlreadyProtectedError(string? error) =>
        !string.IsNullOrWhiteSpace(error) &&
        (error.Contains("closePosition in the direction is existing", StringComparison.OrdinalIgnoreCase) ||
         error.Contains("ReduceOnly Order is rejected", StringComparison.OrdinalIgnoreCase));

    private async Task<TradingCredentialsDto> RequireCredentialsAsync(CancellationToken ct)
    {
        var creds = await LoadCredentialsAsync(ct);
        if (creds is null || string.IsNullOrWhiteSpace(creds.ApiKey) || string.IsNullOrWhiteSpace(creds.ApiSecret))
        {
            throw new InvalidOperationException("Binance API keys not configured. Use Connect first.");
        }

        return creds;
    }

    private async Task<TradingCredentialsDto?> LoadCredentialsAsync(CancellationToken ct)
    {
        using var scope = _scopeFactory.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<RadarDbContext>();
        var row = await db.Settings.AsNoTracking().FirstOrDefaultAsync(x => x.Key == CredentialsKey, ct);
        if (row is null || string.IsNullOrWhiteSpace(row.Value))
        {
            return null;
        }

        return JsonSerializer.Deserialize<TradingCredentialsDto>(row.Value, JsonOptions);
    }

    private async Task UpsertSettingAsync(string key, string value, CancellationToken ct)
    {
        using var scope = _scopeFactory.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<RadarDbContext>();
        var row = await db.Settings.FirstOrDefaultAsync(x => x.Key == key, ct);
        var now = DateTimeOffset.UtcNow;
        if (row is null)
        {
            db.Settings.Add(new RadarSetting { Key = key, Value = value, UpdatedAt = now });
        }
        else
        {
            row.Value = value;
            row.UpdatedAt = now;
        }

        await db.SaveChangesAsync(ct);
    }

    private int EffectiveLeverage(TradingCredentialsDto creds) =>
        creds.Leverage > 0 ? creds.Leverage : _defaults.DefaultLeverage;

    private decimal EffectiveRisk(TradingCredentialsDto creds) =>
        creds.RiskPercentPerTrade > 0 ? creds.RiskPercentPerTrade : _defaults.RiskPercentPerTrade;

    private decimal EffectiveMaxNotional(TradingCredentialsDto creds) =>
        creds.MaxNotionalUsdt > 0 ? creds.MaxNotionalUsdt : _defaults.MaxNotionalUsdt;

    private static OpenTradeResult Fail(string message) =>
        new() { Ok = false, Message = message };

    private static string ExplainBinanceAuthError(string prefix, string? raw)
    {
        var text = raw ?? "";
        if (text.Contains("Invalid API-key", StringComparison.OrdinalIgnoreCase) ||
            text.Contains("permissions for action", StringComparison.OrdinalIgnoreCase) ||
            text.Contains("-2015", StringComparison.Ordinal))
        {
            return
                $"{prefix}. Binance rejected the trading call (read may still work). " +
                "Fix API key: enable Futures, enable Enable Trading / Futures Trading, " +
                "and either disable IP restriction or whitelist this machine's public IP.";
        }

        return prefix;
    }

    private static string MaskKey(string key)
    {
        if (string.IsNullOrEmpty(key))
        {
            return "";
        }

        if (key.Length <= 8)
        {
            return new string('*', key.Length);
        }

        return $"{key[..4]}…{key[^4..]}";
    }

    private static decimal FloorToStep(decimal value, decimal step)
    {
        if (step <= 0)
        {
            return value;
        }

        var steps = Math.Floor(value / step);
        return steps * step;
    }

    private static decimal RoundToTick(decimal price, decimal tick, bool roundUp)
    {
        if (tick <= 0)
        {
            return price;
        }

        var steps = price / tick;
        var rounded = roundUp ? Math.Ceiling(steps) : Math.Floor(steps);
        return rounded * tick;
    }
}

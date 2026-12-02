using System.Globalization;
using System.Text.Json;
using Biboot.Radar.Domain.Entities;
using Biboot.Radar.Domain.Enums;
using Biboot.Radar.Infrastructure.Binance;
using Biboot.Radar.Infrastructure.Persistence;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;

namespace Biboot.Radar.Infrastructure.Services;

public sealed class TradeKpiBucket
{
    public string Strategy { get; init; } = "ALL";
    public int Trades { get; init; }
    public int ClosedTrades { get; init; }
    public int OpenTrades { get; init; }
    public int Wins { get; init; }
    public int Losses { get; init; }
    public decimal WinRatePct { get; init; }
    public decimal ProfitFactor { get; init; }
    public decimal AverageR { get; init; }
    public decimal ExpectancyUsdt { get; init; }
    public decimal ExpectancyR { get; init; }
    public decimal MaxDrawdownUsdt { get; init; }
    public decimal MaxDrawdownPct { get; init; }
    public decimal GrossPnl { get; init; }
    public decimal Commission { get; init; }
    public decimal NetPnl { get; init; }
    public decimal SlippagePctAvg { get; init; }
    public int SlippageSamples { get; init; }
    public decimal ProtectionFailurePct { get; init; }
    public int ProtectionFailures { get; init; }
    public decimal Tp1ConversionPct { get; init; }
    public int Tp1Hits { get; init; }
    public decimal BeExitRatePct { get; init; }
    public int BeExits { get; init; }
}

public sealed class TradeKpiSnapshot
{
    public bool Ok { get; init; } = true;
    public string Message { get; init; } = string.Empty;
    public int Days { get; init; }
    public DateTimeOffset PeriodStart { get; init; }
    public DateTimeOffset PeriodEnd { get; init; }
    public TradeKpiBucket Overall { get; init; } = new();
    public IReadOnlyList<TradeKpiBucket> ByStrategy { get; init; } = [];
    public DateTimeOffset FetchedAt { get; init; } = DateTimeOffset.UtcNow;
}

public interface ITradeKpiService
{
    Task<TradeKpiSnapshot> GetWeeklyKpiAsync(int days = 7, CancellationToken ct = default);
}

public sealed class TradeKpiService : ITradeKpiService
{
    private const string CredentialsKey = "trading_credentials";

    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        PropertyNameCaseInsensitive = true
    };

    private readonly IServiceScopeFactory _scopeFactory;
    private readonly IBinanceFuturesTradeClient _client;
    private readonly ILogger<TradeKpiService> _logger;

    public TradeKpiService(
        IServiceScopeFactory scopeFactory,
        IBinanceFuturesTradeClient client,
        ILogger<TradeKpiService> logger)
    {
        _scopeFactory = scopeFactory;
        _client = client;
        _logger = logger;
    }

    public async Task<TradeKpiSnapshot> GetWeeklyKpiAsync(int days = 7, CancellationToken ct = default)
    {
        var window = Math.Clamp(days, 1, 90);
        var end = DateTimeOffset.UtcNow;
        var start = end.AddDays(-window);

        try
        {
            using var scope = _scopeFactory.CreateScope();
            var db = scope.ServiceProvider.GetRequiredService<RadarDbContext>();

            var trades = await db.BotTrades
                .Where(t => t.IsAuto && t.OpenedAt >= start && t.OpenedAt <= end)
                .OrderBy(t => t.OpenedAt)
                .ToListAsync(ct);

            // Backfill strategy from signal/notification when missing on older rows.
            await BackfillStrategyAsync(db, trades, ct);

            // Enrich closed PnL / commission from Binance income when possible.
            await EnrichCostsAsync(trades, start, end, ct);

            var overall = BuildBucket("ALL", trades, start);
            var byStrategy = trades
                .GroupBy(t => string.IsNullOrWhiteSpace(t.StrategyKind) ? "Unknown" : t.StrategyKind)
                .OrderByDescending(g => g.Count())
                .Select(g => BuildBucket(g.Key, g.ToList(), start))
                .ToList();

            return new TradeKpiSnapshot
            {
                Ok = true,
                Message = trades.Count == 0
                    ? $"No radar auto-trades in last {window}d"
                    : $"{trades.Count} auto-trade(s) · {overall.ClosedTrades} closed · PF {overall.ProfitFactor:0.00}",
                Days = window,
                PeriodStart = start,
                PeriodEnd = end,
                Overall = overall,
                ByStrategy = byStrategy,
                FetchedAt = DateTimeOffset.UtcNow
            };
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "KPI compute failed");
            return new TradeKpiSnapshot
            {
                Ok = false,
                Message = ex.Message,
                Days = window,
                PeriodStart = start,
                PeriodEnd = end,
                FetchedAt = DateTimeOffset.UtcNow
            };
        }
    }

    private async Task BackfillStrategyAsync(RadarDbContext db, List<RadarBotTrade> trades, CancellationToken ct)
    {
        var need = trades.Where(t => string.IsNullOrWhiteSpace(t.StrategyKind) || t.StrategyKind == "Unknown").ToList();
        if (need.Count == 0)
        {
            return;
        }

        var signalIds = need.Where(t => t.SignalId is not null).Select(t => t.SignalId!.Value).Distinct().ToList();
        var notifIds = need.Where(t => t.NotificationId is not null).Select(t => t.NotificationId!.Value).Distinct().ToList();

        var signals = signalIds.Count == 0
            ? new Dictionary<long, SignalKind>()
            : await db.Signals.AsNoTracking()
                .Where(s => signalIds.Contains(s.Id))
                .ToDictionaryAsync(s => s.Id, s => s.Kind, ct);

        var notifs = notifIds.Count == 0
            ? new Dictionary<long, SignalKind>()
            : await db.Notifications.AsNoTracking()
                .Where(n => notifIds.Contains(n.Id))
                .ToDictionaryAsync(n => n.Id, n => n.Kind, ct);

        var changed = false;
        foreach (var t in need)
        {
            SignalKind? kind = null;
            if (t.SignalId is long sid && signals.TryGetValue(sid, out var sk))
            {
                kind = sk;
            }
            else if (t.NotificationId is long nid && notifs.TryGetValue(nid, out var nk))
            {
                kind = nk;
            }

            if (kind is null)
            {
                continue;
            }

            t.StrategyKind = kind.Value.ToString();
            changed = true;
        }

        if (changed)
        {
            await db.SaveChangesAsync(ct);
        }
    }

    private async Task EnrichCostsAsync(
        List<RadarBotTrade> trades,
        DateTimeOffset start,
        DateTimeOffset end,
        CancellationToken ct)
    {
        try
        {
            using var scope = _scopeFactory.CreateScope();
            var db = scope.ServiceProvider.GetRequiredService<RadarDbContext>();
            var row = await db.Settings.AsNoTracking().FirstOrDefaultAsync(x => x.Key == CredentialsKey, ct);
            if (row is null || string.IsNullOrWhiteSpace(row.Value))
            {
                return;
            }

            var creds = JsonSerializer.Deserialize<TradingCredentialsDto>(row.Value, JsonOptions);
            if (creds is null || string.IsNullOrWhiteSpace(creds.ApiKey) || !creds.Enabled)
            {
                return;
            }

            var closedNeed = trades
                .Where(t => t.Status == "CLOSED" && (t.RealizedPnl is null || t.CommissionUsdt is null))
                .ToList();
            if (closedNeed.Count == 0)
            {
                // Still refresh commission for recent closed if missing only commission.
                closedNeed = trades.Where(t => t.Status == "CLOSED" && t.CommissionUsdt is null).ToList();
            }

            if (closedNeed.Count == 0)
            {
                return;
            }

            IReadOnlyList<FuturesIncomeRow> realizedRows = [];
            IReadOnlyList<FuturesIncomeRow> commissionRows = [];
            try
            {
                realizedRows = await _client.GetIncomeHistoryAsync(
                    creds.ApiKey, creds.ApiSecret, creds.UseTestnet,
                    start.AddHours(-1), end, "REALIZED_PNL", 1000, ct);
                commissionRows = await _client.GetIncomeHistoryAsync(
                    creds.ApiKey, creds.ApiSecret, creds.UseTestnet,
                    start.AddHours(-1), end, "COMMISSION", 1000, ct);
            }
            catch (Exception ex)
            {
                _logger.LogDebug(ex, "KPI income fetch failed");
                return;
            }

            var tracked = await db.BotTrades
                .Where(t => closedNeed.Select(x => x.Id).Contains(t.Id))
                .ToListAsync(ct);
            var changed = false;
            foreach (var t in tracked)
            {
                var from = t.OpenedAt.AddMinutes(-1);
                var to = t.ClosedAt ?? end;
                if (t.RealizedPnl is null)
                {
                    var pnl = realizedRows
                        .Where(i => string.Equals(i.Symbol, t.Symbol, StringComparison.OrdinalIgnoreCase)
                                    && i.Time >= from && i.Time <= to.AddMinutes(2))
                        .Sum(i => i.Income);
                    t.RealizedPnl = pnl;
                    changed = true;
                }

                if (t.CommissionUsdt is null)
                {
                    var fee = commissionRows
                        .Where(i => string.Equals(i.Symbol, t.Symbol, StringComparison.OrdinalIgnoreCase)
                                    && i.Time >= from && i.Time <= to.AddMinutes(2))
                        .Sum(i => i.Income);
                    t.CommissionUsdt = fee;
                    changed = true;
                }

                // Mirror into in-memory list used for KPI.
                var mem = trades.FirstOrDefault(x => x.Id == t.Id);
                if (mem is not null)
                {
                    mem.RealizedPnl = t.RealizedPnl;
                    mem.CommissionUsdt = t.CommissionUsdt;
                }
            }

            if (changed)
            {
                await db.SaveChangesAsync(ct);
            }
        }
        catch (Exception ex)
        {
            _logger.LogDebug(ex, "KPI cost enrich skipped");
        }
    }

    private static TradeKpiBucket BuildBucket(string name, List<RadarBotTrade> trades, DateTimeOffset curveStart)
    {
        var closed = trades.Where(t => t.Status == "CLOSED" && t.RealizedPnl is not null).ToList();
        var open = trades.Count(t => t.Status == "OPEN");
        var wins = closed.Where(t => t.RealizedPnl > 0m).ToList();
        var losses = closed.Where(t => t.RealizedPnl < 0m).ToList();

        var grossWin = wins.Sum(t => t.RealizedPnl ?? 0m);
        var grossLoss = Math.Abs(losses.Sum(t => t.RealizedPnl ?? 0m));
        var commission = trades.Sum(t => t.CommissionUsdt ?? 0m);
        var grossPnl = closed.Sum(t => t.RealizedPnl ?? 0m);
        var netPnl = grossPnl + commission;

        var rSamples = new List<decimal>();
        foreach (var t in closed)
        {
            var r = RiskMultiple(t);
            if (r is not null)
            {
                rSamples.Add(r.Value);
            }
        }

        var avgR = rSamples.Count > 0 ? rSamples.Average() : 0m;
        var expectancyR = avgR;
        var expectancyUsdt = closed.Count > 0 ? netPnl / closed.Count : 0m;
        var winRate = closed.Count > 0 ? 100m * wins.Count / closed.Count : 0m;
        var pf = grossLoss > 0m ? grossWin / grossLoss : (grossWin > 0m ? 99m : 0m);

        var protectionFails = trades.Count(t => !t.ProtectionOk);
        var protectionFailPct = trades.Count > 0 ? 100m * protectionFails / trades.Count : 0m;

        var tp1Hits = trades.Count(t =>
            string.Equals(t.ScaleStage, "BE_TP2", StringComparison.OrdinalIgnoreCase) ||
            string.Equals(t.ScaleStage, "DONE", StringComparison.OrdinalIgnoreCase));
        // Denominator: trades that had a scale plan (TP1 stage initially) — all with TakeProfit1>0 or half plan.
        var tp1Eligible = trades.Count(t => t.TakeProfit1 > 0m || t.TakeProfit > 0m);
        var tp1Conv = tp1Eligible > 0 ? 100m * tp1Hits / tp1Eligible : 0m;

        // BE exit: closed after reaching BE_TP2 with |R| small (near fees buffer).
        var beExits = closed.Count(t =>
        {
            if (!string.Equals(t.ScaleStage, "BE_TP2", StringComparison.OrdinalIgnoreCase) &&
                !string.Equals(t.ScaleStage, "DONE", StringComparison.OrdinalIgnoreCase))
            {
                return false;
            }

            var r = RiskMultiple(t);
            return r is not null && r > -0.25m && r < 0.45m;
        });
        // Also count closed from BE stage even if R outside band as soft BE-path exits when stage was BE_TP2.
        var bePathClosed = closed.Count(t =>
            string.Equals(t.ScaleStage, "BE_TP2", StringComparison.OrdinalIgnoreCase));
        var beExitCount = Math.Max(beExits, bePathClosed);
        var beExitRate = closed.Count > 0 ? 100m * beExitCount / closed.Count : 0m;

        var slippageSamples = new List<decimal>();
        foreach (var t in trades)
        {
            var planned = t.PlannedEntry > 0m ? t.PlannedEntry : t.Entry;
            if (planned <= 0m || t.Entry <= 0m)
            {
                continue;
            }

            // Until true fill price is stored separately, Entry≈Planned → slippage ~0.
            // When they diverge (future fill enrich), this becomes meaningful.
            if (t.PlannedEntry > 0m && t.Entry != t.PlannedEntry)
            {
                var slip = Math.Abs(t.Entry - t.PlannedEntry) / t.PlannedEntry * 100m;
                slippageSamples.Add(slip);
            }
        }

        var (maxDd, maxDdPct) = ComputeDrawdown(closed, curveStart);

        return new TradeKpiBucket
        {
            Strategy = name,
            Trades = trades.Count,
            ClosedTrades = closed.Count,
            OpenTrades = open,
            Wins = wins.Count,
            Losses = losses.Count,
            WinRatePct = Round4(winRate),
            ProfitFactor = Round4(pf),
            AverageR = Round4(avgR),
            ExpectancyUsdt = Round4(expectancyUsdt),
            ExpectancyR = Round4(expectancyR),
            MaxDrawdownUsdt = Round4(maxDd),
            MaxDrawdownPct = Round4(maxDdPct),
            GrossPnl = Round4(grossPnl),
            Commission = Round4(commission),
            NetPnl = Round4(netPnl),
            SlippagePctAvg = Round4(slippageSamples.Count > 0 ? slippageSamples.Average() : 0m),
            SlippageSamples = slippageSamples.Count,
            ProtectionFailurePct = Round4(protectionFailPct),
            ProtectionFailures = protectionFails,
            Tp1ConversionPct = Round4(tp1Conv),
            Tp1Hits = tp1Hits,
            BeExitRatePct = Round4(beExitRate),
            BeExits = beExitCount
        };
    }

    private static decimal? RiskMultiple(RadarBotTrade t)
    {
        if (t.RealizedPnl is null || t.Entry <= 0m || t.StopLoss <= 0m || t.NotionalUsdt <= 0m)
        {
            return null;
        }

        var stopDistPct = Math.Abs(t.Entry - t.StopLoss) / t.Entry;
        if (stopDistPct <= 0m)
        {
            return null;
        }

        var riskUsdt = t.NotionalUsdt * stopDistPct;
        if (riskUsdt <= 0m)
        {
            return null;
        }

        return t.RealizedPnl.Value / riskUsdt;
    }

    private static (decimal MaxDd, decimal MaxDdPct) ComputeDrawdown(
        List<RadarBotTrade> closedOrdered,
        DateTimeOffset _)
    {
        if (closedOrdered.Count == 0)
        {
            return (0m, 0m);
        }

        var ordered = closedOrdered
            .OrderBy(t => t.ClosedAt ?? t.OpenedAt)
            .ToList();
        decimal equity = 0m;
        decimal peak = 0m;
        decimal maxDd = 0m;
        foreach (var t in ordered)
        {
            equity += t.RealizedPnl ?? 0m;
            if (equity > peak)
            {
                peak = equity;
            }

            var dd = peak - equity;
            if (dd > maxDd)
            {
                maxDd = dd;
            }
        }

        var pct = peak > 0m ? maxDd / peak * 100m : (maxDd > 0m ? 100m : 0m);
        return (maxDd, pct);
    }

    private static decimal Round4(decimal v) =>
        Math.Round(v, 4, MidpointRounding.AwayFromZero);
}

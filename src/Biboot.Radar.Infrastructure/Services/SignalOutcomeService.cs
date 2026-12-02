using Biboot.Radar.Domain.Entities;
using Biboot.Radar.Domain.Enums;
using Biboot.Radar.Infrastructure.Binance;
using Biboot.Radar.Infrastructure.Persistence;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;

namespace Biboot.Radar.Infrastructure.Services;

public interface ISignalOutcomeService
{
    Task<int> ResolveOpenSignalsAsync(CancellationToken ct);
}

public sealed class SignalOutcomeService : ISignalOutcomeService
{
    private readonly IServiceScopeFactory _scopeFactory;
    private readonly IBinanceAggTradeHub _aggTrades;
    private readonly IRadarActivityService _activity;
    private readonly ILogger<SignalOutcomeService> _logger;

    public SignalOutcomeService(
        IServiceScopeFactory scopeFactory,
        IBinanceAggTradeHub aggTrades,
        IRadarActivityService activity,
        ILogger<SignalOutcomeService> logger)
    {
        _scopeFactory = scopeFactory;
        _aggTrades = aggTrades;
        _activity = activity;
        _logger = logger;
    }

    public async Task<int> ResolveOpenSignalsAsync(CancellationToken ct)
    {
        using var scope = _scopeFactory.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<RadarDbContext>();
        var now = DateTimeOffset.UtcNow;

        var open = await db.Signals
            .Where(s => s.AlertCreated && s.Outcome == SignalOutcome.Open)
            .OrderBy(s => s.CreatedAt)
            .Take(200)
            .ToListAsync(ct);

        if (open.Count == 0)
        {
            return 0;
        }

        var resolved = 0;
        foreach (var signal in open)
        {
            ct.ThrowIfCancellationRequested();
            var hit = await EvaluateAsync(db, signal, now, ct);
            if (hit is null)
            {
                continue;
            }

            signal.Outcome = hit.Value.Outcome;
            signal.ExitPrice = hit.Value.ExitPrice;
            signal.ResolvedAt = hit.Value.ResolvedAt;

            await UpsertOutcomeNotificationsAsync(db, signal, ct);
            signal.OutcomeNotified = true;
            resolved++;
        }

        if (resolved > 0)
        {
            await db.SaveChangesAsync(ct);
            await _activity.InfoAsync(
                "outcome",
                $"Resolved {resolved} alert trade(s): target/stop/time results posted",
                ct);
            _logger.LogInformation("Resolved {Count} open alert signals", resolved);
        }

        return resolved;
    }

    private async Task<(SignalOutcome Outcome, decimal ExitPrice, DateTimeOffset ResolvedAt)?> EvaluateAsync(
        RadarDbContext db,
        RadarSignal signal,
        DateTimeOffset now,
        CancellationToken ct)
    {
        var deadline = signal.CreatedAt.AddMinutes(Math.Max(1, signal.TimeStopMinutes));

        var candles = await db.Candles
            .Where(c =>
                c.Symbol == signal.Symbol &&
                c.Interval == "1m" &&
                c.IsClosed &&
                c.OpenTime >= signal.CreatedAt)
            .OrderBy(c => c.OpenTime)
            .Take(Math.Max(30, signal.TimeStopMinutes + 5))
            .AsNoTracking()
            .ToListAsync(ct);

        foreach (var bar in candles)
        {
            var hit = CheckBar(signal, bar.High, bar.Low, bar.Close, bar.CloseTime);
            if (hit is not null)
            {
                return hit;
            }
        }

        // Live tick check between candle closes.
        if (_aggTrades.TryGetLastPrice(signal.Symbol, out var live) && live > 0)
        {
            var liveHit = CheckPrice(signal, live, live, live, now);
            if (liveHit is not null)
            {
                return liveHit;
            }
        }

        if (now >= deadline)
        {
            decimal exit;
            if (candles.Count > 0)
            {
                exit = candles[^1].Close;
            }
            else if (_aggTrades.TryGetLastPrice(signal.Symbol, out var px) && px > 0)
            {
                exit = px;
            }
            else
            {
                exit = signal.Entry;
            }

            return (SignalOutcome.TimeStop, exit, now);
        }

        return null;
    }

    private static (SignalOutcome Outcome, decimal ExitPrice, DateTimeOffset ResolvedAt)? CheckBar(
        RadarSignal signal,
        decimal high,
        decimal low,
        decimal close,
        DateTimeOffset at) =>
        CheckPrice(signal, high, low, close, at);

    private static (SignalOutcome Outcome, decimal ExitPrice, DateTimeOffset ResolvedAt)? CheckPrice(
        RadarSignal signal,
        decimal high,
        decimal low,
        decimal close,
        DateTimeOffset at)
    {
        // Conservative same-bar rule: stop wins if both SL and TP are touched.
        if (signal.Side == SignalSide.Long)
        {
            if (low <= signal.StopLoss)
            {
                return (SignalOutcome.StopLoss, signal.StopLoss, at);
            }

            if (high >= signal.TakeProfit3)
            {
                return (SignalOutcome.TakeProfit3, signal.TakeProfit3, at);
            }

            if (high >= signal.TakeProfit2)
            {
                return (SignalOutcome.TakeProfit2, signal.TakeProfit2, at);
            }

            if (high >= signal.TakeProfit1)
            {
                return (SignalOutcome.TakeProfit1, signal.TakeProfit1, at);
            }
        }
        else if (signal.Side == SignalSide.Short)
        {
            if (high >= signal.StopLoss)
            {
                return (SignalOutcome.StopLoss, signal.StopLoss, at);
            }

            if (low <= signal.TakeProfit3)
            {
                return (SignalOutcome.TakeProfit3, signal.TakeProfit3, at);
            }

            if (low <= signal.TakeProfit2)
            {
                return (SignalOutcome.TakeProfit2, signal.TakeProfit2, at);
            }

            if (low <= signal.TakeProfit1)
            {
                return (SignalOutcome.TakeProfit1, signal.TakeProfit1, at);
            }
        }

        _ = close;
        return null;
    }

    private static async Task UpsertOutcomeNotificationsAsync(
        RadarDbContext db,
        RadarSignal signal,
        CancellationToken ct)
    {
        var label = FormatOutcome(signal.Outcome);
        var exit = signal.ExitPrice ?? signal.Entry;
        var resolvedAt = signal.ResolvedAt ?? DateTimeOffset.UtcNow;
        var pnlPct = signal.Side == SignalSide.Short
            ? (signal.Entry - exit) / signal.Entry * 100m
            : (exit - signal.Entry) / signal.Entry * 100m;

        var originals = await db.Notifications
            .Where(n => n.SignalId == signal.Id && !n.IsResult)
            .ToListAsync(ct);

        foreach (var note in originals)
        {
            note.Outcome = signal.Outcome;
            note.ExitPrice = exit;
            note.ResolvedAt = resolvedAt;
        }

        if (signal.OutcomeNotified)
        {
            return;
        }

        var already = await db.Notifications.AnyAsync(
            n => n.SignalId == signal.Id && n.IsResult,
            ct);
        if (already)
        {
            return;
        }

        db.Notifications.Add(new AlertNotification
        {
            SignalId = signal.Id,
            Symbol = signal.Symbol,
            Side = signal.Side,
            Kind = signal.Kind,
            Tier = signal.Tier,
            Score = signal.Score,
            Title = $"RESULT · {label} · {signal.Symbol}",
            Body =
                $"{signal.Side.ToString().ToUpperInvariant()} closed via {label} @ {exit:0.######} · " +
                $"Entry {signal.Entry:0.######} · Δ {pnlPct:0.00}% · Score {signal.Score}/100",
            Entry = signal.Entry,
            StopLoss = signal.StopLoss,
            TakeProfit1 = signal.TakeProfit1,
            TakeProfit2 = signal.TakeProfit2,
            TakeProfit3 = signal.TakeProfit3,
            Outcome = signal.Outcome,
            ExitPrice = exit,
            ResolvedAt = resolvedAt,
            IsResult = true,
            IsRead = false,
            CreatedAt = resolvedAt
        });
    }

    public static string FormatOutcome(SignalOutcome outcome) => outcome switch
    {
        SignalOutcome.TakeProfit1 => "TP1",
        SignalOutcome.TakeProfit2 => "TP2",
        SignalOutcome.TakeProfit3 => "TP3",
        SignalOutcome.StopLoss => "STOP",
        SignalOutcome.TimeStop => "TIME",
        _ => "OPEN"
    };
}

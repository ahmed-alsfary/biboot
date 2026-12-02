using Biboot.Radar.Domain.Entities;
using Biboot.Radar.Domain.Enums;
using Biboot.Radar.Infrastructure;
using Biboot.Radar.Infrastructure.Persistence;
using Biboot.Radar.Infrastructure.Redis;
using Biboot.Radar.Infrastructure.Services;
using Microsoft.EntityFrameworkCore;

var builder = WebApplication.CreateBuilder(args);

builder.Services.AddRadarInfrastructure(builder.Configuration);
builder.Services.AddCors(options =>
{
    options.AddDefaultPolicy(policy =>
        policy.AllowAnyHeader().AllowAnyMethod().AllowAnyOrigin());
});

var app = builder.Build();

await DatabaseInitializer.InitializeAsync(app.Services);

app.UseCors();

app.MapGet("/api/health", () => Results.Ok(new { status = "ok", utc = DateTimeOffset.UtcNow }));

app.MapGet("/api/summary", async (RadarDbContext db, CancellationToken ct) =>
{
    var since = DateTimeOffset.UtcNow.AddHours(-6);
    var recent = await db.Signals
        .AsNoTracking()
        .Where(s => s.CreatedAt >= since)
        .ToListAsync(ct);

    var unread = await db.Notifications.AsNoTracking().CountAsync(n => !n.IsRead, ct);

    return Results.Ok(new
    {
        longAlerts = recent.Count(s => s.Side == SignalSide.Long && s.Score >= 65),
        shortAlerts = recent.Count(s => s.Side == SignalSide.Short && s.Score >= 65),
        watchlist = recent.Count(s => s.Side == SignalSide.Watch || (s.Score >= 50 && s.Score < 65)),
        unreadNotifications = unread,
        generatedAt = DateTimeOffset.UtcNow
    });
});

app.MapGet("/api/signals", async (
    RadarDbContext db,
    IRadarCache cache,
    int? limit,
    string? side,
    CancellationToken ct) =>
{
    var take = Math.Clamp(limit ?? 50, 1, 200);
    var cached = await cache.GetLiveSignalsAsync(ct);
    IEnumerable<RadarSignal> query = cached.Count > 0
        ? cached
        : await db.Signals.AsNoTracking().OrderByDescending(s => s.CreatedAt).Take(take).ToListAsync(ct);

    if (!string.IsNullOrWhiteSpace(side) && Enum.TryParse<SignalSide>(side, true, out var parsed))
    {
        query = query.Where(s => s.Side == parsed);
    }

    var items = query
        .OrderByDescending(s => s.CreatedAt)
        .ThenByDescending(s => s.Score)
        .Take(take)
        .Select(MapSignal);

    return Results.Ok(items);
});

app.MapGet("/api/signals/{id:long}", async (long id, RadarDbContext db, CancellationToken ct) =>
{
    var signal = await db.Signals.AsNoTracking().FirstOrDefaultAsync(s => s.Id == id, ct);
    return signal is null ? Results.NotFound() : Results.Ok(MapSignal(signal));
});

app.MapGet("/api/notifications", async (
    RadarDbContext db,
    int? limit,
    bool? unreadOnly,
    CancellationToken ct) =>
{
    var take = Math.Clamp(limit ?? 100, 1, 300);
    var query = db.Notifications.AsNoTracking().AsQueryable();
    if (unreadOnly == true)
    {
        query = query.Where(n => !n.IsRead);
    }

    var rows = await query
        .OrderByDescending(n => n.CreatedAt)
        .Take(take)
        .ToListAsync(ct);

    var items = rows.Select(n => new
    {
        n.Id,
        n.SignalId,
        n.Symbol,
        side = n.Side.ToString().ToUpperInvariant(),
        kind = n.Kind.ToString(),
        tier = n.Tier.ToString(),
        n.Score,
        n.Title,
        n.Body,
        entry = n.Entry,
        stopLoss = n.StopLoss,
        takeProfit1 = n.TakeProfit1,
        takeProfit2 = n.TakeProfit2,
        takeProfit3 = n.TakeProfit3,
        outcome = n.Outcome.ToString(),
        outcomeLabel = FormatOutcomeLabel(n.Outcome),
        exitPrice = n.ExitPrice,
        resolvedAt = n.ResolvedAt,
        isResult = n.IsResult,
        isRead = n.IsRead,
        createdAt = n.CreatedAt
    });

    return Results.Ok(items);
});

app.MapGet("/api/notifications/unread-count", async (RadarDbContext db, CancellationToken ct) =>
{
    var count = await db.Notifications.AsNoTracking().CountAsync(n => !n.IsRead, ct);
    return Results.Ok(new { count });
});

app.MapPost("/api/notifications/{id:long}/read", async (long id, RadarDbContext db, CancellationToken ct) =>
{
    var notification = await db.Notifications.FirstOrDefaultAsync(n => n.Id == id, ct);
    if (notification is null)
    {
        return Results.NotFound();
    }

    notification.IsRead = true;
    await db.SaveChangesAsync(ct);
    return Results.Ok(new { id, isRead = true });
});

app.MapPost("/api/notifications/read-all", async (RadarDbContext db, CancellationToken ct) =>
{
    var unread = await db.Notifications.Where(n => !n.IsRead).ToListAsync(ct);
    foreach (var item in unread)
    {
        item.IsRead = true;
    }

    await db.SaveChangesAsync(ct);
    return Results.Ok(new { marked = unread.Count });
});

app.MapGet("/api/universe", async (RadarDbContext db, IRadarCache cache, CancellationToken ct) =>
{
    var cached = await cache.GetUniverseAsync(ct);
    if (cached.Count > 0)
    {
        return Results.Ok(cached.OrderByDescending(x => x.QuoteVolume24h));
    }

    var rows = await db.SymbolUniverse
        .AsNoTracking()
        .Where(x => x.IsTradable)
        .OrderByDescending(x => x.QuoteVolume24h)
        .ToListAsync(ct);
    return Results.Ok(rows);
});

app.MapGet("/api/universe/{symbol}/analysis", async (
    string symbol,
    ISymbolAnalysisService analysis,
    CancellationToken ct) =>
{
    var result = await analysis.AnalyzeAsync(symbol, ct);
    if (result is null)
    {
        return Results.NotFound();
    }

    return Results.Ok(new
    {
        symbol = result.Symbol,
        recommendation = result.Recommendation,
        regime = result.Regime,
        confidence = result.Confidence,
        summary = result.Summary,
        longScore = result.LongScore,
        shortScore = result.ShortScore,
        activeSide = result.ActiveSide,
        activeKind = result.ActiveKind,
        activeScore = result.ActiveScore,
        activeTier = result.ActiveTier,
        entry = result.Entry,
        stopLoss = result.StopLoss,
        takeProfit1 = result.TakeProfit1,
        takeProfit2 = result.TakeProfit2,
        takeProfit3 = result.TakeProfit3,
        dataWarning = result.DataWarning,
        metrics = result.Snapshot is null ? null : new
        {
            lastPrice = result.Snapshot.LastPrice,
            volumeRatio1m = result.Snapshot.VolumeRatio1m,
            volumeRatio5m = result.Snapshot.VolumeRatio5m,
            takerBuyRatio = result.Snapshot.TakerBuyRatio,
            priceChange1mPercent = result.Snapshot.PriceChange1mPercent,
            openInterestChange5mPercent = result.Snapshot.OpenInterestChange5mPercent,
            tradeCountRatio = result.Snapshot.TradeCountRatio,
            fundingRate = result.Snapshot.FundingRate,
            spreadPercent = result.Snapshot.SpreadPercent,
            quoteVolume24h = result.Snapshot.QuoteVolume24h,
            btcChange1mPercent = result.Snapshot.BtcChange1mPercent
        },
        recentSignals = result.RecentSignals
    });
});

app.MapGet("/api/status", async (
    RadarDbContext db,
    IRadarActivityService activity,
    IRadarCache cache,
    CancellationToken ct) =>
{
    var runtime = await activity.GetStatusAsync(ct);
    var universe = await cache.GetUniverseAsync(ct);
    var tradableDb = await db.SymbolUniverse.AsNoTracking().CountAsync(x => x.IsTradable, ct);
    var candleCount = await db.Candles.AsNoTracking().CountAsync(ct);
    var oiCount = await db.OpenInterestSnapshots.AsNoTracking().CountAsync(ct);
    var signalCount = await db.Signals.AsNoTracking().CountAsync(ct);

    return Results.Ok(new
    {
        healthy = runtime.IsHealthy,
        phase = runtime.Phase,
        detail = runtime.Detail,
        updatedAt = runtime.UpdatedAt,
        lastHeartbeatAt = runtime.LastHeartbeatAt,
        lastUniverseAt = runtime.LastUniverseAt,
        lastCandleCollectAt = runtime.LastCandleCollectAt,
        lastOpenInterestAt = runtime.LastOpenInterestAt,
        lastFundingAt = runtime.LastFundingAt,
        lastScanAt = runtime.LastScanAt,
        universeCandidates = runtime.UniverseCandidates,
        tradableSymbols = runtime.TradableSymbols > 0 ? runtime.TradableSymbols : (universe.Count > 0 ? universe.Count : tradableDb),
        lastScanSymbols = runtime.LastScanSymbols,
        lastScanCandidates = runtime.LastScanCandidates,
        lastScanPersisted = runtime.LastScanPersisted,
        lastScanAlerts = runtime.LastScanAlerts,
        db = new
        {
            candles = candleCount,
            openInterest = oiCount,
            signals = signalCount,
            tradable = tradableDb
        }
    });
});

app.MapGet("/api/logs", async (IRadarActivityService activity, int? limit, CancellationToken ct) =>
{
    var logs = await activity.GetLogsAsync(limit ?? 120, ct);
    return Results.Ok(logs.Select(l => new
    {
        id = l.Id,
        level = l.Level,
        source = l.Source,
        message = l.Message,
        createdAt = l.CreatedAt
    }));
});

app.MapGet("/api/backtest/status", (IFilterBacktestService backtest) => Results.Ok(backtest.GetStatus()));

app.MapGet("/api/backtest/latest", (IFilterBacktestService backtest) =>
{
    var status = backtest.GetStatus();
    return status.Result is null
        ? Results.NotFound(new { message = "No backtest result yet" })
        : Results.Ok(status.Result);
});

app.MapGet("/api/backtest/filters", (Microsoft.Extensions.Options.IOptionsMonitor<Biboot.Radar.Domain.Options.RadarOptions> radar) =>
{
    var o = radar.CurrentValue;
    return Results.Ok(new
    {
        detection = o.Detection,
        scoring = o.Scoring,
        risk = o.Risk,
        alerts = o.Alerts
    });
});

app.MapPost("/api/backtest/run", async (HttpRequest request, IFilterBacktestService backtest) =>
{
    BacktestRunRequest body;
    try
    {
        body = await request.ReadFromJsonAsync<BacktestRunRequest>() ?? new BacktestRunRequest();
    }
    catch
    {
        body = new BacktestRunRequest();
    }

    if (!backtest.TryStart(body, out var message))
    {
        return Results.Conflict(new { message });
    }

    return Results.Accepted("/api/backtest/status", new { message, status = backtest.GetStatus() });
});

app.Run();

static string FormatOutcomeLabel(SignalOutcome outcome) => outcome switch
{
    SignalOutcome.TakeProfit1 => "TP1",
    SignalOutcome.TakeProfit2 => "TP2",
    SignalOutcome.TakeProfit3 => "TP3",
    SignalOutcome.StopLoss => "STOP",
    SignalOutcome.TimeStop => "TIME",
    _ => "OPEN"
};

static object MapSignal(RadarSignal s) => new
{
    s.Id,
    s.Symbol,
    side = s.Side.ToString().ToUpperInvariant(),
    kind = s.Kind.ToString(),
    tier = s.Tier.ToString(),
    s.Score,
    volume = $"{s.VolumeRatio1m:0.0}×",
    volumeRatio1m = s.VolumeRatio1m,
    volumeRatio5m = s.VolumeRatio5m,
    takerBuyRatio = s.TakerBuyRatio,
    priceChange1mPercent = s.PriceChange1mPercent,
    openInterestChange5mPercent = s.OpenInterestChange5mPercent,
    fundingRate = s.FundingRate,
    entry = s.Entry,
    stopLoss = s.StopLoss,
    takeProfit1 = s.TakeProfit1,
    takeProfit2 = s.TakeProfit2,
    takeProfit3 = s.TakeProfit3,
    timeStopMinutes = s.TimeStopMinutes,
    reason = s.Reason,
    alertCreated = s.AlertCreated,
    outcome = s.Outcome.ToString(),
    outcomeLabel = FormatOutcomeLabel(s.Outcome),
    exitPrice = s.ExitPrice,
    resolvedAt = s.ResolvedAt,
    createdAt = s.CreatedAt
};

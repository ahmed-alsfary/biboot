using System.Text.Json;
using Biboot.Radar.Domain.Entities;
using Biboot.Radar.Domain.Enums;
using Biboot.Radar.Domain.Scoring;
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
    var activeKinds = LiveStrategyKinds.Active;
    var recent = await db.Signals
        .AsNoTracking()
        .Where(s => s.CreatedAt >= since && activeKinds.Contains(s.Kind))
        .ToListAsync(ct);

    var unread = await db.Notifications.AsNoTracking().CountAsync(
        n => !n.IsRead && activeKinds.Contains(n.Kind),
        ct);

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

    // Active strategies only: hide classic pump/dump/squeeze rows.
    query = query.Where(s => LiveStrategyKinds.IsActive(s.Kind));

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
    var activeKinds = LiveStrategyKinds.Active;
    var query = db.Notifications.AsNoTracking()
        .Where(n => activeKinds.Contains(n.Kind));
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

app.MapDelete("/api/notifications/{id:long}", async (long id, RadarDbContext db, CancellationToken ct) =>
{
    var notification = await db.Notifications.FirstOrDefaultAsync(n => n.Id == id, ct);
    if (notification is null)
    {
        return Results.NotFound();
    }

    // Remove the clicked alert plus sibling entry/result rows for the same signal.
    List<AlertNotification> toRemove;
    if (notification.SignalId is long signalId)
    {
        toRemove = await db.Notifications
            .Where(n => n.Id == id || n.SignalId == signalId)
            .ToListAsync(ct);
    }
    else
    {
        toRemove = [notification];
    }

    var removedIds = toRemove.Select(n => n.Id).ToList();
    var unreadRemoved = toRemove.Count(n => !n.IsRead);
    db.Notifications.RemoveRange(toRemove);
    await db.SaveChangesAsync(ct);

    return Results.Ok(new { deleted = removedIds.Count, ids = removedIds, unreadRemoved });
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

app.MapGet("/api/coin/{symbol}/lab", async (
    string symbol,
    ICoinLabAnalysisService lab,
    CancellationToken ct) =>
{
    var report = await lab.AnalyzeAsync(symbol, ct);
    if (!string.IsNullOrWhiteSpace(report.Error) && report.Overview is null)
    {
        return Results.BadRequest(new { error = report.Error, symbol = report.Symbol });
    }

    return Results.Ok(report);
});

app.MapGet("/api/coin/{symbol}/candles", async (
    string symbol,
    ICoinLabAnalysisService lab,
    string? interval,
    int? limit,
    CancellationToken ct) =>
{
    var (sym, iv, candles, error) = await lab.GetCandlesAsync(symbol, interval ?? "15m", limit ?? 160, ct);
    if (!string.IsNullOrWhiteSpace(error) && candles.Count == 0)
    {
        return Results.BadRequest(new { error, symbol = sym, interval = iv });
    }

    return Results.Ok(new { symbol = sym, interval = iv, candles });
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
            btcChange1mPercent = result.Snapshot.BtcChange1mPercent,
            hasPositioning = result.Snapshot.HasPositioning,
            globalLongAccount = result.Snapshot.GlobalLongAccount,
            globalLongShortRatio = result.Snapshot.GlobalLongShortRatio,
            topTraderLongShortRatio = result.Snapshot.TopTraderLongShortRatio,
            topTraderPositionRatio = result.Snapshot.TopTraderPositionRatio,
            takerBuySellRatio = result.Snapshot.TakerBuySellRatio,
            externalLongConviction = result.Snapshot.ExternalLongConviction,
            externalShortConviction = result.Snapshot.ExternalShortConviction,
            externalNote = result.Snapshot.ExternalNote,
            setupQuality = SetupQualityLabel(result.Snapshot, result.Recommendation)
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
        engineEnabled = runtime.EngineEnabled,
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
        lastScanSnapshots = runtime.LastScanSnapshots,
        lastScanCandidates = runtime.LastScanCandidates,
        lastScanPersisted = runtime.LastScanPersisted,
        lastScanAlerts = runtime.LastScanAlerts,
        lastScanCooldownBlocked = runtime.LastScanCooldownBlocked,
        lastScanSummary = runtime.LastScanSummary,
        db = new
        {
            candles = candleCount,
            openInterest = oiCount,
            signals = signalCount,
            tradable = tradableDb
        }
    });
});

app.MapGet("/api/trading/status", async (ITradeExecutionService trading, CancellationToken ct) =>
{
    var status = await trading.GetStatusAsync(ct);
    return Results.Ok(status);
});

app.MapPost("/api/trading/connect", async (
    TradingCredentialsDto body,
    ITradeExecutionService trading,
    CancellationToken ct) =>
{
    try
    {
        var status = await trading.SaveCredentialsAsync(body, ct);
        return Results.Ok(status);
    }
    catch (Exception ex)
    {
        return Results.BadRequest(new { message = ex.Message });
    }
});

app.MapPost("/api/trading/test", async (ITradeExecutionService trading, CancellationToken ct) =>
{
    try
    {
        var (ok, message, availableUsdt) = await trading.TestConnectionAsync(ct);
        return ok
            ? Results.Ok(new { ok, message, availableUsdt })
            : Results.BadRequest(new { ok, message, availableUsdt });
    }
    catch (Exception ex)
    {
        return Results.BadRequest(new { ok = false, message = ex.Message });
    }
});

app.MapPost("/api/trading/auto", async (
    AutoTradeToggleRequest body,
    ITradeExecutionService trading,
    CancellationToken ct) =>
{
    try
    {
        var status = await trading.SetAutoTradeAsync(body.Enabled, ct);
        return Results.Ok(status);
    }
    catch (Exception ex)
    {
        return Results.BadRequest(new { message = ex.Message });
    }
});

app.MapGet("/api/trading/positions", async (ITradeExecutionService trading, CancellationToken ct) =>
{
    var snapshot = await trading.GetOpenPositionsAsync(ct);
    return snapshot.Ok
        ? Results.Ok(snapshot)
        : Results.BadRequest(snapshot);
});

app.MapGet("/api/trading/history", async (
    ITradeExecutionService trading,
    int? days,
    CancellationToken ct) =>
{
    var snapshot = await trading.GetTradeHistoryAsync(days ?? 7, ct);
    return snapshot.Ok
        ? Results.Ok(snapshot)
        : Results.BadRequest(snapshot);
});

app.MapGet("/api/trading/kpi", async (
    ITradeKpiService kpi,
    int? days,
    CancellationToken ct) =>
{
    var snapshot = await kpi.GetWeeklyKpiAsync(days ?? 7, ct);
    return snapshot.Ok
        ? Results.Ok(snapshot)
        : Results.BadRequest(snapshot);
});

app.MapDelete("/api/trading/connect", async (ITradeExecutionService trading, CancellationToken ct) =>
{
    await trading.ClearCredentialsAsync(ct);
    return Results.Ok(new { cleared = true });
});

app.MapPost("/api/trading/open", async (
    OpenTradeRequest body,
    ITradeExecutionService trading,
    CancellationToken ct) =>
{
    try
    {
        var result = await trading.OpenFromAlertAsync(body, ct);
        // Entry may fill even when SL/TP fail — always return body; use ok flag.
        return result.Ok || result.EntryOrderId is not null
            ? Results.Ok(result)
            : Results.BadRequest(result);
    }
    catch (Exception ex)
    {
        return Results.BadRequest(new { ok = false, message = ex.Message });
    }
});

app.MapPost("/api/trading/protect", async (
    OpenTradeRequest body,
    ITradeExecutionService trading,
    CancellationToken ct) =>
{
    try
    {
        var result = await trading.ProtectFromAlertAsync(body, ct);
        return result.Ok
            ? Results.Ok(result)
            : Results.BadRequest(result);
    }
    catch (Exception ex)
    {
        return Results.BadRequest(new { ok = false, message = ex.Message });
    }
});

app.MapPost("/api/trading/protect-unprotected", async (
    ITradeExecutionService trading,
    CancellationToken ct) =>
{
    try
    {
        var result = await trading.ProtectUnprotectedBotTradesAsync(ct);
        return result.Ok
            ? Results.Ok(result)
            : Results.BadRequest(result);
    }
    catch (Exception ex)
    {
        return Results.BadRequest(new { ok = false, message = ex.Message });
    }
});

app.MapPost("/api/engine/start", async (IRadarActivityService activity, CancellationToken ct) =>
{
    await activity.SetEngineEnabledAsync(true, ct);
    return Results.Ok(new { engineEnabled = true });
});

app.MapPost("/api/engine/stop", async (IRadarActivityService activity, CancellationToken ct) =>
{
    await activity.SetEngineEnabledAsync(false, ct);
    return Results.Ok(new { engineEnabled = false });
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
        trendBreakout = o.TrendBreakout,
        rangeMeanReversion = o.RangeMeanReversion,
        trendPullback = o.TrendPullback,
        flowPressure = o.FlowPressure,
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

app.MapGet("/api/backtest/cache/status", (ICandleCacheDownloadService cacheDl) => Results.Ok(cacheDl.GetStatus()));

app.MapPost("/api/backtest/cache/download", async (HttpRequest request, ICandleCacheDownloadService cacheDl) =>
{
    int days = 365;
    var interval = "5m";
    var workers = 3;
    var resume = true;
    try
    {
        using var doc = await JsonDocument.ParseAsync(request.Body);
        var root = doc.RootElement;
        if (root.TryGetProperty("days", out var d) && d.TryGetInt32(out var di)) days = di;
        if (root.TryGetProperty("interval", out var iv) && iv.ValueKind == JsonValueKind.String)
            interval = iv.GetString() ?? interval;
        if (root.TryGetProperty("workers", out var w) && w.TryGetInt32(out var wi)) workers = wi;
        if (root.TryGetProperty("resume", out var r))
            resume = r.ValueKind != JsonValueKind.False;
    }
    catch
    {
        // defaults
    }

    if (!cacheDl.TryStart(days, interval, workers, resume, out var message))
    {
        return Results.Conflict(new { message, status = cacheDl.GetStatus() });
    }

    return Results.Accepted("/api/backtest/cache/status", new { message, status = cacheDl.GetStatus() });
});

static string ResolveRepoRoot()
{
    var dir = new DirectoryInfo(AppContext.BaseDirectory);
    for (var i = 0; i < 8 && dir is not null; i++)
    {
        if (File.Exists(Path.Combine(dir.FullName, "Biboot.sln")) ||
            Directory.Exists(Path.Combine(dir.FullName, "artifacts")))
        {
            return dir.FullName;
        }

        dir = dir.Parent;
    }

    return Path.GetFullPath(Path.Combine(AppContext.BaseDirectory, "..", "..", "..", "..", ".."));
}

app.MapGet("/api/tardis", () =>
{
    var root = Path.Combine(ResolveRepoRoot(), "artifacts", "tardis");
    if (!Directory.Exists(root))
    {
        return Results.Ok(Array.Empty<object>());
    }

    var list = new List<object>();
    foreach (var dir in Directory.GetDirectories(root).OrderBy(d => d, StringComparer.OrdinalIgnoreCase))
    {
        var symbol = Path.GetFileName(dir);
        foreach (var file in Directory.GetFiles(dir, "heatmap_*.json").OrderBy(f => f, StringComparer.OrdinalIgnoreCase))
        {
            var name = Path.GetFileNameWithoutExtension(file);
            var date = name.StartsWith("heatmap_", StringComparison.Ordinal)
                ? name["heatmap_".Length..]
                : name;
            list.Add(new
            {
                symbol,
                date,
                bytes = new FileInfo(file).Length
            });
        }
    }

    return Results.Ok(list);
});

app.MapGet("/api/tardis/{symbol}/heatmap", (string symbol, string? date) =>
{
    var sym = (symbol ?? "").Trim().ToUpperInvariant();
    if (string.IsNullOrWhiteSpace(sym))
    {
        return Results.BadRequest(new { message = "symbol required" });
    }

    var day = string.IsNullOrWhiteSpace(date) ? "2026-12-01" : date.Trim();
    var path = Path.Combine(ResolveRepoRoot(), "artifacts", "tardis", sym, $"heatmap_{day}.json");
    if (!File.Exists(path))
    {
        return Results.NotFound(new { message = $"No heatmap for {sym} {day}", path });
    }

    return Results.File(path, "application/json");
});

app.MapGet("/api/tardis/{symbol}/candles", (string symbol, string? date) =>
{
    var sym = (symbol ?? "").Trim().ToUpperInvariant();
    if (string.IsNullOrWhiteSpace(sym))
    {
        return Results.BadRequest(new { message = "symbol required" });
    }

    var day = string.IsNullOrWhiteSpace(date) ? "2026-12-01" : date.Trim();
    var path = Path.Combine(ResolveRepoRoot(), "artifacts", "tardis", sym, $"candles_5m_{day}.json");
    if (!File.Exists(path))
    {
        return Results.NotFound(new { message = $"No candles for {sym} {day}", path });
    }

    return Results.File(path, "application/json");
});

app.MapGet("/api/tardis/{symbol}/wall-scalp", (string symbol, string? date) =>
{
    var sym = (symbol ?? "").Trim().ToUpperInvariant();
    if (string.IsNullOrWhiteSpace(sym))
    {
        return Results.BadRequest(new { message = "symbol required" });
    }

    var day = string.IsNullOrWhiteSpace(date) ? "2026-12-09" : date.Trim();
    var path = Path.Combine(ResolveRepoRoot(), "artifacts", "backtests", "wall_scalp", $"{sym}_{day}.json");
    if (!File.Exists(path))
    {
        return Results.NotFound(new { message = $"No wall-scalp BT for {sym} {day}", path });
    }

    return Results.File(path, "application/json");
});

// Paper-only Magnet S2 results (no live Binance orders)
app.MapGet("/api/paper/magnet", () =>
{
    // Prefer LIVE paper state when the bot is running
    var livePath = Path.Combine(ResolveRepoRoot(), "artifacts", "paper", "magnet_live", "state.json");
    var liveIdx = Path.Combine(ResolveRepoRoot(), "artifacts", "paper", "magnet_s2", "live_index.json");
    if (File.Exists(livePath))
    {
        try
        {
            using var doc = System.Text.Json.JsonDocument.Parse(File.ReadAllText(livePath));
            var root = doc.RootElement;
            var updated = root.TryGetProperty("updatedAt", out var u) ? u.GetString() : null;
            var running = root.TryGetProperty("running", out var r) && r.ValueKind == System.Text.Json.JsonValueKind.True;
            // Treat as live if updated within last 30s or marked running
            var fresh = false;
            if (!string.IsNullOrWhiteSpace(updated) && DateTimeOffset.TryParse(updated, out var ts))
            {
                fresh = (DateTimeOffset.UtcNow - ts.ToUniversalTime()).TotalSeconds < 45;
            }
            if (running || fresh)
            {
                if (File.Exists(liveIdx))
                {
                    return Results.File(liveIdx, "application/json");
                }
            }
        }
        catch
        {
            // fall through to historical paper index
        }
    }

    var path = Path.Combine(ResolveRepoRoot(), "artifacts", "paper", "magnet_s2", "index.json");
    if (!File.Exists(path))
    {
        return Results.NotFound(new { message = "No magnet paper index. Run live: python3 scripts/magnet_live_paper.py", path });
    }

    return Results.File(path, "application/json");
});

app.MapGet("/api/paper/magnet/live", () =>
{
    var path = Path.Combine(ResolveRepoRoot(), "artifacts", "paper", "magnet_live", "state.json");
    if (!File.Exists(path))
    {
        return Results.NotFound(new { message = "Live paper bot not running. Start: python3 scripts/magnet_live_paper.py --top 80", path });
    }

    return Results.File(path, "application/json");
});

app.MapGet("/api/paper/magnet/{symbol}", (string symbol, string? date) =>
{
    var sym = (symbol ?? "").Trim().ToUpperInvariant();
    if (string.IsNullOrWhiteSpace(sym))
    {
        return Results.BadRequest(new { message = "symbol required" });
    }

    // LIVE aggregate detail
    if (sym is "LIVE" or "ALL")
    {
        var livePath = Path.Combine(ResolveRepoRoot(), "artifacts", "paper", "magnet_live", "state.json");
        if (!File.Exists(livePath))
        {
            return Results.NotFound(new { message = "Live paper bot not running" });
        }

        return Results.File(livePath, "application/json");
    }

    var root = Path.Combine(ResolveRepoRoot(), "artifacts", "paper", "magnet_s2");
    string path;
    if (!string.IsNullOrWhiteSpace(date))
    {
        path = Path.Combine(root, $"{sym}_{date.Trim()}.json");
    }
    else
    {
        var matches = Directory.Exists(root)
            ? Directory.GetFiles(root, $"{sym}_*.json")
                .Where(f => !Path.GetFileName(f).Equals("index.json", StringComparison.OrdinalIgnoreCase)
                            && !Path.GetFileName(f).Equals("live_index.json", StringComparison.OrdinalIgnoreCase)
                            && !Path.GetFileName(f).Equals("futures_universe.json", StringComparison.OrdinalIgnoreCase))
                .OrderByDescending(f => f, StringComparer.OrdinalIgnoreCase)
                .ToArray()
            : Array.Empty<string>();
        if (matches.Length == 0)
        {
            return Results.NotFound(new { message = $"No magnet paper run for {sym}" });
        }

        path = matches[0];
    }

    if (!File.Exists(path))
    {
        return Results.NotFound(new { message = $"No magnet paper for {sym}", path });
    }

    return Results.File(path, "application/json");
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

static string SetupQualityLabel(MarketSnapshot s, string recommendation)
{
    var points = 0;
    if (s.VolumeRatio1m >= 4) points++;
    if (s.VolumeRatio5m >= 2.5m) points++;
    if (s.TradeCountRatio >= 2.5m) points++;
    if (recommendation is "SELL" or "SHORT")
    {
        if (s.FundingRate >= 0.0003m) points++;
        if (s.HasPositioning && s.GlobalLongAccount >= 0.55m) points++;
        if (s.HasPositioning && s.TopTraderLongShortRatio > 0 && s.TopTraderLongShortRatio < 1m) points++;
        if (s.OpenInterestChange5mPercent < 0) points++;
        if (s.ExternalShortConviction >= 3) points++;
    }
    else if (recommendation is "BUY" or "LONG")
    {
        if (s.OpenInterestChange5mPercent >= 1m) points++;
        if (s.TakerBuyRatio >= 60m) points++;
        if (s.HasPositioning && s.TakerBuySellRatio >= 1.05m) points++;
        if (s.ExternalLongConviction >= 3) points++;
    }

    return points switch
    {
        >= 6 => "Excellent",
        >= 4 => "Good",
        >= 2 => "Fair",
        _ => "Weak"
    };
}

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

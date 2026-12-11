using System.Collections.Concurrent;
using System.Globalization;
using System.Text.Json;
using Biboot.Radar.Domain.Entities;
using Biboot.Radar.Domain.Enums;
using Biboot.Radar.Domain.Indicators;
using Biboot.Radar.Domain.Options;
using Biboot.Radar.Domain.Scoring;
using Biboot.Radar.Domain.Services;
using Biboot.Radar.Infrastructure.Binance;
using Biboot.Radar.Infrastructure.Persistence;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace Biboot.Radar.Infrastructure.Services;

public sealed class BacktestRunRequest
{
    public int Days { get; set; } = 30;
    /// <summary>0 or negative = all USDT-M perpetuals.</summary>
    public int SymbolCount { get; set; } = 0;
    /// <summary>Optional explicit symbols (bypasses cache-universe pick). Use to OOS-test coins.</summary>
    public List<string>? Symbols { get; set; }
    public decimal Capital { get; set; } = 1000m;
    public decimal? Leverage { get; set; }
    public string Interval { get; set; } = "1m";

    /// <summary>Baseline = short on any 1m drop in band, no flow gates.</summary>
    public bool BaselineMode { get; set; }

    /// <summary>Override slippage bps (protocol: 10 and 20). Null = use FlowPressure liquidity rule.</summary>
    public decimal? SlippageBps { get; set; }

    /// <summary>Swing-long bakeoff variant: A|B (Flow) or C|D (Trend). Null = legacy FlowPressure config.</summary>
    public string? Variant { get; set; }

    /// <summary>When true, run variants A–D sequentially and write comparison report.</summary>
    public bool RunBakeoff { get; set; }

    // Optional filter overrides (applied on top of current Radar options)
    public decimal? VolumeRatio1mMin { get; set; }
    public decimal? VolumeRatio5mMin { get; set; }
    public decimal? TakerBuyRatioLongMin { get; set; }
    public decimal? TakerBuyRatioShortMax { get; set; }
    public decimal? OpenInterestChange5mMin { get; set; }
    public decimal? TradeCountRatioMin { get; set; }
    public int? MinScoreToAlert { get; set; }
    public int? TimeStopMinutes { get; set; }
    public decimal? RiskPercentPerTrade { get; set; }
}

public sealed class BacktestTradeDto
{
    public string Symbol { get; set; } = string.Empty;
    public string Side { get; set; } = string.Empty;
    public string EntryTime { get; set; } = string.Empty;
    public string ExitTime { get; set; } = string.Empty;
    public decimal Entry { get; set; }
    public decimal Exit { get; set; }
    public decimal Pnl { get; set; }
    public decimal PnlR { get; set; }
    public string Reason { get; set; } = string.Empty;
    public int Score { get; set; }
}

public sealed class BacktestResultDto
{
    public decimal StartEquity { get; set; }
    public decimal EndEquity { get; set; }
    public decimal GrowthPct { get; set; }
    public decimal MaxDrawdownPct { get; set; }
    public int Trades { get; set; }
    public int Wins { get; set; }
    public int Losses { get; set; }
    public decimal WinRatePct { get; set; }
    public decimal ProfitFactor { get; set; }
    public decimal AvgR { get; set; }
    public decimal AvgPnl { get; set; }
    public int LongTrades { get; set; }
    public int ShortTrades { get; set; }
    public decimal Leverage { get; set; }
    public decimal RiskPct { get; set; }
    public string PeriodStart { get; set; } = string.Empty;
    public string PeriodEnd { get; set; } = string.Empty;
    public string Interval { get; set; } = string.Empty;
    public IReadOnlyList<string> SymbolsTested { get; set; } = [];
    public IReadOnlyList<BacktestTradeDto> TradeList { get; set; } = [];
    public int PyramidAdds { get; set; }
    public object Assumptions { get; set; } = new();
}

public sealed class BacktestStatusDto
{
    public string State { get; set; } = "idle"; // idle | running | completed | failed
    public string Progress { get; set; } = string.Empty;
    public string Phase { get; set; } = "idle"; // idle | universe | btc | loading | simulating | done | failed
    public string? Error { get; set; }
    public DateTimeOffset? StartedAt { get; set; }
    public DateTimeOffset? FinishedAt { get; set; }
    public double? ElapsedSeconds { get; set; }
    public int Percent { get; set; }
    public int SymbolsTotal { get; set; }
    public int SymbolsDone { get; set; }
    public int SymbolsLoaded { get; set; }
    public int SignalsFound { get; set; }
    public string Interval { get; set; } = string.Empty;
    public int Days { get; set; }
    public IReadOnlyList<string> Log { get; set; } = [];
    public BacktestResultDto? Result { get; set; }
}

public interface IFilterBacktestService
{
    BacktestStatusDto GetStatus();
    bool TryStart(BacktestRunRequest request, out string message);
}

public sealed class FilterBacktestService : IFilterBacktestService
{
    private static readonly JsonSerializerOptions JsonWrite = new() { WriteIndented = true };
    private static readonly HashSet<string> Exclude = new(StringComparer.OrdinalIgnoreCase)
    {
        "BTCUSDT", "ETHUSDT", "BNBUSDT", "SOLUSDT", "XRPUSDT", "DOGEUSDT"
    };

    private readonly IBinanceRestClient _binance;
    private readonly IOptionsMonitor<RadarOptions> _radar;
    private readonly IServiceScopeFactory _scopeFactory;
    private readonly ILogger<FilterBacktestService> _logger;
    private readonly object _gate = new();
    private readonly SignalDetectionService _detection = new();
    private CancellationTokenSource? _cts;
    private BacktestStatusDto _status = new();
    private readonly List<string> _log = [];

    public FilterBacktestService(
        IBinanceRestClient binance,
        IOptionsMonitor<RadarOptions> radar,
        IServiceScopeFactory scopeFactory,
        ILogger<FilterBacktestService> logger)
    {
        _binance = binance;
        _radar = radar;
        _scopeFactory = scopeFactory;
        _logger = logger;
        _status.Result = TryLoadLatest();
        if (_status.Result is not null)
        {
            _status.State = "completed";
            _status.Phase = "done";
            _status.Percent = 100;
            _status.Progress = "Loaded last saved backtest";
        }
    }

    public BacktestStatusDto GetStatus()
    {
        lock (_gate)
        {
            var clone = CloneStatus(_status);
            if (clone.State == "running" && clone.StartedAt is not null)
            {
                clone.ElapsedSeconds = Math.Max(0, (DateTimeOffset.UtcNow - clone.StartedAt.Value).TotalSeconds);
            }

            return clone;
        }
    }

    public bool TryStart(BacktestRunRequest request, out string message)
    {
        lock (_gate)
        {
            if (_status.State == "running")
            {
                message = "Backtest already running";
                return false;
            }

            _cts?.Cancel();
            _cts = new CancellationTokenSource();
            _log.Clear();
            _status = new BacktestStatusDto
            {
                State = "running",
                Phase = "universe",
                Progress = "Starting…",
                Percent = 0,
                StartedAt = DateTimeOffset.UtcNow,
                Interval = string.IsNullOrWhiteSpace(request.Interval) ? "1m" : request.Interval.Trim(),
                Days = Math.Clamp(request.Days, 7, 400),
                Log = []
            };
            PushLogLocked("Backtest started");
        }

        var ct = _cts.Token;
        _ = Task.Run(async () =>
        {
            try
            {
                var result = await RunAsync(request, ct);
                lock (_gate)
                {
                    _status.State = "completed";
                    _status.Phase = "done";
                    _status.Percent = 100;
                    _status.Progress = "Done";
                    _status.FinishedAt = DateTimeOffset.UtcNow;
                    _status.ElapsedSeconds = ElapsedLocked();
                    _status.Result = result;
                    _status.Error = null;
                    _status.SignalsFound = result.Trades;
                    PushLogLocked($"Completed · equity {result.EndEquity:0.00} · trades {result.Trades}");
                    _status.Log = _log.ToList();
                }

                SaveLatest(result);
            }
            catch (OperationCanceledException)
            {
                lock (_gate)
                {
                    _status.State = "failed";
                    _status.Phase = "failed";
                    _status.Error = "Cancelled";
                    _status.FinishedAt = DateTimeOffset.UtcNow;
                    _status.ElapsedSeconds = ElapsedLocked();
                    _status.Progress = "Cancelled";
                    PushLogLocked("Cancelled");
                    _status.Log = _log.ToList();
                }
            }
            catch (Exception ex)
            {
                _logger.LogError(ex, "Backtest failed");
                lock (_gate)
                {
                    _status.State = "failed";
                    _status.Phase = "failed";
                    _status.Error = ex.Message;
                    _status.FinishedAt = DateTimeOffset.UtcNow;
                    _status.ElapsedSeconds = ElapsedLocked();
                    _status.Progress = "Failed";
                    PushLogLocked($"Failed: {ex.Message}");
                    _status.Log = _log.ToList();
                }
            }
        }, ct);

        message = "Backtest started";
        return true;
    }

    private async Task<BacktestResultDto> RunAsync(BacktestRunRequest request, CancellationToken ct)
    {
        if (request.RunBakeoff)
        {
            return await RunBakeoffAsync(request, ct);
        }

        var options = CloneOptions(_radar.CurrentValue, request);
        var days = Math.Clamp(request.Days, 7, 400);
        // 0 / negative = full universe; otherwise clamp to a large cap.
        var symbolCount = request.SymbolCount <= 0 ? 0 : Math.Clamp(request.SymbolCount, 5, 2000);
        var capital = request.Capital <= 0 ? 1000m : request.Capital;
        var leverage = request.Leverage ?? options.Risk.DefaultLeverage;
        if (leverage <= 0) leverage = 3m;
        var interval = string.IsNullOrWhiteSpace(request.Interval) ? "1m" : request.Interval.Trim();
        var barMinutes = IntervalMinutes(interval);
        var holdMinutes = ResolveHoldMinutes(options);
        var coolMinutes = ResolveCooldownMinutes(options);
        var cooldownBars = Math.Max(1, coolMinutes / barMinutes);
        // 0 TimeStopMinutes = hold until TP / SL / EOD (no TIME exit).
        var timeStopBars = holdMinutes <= 0 ? 0 : Math.Max(1, holdMinutes / barMinutes);
        // On 1m, evaluate every N bars to keep full-universe runs tractable without loosening gates.
        var evalStep = barMinutes <= 1 ? 3 : 1;
        var end = DateTimeOffset.UtcNow;
        var start = end.AddDays(-days);

        SetProgress("Fetching symbol universe…", phase: "universe", percent: 1);
        List<string> symbols;
        if (request.Symbols is { Count: > 0 })
        {
            symbols = request.Symbols
                .Select(s => (s ?? string.Empty).Trim().ToUpperInvariant())
                .Where(s => s.Length > 0)
                .Distinct(StringComparer.OrdinalIgnoreCase)
                .ToList();
            SetProgress($"Explicit symbols: {symbols.Count}", phase: "universe", percent: 2);
        }
        else
        {
            symbols = await PickSymbolsAsync(symbolCount, ct);
        }

        SetProgress(
            $"Universe: {symbols.Count} symbols · {interval} · {days}d",
            phase: "universe",
            percent: 3,
            total: symbols.Count);

        SetProgress("Fetching BTC market filter…", phase: "btc", percent: 5, total: symbols.Count);
        IReadOnlyList<CandleBar> btc = CandleCacheReader.TryLoad("BTCUSDT", interval, start, end) ?? [];
        if (btc.Count > 0)
        {
            SetProgress($"BTC from candle cache ({btc.Count} bars)", phase: "btc", percent: 6, total: symbols.Count);
        }
        else
        {
            try
            {
                btc = await _binance.GetKlinesRangeAsync("BTCUSDT", interval, start, end, ct);
            }
            catch (Exception ex)
            {
                _logger.LogWarning(ex, "BTC history failed — continuing without BTC filter");
                SetProgress("BTC unavailable (rate-limit) — continuing", phase: "btc", percent: 6, total: symbols.Count);
                btc = [];
            }
        }

        var btcByT = btc.ToDictionary(
            c => c.OpenTime,
            c => c.Open > 0 ? (c.Close - c.Open) / c.Open * 100m : 0m);
        SetProgress(
            btc.Count > 0 ? $"BTC bars {btc.Count} ready" : "BTC skipped — loading symbols…",
            phase: "loading",
            percent: 8,
            total: symbols.Count);

        var candlesBySym = new ConcurrentDictionary<string, IReadOnlyList<CandleBar>>(StringComparer.OrdinalIgnoreCase);
        var signalsBag = new ConcurrentBag<RawSignal>();
        var done = 0;
        var loaded = 0;
        await Parallel.ForEachAsync(
            symbols,
            // Sequential: Binance bans parallel history pulls ("operation too frequent").
            new ParallelOptions { MaxDegreeOfParallelism = 1, CancellationToken = ct },
            async (symbol, token) =>
            {
                try
                {
                    // Prefer multi-source local candle cache (Vision/Bybit/Bitget/Gate).
                    IReadOnlyList<CandleBar> candles =
                        CandleCacheReader.TryLoad(symbol, interval, start, end) ?? [];
                    var fromCache = candles.Count >= 40;
                    if (!fromCache)
                    {
                        candles = await _binance.GetKlinesRangeAsync(symbol, interval, start, end, token);
                    }

                    if (candles.Count < 40)
                    {
                        var skipped = Interlocked.Increment(ref done);
                        MaybeReportLoad(skipped, loaded, symbols.Count, signalsBag.Count, symbol, skippedOnly: true);
                        if (!fromCache)
                        {
                            await Task.Delay(250, token);
                        }

                        return;
                    }

                    // OI history is the noisiest endpoint — best-effort only (skip when cache-only run).
                    IReadOnlyList<OpenInterestSnapshot> oi = [];
                    if (!fromCache)
                    {
                        try
                        {
                            oi = await _binance.GetOpenInterestHistoryAsync(symbol, "15m", start, end, token);
                        }
                        catch (Exception oiEx)
                        {
                            _logger.LogDebug(oiEx, "OI history skipped for {Symbol}", symbol);
                        }
                    }

                    candlesBySym[symbol] = candles;
                    var found = GenerateSignals(
                        symbol, candles, oi, btcByT, options, cooldownBars, evalStep, request.BaselineMode,
                        request.Variant);
                    foreach (var s in found)
                    {
                        signalsBag.Add(s);
                    }

                    var nLoaded = Interlocked.Increment(ref loaded);
                    var n = Interlocked.Increment(ref done);
                    MaybeReportLoad(
                        n, nLoaded, symbols.Count, signalsBag.Count, symbol,
                        skippedOnly: false, fromCache: fromCache);
                    if (!fromCache)
                    {
                        await Task.Delay(350, token);
                    }
                }
                catch (Exception ex)
                {
                    var n = Interlocked.Increment(ref done);
                    _logger.LogDebug(ex, "Backtest load failed for {Symbol}", symbol);
                    MaybeReportLoad(n, loaded, symbols.Count, signalsBag.Count, symbol, skippedOnly: true);
                    await Task.Delay(500, token);
                }
            });

        var signals = signalsBag.ToList();
        SetProgress(
            $"Simulating portfolio on {signals.Count} signals ({loaded} symbols with data)…",
            phase: "simulating",
            percent: 92,
            done: symbols.Count,
            total: symbols.Count,
            loadedCount: loaded,
            signals: signals.Count);
        var result = Simulate(
            signals,
            candlesBySym.ToDictionary(kv => kv.Key, kv => kv.Value, StringComparer.OrdinalIgnoreCase),
            capital,
            leverage,
            options,
            timeStopBars,
            start,
            end,
            interval,
            symbols,
            btc,
            request.BaselineMode,
            request.Variant);

        SetProgress(
            $"Done · {result.Trades} trades · growth {result.GrowthPct:0.00}%",
            phase: "done",
            percent: 100,
            done: symbols.Count,
            total: symbols.Count,
            loadedCount: loaded,
            signals: result.Trades);
        return result;
    }

    private async Task<BacktestResultDto> RunBakeoffAsync(BacktestRunRequest request, CancellationToken ct)
    {
        // Load local candle cache ONCE — never re-download for each variant.
        var interval = string.IsNullOrWhiteSpace(request.Interval) ? "5m" : request.Interval.Trim();
        var capital = request.Capital > 0 ? request.Capital : 1000m;
        var leverage = request.Leverage ?? 6m;
        if (leverage <= 0) leverage = 6m;
        var slip = request.SlippageBps ?? 20m;

        var symbols = request.Symbols is { Count: > 0 }
            ? request.Symbols.Select(s => s.Trim().ToUpperInvariant()).Where(s => s.Length > 0)
                .Distinct(StringComparer.OrdinalIgnoreCase).ToList()
            : TryLoadUniverseJsonFile("universe_symbols_cached.json", exclude: null);
        if (symbols.Count == 0)
        {
            throw new InvalidOperationException("No cached universe (universe_symbols_cached.json empty).");
        }

        SetProgress(
            $"Bakeoff: reading local candle cache for {symbols.Count} symbols (no Binance download)…",
            phase: "loading",
            percent: 5,
            total: symbols.Count);

        // Only materialize the requested window (avoids OOM on year-long JSON caches).
        var bakeoffDays = Math.Clamp(request.Days > 0 ? request.Days : 30, 7, 400);
        var cacheEnd = DateTimeOffset.UtcNow.AddDays(2);
        // Probe BTC (or first symbol) for the newest bar, then load last N days only.
        IReadOnlyList<CandleBar> probe =
            CandleCacheReader.TryLoad("BTCUSDT", interval, DateTimeOffset.FromUnixTimeMilliseconds(0), cacheEnd)
            ?? [];
        if (probe.Count == 0 && symbols.Count > 0)
        {
            probe = CandleCacheReader.TryLoad(symbols[0], interval, DateTimeOffset.FromUnixTimeMilliseconds(0), cacheEnd) ?? [];
        }

        var fullEnd = probe.Count > 0 ? probe[^1].OpenTime : DateTimeOffset.UtcNow;
        var windowStart = fullEnd.AddDays(-bakeoffDays);

        var candlesBySym = new Dictionary<string, IReadOnlyList<CandleBar>>(StringComparer.OrdinalIgnoreCase);
        var loaded = 0;
        foreach (var symbol in symbols)
        {
            ct.ThrowIfCancellationRequested();
            IReadOnlyList<CandleBar>? candles;
            if (symbol.Equals("BTCUSDT", StringComparison.OrdinalIgnoreCase) && probe.Count > 0)
            {
                candles = probe.Where(c => c.OpenTime >= windowStart).ToList();
            }
            else
            {
                candles = CandleCacheReader.TryLoad(symbol, interval, windowStart, cacheEnd);
            }

            if (candles is null || candles.Count < 40)
            {
                SetProgress(
                    $"Cache miss skip {symbol} ({loaded}/{symbols.Count})",
                    phase: "loading",
                    percent: 5 + loaded * 25 / Math.Max(1, symbols.Count),
                    done: loaded,
                    total: symbols.Count,
                    loadedCount: loaded);
                continue;
            }

            candlesBySym[symbol] = candles;
            loaded++;
            if (loaded % 5 == 0 || loaded == symbols.Count)
            {
                SetProgress(
                    $"Cache read {loaded}/{symbols.Count} · last {symbol} · bars {candles.Count}",
                    phase: "loading",
                    percent: 5 + loaded * 25 / Math.Max(1, symbols.Count),
                    done: loaded,
                    total: symbols.Count,
                    loadedCount: loaded);
            }
        }

        if (candlesBySym.Count == 0)
        {
            throw new InvalidOperationException($"No symbols with ≥40 bars in last {bakeoffDays}d of candle cache.");
        }

        IReadOnlyList<CandleBar> btc = candlesBySym.TryGetValue("BTCUSDT", out var btcCached)
            ? btcCached
            : CandleCacheReader.TryLoad("BTCUSDT", interval, windowStart, cacheEnd) ?? [];

        var btcByT = btc.ToDictionary(
            c => c.OpenTime,
            c => c.Open > 0 ? (c.Close - c.Open) / c.Open * 100m : 0m);
        SetProgress(
            $"Cache ready: {candlesBySym.Count} symbols · last {bakeoffDays}d · BTC bars {btc.Count} · VolumeProfileFade…",
            phase: "simulating",
            percent: 30,
            total: symbols.Count,
            loadedCount: candlesBySym.Count);

        var periodStart = candlesBySym.Values.SelectMany(c => c.Select(x => x.OpenTime)).DefaultIfEmpty(windowStart).Min();
        var periodEnd = candlesBySym.Values.SelectMany(c => c.Select(x => x.OpenTime)).DefaultIfEmpty(fullEnd).Max();
        var symList = candlesBySym.Keys.OrderBy(s => s).ToList();
        var barMinutes = IntervalMinutes(interval);

        // M = 1h MA7 bounce on +50% daily pump · TP signal high · SL MA25 · no TIME.
        var variants = new[] { "M" };
        var gateLabels = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
        {
            ["M"] = "Ma7Bounce · +20%·3G · enter on MA7 touch · TP 1.8R · SL touch low−1.5%"
        };
        var rows = new List<BakeoffRow>();
        BacktestResultDto? best = null;
        string bestId = "";
        decimal bestScore = decimal.MinValue;

        for (var vi = 0; vi < variants.Length; vi++)
        {
            var id = variants[vi];
            ct.ThrowIfCancellationRequested();
            var label = gateLabels.GetValueOrDefault(id, id);
            SetProgress(
                $"Bakeoff {id} {label}: signals…",
                phase: "simulating",
                percent: 30 + vi * 6);

            var req = new BacktestRunRequest
            {
                Days = request.Days > 0 ? request.Days : 30,
                Capital = capital,
                Leverage = leverage,
                Interval = interval,
                SlippageBps = slip,
                RiskPercentPerTrade = request.RiskPercentPerTrade,
                Variant = id
            };
            var options = CloneOptions(_radar.CurrentValue, req);
            var holdMinutes = ResolveHoldMinutes(options);
            var coolMinutes = ResolveCooldownMinutes(options);
            var cooldownBars = Math.Max(1, coolMinutes / Math.Max(1, barMinutes));
            var timeStopBars = holdMinutes <= 0 ? 0 : Math.Max(1, holdMinutes / Math.Max(1, barMinutes));
            var evalStep = 1;

            var signals = new List<RawSignal>();
            var si = 0;
            foreach (var kv in candlesBySym)
            {
                ct.ThrowIfCancellationRequested();
                var found = GenerateSignals(
                    kv.Key, kv.Value, [], btcByT, options, cooldownBars, evalStep, baselineMode: false, id);
                signals.AddRange(found);
                si++;
                if (si % 5 == 0 || si == candlesBySym.Count)
                {
                    SetProgress(
                        $"Variant {id} {label}: signals {si}/{candlesBySym.Count} · {signals.Count} found",
                        phase: "simulating",
                        percent: 30 + vi * 6 + si * 5 / Math.Max(1, candlesBySym.Count),
                        loadedCount: candlesBySym.Count,
                        signals: signals.Count);
                }
            }

            SetProgress(
                $"Variant {id} {label}: simulate {signals.Count} signals…",
                phase: "simulating",
                percent: 35 + vi * 6,
                signals: signals.Count);

            var result = Simulate(
                signals,
                candlesBySym,
                capital,
                leverage,
                options,
                timeStopBars,
                periodStart,
                periodEnd,
                interval,
                symList,
                btc,
                baselineMode: false,
                id);

            var acceptance = ReadAcceptance(result) ?? "INCONCLUSIVE";
            var slHits = result.TradeList.Count(t => t.Reason.StartsWith("SL", StringComparison.OrdinalIgnoreCase));
            var tpHits = result.TradeList.Count(t => t.Reason.StartsWith("TP", StringComparison.OrdinalIgnoreCase));
            var wins = result.Wins > 0 ? result.Wins : result.TradeList.Count(t => t.PnlR > 0);
            // Stops column: SL hits, or pyramid adds when no-SL mode.
            var stopOrAdds = slHits > 0 ? slHits : result.PyramidAdds;
            var rowKey = id + " " + label;
            rows.Add(new BakeoffRow(
                rowKey, result.Trades, wins, stopOrAdds, tpHits, result.WinRatePct, result.ProfitFactor,
                result.GrowthPct, result.MaxDrawdownPct, result.LongTrades, result.ShortTrades, acceptance));

            // Persist after each gate so a late failure still keeps prior rows.
            try
            {
                var partialPath = Path.Combine(ArtifactsDir(), "vp_gate_ablation_partial.json");
                File.WriteAllText(partialPath, JsonSerializer.Serialize(rows, JsonWrite));
            }
            catch { /* best-effort */ }

            SetProgress(
                $"{id} {label}: trades={result.Trades} WR={result.WinRatePct:0.0}% PF={result.ProfitFactor:0.00} growth={result.GrowthPct:0.0}%",
                phase: "simulating",
                percent: 36 + vi * 6,
                signals: signals.Count);

            var score = (acceptance == "PASS" ? 1000m : 0m)
                        + result.ProfitFactor
                        - result.MaxDrawdownPct / 100m
                        + Math.Min(result.Trades, 200) / 1000m;
            if (result.Trades > 0 && score > bestScore)
            {
                bestScore = score;
                best = result;
                bestId = rowKey;
            }
        }

        await Task.CompletedTask;

        var reportPath = Path.Combine(ArtifactsDir(), "swing_long_bakeoff.md");
        var md = new System.Text.StringBuilder();
        md.AppendLine("# MA7 Bounce Long Bakeoff");
        md.AppendLine();
        md.AppendLine($"Generated: {DateTimeOffset.UtcNow:O}");
        md.AppendLine($"Universe: cached 5m→1h · last {Math.Clamp(request.Days > 0 ? request.Days : 30, 7, 400)}d · slip {request.SlippageBps ?? 20} bps · capital {(request.Capital > 0 ? request.Capital : 1000m)}");
        md.AppendLine("Rule: **Δ24h ≥ +20%** · prior **3× green 1h** · **enter immediately on MA7 touch** (same pullback hour, no next-candle wait) · min stop 0.8% · **TP = 1.8R** · **SL = touch 5m low − 1.5%** · no TIME.");
        md.AppendLine();
        md.AppendLine("| Variant | Trades | Wins | Stops | TP | WR% | PF | Growth% | MaxDD% | End$ | Acceptance |");
        md.AppendLine("|---------|--------|------|-------|----|-----|----|---------|--------|------|------------|");
        foreach (var r in rows)
        {
            var endEq = 1000m * (1m + r.Growth / 100m);
            md.AppendLine(
                "| " + r.Variant +
                " | " + r.Trades.ToString(CultureInfo.InvariantCulture) +
                " | " + r.Wins.ToString(CultureInfo.InvariantCulture) +
                " | " + r.Stops.ToString(CultureInfo.InvariantCulture) +
                " | " + r.TpHits.ToString(CultureInfo.InvariantCulture) +
                " | " + r.WinRate.ToString("0.0", CultureInfo.InvariantCulture) +
                " | " + r.Pf.ToString("0.00", CultureInfo.InvariantCulture) +
                " | " + r.Growth.ToString("0.0", CultureInfo.InvariantCulture) +
                " | " + r.MaxDd.ToString("0.0", CultureInfo.InvariantCulture) +
                " | " + endEq.ToString("0", CultureInfo.InvariantCulture) +
                " | " + r.Acceptance + " |");
        }

        md.AppendLine();
        md.AppendLine("## Rule detail");
        md.AppendLine("- Pump filter: prior closed **24h % ≥ +20%** and price above MA25/MA7 at hour open");
        md.AppendLine("- Prior **3 consecutive green 1h**, then pullback hour starts above MA7");
        md.AppendLine("- **Entry = first 5m that touches MA7** (fill at MA7) while forming candle is red vs hour open — no wait for next hour");
        md.AppendLine("- TP: **1.8R** · SL: touch 5m low − 1.5% · stop dist ≥0.8% · no TIME");
        md.AppendLine();
        md.AppendLine("## Winner");
        if (string.IsNullOrEmpty(bestId) || best is null)
        {
            md.AppendLine("**None** — INCONCLUSIVE / no trades. Live stays disabled.");
        }
        else
        {
            var winnerRow = rows.FirstOrDefault(x => x.Variant == bestId)
                            ?? rows.FirstOrDefault(x => x.Variant.StartsWith(bestId, StringComparison.Ordinal))
                            ?? rows[0];
            var otherExits = Math.Max(0, winnerRow.Trades - winnerRow.Stops - winnerRow.TpHits);
            md.AppendLine(
                "**Variant " + bestId + "** (" + winnerRow.Acceptance + ") — PF " +
                best.ProfitFactor.ToString("0.00", CultureInfo.InvariantCulture) +
                ", trades " + best.Trades.ToString(CultureInfo.InvariantCulture) +
                ", DD " + best.MaxDrawdownPct.ToString("0.0", CultureInfo.InvariantCulture) + "%.");
            md.AppendLine();
            md.AppendLine(
                "- ناجحة (ربح): **" + winnerRow.Wins.ToString(CultureInfo.InvariantCulture) + "**" +
                " · ستوب: **" + winnerRow.Stops.ToString(CultureInfo.InvariantCulture) + "**" +
                " · TP: **" + winnerRow.TpHits.ToString(CultureInfo.InvariantCulture) + "**" +
                " · خروج آخر (TIME/EOD/…): **" + otherExits.ToString(CultureInfo.InvariantCulture) + "**");
            md.AppendLine();
            md.AppendLine(winnerRow.Acceptance == "PASS"
                ? "Candidate for live after explicit approval."
                : "Did **not** meet PASS. Do not enable live.");
            md.AppendLine();
            md.AppendLine("Live strategies remain **Enabled=false** until explicit approval.");

            try
            {
                using var assumptionsDoc = JsonDocument.Parse(JsonSerializer.Serialize(best.Assumptions, JsonWrite));
                if (assumptionsDoc.RootElement.TryGetProperty("monthly", out var monthly) &&
                    monthly.ValueKind == JsonValueKind.Array &&
                    monthly.GetArrayLength() > 0)
                {
                    md.AppendLine();
                    md.AppendLine("## Monthly breakdown (by exit month · start capital walk)");
                    md.AppendLine("| Month | Trades | Wins | WR% | PF | PnL $ | Growth% | Equity start → end | TP | SL | EOD |");
                    md.AppendLine("|-------|--------|------|-----|----|-------|---------|--------------------|----|----|-----|");
                    foreach (var m in monthly.EnumerateArray())
                    {
                        var month = m.GetProperty("month").GetString() ?? "";
                        var mTrades = m.GetProperty("trades").GetInt32();
                        var mWins = m.GetProperty("wins").GetInt32();
                        var mWr = m.GetProperty("wr").GetDecimal();
                        var mPf = m.GetProperty("pf").GetDecimal();
                        var mPnl = m.GetProperty("pnl").GetDecimal();
                        var mGrowth = m.GetProperty("growthPct").GetDecimal();
                        var mStart = m.GetProperty("startEquity").GetDecimal();
                        var mEnd = m.GetProperty("endEquity").GetDecimal();
                        var mTp = m.GetProperty("tp").GetInt32();
                        var mSl = m.GetProperty("sl").GetInt32();
                        var mEod = m.GetProperty("eod").GetInt32();
                        md.AppendLine(
                            "| " + month +
                            " | " + mTrades.ToString(CultureInfo.InvariantCulture) +
                            " | " + mWins.ToString(CultureInfo.InvariantCulture) +
                            " | " + mWr.ToString("0.0", CultureInfo.InvariantCulture) +
                            " | " + mPf.ToString("0.00", CultureInfo.InvariantCulture) +
                            " | " + mPnl.ToString("+0.00;-0.00", CultureInfo.InvariantCulture) +
                            " | " + mGrowth.ToString("+0.0;-0.0", CultureInfo.InvariantCulture) +
                            " | " + mStart.ToString("0.##", CultureInfo.InvariantCulture) +
                            " → " + mEnd.ToString("0.##", CultureInfo.InvariantCulture) +
                            " | " + mTp.ToString(CultureInfo.InvariantCulture) +
                            " | " + mSl.ToString(CultureInfo.InvariantCulture) +
                            " | " + mEod.ToString(CultureInfo.InvariantCulture) + " |");
                    }
                }
            }
            catch { /* best-effort monthly table */ }

            // Hold / exit breakdown for the winning (only) variant.
            if (best.TradeList.Count > 0)
            {
                md.AppendLine();
                md.AppendLine("## Trades (hold until TP / SL / TIME / EOD)");
                md.AppendLine("| Symbol | Hold | Days | Exit | R | Entry UTC | Exit UTC |");
                md.AppendLine("|--------|------|------|------|---|-----------|----------|");
                foreach (var t in best.TradeList.OrderBy(x => x.EntryTime))
                {
                    if (!DateTimeOffset.TryParse(t.EntryTime, CultureInfo.InvariantCulture, DateTimeStyles.RoundtripKind, out var et) ||
                        !DateTimeOffset.TryParse(t.ExitTime, CultureInfo.InvariantCulture, DateTimeStyles.RoundtripKind, out var xt))
                    {
                        continue;
                    }

                    var hours = (xt - et).TotalHours;
                    md.AppendLine(
                        "| " + t.Symbol +
                        " | " + hours.ToString("0.0", CultureInfo.InvariantCulture) + "h" +
                        " | " + (hours / 24.0).ToString("0.00", CultureInfo.InvariantCulture) + "d" +
                        " | " + t.Reason +
                        " | " + t.PnlR.ToString("+0.00;-0.00", CultureInfo.InvariantCulture) +
                        " | " + et.UtcDateTime.ToString("yyyy-MM-dd HH:mm", CultureInfo.InvariantCulture) +
                        " | " + xt.UtcDateTime.ToString("yyyy-MM-dd HH:mm", CultureInfo.InvariantCulture) + " |");
                }
            }
        }

        md.AppendLine();
        md.AppendLine("## Acceptance rule");
        md.AppendLine("PASS if trades ≥ 50, PF > 1.3, each window PF ≥ 0.8 at 20 bps.");
        File.WriteAllText(reportPath, md.ToString());
        // Mirror into docs for easy reading
        try
        {
            var docs = Path.GetFullPath(Path.Combine(ArtifactsDir(), "..", "..", "docs"));
            Directory.CreateDirectory(docs);
            File.WriteAllText(Path.Combine(docs, "SWING_LONG_BAKEOFF.md"), md.ToString());
            File.WriteAllText(Path.Combine(docs, "PUMP_FADE_BAKEOFF.md"), md.ToString());
            File.WriteAllText(Path.Combine(docs, "FIB_BOUNCE_BAKEOFF.md"), md.ToString());
            File.WriteAllText(Path.Combine(docs, "FIB_DUMP_LONG_BAKEOFF.md"), md.ToString());
        }
        catch { /* best-effort */ }

        SetProgress($"Bakeoff written → {reportPath}", phase: "done", percent: 100);

        var jsonPath = Path.Combine(ArtifactsDir(), "swing_long_bakeoff.json");
        File.WriteAllText(jsonPath, JsonSerializer.Serialize(new
        {
            winner = bestId,
            rows,
            report = reportPath
        }, JsonWrite));

        return best ?? new BacktestResultDto
        {
            StartEquity = request.Capital > 0 ? request.Capital : 1000m,
            EndEquity = request.Capital > 0 ? request.Capital : 1000m,
            Assumptions = new { bakeoff = true, winner = bestId, report = reportPath, rows }
        };
    }

    private sealed record BakeoffRow(
        string Variant,
        int Trades,
        int Wins,
        int Stops,
        int TpHits,
        decimal WinRate,
        decimal Pf,
        decimal Growth,
        decimal MaxDd,
        int LongTrades,
        int ShortTrades,
        string Acceptance);

    private static int ResolveHoldMinutes(RadarOptions options)
    {
        if (options.FibDumpLong.Enabled)
        {
            return Math.Max(options.FibDumpLong.TimeStopMinutes, options.Risk.TimeStopMinutes);
        }

        if (options.FibBounceShort.Enabled)
        {
            return Math.Max(options.FibBounceShort.TimeStopMinutes, options.Risk.TimeStopMinutes);
        }

        if (options.PumpFadeShort.Enabled)
        {
            return Math.Max(options.PumpFadeShort.TimeStopMinutes, options.Risk.TimeStopMinutes);
        }

        if (options.PumpChaseLong.Enabled)
        {
            // PumpChase holds to SL/TP/EOD only — never inherit Risk.TimeStopMinutes.
            return Math.Max(0, options.PumpChaseLong.TimeStopMinutes);
        }

        if (options.Ma7BounceLong.Enabled)
        {
            return Math.Max(0, options.Ma7BounceLong.TimeStopMinutes);
        }

        if (options.VolumeProfileFade.Enabled)
        {
            return Math.Max(options.VolumeProfileFade.TimeStopMinutes, options.Risk.TimeStopMinutes);
        }

        if (options.FlowPressure.Enabled)
        {
            return Math.Max(options.FlowPressure.TimeStopMinutes, options.Risk.TimeStopMinutes);
        }

        if (options.TrendPullback.Enabled)
        {
            return Math.Max(options.TrendPullback.TimeStopMinutes, options.Risk.TimeStopMinutes);
        }

        if (options.TrendBreakout.Enabled)
        {
            return Math.Max(options.TrendBreakout.TimeStopMinutes, options.Risk.TimeStopMinutes);
        }

        return options.Risk.TimeStopMinutes;
    }

    private static int ResolveCooldownMinutes(RadarOptions options)
    {
        if (options.FibDumpLong.Enabled)
        {
            return Math.Max(options.FibDumpLong.CooldownMinutes, options.Alerts.CooldownMinutesPerSymbol);
        }

        if (options.FibBounceShort.Enabled)
        {
            return Math.Max(options.FibBounceShort.CooldownMinutes, options.Alerts.CooldownMinutesPerSymbol);
        }

        if (options.PumpFadeShort.Enabled)
        {
            return Math.Max(options.PumpFadeShort.CooldownMinutes, options.Alerts.CooldownMinutesPerSymbol);
        }

        if (options.PumpChaseLong.Enabled)
        {
            return Math.Max(options.PumpChaseLong.CooldownMinutes, options.Alerts.CooldownMinutesPerSymbol);
        }

        if (options.Ma7BounceLong.Enabled)
        {
            return Math.Max(options.Ma7BounceLong.CooldownMinutes, options.Alerts.CooldownMinutesPerSymbol);
        }

        if (options.VolumeProfileFade.Enabled)
        {
            return Math.Max(options.VolumeProfileFade.CooldownMinutes, options.Alerts.CooldownMinutesPerSymbol);
        }

        if (options.FlowPressure.Enabled)
        {
            return Math.Max(options.FlowPressure.CooldownMinutes, options.Alerts.CooldownMinutesPerSymbol);
        }

        if (options.TrendPullback.Enabled)
        {
            return Math.Max(options.TrendPullback.CooldownMinutes, options.Alerts.CooldownMinutesPerSymbol);
        }

        if (options.TrendBreakout.Enabled)
        {
            return Math.Max(options.TrendBreakout.CooldownMinutes, options.Alerts.CooldownMinutesPerSymbol);
        }

        return options.Alerts.CooldownMinutesPerSymbol;
    }

    private static decimal ResolveTpR(RadarOptions options)
    {
        if (options.FibDumpLong.Enabled)
        {
            var entry = Math.Max(0.05m, options.FibDumpLong.EntryFibMax / 2m);
            var stopDist = entry + 0.05m;
            var tpDist = Math.Max(0.1m, options.FibDumpLong.TakeProfitFib - entry);
            return Math.Max(0.5m, tpDist / stopDist);
        }

        if (options.FibBounceShort.Enabled)
        {
            // Approx R: mid entry → stop Fib, TP at prior low / extension.
            var entry = (options.FibBounceShort.EntryFibMin + options.FibBounceShort.EntryFibMax) / 2m;
            var stopDist = Math.Max(0.01m, options.FibBounceShort.StopFibLevel - entry);
            var tpDist = entry + Math.Max(0m, options.FibBounceShort.TakeProfitExtension - 1m);
            return Math.Max(0.2m, tpDist / stopDist);
        }

        if (options.PumpFadeShort.Enabled)
        {
            // TP% / Stop% → R multiple (0.5 / 1.0 = 0.5R).
            var stop = Math.Max(0.01m, options.PumpFadeShort.StopPctOfPrice);
            return Math.Max(0.01m, options.PumpFadeShort.TakeProfitPctOfPrice) / stop;
        }

        if (options.TrendPullback.Enabled)
        {
            return options.TrendPullback.Tp1RMultiple;
        }

        if (options.TrendBreakout.Enabled)
        {
            return options.TrendBreakout.Tp1RMultiple;
        }

        return options.FlowPressure.Tp1RMultiple;
    }

    private void MaybeReportLoad(
        int done,
        int loaded,
        int total,
        int signals,
        string symbol,
        bool skippedOnly,
        bool fromCache = false)
    {
        if (done % 2 != 0 && done != total)
        {
            return;
        }

        var pct = total <= 0 ? 90 : 8 + (int)Math.Round(done * 82.0 / total);
        var src = fromCache ? "cache" : "download";
        SetProgress(
            skippedOnly
                ? $"Scanning {done}/{total} · loaded {loaded} · signals {signals} · skip {symbol}"
                : $"{src}+signals {done}/{total} · loaded {loaded} · signals {signals} · {symbol}",
            phase: "loading",
            percent: Math.Clamp(pct, 8, 90),
            done: done,
            total: total,
            loadedCount: loaded,
            signals: signals);
    }

    /// <summary>
    /// <summary>
    /// After an impulsive dump, long near the lows (0–0.236) and target the 0.618 bounce.
    /// </summary>
    private List<RawSignal> GenerateFibDumpLongSignals(
        string symbol,
        IReadOnlyList<CandleBar> candles,
        RadarOptions options,
        int cooldownBars)
    {
        var list = new List<RawSignal>();
        var cfg = options.FibDumpLong;
        var feeCfg = options.FlowPressure;
        var step = candles.Count > 1 ? candles[1].OpenTime - candles[0].OpenTime : TimeSpan.FromMinutes(5);
        var bars15 = step.TotalMinutes <= 1.5 ? 15 : Math.Max(3, (int)Math.Round(15.0 / Math.Max(1.0, step.TotalMinutes)));
        var evalStep = bars15;
        var lookback = Math.Max(24, cfg.SwingLookback15m) * bars15;
        var minImpulse = Math.Max(0.05m, cfg.MinImpulsePercent / 100m);
        var entryMax = Math.Clamp(cfg.EntryFibMax, 0.05m, 0.40m);
        var tpFib = Math.Clamp(cfg.TakeProfitFib, entryMax + 0.15m, 0.90m);
        var stopBuf = Math.Max(0m, cfg.StopBufferPercent) / 100m;
        var minAfter = Math.Max(0, cfg.MinBarsAfterLow15m);
        var maxAfter = Math.Max(minAfter + 1, cfg.MaxBarsAfterLow15m);
        var slip = feeCfg.SlippageBpsLowLiquidity / 10_000m;
        var lastSig = -10_000;

        for (var i = lookback + bars15; i < candles.Count - 2; i += evalStep)
        {
            if (i - lastSig < cooldownBars)
            {
                continue;
            }

            var start = Math.Max(0, i - lookback + 1);
            var window = new List<CandleBar>(i - start + 1);
            for (var k = start; k <= i; k++)
            {
                window.Add(candles[k]);
            }

            var bars15m = AggregateBars(window, bars15);
            if (bars15m.Count < 12)
            {
                continue;
            }

            var loIdx = bars15m.Count - 2;
            for (var b = bars15m.Count - 2; b >= Math.Max(3, bars15m.Count - 1 - maxAfter - 6); b--)
            {
                if (bars15m[b].Low <= bars15m[loIdx].Low)
                {
                    loIdx = b;
                }
            }

            var barsAfterLow = bars15m.Count - 1 - loIdx;
            if (barsAfterLow < minAfter || barsAfterLow > maxAfter)
            {
                continue;
            }

            var hiIdx = 0;
            for (var b = 0; b < loIdx; b++)
            {
                if (bars15m[b].High >= bars15m[hiIdx].High)
                {
                    hiIdx = b;
                }
            }

            if (loIdx - hiIdx < 2)
            {
                continue;
            }

            var swingHigh = bars15m[hiIdx].High;
            var swingLow = bars15m[loIdx].Low;
            if (swingHigh <= 0 || swingLow <= 0 || swingLow >= swingHigh)
            {
                continue;
            }

            var impulse = (swingHigh - swingLow) / swingHigh;
            if (impulse < minImpulse)
            {
                continue;
            }

            // Dump mostly red.
            var dumpBear = 0;
            var dumpBars = Math.Max(1, loIdx - hiIdx);
            for (var b = hiIdx + 1; b <= loIdx; b++)
            {
                if (bars15m[b].Close < bars15m[b].Open)
                {
                    dumpBear++;
                }
            }

            if (dumpBear * 2 < dumpBars)
            {
                continue;
            }

            if (cfg.MaxDumpTakerBuyPercent > 0)
            {
                var qv = 0m;
                var tbq = 0m;
                for (var b = hiIdx; b <= loIdx; b++)
                {
                    qv += bars15m[b].QuoteVolume;
                    tbq += bars15m[b].TakerBuyQuoteVolume;
                }

                if (qv > 0 && tbq / qv * 100m > cfg.MaxDumpTakerBuyPercent)
                {
                    continue; // dump still buy-dominated — not exhausted
                }
            }

            var range = swingHigh - swingLow;
            var zoneHi = swingLow + entryMax * range;
            var tpPx = swingLow + tpFib * range;
            var stopPx = swingLow * (1m - stopBuf);
            var latest = bars15m[^1];

            // Still in the discount zone near lows.
            if (latest.Close > zoneHi || latest.Low > zoneHi)
            {
                continue;
            }

            if (cfg.RequireBullishReject && latest.Close <= latest.Open)
            {
                continue;
            }

            // Prefer hammer-ish: close in upper half after probing lows.
            var barRange = latest.High - latest.Low;
            if (barRange > 0)
            {
                var closePos = (latest.Close - latest.Low) / barRange;
                if (closePos < 0.45m)
                {
                    continue;
                }
            }

            var entryBar = candles[i + 1];
            var entry = entryBar.Open * (1m + slip); // long worse fill
            if (entry <= 0 || entry <= stopPx || entry >= tpPx)
            {
                continue;
            }

            var risk = entry - stopPx;
            var reward = tpPx - entry;
            if (risk / entry < 0.006m || reward / risk < 1.5m)
            {
                continue;
            }

            list.Add(new RawSignal
            {
                Symbol = symbol,
                Side = SignalSide.Long,
                Score = 70,
                EntryIdx = i + 1,
                EntryTime = entryBar.OpenTime,
                Entry = entry,
                SignalPrice = latest.Close,
                StopLoss = stopPx,
                TakeProfit1 = tpPx,
                TakeProfit2 = tpPx
            });

            lastSig = i;
        }

        return list;
    }

    /// <summary>
    /// After an impulsive dump (swing high→low), short the Fib bounce into 0.50–0.618.
    /// SL at 0.786 of the impulse; TP at 1.272 extension below the low.
    /// </summary>
    private List<RawSignal> GenerateFibBounceSignals(
        string symbol,
        IReadOnlyList<CandleBar> candles,
        RadarOptions options,
        int cooldownBars)
    {
        var list = new List<RawSignal>();
        var cfg = options.FibBounceShort;
        var feeCfg = options.FlowPressure;
        var step = candles.Count > 1 ? candles[1].OpenTime - candles[0].OpenTime : TimeSpan.FromMinutes(5);
        var bars15 = step.TotalMinutes <= 1.5 ? 15 : Math.Max(3, (int)Math.Round(15.0 / Math.Max(1.0, step.TotalMinutes)));
        var evalStep = bars15;
        var lookback = Math.Max(24, cfg.SwingLookback15m) * bars15;
        var minImpulse = Math.Max(0.05m, cfg.MinImpulsePercent / 100m);
        var fibLo = Math.Clamp(cfg.EntryFibMin, 0.3m, 0.9m);
        var fibHi = Math.Clamp(cfg.EntryFibMax, fibLo, 0.95m);
        var stopFib = Math.Clamp(cfg.StopFibLevel, fibHi + 0.02m, 1.15m);
        var tpExt = Math.Max(1.0m, cfg.TakeProfitExtension);
        var maxBounce = Math.Clamp(cfg.MaxBounceFib, Math.Max(stopFib, fibHi), 1.2m);
        var stopBuf = Math.Max(0m, cfg.StopBufferPercent) / 100m;
        var minAfter = Math.Max(1, cfg.MinBarsAfterLow15m);
        var maxAfter = Math.Max(minAfter + 1, cfg.MaxBarsAfterLow15m);
        var slip = feeCfg.SlippageBpsLowLiquidity / 10_000m;
        var lastSig = -10_000;

        for (var i = lookback + bars15; i < candles.Count - 2; i += evalStep)
        {
            if (i - lastSig < cooldownBars)
            {
                continue;
            }

            var start = Math.Max(0, i - lookback + 1);
            var window = new List<CandleBar>(i - start + 1);
            for (var k = start; k <= i; k++)
            {
                window.Add(candles[k]);
            }

            var bars15m = AggregateBars(window, bars15);
            if (bars15m.Count < 12)
            {
                continue;
            }

            // Most recent dump: swing low near the end, swing high = max high before that low.
            var loIdx = bars15m.Count - 2;
            for (var b = bars15m.Count - 2; b >= Math.Max(3, bars15m.Count - 1 - maxAfter - 8); b--)
            {
                if (bars15m[b].Low <= bars15m[loIdx].Low)
                {
                    loIdx = b;
                }
            }

            var barsAfterLow = bars15m.Count - 1 - loIdx;
            if (barsAfterLow < minAfter || barsAfterLow > maxAfter)
            {
                continue;
            }

            var hiIdx = 0;
            for (var b = 0; b < loIdx; b++)
            {
                if (bars15m[b].High >= bars15m[hiIdx].High)
                {
                    hiIdx = b;
                }
            }

            if (loIdx - hiIdx < 2)
            {
                continue;
            }

            var swingHigh = bars15m[hiIdx].High;
            var swingLow = bars15m[loIdx].Low;
            if (swingHigh <= 0 || swingLow <= 0 || swingLow >= swingHigh)
            {
                continue;
            }

            var impulse = (swingHigh - swingLow) / swingHigh;
            if (impulse < minImpulse)
            {
                continue;
            }

            // Optional: swing high must sit on a prior +N% pump from lookback low.
            if (cfg.RequirePriorPumpPercent > 0)
            {
                var priorLow = swingHigh;
                for (var b = 0; b <= hiIdx; b++)
                {
                    priorLow = Math.Min(priorLow, bars15m[b].Low);
                }

                if (priorLow <= 0 || (swingHigh / priorLow - 1m) * 100m < cfg.RequirePriorPumpPercent)
                {
                    continue;
                }
            }

            // Dump should be mostly bearish closes (real impulse, not a wick).
            var dumpBear = 0;
            var dumpBars = Math.Max(1, loIdx - hiIdx);
            for (var b = hiIdx + 1; b <= loIdx; b++)
            {
                if (bars15m[b].Close < bars15m[b].Open)
                {
                    dumpBear++;
                }
            }

            var minBearRatio = Math.Clamp(cfg.MinDumpBearishRatio, 0m, 1m);
            if (dumpBars > 0 && dumpBear < (int)Math.Ceiling(dumpBars * (double)minBearRatio))
            {
                continue;
            }

            var range = swingHigh - swingLow;
            var zoneLo = swingLow + fibLo * range;
            var zoneHi = swingLow + fibHi * range;
            // Failed bounce = tagged pocket then closed back under FailFib of the dump range.
            var failFib = Math.Clamp(cfg.FailFibLevel, 0.20m, 0.70m);
            var failLine = swingLow + failFib * range;
            var maxBouncePx = swingLow + maxBounce * range;
            var hardCap = swingLow + stopFib * range;
            var tpPx = swingLow - (tpExt - 1m) * range;
            if (tpPx <= 0)
            {
                tpPx = swingLow * 0.85m;
            }

            // Bounce path after the low.
            var bounceHigh = 0m;
            var taggedPocket = false;
            for (var b = loIdx; b < bars15m.Count; b++)
            {
                bounceHigh = Math.Max(bounceHigh, bars15m[b].High);
                if (bars15m[b].High >= zoneLo)
                {
                    taggedPocket = true;
                }
            }

            // Must have reached Fib pocket, but not the full swing-high reclaim.
            if (!taggedPocket || bounceHigh >= maxBouncePx || bounceHigh >= hardCap)
            {
                continue;
            }

            var latest = bars15m[^1];
            // Failed-bounce trigger: close back below mid/pocket floor after tagging it.
            if (latest.Close >= failLine)
            {
                continue;
            }

            if (cfg.RequireBearishReject && latest.Close >= latest.Open)
            {
                continue;
            }

            if (cfg.RequireWickReject)
            {
                var barRange = latest.High - latest.Low;
                if (barRange <= 0)
                {
                    continue;
                }

                var closePos = (latest.Close - latest.Low) / barRange;
                if (closePos > 0.55m)
                {
                    continue;
                }
            }

            // Weak bounce participation vs the dump.
            if (cfg.MaxBounceVolumeVsDump > 0)
            {
                var dumpVol = 0m;
                for (var b = hiIdx; b <= loIdx; b++)
                {
                    dumpVol += bars15m[b].QuoteVolume;
                }

                var bounceVol = 0m;
                for (var b = loIdx + 1; b < bars15m.Count; b++)
                {
                    bounceVol += bars15m[b].QuoteVolume;
                }

                var dumpBarsN = Math.Max(1, loIdx - hiIdx + 1);
                var bounceBarsN = Math.Max(1, bars15m.Count - 1 - loIdx);
                var dumpAvg = dumpVol / dumpBarsN;
                var bounceAvg = bounceVol / bounceBarsN;
                if (dumpAvg > 0 && bounceAvg / dumpAvg > cfg.MaxBounceVolumeVsDump)
                {
                    continue;
                }
            }

            if (cfg.MaxTakerBuyRatioPercent > 0)
            {
                var qv = 0m;
                var tbq = 0m;
                for (var b = loIdx; b < bars15m.Count; b++)
                {
                    qv += bars15m[b].QuoteVolume;
                    tbq += bars15m[b].TakerBuyQuoteVolume;
                }

                if (qv > 0 && tbq / qv * 100m > cfg.MaxTakerBuyRatioPercent)
                {
                    continue;
                }
            }

            // Stop above the actual bounce high (structure), not blindly at full Fib 1.0.
            var stopPx = Math.Max(bounceHigh * (1m + stopBuf), latest.Close * 1.012m);

            var entryBar = candles[i + 1];
            var entry = entryBar.Open * (1m - slip);
            if (entry <= 0 || entry >= stopPx || entry <= tpPx)
            {
                continue;
            }

            // Need enough R to extension target (winners should still pay for stops).
            var risk = stopPx - entry;
            var reward = entry - tpPx;
            var minRr = Math.Max(0.8m, cfg.MinRewardRisk);
            if (risk / entry < 0.008m || reward / risk < minRr)
            {
                continue;
            }

            list.Add(new RawSignal
            {
                Symbol = symbol,
                Side = SignalSide.Short,
                Score = 72,
                EntryIdx = i + 1,
                EntryTime = entryBar.OpenTime,
                Entry = entry,
                SignalPrice = latest.Close,
                StopLoss = stopPx,
                TakeProfit1 = tpPx,
                TakeProfit2 = tpPx
            });

            lastSig = i;
        }

        return list;
    }

    /// <summary>
    /// Rolling 24h Volume Profile fade + EMA/RSI/MACD/ADX/Vol confluence.
    /// Long on VAL reclaim, short on VAH reject, TP at POC.
    /// </summary>
    private List<RawSignal> GenerateVolumeProfileFadeSignals(
        string symbol,
        IReadOnlyList<CandleBar> candles,
        RadarOptions options,
        int cooldownBars)
    {
        var list = new List<RawSignal>();
        var cfg = options.VolumeProfileFade;
        var feeCfg = options.FlowPressure;
        var step = candles.Count > 1 ? candles[1].OpenTime - candles[0].OpenTime : TimeSpan.FromMinutes(5);
        var bars15 = step.TotalMinutes <= 1.5 ? 15 : Math.Max(3, (int)Math.Round(15.0 / Math.Max(1.0, step.TotalMinutes)));
        var barsProfile = Math.Max(
            40,
            (int)Math.Round(TimeSpan.FromHours(Math.Max(4, cfg.ProfileHours)).TotalMinutes / Math.Max(1.0, step.TotalMinutes)));
        // Soft confluence needs ~55×15m bars (EMA50/MACD/ADX warm-up).
        var barsInd = Math.Max(barsProfile, bars15 * 60);
        var bins = Math.Clamp(cfg.ProfileBins, 20, 80);
        var stopBuf = Math.Max(0.05m, cfg.StopBufferPercent) / 100m;
        var minVa = Math.Max(0.1m, cfg.MinVaWidthPercent);
        var maxVa = Math.Max(minVa + 0.1m, cfg.MaxVaWidthPercent);
        var minRr = Math.Max(0.3m, cfg.MinRewardRisk);
        var minAdx = Math.Max(10m, cfg.MinAdx);
        var minVolMa = Math.Max(0.5m, cfg.MinVolumeVsMa);
        var slip = feeCfg.SlippageBpsLowLiquidity / 10_000m;
        var lastSig = -10_000;
        var evalStep = bars15;

        for (var i = barsInd + 2; i < candles.Count - 2; i += evalStep)
        {
            if (i - lastSig < cooldownBars)
            {
                continue;
            }

            var latest = candles[i];
            var prev = candles[i - bars15];
            if (latest.Close <= 0 || prev.Close <= 0)
            {
                continue;
            }

            var start = i - barsProfile + 1;
            var vp = BuildRollingVolumeProfile(candles, start, i, bins);
            if (vp is null)
            {
                continue;
            }

            var (poc, val, vah, mid) = vp.Value;
            if (poc <= 0 || val <= 0 || vah <= val || mid <= 0)
            {
                continue;
            }

            var vaWidthPct = (vah - val) / mid * 100m;
            if (vaWidthPct < minVa || vaWidthPct > maxVa)
            {
                continue;
            }

            SignalSide? side = null;
            // Long: was below VAL, reclaim back into VA with bullish bar.
            if (prev.Close < val && latest.Close > val)
            {
                var candleOk = !cfg.RequireRejectCandle || latest.Close > latest.Open;
                if (candleOk && latest.Close < poc)
                {
                    side = SignalSide.Long;
                }
            }

            // Short: was above VAH, reject back into VA with bearish bar.
            if (side is null && prev.Close > vah && latest.Close < vah)
            {
                var candleOk = !cfg.RequireRejectCandle || latest.Close < latest.Open;
                if (candleOk && latest.Close > poc)
                {
                    side = SignalSide.Short;
                }
            }

            if (side is null)
            {
                continue;
            }

            if (cfg.RequireIndicatorConfluence)
            {
                var indStart = Math.Max(0, i - barsInd + 1);
                var hist = new List<CandleBar>(i - indStart + 1);
                for (var k = indStart; k <= i; k++)
                {
                    hist.Add(candles[k]);
                }

                var bars15m = AggregateBars(hist, bars15);
                if (!PassesVpIndicatorConfluence(bars15m, side.Value, minAdx, minVolMa, cfg.IndicatorGate))
                {
                    continue;
                }
            }

            var entryBar = candles[i + 1];
            var entry = side == SignalSide.Long
                ? entryBar.Open * (1m + slip)
                : entryBar.Open * (1m - slip);
            if (entry <= 0)
            {
                continue;
            }

            decimal stop;
            decimal tp;
            if (side == SignalSide.Long)
            {
                stop = Math.Min(val, latest.Low) * (1m - stopBuf);
                tp = poc;
                if (entry <= stop || tp <= entry)
                {
                    continue;
                }
            }
            else
            {
                stop = Math.Max(vah, latest.High) * (1m + stopBuf);
                tp = poc;
                if (entry >= stop || tp >= entry)
                {
                    continue;
                }
            }

            var risk = Math.Abs(entry - stop);
            var reward = Math.Abs(tp - entry);
            if (risk <= 0 || reward / risk < minRr)
            {
                continue;
            }

            list.Add(new RawSignal
            {
                Symbol = symbol,
                Side = side.Value,
                Score = 82,
                EntryIdx = i + 1,
                EntryTime = entryBar.OpenTime,
                Entry = entry,
                SignalPrice = latest.Close,
                StopLoss = stop,
                TakeProfit1 = tp,
                TakeProfit2 = tp
            });
            lastSig = i;
        }

        return list;
    }

    private static bool PassesVpIndicatorConfluence(
        IReadOnlyList<CandleBar> bars15m,
        SignalSide side,
        decimal minAdx,
        decimal minVolMa,
        string? indicatorGate)
    {
        var gate = (indicatorGate ?? "Soft").Trim();
        if (gate.Equals("None", StringComparison.OrdinalIgnoreCase))
        {
            return true;
        }

        if (bars15m.Count < 55)
        {
            return false;
        }

        var closes = bars15m.Select(c => c.Close).ToList();
        var price = closes[^1];
        var e20 = IndicatorCalculator.EmaLast(closes, 20);
        var e50 = IndicatorCalculator.EmaLast(closes, 50);
        if (e20 <= 0 || e50 <= 0)
        {
            return false;
        }

        var rsi = IndicatorCalculator.Rsi(closes, 14);
        var macd = IndicatorCalculator.MacdLast(closes, 12, 26, 9);
        if (macd is null)
        {
            return false;
        }

        var adxBundle = IndicatorCalculator.AdxLast(bars15m, 14);
        if (adxBundle is null)
        {
            return false;
        }

        var vols = bars15m.Select(c => c.QuoteVolume > 0 ? c.QuoteVolume : c.Volume).ToList();
        if (vols.Count < 20)
        {
            return false;
        }

        var volMa = IndicatorCalculator.Sma(vols, 20);
        var volNow = vols[^1];
        var volOk = volMa > 0 && volNow / volMa >= minVolMa;
        var adxOk = adxBundle.Value.Adx >= minAdx;
        var longSide = side == SignalSide.Long;
        var emaOk = longSide
            ? price > e20 && e20 >= e50
            : price < e20 && e20 <= e50;
        var rsiOk = longSide ? rsi > 45m : rsi < 55m;
        var macdOk = longSide
            ? macd.Value.Macd >= macd.Value.Signal
            : macd.Value.Macd <= macd.Value.Signal;
        var diOk = longSide
            ? adxBundle.Value.PlusDi > adxBundle.Value.MinusDi
            : adxBundle.Value.MinusDi > adxBundle.Value.PlusDi;

        if (gate.Equals("Adx", StringComparison.OrdinalIgnoreCase)) return adxOk;
        if (gate.Equals("Vol", StringComparison.OrdinalIgnoreCase)) return volOk;
        if (gate.Equals("Ema", StringComparison.OrdinalIgnoreCase)) return emaOk;
        if (gate.Equals("Rsi", StringComparison.OrdinalIgnoreCase)) return rsiOk;
        if (gate.Equals("Macd", StringComparison.OrdinalIgnoreCase)) return macdOk;
        if (gate.Equals("Di", StringComparison.OrdinalIgnoreCase)) return diOk;

        // Soft (default): ADX + Vol required; need ≥2 of EMA/RSI/MACD/DI.
        if (!adxOk || !volOk)
        {
            return false;
        }

        var hits = (emaOk ? 1 : 0) + (rsiOk ? 1 : 0) + (macdOk ? 1 : 0) + (diOk ? 1 : 0);
        return hits >= 2;
    }

    private static (decimal Poc, decimal Val, decimal Vah, decimal Mid)? BuildRollingVolumeProfile(
        IReadOnlyList<CandleBar> candles,
        int start,
        int end,
        int bins)
    {
        if (end < start || bins < 8 || start < 0 || end >= candles.Count)
        {
            return null;
        }

        var lo = decimal.MaxValue;
        var hi = decimal.MinValue;
        for (var i = start; i <= end; i++)
        {
            var b = candles[i];
            if (b.Low < lo) lo = b.Low;
            if (b.High > hi) hi = b.High;
        }

        if (hi <= lo || lo <= 0)
        {
            return null;
        }

        var step = (hi - lo) / bins;
        var vol = new decimal[bins];
        for (var i = start; i <= end; i++)
        {
            var b = candles[i];
            var q = b.QuoteVolume > 0 ? b.QuoteVolume : b.Volume;
            if (q <= 0)
            {
                continue;
            }

            if (b.High <= b.Low)
            {
                var idx = Math.Clamp((int)((b.Close - lo) / step), 0, bins - 1);
                vol[idx] += q;
                continue;
            }

            var br = b.High - b.Low;
            for (var j = 0; j < bins; j++)
            {
                var a = lo + j * step;
                var e = a + step;
                var overlap = Math.Max(0m, Math.Min(b.High, e) - Math.Max(b.Low, a));
                if (overlap <= 0)
                {
                    continue;
                }

                vol[j] += q * (overlap / br);
            }
        }

        var total = vol.Sum();
        if (total <= 0)
        {
            return null;
        }

        var pocI = 0;
        for (var j = 1; j < bins; j++)
        {
            if (vol[j] > vol[pocI])
            {
                pocI = j;
            }
        }

        var need = 0.70m * total;
        var left = pocI;
        var right = pocI;
        var acc = vol[pocI];
        while (acc < need && (left > 0 || right < bins - 1))
        {
            var addL = left > 0 ? vol[left - 1] : -1m;
            var addR = right < bins - 1 ? vol[right + 1] : -1m;
            if (addR >= addL)
            {
                right++;
                acc += vol[right];
            }
            else
            {
                left--;
                acc += vol[left];
            }
        }

        var poc = lo + (pocI + 0.5m) * step;
        var val = lo + left * step;
        var vah = lo + (right + 1) * step;
        var mid = (lo + hi) / 2m;
        return (poc, val, vah, mid);
    }

    /// <summary>
    /// Chase: when Δ24h ≥ threshold, long next open. SL/TP as fractions of entry (default ±50%).
    /// </summary>
    private List<RawSignal> GeneratePumpChaseLongSignals(
        string symbol,
        IReadOnlyList<CandleBar> candles,
        RadarOptions options,
        int cooldownBars)
    {
        var list = new List<RawSignal>();
        var cfg = options.PumpChaseLong;
        var feeCfg = options.FlowPressure;
        var step = candles.Count > 1 ? candles[1].OpenTime - candles[0].OpenTime : TimeSpan.FromMinutes(5);
        var bars15 = step.TotalMinutes <= 1.5 ? 15 : Math.Max(3, (int)Math.Round(15.0 / Math.Max(1.0, step.TotalMinutes)));
        var bars24h = Math.Max(1, (int)Math.Round(TimeSpan.FromHours(24).TotalMinutes / Math.Max(1.0, step.TotalMinutes)));
        var evalStep = bars15;
        var stopFrac = Math.Max(0.01m, cfg.StopPctOfPrice);
        var tp1Frac = Math.Max(0.01m, cfg.TakeProfit1PctOfPrice);
        var tp2Frac = Math.Max(tp1Frac, cfg.TakeProfit2PctOfPrice);
        var slip = feeCfg.SlippageBpsLowLiquidity / 10_000m;
        var lastSig = -10_000;

        static decimal PctAt(IReadOnlyList<CandleBar> c, int i, int bars)
        {
            if (i < 0 || bars <= 0 || c.Count == 0)
            {
                return 0m;
            }

            var take = Math.Min(bars, i + 1);
            var start = c[i - take + 1];
            var end = c[i];
            return start.Open > 0 ? (end.Close - start.Open) / start.Open * 100m : 0m;
        }

        // Fixed-minute lookback only if > 0; else (JC default) size window from Stop/TP1 %.
        var fixedContBars = cfg.ContinuationLookbackMinutes > 0 && step.TotalMinutes > 0
            ? Math.Max(3, (int)Math.Round(cfg.ContinuationLookbackMinutes / Math.Max(1.0, step.TotalMinutes)))
            : 0;
        var riskContRange = Math.Max(0.05m, Math.Min(stopFrac, tp1Frac));
        var minHistoryBars = cfg.MinHistoryDays > 0 && step.TotalMinutes > 0
            ? Math.Max(1, (int)Math.Round(TimeSpan.FromDays(cfg.MinHistoryDays).TotalMinutes / Math.Max(1.0, step.TotalMinutes)))
            : 0;

        for (var i = bars24h + 10; i < candles.Count - 2; i += evalStep)
        {
            if (i - lastSig < cooldownBars)
            {
                continue;
            }

            if (minHistoryBars > 0 && i + 1 < minHistoryBars)
            {
                continue;
            }

            var latest = candles[i];
            var chg24 = PctAt(candles, i, bars24h);
            if (chg24 < cfg.MinPump24hPercent)
            {
                continue;
            }

            if (cfg.MaxPump24hPercent > 0 && chg24 > cfg.MaxPump24hPercent)
            {
                continue;
            }

            if (cfg.MinQuoteVolume24h > 0)
            {
                decimal qv24 = 0m;
                var from = Math.Max(0, i - bars24h + 1);
                for (var k = from; k <= i; k++)
                {
                    var q = candles[k].QuoteVolume;
                    qv24 += q > 0 ? q : candles[k].Volume * candles[k].Close;
                }

                if (qv24 < cfg.MinQuoteVolume24h)
                {
                    continue;
                }
            }

            var px = latest.Close > 0 ? latest.Close : latest.High;
            if (px <= 0)
            {
                continue;
            }

            if (cfg.MaxPullbackFromPeakPercent > 0)
            {
                var from = Math.Max(0, i - bars24h + 1);
                var peak = 0m;
                for (var k = from; k <= i; k++)
                {
                    if (candles[k].High > peak)
                    {
                        peak = candles[k].High;
                    }
                }

                if (peak > 0)
                {
                    var ddFromPeak = (peak - px) / peak * 100m;
                    if (ddFromPeak > cfg.MaxPullbackFromPeakPercent)
                    {
                        continue;
                    }
                }
            }

            if (cfg.RequireContinuation)
            {
                var from = 0;
                if (fixedContBars > 1)
                {
                    from = Math.Max(0, i - fixedContBars);
                }
                else
                {
                    // Walk back until window high−low covers min(SL%, TP1%) of price.
                    var hi = latest.High;
                    var lo = latest.Low > 0 ? latest.Low : latest.Close;
                    from = i;
                    var floor = Math.Max(0, i - bars24h);
                    for (var k = i - 1; k >= floor; k--)
                    {
                        if (candles[k].High > hi)
                        {
                            hi = candles[k].High;
                        }

                        if (candles[k].Low > 0 && candles[k].Low < lo)
                        {
                            lo = candles[k].Low;
                        }

                        from = k;
                        if (lo > 0 && (hi - lo) / px >= riskContRange)
                        {
                            break;
                        }
                    }
                }

                var priorHigh = 0m;
                for (var k = from; k < i; k++)
                {
                    if (candles[k].High > priorHigh)
                    {
                        priorHigh = candles[k].High;
                    }
                }

                if (priorHigh > 0 && px < priorHigh)
                {
                    continue;
                }
            }

            var entryBar = candles[i + 1];
            var entry = entryBar.Open * (1m + slip);
            if (entry <= 0)
            {
                continue;
            }

            var stop = entry * (1m - stopFrac);
            var tp1 = entry * (1m + tp1Frac);
            var tp2 = entry * (1m + tp2Frac);
            if (stop <= 0 || tp1 <= entry || tp2 < tp1 || entry <= stop)
            {
                continue;
            }

            list.Add(new RawSignal
            {
                Symbol = symbol,
                Side = SignalSide.Long,
                Score = 75,
                EntryIdx = i + 1,
                EntryTime = entryBar.OpenTime,
                Entry = entry,
                SignalPrice = px,
                StopLoss = stop,
                TakeProfit1 = tp1,
                TakeProfit2 = tp2
            });
            lastSig = i;
        }

        return list;
    }

    /// <summary>
    /// 1h MA7 bounce while daily pump ≥ threshold: red 1h touches MA7, closes ≥ MA7 →
    /// long next 1h open; TP = signal high; SL = MA25 at signal. No TIME.
    /// </summary>
    private List<RawSignal> GenerateMa7BounceLongSignals(
        string symbol,
        IReadOnlyList<CandleBar> candles,
        RadarOptions options,
        int cooldownBars)
    {
        var list = new List<RawSignal>();
        var cfg = options.Ma7BounceLong;
        var feeCfg = options.FlowPressure;
        var slip = feeCfg.SlippageBpsLowLiquidity / 10_000m;
        var fastN = Math.Max(2, cfg.MaFastPeriod);
        var slowN = Math.Max(fastN + 1, cfg.MaSlowPeriod);
        var hours1 = AggregateCalendarMinutes(candles, 60);
        if (hours1.Count < slowN + 26)
        {
            return list;
        }

        var byOpen = new Dictionary<DateTimeOffset, int>();
        for (var i = 0; i < candles.Count; i++)
        {
            byOpen[candles[i].OpenTime] = i;
        }

        var closes = hours1.Select(h => h.Bar.Close).ToList();
        var lastSigHour = -10_000;
        // cooldownBars is in base TF (5m); convert roughly to 1h bars.
        var coolHours = Math.Max(1, (cooldownBars * 5 + 59) / 60);
        var buf = Math.Max(0m, cfg.StopBufferPercent) / 100m;
        var rMult = cfg.TpRMultiple > 0 ? cfg.TpRMultiple : 1.8m;
        var needGreen = cfg.RequirePriorGreenHour ? Math.Max(1, cfg.PriorGreenHours) : 0;

        // Enter on first 5m touch of MA7 during the pullback hour — no wait for next candle.
        for (var hi = Math.Max(slowN, needGreen); hi < hours1.Count; hi++)
        {
            if (hi - lastSigHour < coolHours)
            {
                continue;
            }

            // MA / pump from last *closed* hour (no lookahead into current hour).
            var prev = hi - 1;
            if (prev < 24)
            {
                continue;
            }

            var ma7 = SmaAt(closes, prev, fastN);
            var ma25 = SmaAt(closes, prev, slowN);
            if (ma7 <= 0 || ma25 <= 0)
            {
                continue;
            }

            var refPx = closes[prev - 24];
            if (refPx <= 0)
            {
                continue;
            }

            var chg24 = (closes[prev] - refPx) / refPx * 100m;
            if (chg24 < cfg.MinPump24hPercent)
            {
                continue;
            }

            // Still above MA25 / MA7 at the open of this hour.
            if (closes[prev] < ma25 || closes[prev] < ma7)
            {
                continue;
            }

            if (needGreen > 0)
            {
                var greensOk = true;
                for (var g = 1; g <= needGreen; g++)
                {
                    var prior = hours1[hi - g].Bar;
                    if (prior.Close <= prior.Open)
                    {
                        greensOk = false;
                        break;
                    }
                }

                if (!greensOk)
                {
                    continue;
                }
            }

            var hour = hours1[hi];
            if (hour.Bar.Open < ma7)
            {
                continue;
            }

            // First 5m in this hour that touches MA7 from above → enter immediately at MA7.
            var entryIdx = -1;
            CandleBar? touchBar = null;
            for (var i = hour.FirstIdx; i <= hour.LastIdx && i < candles.Count; i++)
            {
                var bar = candles[i];
                if (bar.Low <= ma7 && bar.High >= ma7)
                {
                    // Forming pullback (red bias): last close below hour open.
                    if (bar.Close >= hour.Bar.Open)
                    {
                        continue;
                    }

                    if (cfg.MaxMa7PiercePercent > 0)
                    {
                        var pierce = (ma7 - bar.Low) / ma7;
                        if (pierce > cfg.MaxMa7PiercePercent / 100m)
                        {
                            continue;
                        }
                    }

                    entryIdx = i;
                    touchBar = bar;
                    break;
                }
            }

            if (entryIdx < 0 || touchBar is null)
            {
                continue;
            }

            var entry = ma7 * (1m + slip);
            // Structural stop under the touch 5m low (known once that 5m is closed).
            var stop = touchBar.Low * (1m - buf);
            if (stop >= entry)
            {
                stop = ma7 * (1m - Math.Max(buf, 0.005m));
            }

            if (entry <= 0 || stop <= 0 || stop >= entry)
            {
                continue;
            }

            var stopDistPct = (entry - stop) / entry * 100m;
            if (stopDistPct < Math.Max(0m, cfg.MinStopDistancePercent))
            {
                continue;
            }

            var tp = entry + rMult * (entry - stop);
            if (tp <= entry)
            {
                continue;
            }

            list.Add(new RawSignal
            {
                Symbol = symbol,
                Side = SignalSide.Long,
                Score = 75,
                EntryIdx = entryIdx,
                EntryTime = touchBar.OpenTime,
                Entry = entry,
                SignalPrice = ma7,
                StopLoss = stop,
                TakeProfit1 = tp,
                TakeProfit2 = tp
            });
            lastSigHour = hi;
        }

        return list;
    }

    private static decimal SmaAt(IReadOnlyList<decimal> closes, int idx, int period)
    {
        if (idx < 0 || period <= 0 || closes.Count == 0 || idx >= closes.Count)
        {
            return 0m;
        }

        var from = Math.Max(0, idx - period + 1);
        var n = idx - from + 1;
        if (n <= 0)
        {
            return 0m;
        }

        decimal sum = 0m;
        for (var i = from; i <= idx; i++)
        {
            sum += closes[i];
        }

        return sum / n;
    }

    private readonly record struct HourBar(CandleBar Bar, int FirstIdx, int LastIdx);

    private static List<HourBar> AggregateCalendarMinutes(IReadOnlyList<CandleBar> source, int minutes)
    {
        var result = new List<HourBar>();
        if (source.Count == 0 || minutes <= 0)
        {
            return result;
        }

        DateTimeOffset? bucketStart = null;
        var firstIdx = 0;
        CandleBar? open = null;
        var high = 0m;
        var low = 0m;
        var volume = 0m;
        var quote = 0m;
        var trades = 0;
        var tbv = 0m;
        var tbq = 0m;
        CandleBar? last = null;
        var lastIdx = 0;
        var intervalLabel = minutes == 60 ? "1h" : minutes + "m";

        void Flush()
        {
            if (open is null || last is null || bucketStart is null)
            {
                return;
            }

            result.Add(new HourBar(
                new CandleBar
                {
                    Symbol = open.Symbol,
                    Interval = intervalLabel,
                    OpenTime = bucketStart.Value,
                    CloseTime = last.CloseTime,
                    Open = open.Open,
                    High = high,
                    Low = low,
                    Close = last.Close,
                    Volume = volume,
                    QuoteVolume = quote,
                    TradeCount = trades,
                    TakerBuyVolume = tbv,
                    TakerBuyQuoteVolume = tbq,
                    IsClosed = true
                },
                firstIdx,
                lastIdx));
        }

        static DateTimeOffset FloorBucket(DateTimeOffset t, int mins)
        {
            var utc = t.UtcDateTime;
            var totalMins = utc.Hour * 60 + utc.Minute;
            var floored = totalMins - (totalMins % mins);
            return new DateTimeOffset(utc.Year, utc.Month, utc.Day, floored / 60, floored % 60, 0, TimeSpan.Zero);
        }

        for (var i = 0; i < source.Count; i++)
        {
            var c = source[i];
            var bs = FloorBucket(c.OpenTime, minutes);
            if (bucketStart is null || bs != bucketStart)
            {
                Flush();
                bucketStart = bs;
                firstIdx = i;
                open = c;
                high = c.High;
                low = c.Low;
                volume = c.Volume;
                quote = c.QuoteVolume;
                trades = c.TradeCount;
                tbv = c.TakerBuyVolume;
                tbq = c.TakerBuyQuoteVolume;
                last = c;
                lastIdx = i;
                continue;
            }

            if (c.High > high) high = c.High;
            if (c.Low < low) low = c.Low;
            volume += c.Volume;
            quote += c.QuoteVolume;
            trades += c.TradeCount;
            tbv += c.TakerBuyVolume;
            tbq += c.TakerBuyQuoteVolume;
            last = c;
            lastIdx = i;
        }

        Flush();
        return result;
    }

    /// <summary>
    /// Map last 5m open-time of each closed Nm bar → (open, close, MA) for stop-on-close rules.
    /// </summary>
    private static Dictionary<DateTimeOffset, (decimal Open, decimal Close, decimal Ma)> BuildCloseMaLookup(
        IReadOnlyList<CandleBar> candles5m,
        int bucketMinutes,
        int maPeriod)
    {
        var map = new Dictionary<DateTimeOffset, (decimal Open, decimal Close, decimal Ma)>();
        var buckets = AggregateCalendarMinutes(candles5m, bucketMinutes);
        if (buckets.Count == 0 || maPeriod <= 0)
        {
            return map;
        }

        var closes = buckets.Select(b => b.Bar.Close).ToList();
        for (var i = 0; i < buckets.Count; i++)
        {
            var ma = SmaAt(closes, i, maPeriod);
            if (ma <= 0)
            {
                continue;
            }

            var lastOpen = candles5m[buckets[i].LastIdx].OpenTime;
            var bar = buckets[i].Bar;
            map[lastOpen] = (bar.Open, bar.Close, ma);
        }

        return map;
    }

    /// <summary>
    /// Arm after Δ24h ≥ threshold. With exhaustion: wait for stall/cool. Without: short next open.
    /// Stop level = optional pyramid add trigger; TP from entry/stall.
    /// </summary>
    private List<RawSignal> GeneratePumpFadeSignals(
        string symbol,
        IReadOnlyList<CandleBar> candles,
        RadarOptions options,
        int cooldownBars)
    {
        var list = new List<RawSignal>();
        var cfg = options.PumpFadeShort;
        var feeCfg = options.FlowPressure;
        var step = candles.Count > 1 ? candles[1].OpenTime - candles[0].OpenTime : TimeSpan.FromMinutes(5);
        var bars15 = step.TotalMinutes <= 1.5 ? 15 : Math.Max(3, (int)Math.Round(15.0 / Math.Max(1.0, step.TotalMinutes)));
        var bars1h = Math.Max(1, (int)Math.Round(60.0 / Math.Max(1.0, step.TotalMinutes)));
        var bars24h = Math.Max(1, (int)Math.Round(TimeSpan.FromHours(24).TotalMinutes / Math.Max(1.0, step.TotalMinutes)));
        var evalStep = bars15;
        var exhaustNeed = Math.Max(1, cfg.ExhaustionBars15m) * bars15;
        var maxArmed = Math.Max(exhaustNeed, cfg.MaxArmedBars15m * bars15);
        var minPullFrac = Math.Max(0m, cfg.MinPullbackFromPeakPercent) / 100m;
        var needBearish = Math.Max(0, cfg.MinConsecutiveBearish15m);
        var stopFrac = Math.Max(0.01m, cfg.StopPctOfPrice);
        var tpFrac = Math.Max(0.01m, cfg.TakeProfitPctOfPrice);
        var slip = feeCfg.SlippageBpsLowLiquidity / 10_000m;
        var requireExhaust = cfg.RequirePumpExhaustion;

        var armed = false;
        var peak = 0m;
        var peakIdx = -1;
        var armedIdx = -1;
        var lastSig = -10_000;

        // Index-based % change — avoid O(n²) list copies on year caches.
        static decimal PctAt(IReadOnlyList<CandleBar> c, int i, int bars)
        {
            if (i < 0 || bars <= 0 || c.Count == 0)
            {
                return 0m;
            }

            var take = Math.Min(bars, i + 1);
            var start = c[i - take + 1];
            var end = c[i];
            return start.Open > 0 ? (end.Close - start.Open) / start.Open * 100m : 0m;
        }

        for (var i = bars24h + 10; i < candles.Count - 2; i += evalStep)
        {
            if (i - lastSig < cooldownBars)
            {
                if (armed && i - armedIdx > maxArmed)
                {
                    armed = false;
                    peak = 0m;
                }

                continue;
            }

            var latest = candles[i];
            var chg24 = PctAt(candles, i, bars24h);

            if (!armed)
            {
                if (chg24 < cfg.MinPump24hPercent)
                {
                    continue;
                }

                // Immediate short on +N% (no cool / no stall) — next open.
                if (!requireExhaust)
                {
                    var px = latest.Close > 0 ? latest.Close : latest.High;
                    if (px <= 0)
                    {
                        continue;
                    }

                    var entryBarNow = candles[i + 1];
                    var entryNow = entryBarNow.Open * (1m - slip);
                    var stopNow = entryNow * (1m + stopFrac);
                    var tpNow = Math.Max(entryNow * 0.001m, entryNow * (1m - tpFrac));
                    if (!cfg.NoHardStop && entryNow >= stopNow)
                    {
                        continue;
                    }

                    list.Add(new RawSignal
                    {
                        Symbol = symbol,
                        Side = SignalSide.Short,
                        Score = 70,
                        EntryIdx = i + 1,
                        EntryTime = entryBarNow.OpenTime,
                        Entry = entryNow,
                        SignalPrice = px,
                        StopLoss = stopNow,
                        TakeProfit1 = tpNow,
                        TakeProfit2 = tpNow
                    });

                    lastSig = i;
                    continue;
                }

                // Arm radar — wait for exhaustion before entry.
                armed = true;
                armedIdx = i;
                peak = latest.High > 0 ? latest.High : latest.Close;
                peakIdx = i;
                continue;
            }

            // Track peak while armed.
            if (latest.High > peak)
            {
                peak = latest.High;
                peakIdx = i;
            }

            if (i - armedIdx > maxArmed)
            {
                armed = false;
                peak = 0m;
                continue;
            }

            var chg15 = PctAt(candles, i, bars15);
            var barsSincePeak = i - peakIdx;
            var pullFromPeak = peak > 0 ? (peak - latest.Close) / peak : 0m;
            var pumpStopped =
                barsSincePeak >= exhaustNeed &&
                pullFromPeak >= minPullFrac &&
                chg15 <= cfg.MaxPullback15mPercent &&
                latest.Close > 0;

            if (!pumpStopped)
            {
                continue;
            }

            // Build a short window only when exhaustion path needs filters / entry.
            var histStart = Math.Max(0, i - Math.Max(bars1h * 2, bars15 * 40));
            var hist = new List<CandleBar>(i - histStart + 1);
            for (var k = histStart; k <= i; k++)
            {
                hist.Add(candles[k]);
            }

            // High-conviction: consecutive bearish 15m candles (dump underway, not a pause).
            if (needBearish > 0)
            {
                var bars15m = AggregateBars(hist, bars15);
                if (bars15m.Count < needBearish)
                {
                    continue;
                }

                var bearOk = true;
                for (var b = 0; b < needBearish; b++)
                {
                    var bar = bars15m[^(b + 1)];
                    if (bar.Close >= bar.Open)
                    {
                        bearOk = false;
                        break;
                    }
                }

                if (!bearOk)
                {
                    continue;
                }
            }

            // 1h must already be dumping — avoids shorting into a still-rising hour.
            if (i + 1 > bars1h)
            {
                var chg1h = PctAt(candles, i, bars1h);
                if (chg1h > cfg.MaxChange1hPercent)
                {
                    continue;
                }
            }

            // MA gate optional (0 = off).
            if (cfg.EntryMaPeriod15m > 0)
            {
                var bars15m = AggregateBars(hist, bars15);
                var maPeriod = cfg.EntryMaPeriod15m;
                if (bars15m.Count < maPeriod + 1)
                {
                    continue;
                }

                var closes15 = bars15m.Select(c => c.Close).ToList();
                var maCur = IndicatorCalculator.EmaLast(closes15, maPeriod);
                var maPrev = IndicatorCalculator.EmaLast(closes15.Take(closes15.Count - 1).ToList(), maPeriod);
                var curClose = closes15[^1];
                var prevClose = closes15[^2];
                var maOk = cfg.RequireMaCrossUnder
                    ? prevClose >= maPrev && curClose < maCur && maCur > 0
                    : curClose < maCur && maCur > 0;
                if (!maOk)
                {
                    continue;
                }
            }

            // Buy-pressure cool: taker buy share of quote vol over ~1h must be ≤ threshold.
            if (cfg.MaxTakerBuyRatioPercent > 0 && hist.Count > bars1h)
            {
                var qv = 0m;
                var tbq = 0m;
                for (var k = hist.Count - bars1h; k < hist.Count; k++)
                {
                    qv += hist[k].QuoteVolume;
                    tbq += hist[k].TakerBuyQuoteVolume;
                }

                if (qv > 0)
                {
                    var buyPct = tbq / qv * 100m;
                    if (buyPct > cfg.MaxTakerBuyRatioPercent)
                    {
                        continue;
                    }
                }
            }

            // Volume cool-off: recent ~45m quote vol vs prior ~45m.
            if (cfg.MaxRecentVolumeVsPrior > 0)
            {
                var coolBars = bars15 * 3;
                if (hist.Count > coolBars * 2)
                {
                    var recent = 0m;
                    var prior = 0m;
                    for (var k = hist.Count - coolBars; k < hist.Count; k++)
                    {
                        recent += hist[k].QuoteVolume;
                    }

                    for (var k = hist.Count - coolBars * 2; k < hist.Count - coolBars; k++)
                    {
                        prior += hist[k].QuoteVolume;
                    }

                    if (prior > 0 && recent / prior > cfg.MaxRecentVolumeVsPrior)
                    {
                        continue;
                    }
                }
            }

            // Entry at next open after cool/stall; TP from stall. StopLoss = synthetic R / pyramid trigger.
            var stallPx = latest.Close;
            var entryBar = candles[i + 1];
            var entry = entryBar.Open * (1m - slip);
            var stop = stallPx * (1m + stopFrac);
            var tp = Math.Max(stallPx * 0.001m, stallPx * (1m - tpFrac));

            // Hard-SL profiles only: skip if fill already through stop.
            if (!cfg.NoHardStop && entry >= stop)
            {
                armed = false;
                peak = 0m;
                continue;
            }

            list.Add(new RawSignal
            {
                Symbol = symbol,
                Side = SignalSide.Short,
                Score = 70,
                EntryIdx = i + 1,
                EntryTime = entryBar.OpenTime,
                Entry = entry,
                SignalPrice = stallPx,
                StopLoss = stop,
                TakeProfit1 = tp,
                TakeProfit2 = tp
            });

            lastSig = i;
            armed = false;
            peak = 0m;
            peakIdx = -1;
        }

        return list;
    }

    private List<RawSignal> GenerateSignals(
        string symbol,
        IReadOnlyList<CandleBar> candles,
        IReadOnlyList<OpenInterestSnapshot> oi,
        IReadOnlyDictionary<DateTimeOffset, decimal> btcByT,
        RadarOptions options,
        int cooldownBars,
        int evalStep = 1,
        bool baselineMode = false,
        string? variant = null)
    {
        if (options.FibDumpLong.Enabled && !baselineMode)
        {
            return GenerateFibDumpLongSignals(symbol, candles, options, cooldownBars);
        }

        if (options.FibBounceShort.Enabled && !baselineMode)
        {
            return GenerateFibBounceSignals(symbol, candles, options, cooldownBars);
        }

        if (options.PumpFadeShort.Enabled && !baselineMode)
        {
            return GeneratePumpFadeSignals(symbol, candles, options, cooldownBars);
        }

        if (options.PumpChaseLong.Enabled && !baselineMode)
        {
            return GeneratePumpChaseLongSignals(symbol, candles, options, cooldownBars);
        }

        if (options.Ma7BounceLong.Enabled && !baselineMode)
        {
            return GenerateMa7BounceLongSignals(symbol, candles, options, cooldownBars);
        }

        if (options.VolumeProfileFade.Enabled && !baselineMode)
        {
            return GenerateVolumeProfileFadeSignals(symbol, candles, options, cooldownBars);
        }

        var list = new List<RawSignal>();
        var period = Math.Max(10, options.Detection.IndicatorSmaPeriod);
        var cfg = options.FlowPressure;
        var lastSig = -10_000;
        var step = candles.Count > 1 ? candles[1].OpenTime - candles[0].OpenTime : TimeSpan.FromMinutes(5);
        evalStep = Math.Max(1, evalStep);
        // Closed-only mapping: on 5m history, 1 bar ≈ 5m, 3 bars ≈ 15m.
        var bars15 = step.TotalMinutes <= 1.5 ? 15 : Math.Max(3, (int)Math.Round(15.0 / Math.Max(1.0, step.TotalMinutes)));
        var bars5Price = step.TotalMinutes <= 1.5 ? 5 : Math.Max(1, (int)Math.Round(5.0 / Math.Max(1.0, step.TotalMinutes)));
        // Volume "5m" must span multiple bars on 5m TF or acceleration collapses to ~1.
        var bars5Vol = step.TotalMinutes <= 1.5 ? 5 : Math.Max(3, bars5Price);
        var bars24h = Math.Max(1, (int)Math.Round(TimeSpan.FromHours(24).TotalMinutes / Math.Max(1.0, step.TotalMinutes)));
        var bars1h = Math.Max(1, (int)Math.Round(60.0 / Math.Max(1.0, step.TotalMinutes)));
        var useTrend = options.TrendBreakout.Enabled;
        var usePullback = options.TrendPullback.Enabled;
        var usePumpFade = false;
        var trendCfg = options.TrendBreakout;
        var signalBarMinutes = Math.Max(1, trendCfg.SignalBarMinutes <= 0 ? 15 : trendCfg.SignalBarMinutes);
        var barsSignal = Math.Max(1, (int)Math.Round(signalBarMinutes / Math.Max(1.0, step.TotalMinutes)));
        // Higher-TF filter: 1h for 15m signals; daily for 4h swing Donchian.
        var barsHigher = signalBarMinutes >= 240
            ? Math.Max(1, (int)Math.Round(1440.0 / Math.Max(1.0, step.TotalMinutes)))
            : bars1h;
        // Trend / pullback / pump-fade evaluate on closed signal-bar boundaries only.
        if (useTrend)
        {
            evalStep = Math.Max(evalStep, barsSignal);
        }
        else if (usePullback || usePumpFade)
        {
            evalStep = Math.Max(evalStep, bars15);
        }

        for (var i = period + 10; i < candles.Count - 2; i += evalStep)
        {
            if (i - lastSig < cooldownBars)
            {
                continue;
            }

            var window = candles.Skip(i - (period + 9)).Take(period + 10).ToList();
            var latest = window[^1]; // closed signal bar
            var oiWindow = oi.Where(x => x.CapturedAt <= latest.OpenTime)
                .TakeLast(40)
                .ToList();
            var (swingHigh, swingLow) = IndicatorCalculator.RecentSwing(window, options.Risk.SwingLookbackBars);
            var atr = IndicatorCalculator.Atr(window, 14);
            var prior = window.Count > 2 ? window.Take(window.Count - 1).TakeLast(5).ToList() : window;
            btcByT.TryGetValue(latest.OpenTime, out var btcPct);
            // On 5m interval the bar change is already 5m; on 1m sum ~5 bars via window helper on BTC map is approximate.
            var btc5 = btcPct;

            var chg1 = IndicatorCalculator.PriceChangePercent(latest);
            var hist = candles.Take(i + 1).ToList();
            var chg24 = hist.Count > bars24h
                ? IndicatorCalculator.PriceChangeWindowPercent(hist, bars24h)
                : 0m;

            EvaluatedSignal? evaluated;
            if (baselineMode)
            {
                var abs1 = Math.Abs(chg1);
                if (chg1 >= 0 || abs1 < cfg.PriceChange1mMinAbs || abs1 > cfg.PriceChange1mMaxAbs)
                {
                    continue;
                }

                var snap = new MarketSnapshot
                {
                    Symbol = symbol,
                    LastPrice = latest.Close,
                    SpreadPercent = 0.05m,
                    QuoteVolume24h = 50_000_000m,
                    PriceChange1mPercent = chg1,
                    PriceChange5mPercent = bars5Price <= 1
                        ? chg1
                        : IndicatorCalculator.PriceChangeWindowPercent(window, bars5Price),
                    PriceChange15mPercent = IndicatorCalculator.PriceChangeWindowPercent(window, bars15),
                    PriceChange24hPercent = chg24,
                    Atr = atr,
                    Atr5m = atr,
                    BtcChange1mPercent = btcPct,
                    BtcChange5mPercent = btc5,
                    HasGaplessHistory = true,
                    BrokeLocalSupport = true,
                    FundingRate = 0m,
                    TakerBuyRatio = 20m
                };
                // Reuse cost-derived levels via detection helper path: build a minimal short signal.
                var fpOpts = options;
                // Force levels only — call Evaluate with a snapshot that passes gates is hard in baseline;
                // compute levels inline matching BuildFlowPressureLevels.
                var levels = BuildCostLevels(snap, cfg);
                evaluated = new EvaluatedSignal
                {
                    Symbol = symbol,
                    Side = SignalSide.Short,
                    Kind = SignalKind.FlowPressureShort,
                    Tier = SignalTier.Strong,
                    Score = new ScoreBreakdown(),
                    Snapshot = snap,
                    Entry = levels.Entry,
                    StopLoss = levels.StopLoss,
                    TakeProfit1 = levels.Tp1,
                    TakeProfit2 = levels.Tp1,
                    TakeProfit3 = levels.Tp1,
                    TimeStopMinutes = cfg.TimeStopMinutes,
                    Reason = "BASELINE short Δ1m dump"
                };
            }
            else
            {
                var chg15 = IndicatorCalculator.PriceChangeWindowPercent(window, bars15);
                var snapBuilder = new MarketSnapshot
                {
                    Symbol = symbol,
                    LastPrice = latest.Close,
                    SpreadPercent = 0.05m,
                    QuoteVolume24h = 50_000_000m,
                    VolumeRatio1m = IndicatorCalculator.VolumeRatio(window, period),
                    VolumeRatio5m = IndicatorCalculator.VolumeRatioWindow(window, bars5Vol, period),
                    TakerBuyRatio = IndicatorCalculator.TakerBuyRatio(latest),
                    PriceChange1mPercent = chg1,
                    PriceChange5mPercent = bars5Price <= 1
                        ? chg1
                        : IndicatorCalculator.PriceChangeWindowPercent(window, bars5Price),
                    PriceChange15mPercent = chg15,
                    PriceChange24hPercent = chg24,
                    OpenInterestChange5mPercent = IndicatorCalculator.OpenInterestChangePercent(
                        oiWindow,
                        TimeSpan.FromMinutes(15)),
                    TradeCountRatio = IndicatorCalculator.TradeCountRatio(window, period),
                    FundingRate = 0m, // unknown in candle cache — gate uses MinFunding > -0.05%; 0 passes
                    BtcChange1mPercent = btcPct,
                    BtcChange5mPercent = btc5,
                    Atr = atr,
                    Atr5m = atr,
                    SwingHigh = swingHigh,
                    SwingLow = swingLow,
                    BrokeLocalResistance = latest.Close > prior.Max(c => c.High),
                    BrokeLocalSupport = latest.Close < prior.Min(c => c.Low),
                    HasGaplessHistory = !IndicatorCalculator.HasMissingClosedCandles(
                        window,
                        Math.Min(20, window.Count),
                        step)
                };

                MarketSnapshot snapshot = snapBuilder;
                if (useTrend || usePullback)
                {
                    // Only the recent lookback is needed for Donchian/SMA — avoid O(n²) full-history agg.
                    var needBars = Math.Max(
                        (trendCfg.DonchianPeriod + 8) * barsSignal,
                        barsHigher * (Math.Max(trendCfg.TrendSma1hPeriod, options.TrendPullback.TrendSma1hPeriod) + 3));
                    needBars = Math.Max(needBars, bars15 * (options.TrendPullback.Ema15mPeriod + 20));
                    var histTrim = hist.Count > needBars
                        ? hist.Skip(hist.Count - needBars).ToList()
                        : hist;
                    snapshot = AttachTrendBreakoutContext(
                        snapBuilder, histTrim, barsSignal, barsHigher, atr, trendCfg);
                    if (usePullback)
                    {
                        snapshot = AttachTrendPullbackContext(snapshot, histTrim, bars15, options.TrendPullback);
                    }
                }

                evaluated = _detection.Evaluate(snapshot, options)
                    .Where(s => s.Side is SignalSide.Long or SignalSide.Short)
                    .Where(s => IsBakeoffKindAllowed(s.Kind, options, variant))
                    .OrderByDescending(s => s.Score.Total)
                    .FirstOrDefault();
            }

            if (evaluated is null)
            {
                continue;
            }

            var entryBar = candles[i + 1];
            var slip = cfg.SlippageBpsLowLiquidity / 10_000m;
            var signalPx = latest.Close;
            var rawOpen = entryBar.Open;
            var entry = evaluated.Side == SignalSide.Long
                ? rawOpen * (1 + slip)
                : rawOpen * (1 - slip);

            // Chase guard: |fill − signal| > 0.3R → skip.
            var rDist = Math.Abs(evaluated.Entry - evaluated.StopLoss);
            if (rDist <= 0)
            {
                rDist = signalPx * 0.012m;
            }

            if (Math.Abs(entry - signalPx) > cfg.MaxChaseR * rDist)
            {
                continue;
            }

            var tpR = ResolveTpR(options);
            decimal stop, tp1;
            if (usePumpFade && evaluated.Entry > 0)
            {
                // Preserve absolute % geometry from the signal (SL +100%, TP −50%).
                var stopPct = Math.Abs(evaluated.StopLoss - evaluated.Entry) / evaluated.Entry;
                var tpPct = Math.Abs(evaluated.Entry - evaluated.TakeProfit1) / evaluated.Entry;
                if (evaluated.Side == SignalSide.Short)
                {
                    stop = entry * (1m + stopPct);
                    tp1 = entry * (1m - tpPct);
                }
                else
                {
                    stop = entry * (1m - stopPct);
                    tp1 = entry * (1m + tpPct);
                }
            }
            else if (evaluated.Side == SignalSide.Long)
            {
                stop = entry - rDist;
                tp1 = entry + rDist * tpR;
            }
            else
            {
                stop = entry + rDist;
                tp1 = entry - rDist * tpR;
            }

            list.Add(new RawSignal
            {
                Symbol = symbol,
                Side = evaluated.Side,
                Score = evaluated.Score.Total,
                EntryIdx = i + 1,
                EntryTime = entryBar.OpenTime,
                Entry = entry,
                SignalPrice = signalPx,
                StopLoss = stop,
                TakeProfit1 = tp1,
                TakeProfit2 = tp1
            });
            lastSig = i;
        }

        return list;
    }

    private static bool IsBakeoffKindAllowed(SignalKind kind, RadarOptions options, string? variant)
    {
        if (!string.IsNullOrWhiteSpace(variant))
        {
            if (options.FibDumpLong.Enabled)
            {
                return kind is SignalKind.FibDumpLong;
            }

            if (options.FibBounceShort.Enabled)
            {
                return kind is SignalKind.FibBounceShort;
            }

            if (options.PumpFadeShort.Enabled)
            {
                return kind is SignalKind.PumpFadeShort;
            }

            if (options.PumpChaseLong.Enabled)
            {
                return kind is SignalKind.PumpChaseLong;
            }

            if (options.Ma7BounceLong.Enabled)
            {
                return kind is SignalKind.Ma7BounceLong;
            }

            if (options.VolumeProfileFade.Enabled)
            {
                return kind is SignalKind.VolumeProfileFadeLong or SignalKind.VolumeProfileFadeShort;
            }

            if (options.TrendPullback.Enabled)
            {
                return kind is SignalKind.TrendPullbackLong or SignalKind.TrendPullbackShort;
            }

            if (options.TrendBreakout.Enabled)
            {
                return kind is SignalKind.TrendBreakoutLong or SignalKind.TrendBreakoutShort;
            }

            if (options.FlowPressure.Enabled)
            {
                return kind is SignalKind.FlowPressureLong or SignalKind.FlowPressureShort;
            }

            return false;
        }

        return LiveStrategyKinds.IsActive(kind);
    }

    private static MarketSnapshot AttachTrendBreakoutContext(
        MarketSnapshot s,
        IReadOnlyList<CandleBar> hist,
        int barsSignal,
        int barsHigher,
        decimal atr,
        TrendBreakoutOptions cfg)
    {
        var signalBars = AggregateBars(hist, barsSignal);
        if (signalBars.Count < cfg.DonchianPeriod + 3)
        {
            return s with { HasTrendBreakoutContext = false };
        }

        var (donH, donL) = IndicatorCalculator.DonchianPrior(signalBars, cfg.DonchianPeriod, excludeLast: true);
        var closesSig = signalBars.Select(c => c.Close).ToList();
        var smaSig = IndicatorCalculator.Sma(closesSig, Math.Min(cfg.TrendSmaPeriod, closesSig.Count));
        var lastSig = signalBars[^1];
        var brokeHi = donH > 0 && lastSig.Close > donH;
        var brokeLo = donL > 0 && lastSig.Close < donL;
        var volSig = IndicatorCalculator.VolumeRatio(signalBars, Math.Min(20, signalBars.Count));
        var atrSig = IndicatorCalculator.Atr(signalBars, 14);
        var chgSig = IndicatorCalculator.PriceChangePercent(lastSig);

        decimal smaHigher = 0m;
        var trendUpHigher = true;
        var trendDownHigher = true;
        if (cfg.TrendSma1hPeriod > 0)
        {
            var higherBars = AggregateBars(hist, barsHigher);
            if (higherBars.Count >= cfg.TrendSma1hPeriod)
            {
                var closesH = higherBars.Select(c => c.Close).ToList();
                smaHigher = IndicatorCalculator.Sma(closesH, cfg.TrendSma1hPeriod);
                var lastH = higherBars[^1].Close;
                trendUpHigher = lastH > smaHigher;
                trendDownHigher = lastH < smaHigher;
            }
        }

        return s with
        {
            DonchianHigh15m = donH,
            DonchianLow15m = donL,
            Sma15m = smaSig,
            Sma1h = smaHigher,
            Atr15m = atrSig > 0 ? atrSig : atr,
            VolumeRatio15m = volSig,
            PriceChange15mPercent = chgSig != 0 ? chgSig : s.PriceChange15mPercent,
            BrokeDonchianHigh15m = brokeHi,
            BrokeDonchianLow15m = brokeLo,
            TrendUp15m = lastSig.Close > smaSig,
            TrendDown15m = lastSig.Close < smaSig,
            TrendUp1h = trendUpHigher,
            TrendDown1h = trendDownHigher,
            HasTrendBreakoutContext = true
        };
    }

    private static MarketSnapshot AttachTrendPullbackContext(
        MarketSnapshot s,
        IReadOnlyList<CandleBar> hist,
        int bars15,
        TrendPullbackOptions cfg)
    {
        var bars15m = AggregateBars(hist, bars15);
        var need = Math.Max(cfg.Ema15mPeriod, cfg.RsiPeriod) + 5;
        if (bars15m.Count < need)
        {
            return s with { HasTrendPullbackContext = false };
        }

        var closes = bars15m.Select(c => c.Close).ToList();
        var ema = IndicatorCalculator.EmaLast(closes, cfg.Ema15mPeriod);
        var rsi = IndicatorCalculator.Rsi(closes, cfg.RsiPeriod);

        // Ensure 1h trend flags exist even when TrendBreakout is off.
        decimal sma1h = s.Sma1h;
        var trendUp1h = s.TrendUp1h;
        var trendDown1h = s.TrendDown1h;
        if (cfg.Require1hTrend && sma1h <= 0)
        {
            var bars1h = Math.Max(1, bars15 * 4);
            var bars1hList = AggregateBars(hist, bars1h);
            if (bars1hList.Count >= cfg.TrendSma1hPeriod)
            {
                var closes1h = bars1hList.Select(c => c.Close).ToList();
                sma1h = IndicatorCalculator.Sma(closes1h, cfg.TrendSma1hPeriod);
                var last1h = bars1hList[^1].Close;
                trendUp1h = last1h > sma1h;
                trendDown1h = last1h < sma1h;
            }
        }

        return s with
        {
            Ema20_15m = ema,
            Rsi15m = rsi,
            Sma1h = sma1h > 0 ? sma1h : s.Sma1h,
            TrendUp1h = trendUp1h,
            TrendDown1h = trendDown1h,
            Atr15m = s.Atr15m > 0 ? s.Atr15m : IndicatorCalculator.Atr(bars15m, 14),
            HasTrendPullbackContext = ema > 0
        };
    }

    private static List<CandleBar> AggregateBars(IReadOnlyList<CandleBar> source, int groupSize)
    {
        if (groupSize <= 1)
        {
            return source.ToList();
        }

        var result = new List<CandleBar>(source.Count / groupSize + 1);
        for (var i = 0; i + groupSize <= source.Count; i += groupSize)
        {
            var open = source[i];
            var high = open.High;
            var low = open.Low;
            var volume = open.Volume;
            var quote = open.QuoteVolume;
            var trades = open.TradeCount;
            var tbv = open.TakerBuyVolume;
            var tbq = open.TakerBuyQuoteVolume;
            for (var j = 1; j < groupSize; j++)
            {
                var c = source[i + j];
                if (c.High > high) high = c.High;
                if (c.Low < low) low = c.Low;
                volume += c.Volume;
                quote += c.QuoteVolume;
                trades += c.TradeCount;
                tbv += c.TakerBuyVolume;
                tbq += c.TakerBuyQuoteVolume;
            }

            var last = source[i + groupSize - 1];
            result.Add(new CandleBar
            {
                OpenTime = open.OpenTime,
                CloseTime = last.CloseTime,
                Open = open.Open,
                High = high,
                Low = low,
                Close = last.Close,
                Volume = volume,
                QuoteVolume = quote,
                TradeCount = trades,
                TakerBuyVolume = tbv,
                TakerBuyQuoteVolume = tbq,
                IsClosed = true,
                Interval = "agg"
            });
        }

        return result;
    }

    private static (decimal Entry, decimal StopLoss, decimal Tp1, decimal Tp2, decimal Tp3) BuildCostLevels(
        MarketSnapshot s,
        FlowPressureOptions cfg)
    {
        var entry = s.LastPrice;
        var slipBps = s.QuoteVolume24h >= cfg.HighLiquidityQuoteVolume24h
            ? cfg.SlippageBpsHighLiquidity
            : cfg.SlippageBpsLowLiquidity;
        var costFrac = (cfg.FeeBpsRoundTrip + slipBps) / 10_000m;
        var costStop = entry * costFrac * cfg.StopCostMultiple;
        var atr = s.Atr5m > 0 ? s.Atr5m : s.Atr;
        var atrStop = atr * cfg.AtrStopMultiplier;
        var riskDistance = Math.Max(atrStop, costStop);
        if (cfg.UseSwingStopBand)
        {
            riskDistance = Math.Clamp(
                riskDistance,
                entry * Math.Max(0.005m, cfg.SwingStopMinPct),
                entry * Math.Max(cfg.SwingStopMinPct + 0.001m, cfg.SwingStopMaxPct));
        }
        else
        {
            riskDistance = Math.Clamp(riskDistance, entry * 0.011m, entry * 0.017m);
        }

        // Baseline remains short-oriented.
        return (
            entry,
            entry + riskDistance,
            entry - riskDistance * cfg.Tp1RMultiple,
            entry - riskDistance * cfg.Tp1RMultiple,
            entry - riskDistance * cfg.Tp1RMultiple);
    }

    private static BacktestResultDto Simulate(
        List<RawSignal> allSignals,
        Dictionary<string, IReadOnlyList<CandleBar>> candlesBySym,
        decimal startEquity,
        decimal leverage,
        RadarOptions options,
        int timeStopBars,
        DateTimeOffset start,
        DateTimeOffset end,
        string interval,
        IReadOnlyList<string> symbols,
        IReadOnlyList<CandleBar> btcBars,
        bool baselineMode,
        string? variant = null)
    {
        var cfg = options.FlowPressure;
        var feeRate = cfg.FeeBpsRoundTrip / 2m / 10_000m; // per side
        var slipFrac = cfg.SlippageBpsLowLiquidity / 10_000m;
        var maxOpen = Math.Max(1, cfg.MaxOpenPositions);
        var dailyLossLimit = cfg.DailyLossLimitPct / 100m;
        var longOnly = options.FibDumpLong.Enabled
                       || options.PumpChaseLong.Enabled
                       || options.FlowPressure is { Enabled: true, EnableLong: true, EnableShort: false }
                       || options.TrendBreakout is { Enabled: true, EnableLong: true, EnableShort: false }
                       || options.TrendPullback is { Enabled: true, EnableLong: true, EnableShort: false }
                       || options.Ma7BounceLong.Enabled;
        var crashPct = Math.Abs(cfg.BtcCrash5mPercent > 0 ? cfg.BtcCrash5mPercent : 1.0m);
        var pumpFade = options.PumpFadeShort.Enabled;
        var pumpChase = options.PumpChaseLong.Enabled;
        var ma7Bounce = options.Ma7BounceLong.Enabled;
        var ma7BeAtR = ma7Bounce ? Math.Max(0m, options.Ma7BounceLong.BreakevenAtR) : 0m;
        var chaseScaleFrac = pumpChase
            ? Math.Clamp(options.PumpChaseLong.Tp1ScaleOutFraction, 0.05m, 0.95m)
            : 0m;
        // Stepped SL only when both step + scale > 0; otherwise hard SL at StopPctOfPrice.
        var chaseStopStep = pumpChase && options.PumpChaseLong.StopStepPercent > 0
            ? Math.Clamp(options.PumpChaseLong.StopStepPercent, 0.01m, 0.50m)
            : 0m;
        var chaseStopScale = pumpChase && options.PumpChaseLong.StopScaleOutFraction > 0
            ? Math.Clamp(options.PumpChaseLong.StopScaleOutFraction, 0.05m, 0.50m)
            : 0m;
        var chaseStopMax = pumpChase
            ? Math.Max(chaseStopStep, options.PumpChaseLong.StopPctOfPrice)
            : 0m;
        var chaseStopRungs = chaseStopStep > 0 && chaseStopScale > 0
            ? Math.Max(1, (int)Math.Round(chaseStopMax / chaseStopStep))
            : 0;
        var chaseStepped = chaseStopRungs > 0;
        var noHardStop = pumpFade && options.PumpFadeShort.NoHardStop;
        var pyramidMode = noHardStop && options.PumpFadeShort.PyramidInsteadOfStop;
        var maxPyramidAdds = pyramidMode ? Math.Max(0, options.PumpFadeShort.MaxPyramidAdds) : 0;
        var addFrac = Math.Max(0.01m, options.PumpFadeShort.StopPctOfPrice);
        var earlyProfitMins = pumpFade ? Math.Max(0, options.PumpFadeShort.TakeAnyProfitAfterMinutes) : 0;
        var barMin = IntervalMinutes(interval);
        var earlyProfitBars = earlyProfitMins <= 0 || barMin <= 0
            ? 0
            : Math.Max(1, earlyProfitMins / barMin);
        var reentryRiseFrac = pumpFade && !noHardStop
            ? Math.Max(0m, options.PumpFadeShort.ReentryMinRiseAfterStopPct) / 100m
            : 0m;
        // After SL: require LastPrice >= exitPx * (1 + rise) before re-shorting same symbol.
        var reentryMinPrice = new Dictionary<string, decimal>(StringComparer.OrdinalIgnoreCase);
        var pyramidAdds = 0;

        var equity = startEquity;
        var peak = equity;
        var maxDd = 0m;
        var trades = new List<BacktestTradeDto>();
        var open = new List<OpenPos>();
        var indexed = candlesBySym.ToDictionary(
            kv => kv.Key,
            kv => kv.Value.Select((c, i) => (i, c)).ToDictionary(x => x.c.OpenTime, x => x),
            StringComparer.OrdinalIgnoreCase);
        var btcIdx = btcBars
            .Select((c, i) => (c, i))
            .ToDictionary(x => x.c.OpenTime, x => x, EqualityComparer<DateTimeOffset>.Default);
        var timeline = candlesBySym.Values.SelectMany(c => c.Select(x => x.OpenTime)).Distinct().OrderBy(t => t).ToList();
        var sigQ = allSignals.OrderBy(s => s.EntryTime).ThenByDescending(s => s.Score).ToList();
        var sigI = 0;
        DateOnly? currentDay = null;
        var dayStart = equity;
        var killBlock = false;

        foreach (var t in timeline)
        {
            var day = DateOnly.FromDateTime(t.UtcDateTime);
            if (currentDay is null || day != currentDay)
            {
                currentDay = day;
                dayStart = equity;
                killBlock = false;
            }

            // BTC kill: shorts flatten on spike; long-only books flatten on crash.
            if (btcIdx.TryGetValue(t, out var btcPair))
            {
                var btcBar = btcPair.c;
                var btcChg = btcBar.Open > 0 ? (btcBar.Close - btcBar.Open) / btcBar.Open * 100m : 0m;
                var kill = longOnly
                    ? btcChg <= -crashPct
                    : btcChg >= cfg.BtcKill5mPercent;
                if (kill)
                {
                    killBlock = true;
                    foreach (var pos in open.ToList())
                    {
                        if (!indexed.TryGetValue(pos.Symbol, out var map) || !map.TryGetValue(t, out var pair))
                        {
                            continue;
                        }

                        var exitPx = pair.c.Close * (pos.Side == SignalSide.Long ? (1 - slipFrac) : (1 + slipFrac));
                        equity = ApplyExit(trades, ref equity, ref peak, ref maxDd, pos, exitPx, t, "KILL");
                    }

                    open.Clear();
                }
            }

            var still = new List<OpenPos>();
            var newPyramids = new List<OpenPos>();
            foreach (var pos in open)
            {
                if (!indexed.TryGetValue(pos.Symbol, out var map) || !map.TryGetValue(t, out var pair))
                {
                    still.Add(pos);
                    continue;
                }

                var (idx, bar) = pair;
                string? reason = null;
                decimal? exitPx = null;

                if (pos.Side == SignalSide.Long)
                {
                    if (ma7Bounce)
                    {
                        // Hard SL (signal low − buffer); at +BreakevenAtR move SL → entry; TP = N×R.
                        // Same-bar: SL first (conservative), then arm BE, then TP.
                        if (bar.Low <= pos.Stop)
                        {
                            reason = pos.BreakevenArmed ? "BE" : "SL";
                            exitPx = pos.Stop * (1 - slipFrac);
                        }
                        else
                        {
                            if (!pos.BreakevenArmed && ma7BeAtR > 0)
                            {
                                var initStop = pos.InitialStop > 0 ? pos.InitialStop : pos.Stop;
                                var risk = pos.Entry - initStop;
                                if (risk > 0)
                                {
                                    var beTrigger = pos.Entry + ma7BeAtR * risk;
                                    if (bar.High >= beTrigger)
                                    {
                                        pos.Stop = pos.Entry;
                                        pos.BreakevenArmed = true;
                                    }
                                }
                            }

                            if (bar.High >= pos.Tp1 && pos.Tp1 > 0)
                            {
                                reason = "TP1";
                                exitPx = pos.Tp1 * (1 - slipFrac);
                            }
                            else if (timeStopBars > 0 && idx - pos.EntryIdx >= timeStopBars)
                            {
                                reason = "TIME";
                                exitPx = bar.Close * (1 - slipFrac);
                            }
                            else
                            {
                                still.Add(pos);
                                continue;
                            }
                        }
                    }
                    else if (pumpChase)
                    {
                        if (pos.InitialQty <= 0)
                        {
                            pos.InitialQty = pos.Qty;
                        }

                        if (chaseStepped)
                        {
                            // Stepped adverse scale-out: −10% → close 20% of initial … until max flat.
                            while (pos.StopRungsDone < chaseStopRungs && pos.Qty > 0.00000001m)
                            {
                                var rung = pos.StopRungsDone + 1;
                                var level = pos.Entry * (1m - chaseStopStep * rung);
                                if (level <= 0 || bar.Low > level)
                                {
                                    break;
                                }

                                var closeQty = Math.Min(pos.Qty, pos.InitialQty * chaseStopScale);
                                if (closeQty <= 0)
                                {
                                    break;
                                }

                                var slPx = level * (1m - slipFrac);
                                var slReason = "SL" + (rung * 10).ToString(CultureInfo.InvariantCulture);
                                equity = ApplyExit(
                                    trades, ref equity, ref peak, ref maxDd, pos, slPx, t, slReason, closeQty);
                                pos.Qty -= closeQty;
                                pos.StopRungsDone = rung;
                            }

                            if (pos.Qty <= 0.00000001m)
                            {
                                continue;
                            }
                        }
                        else if (bar.Low <= pos.Stop)
                        {
                            reason = "SL";
                            exitPx = pos.Stop * (1 - slipFrac);
                        }

                        if (reason is null && pos.ScaleOutFraction > 0 && !pos.ScaleOutDone &&
                            pos.Tp1 > 0 && bar.High >= pos.Tp1)
                        {
                            var scaleQty = pos.Qty * pos.ScaleOutFraction;
                            if (scaleQty > 0 && scaleQty < pos.Qty)
                            {
                                var tp1Px = pos.Tp1 * (1 - slipFrac);
                                equity = ApplyExit(
                                    trades, ref equity, ref peak, ref maxDd, pos, tp1Px, t, "TP1", scaleQty);
                                pos.Qty -= scaleQty;
                                pos.ScaleOutDone = true;
                                if (pos.Tp2 > 0 && bar.High >= pos.Tp2)
                                {
                                    reason = "TP2";
                                    exitPx = pos.Tp2 * (1 - slipFrac);
                                }
                                else
                                {
                                    still.Add(pos);
                                    continue;
                                }
                            }
                            else
                            {
                                reason = "TP1";
                                exitPx = pos.Tp1 * (1 - slipFrac);
                            }
                        }
                        else if (reason is null && pos.ScaleOutDone && pos.Tp2 > 0 && bar.High >= pos.Tp2)
                        {
                            reason = "TP2";
                            exitPx = pos.Tp2 * (1 - slipFrac);
                        }
                        else if (reason is null && timeStopBars > 0 && idx - pos.EntryIdx >= timeStopBars)
                        {
                            reason = "TIME";
                            exitPx = bar.Close * (1 - slipFrac);
                        }
                        else if (reason is null)
                        {
                            still.Add(pos);
                            continue;
                        }
                    }
                    else if (bar.Low <= pos.Stop)
                    {
                        reason = "SL";
                        exitPx = pos.Stop * (1 - slipFrac);
                    }
                    else if (bar.High >= pos.Tp1)
                    {
                        reason = "TP1";
                        exitPx = pos.Tp1 * (1 - slipFrac);
                    }
                    else if (timeStopBars > 0 && idx - pos.EntryIdx >= timeStopBars)
                    {
                        reason = "TIME";
                        exitPx = bar.Close * (1 - slipFrac);
                    }
                }
                else if (noHardStop)
                {
                    // Pyramid: +N% against short opens one more leg; TP = −TakeProfit% from add entry.
                    if (pyramidMode &&
                        pos.CanPyramid &&
                        pos.PyramidAddsDone < maxPyramidAdds &&
                        pos.Stop > 0 &&
                        bar.High >= pos.Stop)
                    {
                        var addEntry = pos.Stop * (1m - slipFrac);
                        if (addEntry > 0)
                        {
                            pos.CanPyramid = false;
                            pos.PyramidAddsDone++;
                            pyramidAdds++;
                            var riskStop = addEntry * (1m + addFrac);
                            var tpFracAdd = Math.Max(0.01m, options.PumpFadeShort.TakeProfitPctOfPrice);
                            var addTp = Math.Max(addEntry * 0.001m, addEntry * (1m - tpFracAdd));
                            newPyramids.Add(new OpenPos
                            {
                                Symbol = pos.Symbol,
                                Side = SignalSide.Short,
                                Entry = addEntry,
                                Stop = riskStop,
                                Tp1 = addTp,
                                Tp2 = addTp,
                                Qty = pos.Qty,
                                EntryIdx = idx,
                                EntryTime = t,
                                Score = pos.Score,
                                CanPyramid = false,
                                NoHardStop = true,
                                PyramidAddsDone = maxPyramidAdds
                            });
                        }
                    }

                    if (bar.Low <= pos.Tp1)
                    {
                        reason = "TP1";
                        exitPx = pos.Tp1 * (1 + slipFrac);
                    }
                    else if (earlyProfitBars > 0 &&
                             idx - pos.EntryIdx >= earlyProfitBars)
                    {
                        // After N days: bank any profit; stay open if still red.
                        var mark = bar.Close * (1m + slipFrac);
                        if (mark < pos.Entry)
                        {
                            reason = "EARLY_P";
                            exitPx = mark;
                        }
                    }
                    else if (timeStopBars > 0 && idx - pos.EntryIdx >= timeStopBars)
                    {
                        reason = "TIME";
                        exitPx = bar.Close * (1 + slipFrac);
                    }
                }
                else
                {
                    if (bar.High >= pos.Stop)
                    {
                        reason = "SL";
                        exitPx = pos.Stop * (1 + slipFrac);
                    }
                    else if (bar.Low <= pos.Tp1)
                    {
                        reason = "TP1";
                        exitPx = pos.Tp1 * (1 + slipFrac);
                    }
                    else if (timeStopBars > 0 && idx - pos.EntryIdx >= timeStopBars)
                    {
                        reason = "TIME";
                        exitPx = bar.Close * (1 + slipFrac);
                    }
                }

                if (reason is null || exitPx is null)
                {
                    still.Add(pos);
                    continue;
                }

                if (pumpFade && reason == "SL" && reentryRiseFrac > 0 && exitPx.Value > 0)
                {
                    reentryMinPrice[pos.Symbol] = exitPx.Value * (1m + reentryRiseFrac);
                }

                equity = ApplyExit(trades, ref equity, ref peak, ref maxDd, pos, exitPx.Value, t, reason);
            }

            open = still;
            open.AddRange(newPyramids);
            var dailyLoss = dayStart > 0 ? (dayStart - equity) / dayStart : 0m;
            while (sigI < sigQ.Count && sigQ[sigI].EntryTime <= t)
            {
                var s = sigQ[sigI++];
                if (s.EntryTime != t || open.Count >= maxOpen || dailyLoss >= dailyLossLimit || killBlock)
                {
                    continue;
                }

                if (open.Any(p => p.Symbol.Equals(s.Symbol, StringComparison.OrdinalIgnoreCase)))
                {
                    continue;
                }

                if (pumpFade &&
                    reentryMinPrice.TryGetValue(s.Symbol, out var minPx) &&
                    s.Entry < minPx)
                {
                    // Still waiting for +N% rise after prior SL on this symbol.
                    continue;
                }

                var group = CorrelationGroups.Of(s.Symbol);
                if (open.Any(p => CorrelationGroups.Of(p.Symbol) == group))
                {
                    continue;
                }

                var stopDist = Math.Abs(s.Entry - s.StopLoss) / s.Entry;
                if (stopDist <= 0)
                {
                    continue;
                }

                var riskAmount = equity * (options.Risk.RiskPercentPerTrade / 100m);
                var notional = Math.Min(riskAmount / stopDist, equity * leverage * 0.95m);
                var margin = notional / leverage;
                if (margin > equity * 0.9m || notional <= 0)
                {
                    continue;
                }

                // Cleared the post-SL gate by entering again.
                if (pumpFade)
                {
                    reentryMinPrice.Remove(s.Symbol);
                }

                var openQty = notional / s.Entry;
                open.Add(new OpenPos
                {
                    Symbol = s.Symbol,
                    Side = s.Side,
                    Entry = s.Entry,
                    Stop = s.StopLoss,
                    InitialStop = s.StopLoss,
                    Tp1 = s.TakeProfit1 > 0 ? s.TakeProfit1 : s.TakeProfit2,
                    Tp2 = s.TakeProfit2,
                    Qty = openQty,
                    InitialQty = openQty,
                    EntryIdx = s.EntryIdx,
                    EntryTime = s.EntryTime,
                    Score = s.Score,
                    CanPyramid = pyramidMode && s.Side == SignalSide.Short && maxPyramidAdds > 0,
                    NoHardStop = noHardStop,
                    PyramidAddsDone = 0,
                    ScaleOutFraction = pumpChase && s.Side == SignalSide.Long ? chaseScaleFrac : 0m,
                    ScaleOutDone = false,
                    StopRungsDone = 0,
                    BreakevenArmed = false
                });
            }
        }

        decimal ApplyExit(
            List<BacktestTradeDto> trades,
            ref decimal equity,
            ref decimal peak,
            ref decimal maxDd,
            OpenPos pos,
            decimal exitPx,
            DateTimeOffset t,
            string reason,
            decimal? qtyOverride = null)
        {
            var qty = qtyOverride ?? pos.Qty;
            var raw = pos.Side == SignalSide.Long
                ? (exitPx - pos.Entry) * qty
                : (pos.Entry - exitPx) * qty;
            var fees = (pos.Entry + exitPx) * qty * feeRate;
            var pnl = raw - fees;
            equity += pnl;
            peak = Math.Max(peak, equity);
            if (peak > 0)
            {
                maxDd = Math.Max(maxDd, (peak - equity) / peak);
            }

            // R always vs original stop (not the moved breakeven stop).
            var riskStop = pos.InitialStop > 0 ? pos.InitialStop : pos.Stop;
            var risk = Math.Abs(pos.Entry - riskStop) * qty;
            trades.Add(new BacktestTradeDto
            {
                Symbol = pos.Symbol,
                Side = pos.Side.ToString().ToUpperInvariant(),
                EntryTime = pos.EntryTime.ToString("O"),
                ExitTime = t.ToString("O"),
                Entry = pos.Entry,
                Exit = exitPx,
                Pnl = pnl,
                PnlR = risk > 0 ? pnl / risk : 0,
                Reason = reason,
                Score = pos.Score
            });
            return equity;
        }

        foreach (var pos in open.ToList())
        {
            if (!candlesBySym.TryGetValue(pos.Symbol, out var cs) || cs.Count == 0)
            {
                continue;
            }

            var bar = cs[^1];
            var exitPx = bar.Close * (pos.Side == SignalSide.Long ? (1 - slipFrac) : (1 + slipFrac));
            equity = ApplyExit(trades, ref equity, ref peak, ref maxDd, pos, exitPx, bar.OpenTime, "EOD");
        }

        var wins = trades.Where(t => t.Pnl > 0).ToList();
        var losses = trades.Where(t => t.Pnl <= 0).ToList();
        var grossWin = wins.Sum(t => t.Pnl);
        var grossLoss = Math.Abs(losses.Sum(t => t.Pnl));
        var span = end - start;
        var w1End = start + TimeSpan.FromTicks(span.Ticks / 3);
        var w2End = start + TimeSpan.FromTicks(span.Ticks * 2 / 3);
        decimal WindowPf(DateTimeOffset a, DateTimeOffset b)
        {
            var slice = trades.Where(t =>
            {
                if (!DateTimeOffset.TryParse(t.EntryTime, out var et)) return false;
                return et >= a && et < b;
            }).ToList();
            if (slice.Count == 0) return 0m;
            var w = slice.Where(x => x.Pnl > 0).Sum(x => x.Pnl);
            var l = Math.Abs(slice.Where(x => x.Pnl <= 0).Sum(x => x.Pnl));
            return l > 0 ? w / l : (w > 0 ? 99m : 0m);
        }

        var pf = grossLoss > 0 ? grossWin / grossLoss : (grossWin > 0 ? 99m : 0m);
        var pfW1 = WindowPf(start, w1End);
        var pfW2 = WindowPf(w1End, w2End);
        var pfW3 = WindowPf(w2End, end.AddTicks(1));
        var acceptance =
            trades.Count >= 50 && pf > 1.3m && pfW1 >= 0.8m && pfW2 >= 0.8m && pfW3 >= 0.8m
                ? "PASS"
                : "INCONCLUSIVE";
        var monthly = BuildMonthlyBreakdown(trades, startEquity, start, end);

        if (options.PumpChaseLong.Enabled)
        {
            try
            {
                var dumpPath = Path.Combine(ArtifactsDir(), "pump_chase_all_trades.json");
                File.WriteAllText(dumpPath, JsonSerializer.Serialize(trades, JsonWrite));
            }
            catch { /* best-effort */ }
        }

        return new BacktestResultDto
        {
            StartEquity = startEquity,
            EndEquity = equity,
            GrowthPct = startEquity > 0 ? (equity / startEquity - 1m) * 100m : 0m,
            MaxDrawdownPct = maxDd * 100m,
            Trades = trades.Count,
            Wins = wins.Count,
            Losses = losses.Count,
            WinRatePct = trades.Count == 0 ? 0 : wins.Count * 100m / trades.Count,
            PyramidAdds = pyramidAdds,
            ProfitFactor = pf,
            AvgR = trades.Count == 0 ? 0 : trades.Average(t => t.PnlR),
            AvgPnl = trades.Count == 0 ? 0 : trades.Average(t => t.Pnl),
            LongTrades = trades.Count(t => t.Side == "LONG"),
            ShortTrades = trades.Count(t => t.Side == "SHORT"),
            Leverage = leverage,
            RiskPct = options.Risk.RiskPercentPerTrade,
            PeriodStart = start.ToString("O"),
            PeriodEnd = end.ToString("O"),
            Interval = interval,
            SymbolsTested = symbols,
            // Keep full list for bakeoff SL/TP counts (partial exits expand row count).
            TradeList = trades.OrderByDescending(t => t.ExitTime).ToList(),
            Assumptions = new
            {
                attempt = string.IsNullOrWhiteSpace(variant) ? 5 : 6,
                variant = variant ?? "",
                strategy = options.Ma7BounceLong.Enabled
                    ? "Ma7BounceLong"
                    : options.PumpChaseLong.Enabled
                    ? "PumpChaseLong"
                    : options.FibDumpLong.Enabled
                    ? "FibDumpLong"
                    : options.FibBounceShort.Enabled
                    ? "FibBounceShort"
                    : options.PumpFadeShort.Enabled
                    ? "PumpFadeShort"
                    : options.TrendPullback.Enabled
                        ? "TrendPullbackLong"
                        : options.TrendBreakout.Enabled
                            ? (options.TrendBreakout.SignalBarMinutes >= 240 ? "Donchian4hLong" : "TrendBreakoutLong")
                            : "FlowPressureLong",
                baselineMode,
                closedCandlesOnly = true,
                scoreIsGate = false,
                oiIsGate = false,
                structureBreakRequired = cfg.RequireStructureBreak,
                feeBpsRoundTrip = cfg.FeeBpsRoundTrip,
                slippageBps = cfg.SlippageBpsLowLiquidity,
                tpR = ResolveTpR(options),
                timeStopMinutes = ResolveHoldMinutes(options),
                maxOpen,
                dailyLossLimitPct = cfg.DailyLossLimitPct,
                maxChaseR = cfg.MaxChaseR,
                windowPf = new { w1 = pfW1, w2 = pfW2, w3 = pfW3 },
                acceptance,
                monthly,
                exitRule = noHardStop
                    ? (pyramidMode
                        ? $"TP1 or time-stop · no SL · +{addFrac * 100m:0.#}% adverse = 2nd short (adds={pyramidAdds})"
                        : "TP1 or time-stop · no SL · no pyramid")
                    : "TP1 or SL or time-stop (no BE)",
                pyramidAdds,
                cooldownMinutes = ResolveCooldownMinutes(options),
                note = string.IsNullOrWhiteSpace(variant)
                    ? "Attempt 5 protocol — closed bars only; score/OI not gates; tested==live."
                    : $"Swing-long bakeoff variant {variant} — closed bars only; live disabled until approval."
            }
        };
    }

    private static List<object> BuildMonthlyBreakdown(
        List<BacktestTradeDto> trades,
        decimal startEquity,
        DateTimeOffset periodStart,
        DateTimeOffset periodEnd)
    {
        var ordered = trades
            .Select(t =>
            {
                DateTimeOffset.TryParse(t.ExitTime, CultureInfo.InvariantCulture, DateTimeStyles.RoundtripKind, out var xt);
                return (t, xt);
            })
            .Where(x => x.xt != default)
            .OrderBy(x => x.xt)
            .ToList();

        var cursor = startEquity;
        var byMonth = new Dictionary<(int Y, int M), (decimal StartEq, decimal EndEq, List<BacktestTradeDto> Rows)>();

        // Seed empty months across the window so the table is continuous.
        var probe = new DateTimeOffset(periodStart.Year, periodStart.Month, 1, 0, 0, 0, TimeSpan.Zero);
        var endMonth = new DateTimeOffset(periodEnd.Year, periodEnd.Month, 1, 0, 0, 0, TimeSpan.Zero);
        while (probe <= endMonth)
        {
            byMonth[(probe.Year, probe.Month)] = (startEquity, startEquity, []);
            probe = probe.AddMonths(1);
        }

        foreach (var (t, xt) in ordered)
        {
            var key = (xt.Year, xt.Month);
            if (!byMonth.TryGetValue(key, out var bucket))
            {
                bucket = (cursor, cursor, []);
            }

            if (bucket.Rows.Count == 0)
            {
                bucket.StartEq = cursor;
            }

            cursor += t.Pnl;
            bucket.Rows.Add(t);
            bucket.EndEq = cursor;
            byMonth[key] = bucket;
        }

        // Forward equity for empty months after activity.
        decimal running = startEquity;
        var rows = new List<object>();
        foreach (var key in byMonth.Keys.OrderBy(k => k.Y).ThenBy(k => k.M))
        {
            var b = byMonth[key];
            if (b.Rows.Count == 0)
            {
                b.StartEq = running;
                b.EndEq = running;
            }
            else
            {
                running = b.EndEq;
            }

            var wins = b.Rows.Count(x => x.Pnl > 0);
            var grossW = b.Rows.Where(x => x.Pnl > 0).Sum(x => x.Pnl);
            var grossL = Math.Abs(b.Rows.Where(x => x.Pnl <= 0).Sum(x => x.Pnl));
            var monthPf = grossL > 0 ? grossW / grossL : (grossW > 0 ? 99m : 0m);
            var pnl = b.EndEq - b.StartEq;
            var growth = b.StartEq > 0 ? (b.EndEq / b.StartEq - 1m) * 100m : 0m;
            rows.Add(new
            {
                month = $"{key.Y:D4}-{key.M:D2}",
                trades = b.Rows.Count,
                wins,
                wr = b.Rows.Count == 0 ? 0m : wins * 100m / b.Rows.Count,
                pf = monthPf,
                pnl,
                growthPct = growth,
                startEquity = b.StartEq,
                endEquity = b.EndEq,
                tp = b.Rows.Count(x => x.Reason.StartsWith("TP", StringComparison.OrdinalIgnoreCase)),
                sl = b.Rows.Count(x => x.Reason.StartsWith("SL", StringComparison.OrdinalIgnoreCase)),
                eod = b.Rows.Count(x => x.Reason.Equals("EOD", StringComparison.OrdinalIgnoreCase))
            });
        }

        return rows;
    }

    private async Task<List<string>> PickSymbolsAsync(int limit, CancellationToken ct)
    {
        var radar = _radar.CurrentValue.Universe;
        var exclude = new HashSet<string>(Exclude, StringComparer.OrdinalIgnoreCase);
        foreach (var x in radar.ExcludeSymbols)
        {
            exclude.Add(x);
        }

        // 1) Prefer candle-cache subset / frozen JSON (no Binance during banned IP).
        var fromCacheUniverse = TryLoadUniverseJsonFile("universe_symbols_cached.json", exclude: null);
        if (fromCacheUniverse.Count > 0)
        {
            SetProgress($"Universe from candle cache: {fromCacheUniverse.Count} symbols", phase: "universe", percent: 2);
            if (limit <= 0 || limit >= fromCacheUniverse.Count)
            {
                return fromCacheUniverse;
            }

            return fromCacheUniverse.Take(limit).ToList();
        }

        var fromJson = TryLoadUniverseJsonFile("universe_symbols.json", exclude);
        if (fromJson.Count > 0)
        {
            SetProgress($"Universe from JSON: {fromJson.Count} symbols", phase: "universe", percent: 2);
            if (limit <= 0 || limit >= fromJson.Count)
            {
                return fromJson;
            }

            return fromJson.Take(limit).ToList();
        }

        // 2) Prefer local Radar universe (already IncludeAll).
        try
        {
            using var scope = _scopeFactory.CreateScope();
            var db = scope.ServiceProvider.GetRequiredService<RadarDbContext>();
            var local = await db.SymbolUniverse
                .AsNoTracking()
                .Where(x => x.IsTradable)
                .OrderByDescending(x => x.QuoteVolume24h)
                .Select(x => new { x.Symbol, x.QuoteVolume24h })
                .ToListAsync(ct);

            var rankedLocal = local
                .Where(x => !exclude.Contains(x.Symbol))
                .Select(x => x.Symbol)
                .ToList();

            if (rankedLocal.Count > 0)
            {
                SetProgress($"Universe from DB: {rankedLocal.Count} tradable", phase: "universe", percent: 2);
                if (limit <= 0 || limit >= rankedLocal.Count)
                {
                    return rankedLocal;
                }

                return rankedLocal.Take(limit).ToList();
            }
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Local universe read failed — falling back to Binance");
        }

        var info = await _binance.GetUsdtPerpetualsAsync(ct);
        var tickers = await _binance.Get24hTickersAsync(ct);
        var vol = tickers.ToDictionary(
            t => t.Symbol,
            t => decimal.TryParse(t.QuoteVolume, NumberStyles.Any, CultureInfo.InvariantCulture, out var v) ? v : 0m,
            StringComparer.OrdinalIgnoreCase);

        // Full universe (limit <= 0): every USDT-M perpetual not excluded.
        var ranked = info
            .Where(s => !exclude.Contains(s.Symbol))
            .Select(s => new { s.Symbol, Vol = vol.GetValueOrDefault(s.Symbol) })
            .OrderByDescending(x => x.Vol)
            .Select(x => x.Symbol)
            .ToList();

        if (limit <= 0 || limit >= ranked.Count)
        {
            return ranked;
        }

        return ranked.Take(limit).ToList();
    }

    private static List<string> TryLoadUniverseJsonFile(string fileName, HashSet<string>? exclude)
    {
        try
        {
            var path = Path.Combine(ArtifactsDir(), fileName);
            if (!File.Exists(path))
            {
                return [];
            }

            using var doc = JsonDocument.Parse(File.ReadAllText(path));
            var root = doc.RootElement;
            if (!root.TryGetProperty("symbols", out var arr) || arr.ValueKind != JsonValueKind.Array)
            {
                return [];
            }

            return arr.EnumerateArray()
                .Select(x => x.GetString() ?? "")
                .Where(s => s.Length > 0 && (exclude is null || !exclude.Contains(s)))
                .Distinct(StringComparer.OrdinalIgnoreCase)
                .ToList();
        }
        catch
        {
            return [];
        }
    }

    private static string? ReadAcceptance(BacktestResultDto result)
    {
        try
        {
            var json = JsonSerializer.Serialize(result.Assumptions);
            using var doc = JsonDocument.Parse(json);
            if (doc.RootElement.TryGetProperty("acceptance", out var acc))
            {
                return acc.GetString();
            }
        }
        catch
        {
            // ignore
        }

        return null;
    }

    private static RadarOptions CloneOptions(RadarOptions source, BacktestRunRequest request)
    {
        var json = JsonSerializer.Serialize(source);
        var clone = JsonSerializer.Deserialize<RadarOptions>(json) ?? new RadarOptions();
        if (request.VolumeRatio1mMin is { } v1) clone.Detection.VolumeRatio1mMin = v1;
        if (request.VolumeRatio5mMin is { } v5) clone.Detection.VolumeRatio5mMin = v5;
        if (request.TakerBuyRatioLongMin is { } tl) clone.Detection.TakerBuyRatioLongMin = tl;
        if (request.TakerBuyRatioShortMax is { } ts) clone.Detection.TakerBuyRatioShortMax = ts;
        if (request.OpenInterestChange5mMin is { } oi) clone.Detection.OpenInterestChange5mMin = oi;
        if (request.TradeCountRatioMin is { } tc) clone.Detection.TradeCountRatioMin = tc;
        if (request.MinScoreToAlert is { } ms) clone.Alerts.MinScoreToAlert = ms;
        if (request.TimeStopMinutes is { } tm) clone.Risk.TimeStopMinutes = tm;
        if (request.RiskPercentPerTrade is { } rp) clone.Risk.RiskPercentPerTrade = rp;
        if (request.Leverage is { } lev) clone.Risk.DefaultLeverage = lev;

        // Disable all strategies first; variant (or legacy) re-enables one.
        clone.FlowPressure.Enabled = false;
        clone.TrendBreakout.Enabled = false;
        clone.TrendPullback.Enabled = false;
        clone.RangeMeanReversion.Enabled = false;
        clone.FailedRallyShort.Enabled = false;
        clone.CascadeFlushShort.Enabled = false;
        clone.CrowdedFadeShort.Enabled = false;
        clone.ScalpMomentum.Enabled = false;
        clone.PumpFadeShort.Enabled = false;
        clone.PumpChaseLong.Enabled = false;
        clone.Ma7BounceLong.Enabled = false;
        clone.FibBounceShort.Enabled = false;
        clone.FibDumpLong.Enabled = false;
        clone.VolumeProfileFade.Enabled = false;

        var variant = (request.Variant ?? "").Trim().ToUpperInvariant();
        switch (variant)
        {
            case "A": // TrendPullback long · 3d · 2.5R
                ApplyTrendPullbackSwingLong(clone, timeStopMinutes: 3 * 24 * 60, tpR: 2.5m);
                break;
            case "B": // TrendPullback long · 5d · 3R
                ApplyTrendPullbackSwingLong(clone, timeStopMinutes: 5 * 24 * 60, tpR: 3.0m);
                break;
            case "C": // Donchian 4H long · 3d · 2.5R
                ApplyDonchian4hSwingLong(clone, timeStopMinutes: 3 * 24 * 60, tpR: 2.5m);
                break;
            case "D": // Donchian 4H long · 5d · 3R
                ApplyDonchian4hSwingLong(clone, timeStopMinutes: 5 * 24 * 60, tpR: 3.0m);
                break;
            case "P": // Pump fade short
                ApplyPumpFadeShort(clone);
                break;
            case "M": // 1h MA7 bounce on +50% daily pump
                ApplyMa7BounceLong(clone);
                break;
            case "J":
            case "JC": // Locked: PumpChase JC entry gates
                ApplyPumpChaseLong(clone, entryGate: "JC");
                break;
            case "J0":
                ApplyPumpChaseLong(clone, entryGate: "J0");
                break;
            case "JA":
                ApplyPumpChaseLong(clone, entryGate: "JA");
                break;
            case "JB":
                ApplyPumpChaseLong(clone, entryGate: "JB");
                break;
            case "JD":
                ApplyPumpChaseLong(clone, entryGate: "JD");
                break;
            case "F": // Fib bounce short after dump
                ApplyFibBounceShort(clone);
                break;
            case "H": // Pump + Fib failed-bounce short
                ApplyPumpFibFadeShort(clone);
                break;
            case "L": // Fib dump long → TP 0.618
                ApplyFibDumpLong(clone);
                break;
            case "V": // Volume Profile soft combo (current live candidate)
            case "V10":
                ApplyVolumeProfileFade(clone, "soft");
                break;
            case "V0":
                ApplyVolumeProfileFade(clone, "base");
                break;
            case "V1":
                ApplyVolumeProfileFade(clone, "va");
                break;
            case "V2":
                ApplyVolumeProfileFade(clone, "candle");
                break;
            case "V3":
                ApplyVolumeProfileFade(clone, "rr");
                break;
            case "V4":
                ApplyVolumeProfileFade(clone, "adx");
                break;
            case "V5":
                ApplyVolumeProfileFade(clone, "vol");
                break;
            case "V6":
                ApplyVolumeProfileFade(clone, "ema");
                break;
            case "V7":
                ApplyVolumeProfileFade(clone, "rsi");
                break;
            case "V8":
                ApplyVolumeProfileFade(clone, "macd");
                break;
            case "V9":
                ApplyVolumeProfileFade(clone, "di");
                break;
            default:
                // Legacy attempt-5 path: restore FlowPressure from serialized source.
                clone.FlowPressure = JsonSerializer.Deserialize<FlowPressureOptions>(
                    JsonSerializer.Serialize(source.FlowPressure)) ?? new FlowPressureOptions();
                if (request.TimeStopMinutes is { } tsFp)
                {
                    clone.FlowPressure.TimeStopMinutes = tsFp;
                }

                break;
        }

        if (request.SlippageBps is { } slip)
        {
            clone.FlowPressure.SlippageBpsHighLiquidity = slip;
            clone.FlowPressure.SlippageBpsLowLiquidity = slip;
        }

        if (request.TimeStopMinutes is { } tsRisk)
        {
            clone.Risk.TimeStopMinutes = tsRisk;
        }

        return clone;
    }

    private static void MirrorSwingRisk(RadarOptions clone, int timeStopMinutes, decimal tpR)
    {
        clone.ScalpMomentum.Enabled = false;
        clone.FlowPressure.Enabled = false;
        clone.FlowPressure.FeeBpsRoundTrip = 8m;
        clone.FlowPressure.SlippageBpsHighLiquidity = 20m;
        clone.FlowPressure.SlippageBpsLowLiquidity = 20m;
        clone.FlowPressure.MaxOpenPositions = 2;
        clone.FlowPressure.DailyLossLimitPct = 1.0m;
        clone.FlowPressure.MaxChaseR = 0.35m;
        clone.FlowPressure.BtcCrash5mPercent = 1.0m;
        clone.FlowPressure.BtcKill5mPercent = 1.0m;
        clone.FlowPressure.TimeStopMinutes = timeStopMinutes;
        clone.FlowPressure.Tp1RMultiple = tpR;
        clone.Risk.TimeStopMinutes = timeStopMinutes;
    }

    private static void ApplyTrendPullbackSwingLong(RadarOptions clone, int timeStopMinutes, decimal tpR)
    {
        MirrorSwingRisk(clone, timeStopMinutes, tpR);
        clone.TrendPullback.Enabled = true;
        clone.TrendPullback.EnableLong = true;
        clone.TrendPullback.EnableShort = false;
        clone.TrendPullback.TimeStopMinutes = timeStopMinutes;
        clone.TrendPullback.Tp1RMultiple = tpR;
        clone.TrendPullback.Tp2RMultiple = tpR;
        clone.TrendPullback.Tp3RMultiple = tpR;
        clone.TrendPullback.AtrStopMultiplier = 2.5m;
        clone.TrendPullback.StopPercent = 3.0m;
        clone.TrendPullback.MaxDistanceToEmaPercent = 1.20m;
        clone.TrendPullback.RsiLongMin = 38m;
        clone.TrendPullback.RsiLongMax = 58m;
        clone.TrendPullback.TakerBuyRatioLongMin = 45m;
        clone.TrendPullback.RejectDonchianBreakout = true;
        clone.TrendPullback.Require1hTrend = true;
        clone.TrendPullback.MinScore = 0;
        clone.TrendPullback.CooldownMinutes = Math.Max(360, timeStopMinutes / 4);
        // Soft volume gate for cache BT (no real 24h ticker).
        clone.TrendPullback.MinQuoteVolume24h = 0m;
    }

    private static void ApplyPumpFibFadeShort(RadarOptions clone)
    {
        ApplyFibBounceShort(clone);
        // Looser gates for more samples: still requires a prior pump, then failed bounce fade.
        clone.FibBounceShort.SwingLookback15m = 384; // ~4d of 15m
        clone.FibBounceShort.RequirePriorPumpPercent = 50m;
        clone.FibBounceShort.MinImpulsePercent = 8m;
        clone.FibBounceShort.EntryFibMin = 0.45m;
        clone.FibBounceShort.EntryFibMax = 0.786m;
        clone.FibBounceShort.MaxBounceFib = 0.95m;
        clone.FibBounceShort.FailFibLevel = 0.50m; // easier fail vs 0.382
        clone.FibBounceShort.MinRewardRisk = 1.3m;
        clone.FibBounceShort.MinDumpBearishRatio = 0.33m;
        clone.FibBounceShort.TakeProfitExtension = 1.272m;
        clone.FibBounceShort.MinBarsAfterLow15m = 2;
        clone.FibBounceShort.MaxBarsAfterLow15m = 48;
        clone.FibBounceShort.RequireBearishReject = false;
        clone.FibBounceShort.MaxTakerBuyRatioPercent = 0m; // off
        clone.FibBounceShort.MaxBounceVolumeVsDump = 0m; // off
        clone.FibBounceShort.CooldownMinutes = 12 * 60;
    }

    private static void ApplyFibDumpLong(RadarOptions clone)
    {
        var hold = 2 * 24 * 60;
        MirrorSwingRisk(clone, hold, tpR: 2.5m);
        clone.FibDumpLong.Enabled = true;
        clone.FibDumpLong.MinImpulsePercent = 15m;
        clone.FibDumpLong.SwingLookback15m = 64;
        clone.FibDumpLong.EntryFibMax = 0.236m;
        clone.FibDumpLong.TakeProfitFib = 0.618m;
        clone.FibDumpLong.StopBufferPercent = 0.4m;
        clone.FibDumpLong.RequireBullishReject = true;
        clone.FibDumpLong.MinBarsAfterLow15m = 1;
        clone.FibDumpLong.MaxBarsAfterLow15m = 12;
        clone.FibDumpLong.MaxDumpTakerBuyPercent = 45m;
        clone.FibDumpLong.TimeStopMinutes = hold;
        clone.FibDumpLong.CooldownMinutes = 18 * 60;
        clone.FibDumpLong.MinScore = 0;
        clone.FibDumpLong.MinQuoteVolume24h = 0m;
        clone.FlowPressure.MaxOpenPositions = 4;
        clone.FlowPressure.DailyLossLimitPct = 2.5m;
        clone.FlowPressure.BtcKill5mPercent = 999m;
        clone.FlowPressure.BtcCrash5mPercent = 999m;
    }

    private static void ApplyFibBounceShort(RadarOptions clone)
    {
        var hold = 2 * 24 * 60;
        MirrorSwingRisk(clone, hold, tpR: 1.8m);
        clone.FibBounceShort.Enabled = true;
        // v5: stronger fail (close < 0.382) + wider TP 1.272 so winners pay for losers.
        clone.FibBounceShort.MinImpulsePercent = 20m;
        clone.FibBounceShort.SwingLookback15m = 72;
        clone.FibBounceShort.EntryFibMin = 0.55m;           // pocket that must be tagged
        clone.FibBounceShort.EntryFibMax = 0.70m;
        clone.FibBounceShort.StopFibLevel = 1.0m;
        clone.FibBounceShort.StopBufferPercent = 0.30m;     // stop = bounce-high + buffer
        clone.FibBounceShort.TakeProfitExtension = 1.272m;
        clone.FibBounceShort.RequireBearishReject = true;
        clone.FibBounceShort.RequireWickReject = false;
        clone.FibBounceShort.MinBarsAfterLow15m = 4;
        clone.FibBounceShort.MaxBarsAfterLow15m = 28;
        clone.FibBounceShort.MaxTakerBuyRatioPercent = 50m;
        clone.FibBounceShort.MaxBounceVolumeVsDump = 0.95m;
        clone.FibBounceShort.MaxBounceFib = 0.90m;
        clone.FibBounceShort.TimeStopMinutes = hold;
        clone.FibBounceShort.CooldownMinutes = 18 * 60;
        clone.FibBounceShort.MinScore = 0;
        clone.FibBounceShort.MinQuoteVolume24h = 0m;
        clone.FlowPressure.MaxOpenPositions = 4;
        clone.FlowPressure.DailyLossLimitPct = 2.5m;
        clone.FlowPressure.BtcKill5mPercent = 999m;
        clone.FlowPressure.BtcCrash5mPercent = 999m;
    }

    private static void ApplyVolumeProfileFade(RadarOptions clone, string gate = "soft")
    {
        var hold = 18 * 60;
        MirrorSwingRisk(clone, timeStopMinutes: hold, tpR: 1.3m);
        clone.Risk.TimeStopMinutes = hold;
        clone.VolumeProfileFade.Enabled = true;
        clone.VolumeProfileFade.ProfileHours = 24;
        clone.VolumeProfileFade.ProfileBins = 40;
        clone.VolumeProfileFade.StopBufferPercent = 1.0m;
        // Bare VP defaults — ablation enables one gate at a time.
        clone.VolumeProfileFade.MinVaWidthPercent = 0.1m;
        clone.VolumeProfileFade.MaxVaWidthPercent = 100m;
        clone.VolumeProfileFade.RequireRejectCandle = false;
        clone.VolumeProfileFade.MinRewardRisk = 0.3m;
        clone.VolumeProfileFade.RequireIndicatorConfluence = false;
        clone.VolumeProfileFade.IndicatorGate = "None";
        clone.VolumeProfileFade.MinAdx = 18m;
        clone.VolumeProfileFade.MinVolumeVsMa = 0.9m;
        clone.VolumeProfileFade.TimeStopMinutes = hold;
        clone.VolumeProfileFade.CooldownMinutes = 8 * 60;
        clone.VolumeProfileFade.MinScore = 0;
        clone.VolumeProfileFade.MinQuoteVolume24h = 0m;
        clone.FlowPressure.MaxOpenPositions = 4;
        clone.FlowPressure.DailyLossLimitPct = 2.0m;
        clone.FlowPressure.BtcKill5mPercent = 999m;
        clone.FlowPressure.BtcCrash5mPercent = 999m;

        switch ((gate ?? "soft").Trim().ToLowerInvariant())
        {
            case "base":
                break;
            case "va":
                clone.VolumeProfileFade.MinVaWidthPercent = 1.2m;
                clone.VolumeProfileFade.MaxVaWidthPercent = 20m;
                break;
            case "candle":
                clone.VolumeProfileFade.RequireRejectCandle = true;
                break;
            case "rr":
                clone.VolumeProfileFade.MinRewardRisk = 0.9m;
                break;
            case "adx":
                clone.VolumeProfileFade.RequireIndicatorConfluence = true;
                clone.VolumeProfileFade.IndicatorGate = "Adx";
                break;
            case "vol":
                clone.VolumeProfileFade.RequireIndicatorConfluence = true;
                clone.VolumeProfileFade.IndicatorGate = "Vol";
                break;
            case "ema":
                clone.VolumeProfileFade.RequireIndicatorConfluence = true;
                clone.VolumeProfileFade.IndicatorGate = "Ema";
                break;
            case "rsi":
                clone.VolumeProfileFade.RequireIndicatorConfluence = true;
                clone.VolumeProfileFade.IndicatorGate = "Rsi";
                break;
            case "macd":
                clone.VolumeProfileFade.RequireIndicatorConfluence = true;
                clone.VolumeProfileFade.IndicatorGate = "Macd";
                break;
            case "di":
                clone.VolumeProfileFade.RequireIndicatorConfluence = true;
                clone.VolumeProfileFade.IndicatorGate = "Di";
                break;
            default: // soft combo
                clone.VolumeProfileFade.MinVaWidthPercent = 1.2m;
                clone.VolumeProfileFade.MaxVaWidthPercent = 20m;
                clone.VolumeProfileFade.RequireRejectCandle = true;
                clone.VolumeProfileFade.MinRewardRisk = 0.9m;
                clone.VolumeProfileFade.RequireIndicatorConfluence = true;
                clone.VolumeProfileFade.IndicatorGate = "Soft";
                break;
        }
    }

    private static void ApplyMa7BounceLong(RadarOptions clone)
    {
        MirrorSwingRisk(clone, timeStopMinutes: 14 * 24 * 60, tpR: 1.0m);
        clone.Risk.TimeStopMinutes = 0;
        clone.Ma7BounceLong.Enabled = true;
        clone.Ma7BounceLong.MinPump24hPercent = 20m;
        clone.Ma7BounceLong.MaFastPeriod = 7;
        clone.Ma7BounceLong.MaSlowPeriod = 25;
        clone.Ma7BounceLong.StopCloseMinutes = 60;
        clone.Ma7BounceLong.StopMaPeriod = 7;
        clone.Ma7BounceLong.StopBufferPercent = 1.5m;
        clone.Ma7BounceLong.TpRMultiple = 1.8m;
        clone.Ma7BounceLong.BreakevenAtR = 0m;
        clone.Ma7BounceLong.MinStopDistancePercent = 0.8m;
        clone.Ma7BounceLong.MaxMa7PiercePercent = 0m;
        clone.Ma7BounceLong.RequirePriorGreenHour = true;
        clone.Ma7BounceLong.PriorGreenHours = 3;
        clone.Ma7BounceLong.RequireEntryAboveMa7 = false;
        clone.Ma7BounceLong.TimeStopMinutes = 0;
        clone.Ma7BounceLong.CooldownMinutes = 6 * 60;
        clone.Ma7BounceLong.MinScore = 0;
        clone.Ma7BounceLong.MinQuoteVolume24h = 0m;
        clone.FlowPressure.MaxOpenPositions = 6;
        clone.FlowPressure.DailyLossLimitPct = 10.0m;
        clone.FlowPressure.MaxChaseR = 0.5m;
        clone.FlowPressure.BtcKill5mPercent = 999m;
        clone.FlowPressure.BtcCrash5mPercent = 999m;
    }

    private static void ApplyPumpChaseLong(RadarOptions clone, string entryGate = "JC")
    {
        // +30%/24h → long · hard SL −30% · TP1 +20%½ · TP2 +50% · default entry gates = JC.
        MirrorSwingRisk(clone, timeStopMinutes: 14 * 24 * 60, tpR: 1.0m);
        clone.Risk.TimeStopMinutes = 0;
        clone.PumpChaseLong.Enabled = true;
        clone.PumpChaseLong.MinPump24hPercent = 30m;
        clone.PumpChaseLong.StopPctOfPrice = 0.30m;
        clone.PumpChaseLong.StopStepPercent = 0m;
        clone.PumpChaseLong.StopScaleOutFraction = 0m;
        clone.PumpChaseLong.TakeProfit1PctOfPrice = 0.20m;
        clone.PumpChaseLong.TakeProfit2PctOfPrice = 0.50m;
        clone.PumpChaseLong.Tp1ScaleOutFraction = 0.5m;
        clone.PumpChaseLong.TimeStopMinutes = 0;
        clone.PumpChaseLong.CooldownMinutes = 24 * 60;
        clone.PumpChaseLong.MinScore = 0;
        clone.PumpChaseLong.MinQuoteVolume24h = 0m;
        clone.PumpChaseLong.MaxPump24hPercent = 0m;
        clone.PumpChaseLong.MaxPullbackFromPeakPercent = 0m;
        clone.PumpChaseLong.RequireContinuation = false;
        clone.PumpChaseLong.ContinuationLookbackMinutes = 4 * 60;
        clone.PumpChaseLong.MinHistoryDays = 0;
        switch ((entryGate ?? "J0").Trim().ToUpperInvariant())
        {
            case "JD":
                clone.PumpChaseLong.MinHistoryDays = 60;
                goto case "JC";
            case "JC":
                clone.PumpChaseLong.MaxPullbackFromPeakPercent = 12m;
                clone.PumpChaseLong.RequireContinuation = true;
                // 0 = continuation window sized from min(SL%, TP1%), not fixed hours.
                clone.PumpChaseLong.ContinuationLookbackMinutes = 0;
                goto case "JB";
            case "JB":
                clone.PumpChaseLong.MaxPump24hPercent = 70m;
                goto case "JA";
            case "JA":
                clone.PumpChaseLong.MinQuoteVolume24h = 20_000_000m;
                break;
        }

        clone.FlowPressure.MaxOpenPositions = 6;
        clone.FlowPressure.DailyLossLimitPct = 10.0m;
        clone.FlowPressure.MaxChaseR = 0.5m;
        clone.FlowPressure.BtcKill5mPercent = 999m;
        clone.FlowPressure.BtcCrash5mPercent = 999m;
    }

    private static void ApplyPumpFadeShort(RadarOptions clone)
    {
        // 0 = no TIME exit; hold until TP / EOD only.
        var hold = 0;
        MirrorSwingRisk(clone, timeStopMinutes: 14 * 24 * 60, tpR: 0.5m); // risk defaults only
        clone.Risk.TimeStopMinutes = 0;
        clone.PumpFadeShort.Enabled = true;
        // Immediate short at +100%/24h (no cool). Pyramid add at +50%. TP −70%. No hard SL.
        clone.PumpFadeShort.MinPump24hPercent = 100m;
        clone.PumpFadeShort.RequirePumpExhaustion = false;
        clone.PumpFadeShort.ExhaustionBars15m = 4;
        clone.PumpFadeShort.MinPullbackFromPeakPercent = 0m;
        clone.PumpFadeShort.MaxPullback15mPercent = 999m;
        clone.PumpFadeShort.MinConsecutiveBearish15m = 0;
        clone.PumpFadeShort.MaxChange1hPercent = 999m;
        clone.PumpFadeShort.MaxTakerBuyRatioPercent = 0m;
        clone.PumpFadeShort.MaxRecentVolumeVsPrior = 0m;
        clone.PumpFadeShort.MaxArmedBars15m = 48;
        clone.PumpFadeShort.EntryMaPeriod15m = 0;
        clone.PumpFadeShort.RequireMaCrossUnder = false;
        clone.PumpFadeShort.StopPctOfPrice = 0.50m; // +50% adverse → 2nd short
        clone.PumpFadeShort.TakeProfitPctOfPrice = 0.70m;
        clone.PumpFadeShort.NoHardStop = true;
        clone.PumpFadeShort.PyramidInsteadOfStop = true;
        clone.PumpFadeShort.MaxPyramidAdds = 1;
        clone.PumpFadeShort.ReentryMinRiseAfterStopPct = 0m;
        clone.PumpFadeShort.TimeStopMinutes = hold;
        clone.PumpFadeShort.TakeAnyProfitAfterMinutes = 0; // off
        clone.PumpFadeShort.CooldownMinutes = 24 * 60;
        clone.PumpFadeShort.MinScore = 0;
        clone.PumpFadeShort.MinQuoteVolume24h = 0m;
        clone.FlowPressure.MaxOpenPositions = 8;
        clone.FlowPressure.DailyLossLimitPct = 10.0m;
        clone.FlowPressure.MaxChaseR = 0.5m;
        clone.FlowPressure.BtcKill5mPercent = 999m;
        clone.FlowPressure.BtcCrash5mPercent = 999m;
    }

    private static void ApplyDonchian4hSwingLong(RadarOptions clone, int timeStopMinutes, decimal tpR)
    {
        MirrorSwingRisk(clone, timeStopMinutes, tpR);
        clone.TrendBreakout.Enabled = true;
        clone.TrendBreakout.EnableLong = true;
        clone.TrendBreakout.EnableShort = false;
        clone.TrendBreakout.SignalInterval = "4h";
        clone.TrendBreakout.SignalBarMinutes = 240;
        clone.TrendBreakout.DonchianPeriod = 20;
        clone.TrendBreakout.TrendSmaPeriod = 20;
        clone.TrendBreakout.TrendSma1hPeriod = 20; // daily SMA filter when barsHigher=1d
        clone.TrendBreakout.MinVolumeRatio15m = 1.0m;
        clone.TrendBreakout.RequireTrendFilter = true;
        clone.TrendBreakout.MaxExtensionFromBreakoutPercent = 4.0m;
        clone.TrendBreakout.TimeStopMinutes = timeStopMinutes;
        clone.TrendBreakout.Tp1RMultiple = tpR;
        clone.TrendBreakout.Tp2RMultiple = tpR;
        clone.TrendBreakout.Tp3RMultiple = tpR;
        clone.TrendBreakout.AtrStopMultiplier = 2.5m;
        clone.TrendBreakout.StopPercent = 3.5m;
        clone.TrendBreakout.MinScore = 0;
        clone.TrendBreakout.CooldownMinutes = Math.Max(360, timeStopMinutes / 4);
        clone.TrendBreakout.MinQuoteVolume24h = 0m;
    }

    private void SetProgress(
        string message,
        string? phase = null,
        int? percent = null,
        int? done = null,
        int? total = null,
        int? loadedCount = null,
        int? signals = null)
    {
        lock (_gate)
        {
            _status.Progress = message;
            if (phase is not null) _status.Phase = phase;
            if (percent is not null) _status.Percent = Math.Clamp(percent.Value, 0, 100);
            if (done is not null) _status.SymbolsDone = done.Value;
            if (total is not null) _status.SymbolsTotal = total.Value;
            if (loadedCount is not null) _status.SymbolsLoaded = loadedCount.Value;
            if (signals is not null) _status.SignalsFound = signals.Value;
            _status.ElapsedSeconds = ElapsedLocked();
            PushLogLocked(message);
            _status.Log = _log.ToList();
        }
    }

    private double ElapsedLocked()
    {
        if (_status.StartedAt is null)
        {
            return 0;
        }

        var end = _status.FinishedAt ?? DateTimeOffset.UtcNow;
        return Math.Max(0, (end - _status.StartedAt.Value).TotalSeconds);
    }

    private void PushLogLocked(string message)
    {
        var line = $"{DateTimeOffset.UtcNow:HH:mm:ss}  {message}";
        _log.Add(line);
        while (_log.Count > 40)
        {
            _log.RemoveAt(0);
        }
    }

    private static int IntervalMinutes(string interval) => interval switch
    {
        "1m" => 1,
        "3m" => 3,
        "5m" => 5,
        "15m" => 15,
        _ => 5
    };

    private static string ArtifactsDir()
    {
        var root = Path.GetFullPath(Path.Combine(AppContext.BaseDirectory, "..", "..", "..", "..", ".."));
        var dir = Path.Combine(root, "artifacts", "backtests");
        Directory.CreateDirectory(dir);
        return dir;
    }

    private static void SaveLatest(BacktestResultDto result)
    {
        try
        {
            var path = Path.Combine(ArtifactsDir(), "latest_web.json");
            File.WriteAllText(path, JsonSerializer.Serialize(result, JsonWrite));
        }
        catch
        {
            // best-effort
        }
    }

    private static BacktestResultDto? TryLoadLatest()
    {
        try
        {
            var path = Path.Combine(ArtifactsDir(), "latest_web.json");
            if (!File.Exists(path))
            {
                // fall back to python artifact if present
                var alt = Directory.GetFiles(ArtifactsDir(), "backtest_*_5m.json")
                    .OrderByDescending(File.GetLastWriteTimeUtc)
                    .FirstOrDefault();
                if (alt is null)
                {
                    return null;
                }

                path = alt;
            }

            var json = File.ReadAllText(path);
            using var doc = JsonDocument.Parse(json);
            var root = doc.RootElement;
            return new BacktestResultDto
            {
                StartEquity = GetDec(root, "startEquity", "start_equity"),
                EndEquity = GetDec(root, "endEquity", "end_equity"),
                GrowthPct = GetDec(root, "growthPct", "growth_pct"),
                MaxDrawdownPct = GetDec(root, "maxDrawdownPct", "max_drawdown_pct"),
                Trades = (int)GetDec(root, "trades"),
                Wins = (int)GetDec(root, "wins"),
                Losses = (int)GetDec(root, "losses"),
                WinRatePct = GetDec(root, "winRatePct", "win_rate_pct"),
                ProfitFactor = GetDec(root, "profitFactor", "profit_factor"),
                AvgR = GetDec(root, "avgR", "avg_r"),
                AvgPnl = GetDec(root, "avgPnl", "avg_pnl"),
                LongTrades = (int)GetDec(root, "longTrades", "long_trades"),
                ShortTrades = (int)GetDec(root, "shortTrades", "short_trades"),
                Leverage = GetDec(root, "leverage"),
                RiskPct = GetDec(root, "riskPct", "risk_pct"),
                PeriodStart = GetStr(root, "periodStart", "period_start"),
                PeriodEnd = GetStr(root, "periodEnd", "period_end"),
                Interval = GetStr(root, "interval") is { Length: > 0 } i ? i : "5m",
                SymbolsTested = root.TryGetProperty("symbolsTested", out var st) || root.TryGetProperty("symbols_tested", out st)
                    ? st.EnumerateArray().Select(x => x.GetString() ?? "").Where(x => x.Length > 0).ToList()
                    : [],
                TradeList = [],
                Assumptions = root.TryGetProperty("assumptions", out var a) ? a.Clone() : new { }
            };
        }
        catch
        {
            return null;
        }
    }

    private static decimal GetDec(JsonElement root, params string[] names)
    {
        foreach (var name in names)
        {
            if (root.TryGetProperty(name, out var p) && p.TryGetDecimal(out var d))
            {
                return d;
            }
        }

        return 0;
    }

    private static string GetStr(JsonElement root, params string[] names)
    {
        foreach (var name in names)
        {
            if (root.TryGetProperty(name, out var p))
            {
                return p.GetString() ?? "";
            }
        }

        return "";
    }

    private static BacktestStatusDto CloneStatus(BacktestStatusDto s) => new()
    {
        State = s.State,
        Progress = s.Progress,
        Phase = s.Phase,
        Error = s.Error,
        StartedAt = s.StartedAt,
        FinishedAt = s.FinishedAt,
        ElapsedSeconds = s.ElapsedSeconds,
        Percent = s.Percent,
        SymbolsTotal = s.SymbolsTotal,
        SymbolsDone = s.SymbolsDone,
        SymbolsLoaded = s.SymbolsLoaded,
        SignalsFound = s.SignalsFound,
        Interval = s.Interval,
        Days = s.Days,
        Log = s.Log?.ToList() ?? [],
        Result = s.Result
    };

    private sealed class RawSignal
    {
        public string Symbol { get; set; } = "";
        public SignalSide Side { get; set; }
        public int Score { get; set; }
        public int EntryIdx { get; set; }
        public DateTimeOffset EntryTime { get; set; }
        public decimal Entry { get; set; }
        public decimal SignalPrice { get; set; }
        public decimal StopLoss { get; set; }
        public decimal TakeProfit1 { get; set; }
        public decimal TakeProfit2 { get; set; }
    }

    private sealed class OpenPos
    {
        public string Symbol { get; set; } = "";
        public SignalSide Side { get; set; }
        public decimal Entry { get; set; }
        public decimal Stop { get; set; }
        /// <summary>Original stop at entry (for R / breakeven trigger).</summary>
        public decimal InitialStop { get; set; }
        public decimal Tp1 { get; set; }
        public decimal Tp2 { get; set; }
        public decimal Qty { get; set; }
        public decimal InitialQty { get; set; }
        public int EntryIdx { get; set; }
        public DateTimeOffset EntryTime { get; set; }
        public int Score { get; set; }
        /// <summary>When true, Stop is an add trigger (not an exit).</summary>
        public bool CanPyramid { get; set; }
        public bool NoHardStop { get; set; }
        public int PyramidAddsDone { get; set; }
        /// <summary>Fraction closed at Tp1 (0 = no scale-out).</summary>
        public decimal ScaleOutFraction { get; set; }
        public bool ScaleOutDone { get; set; }
        /// <summary>How many adverse −10% rungs already filled (0..5).</summary>
        public int StopRungsDone { get; set; }
        /// <summary>Ma7Bounce: SL already moved to entry after +BreakevenAtR.</summary>
        public bool BreakevenArmed { get; set; }
    }
}

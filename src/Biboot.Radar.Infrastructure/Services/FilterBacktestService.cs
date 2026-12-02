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
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace Biboot.Radar.Infrastructure.Services;

public sealed class BacktestRunRequest
{
    public int Days { get; set; } = 30;
    public int SymbolCount { get; set; } = 20;
    public decimal Capital { get; set; } = 1000m;
    public decimal? Leverage { get; set; }
    public string Interval { get; set; } = "5m";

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
    public object Assumptions { get; set; } = new();
}

public sealed class BacktestStatusDto
{
    public string State { get; set; } = "idle"; // idle | running | completed | failed
    public string Progress { get; set; } = string.Empty;
    public string? Error { get; set; }
    public DateTimeOffset? StartedAt { get; set; }
    public DateTimeOffset? FinishedAt { get; set; }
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
    private readonly ILogger<FilterBacktestService> _logger;
    private readonly object _gate = new();
    private readonly SignalDetectionService _detection = new();
    private CancellationTokenSource? _cts;
    private BacktestStatusDto _status = new();

    public FilterBacktestService(
        IBinanceRestClient binance,
        IOptionsMonitor<RadarOptions> radar,
        ILogger<FilterBacktestService> logger)
    {
        _binance = binance;
        _radar = radar;
        _logger = logger;
        _status.Result = TryLoadLatest();
        if (_status.Result is not null)
        {
            _status.State = "completed";
            _status.Progress = "Loaded last saved backtest";
        }
    }

    public BacktestStatusDto GetStatus()
    {
        lock (_gate)
        {
            return CloneStatus(_status);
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
            _status = new BacktestStatusDto
            {
                State = "running",
                Progress = "Starting…",
                StartedAt = DateTimeOffset.UtcNow
            };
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
                    _status.Progress = "Done";
                    _status.FinishedAt = DateTimeOffset.UtcNow;
                    _status.Result = result;
                    _status.Error = null;
                }

                SaveLatest(result);
            }
            catch (OperationCanceledException)
            {
                lock (_gate)
                {
                    _status.State = "failed";
                    _status.Error = "Cancelled";
                    _status.FinishedAt = DateTimeOffset.UtcNow;
                    _status.Progress = "Cancelled";
                }
            }
            catch (Exception ex)
            {
                _logger.LogError(ex, "Backtest failed");
                lock (_gate)
                {
                    _status.State = "failed";
                    _status.Error = ex.Message;
                    _status.FinishedAt = DateTimeOffset.UtcNow;
                    _status.Progress = "Failed";
                }
            }
        }, ct);

        message = "Backtest started";
        return true;
    }

    private async Task<BacktestResultDto> RunAsync(BacktestRunRequest request, CancellationToken ct)
    {
        var options = CloneOptions(_radar.CurrentValue, request);
        var days = Math.Clamp(request.Days, 7, 45);
        var symbolCount = Math.Clamp(request.SymbolCount, 5, 40);
        var capital = request.Capital <= 0 ? 1000m : request.Capital;
        var leverage = request.Leverage ?? options.Risk.DefaultLeverage;
        if (leverage <= 0) leverage = 3m;
        var interval = string.IsNullOrWhiteSpace(request.Interval) ? "5m" : request.Interval.Trim();
        var barMinutes = IntervalMinutes(interval);
        var cooldownBars = Math.Max(1, options.Alerts.CooldownMinutesPerSymbol / barMinutes);
        var timeStopBars = Math.Max(1, options.Risk.TimeStopMinutes / barMinutes);
        var end = DateTimeOffset.UtcNow;
        var start = end.AddDays(-days);

        SetProgress("Fetching symbol universe…");
        var symbols = await PickSymbolsAsync(symbolCount, ct);

        SetProgress("Fetching BTC market filter…");
        var btc = await _binance.GetKlinesRangeAsync("BTCUSDT", interval, start, end, ct);
        var btcByT = btc.ToDictionary(
            c => c.OpenTime,
            c => c.Open > 0 ? (c.Close - c.Open) / c.Open * 100m : 0m);

        var candlesBySym = new ConcurrentDictionary<string, IReadOnlyList<CandleBar>>(StringComparer.OrdinalIgnoreCase);
        var signals = new List<RawSignal>();
        var idx = 0;
        foreach (var symbol in symbols)
        {
            ct.ThrowIfCancellationRequested();
            idx++;
            SetProgress($"Loading {symbol} ({idx}/{symbols.Count})…");
            await Task.Delay(200, ct);
            var candles = await _binance.GetKlinesRangeAsync(symbol, interval, start, end, ct);
            if (candles.Count < 40)
            {
                continue;
            }

            await Task.Delay(150, ct);
            var oi = await _binance.GetOpenInterestHistoryAsync(symbol, "15m", start, end, ct);
            candlesBySym[symbol] = candles;
            var found = GenerateSignals(symbol, candles, oi, btcByT, options, cooldownBars);
            signals.AddRange(found);
            SetProgress($"{symbol}: {found.Count} signals · total {signals.Count}");
        }

        SetProgress($"Simulating portfolio on {signals.Count} signals…");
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
            symbols);

        return result;
    }

    private List<RawSignal> GenerateSignals(
        string symbol,
        IReadOnlyList<CandleBar> candles,
        IReadOnlyList<OpenInterestSnapshot> oi,
        IReadOnlyDictionary<DateTimeOffset, decimal> btcByT,
        RadarOptions options,
        int cooldownBars)
    {
        var list = new List<RawSignal>();
        var period = Math.Max(10, options.Detection.IndicatorSmaPeriod);
        var lastSig = -10_000;
        var step = candles.Count > 1 ? candles[1].OpenTime - candles[0].OpenTime : TimeSpan.FromMinutes(5);

        for (var i = period + 10; i < candles.Count - 2; i++)
        {
            if (i - lastSig < cooldownBars)
            {
                continue;
            }

            var window = candles.Skip(i - (period + 9)).Take(period + 10).ToList();
            var latest = window[^1];
            var oiWindow = oi.Where(x => x.CapturedAt <= latest.OpenTime)
                .TakeLast(40)
                .ToList();
            var (swingHigh, swingLow) = IndicatorCalculator.RecentSwing(window, options.Risk.SwingLookbackBars);
            var atr = IndicatorCalculator.Atr(window, 14);
            var prior = window.Count > 2 ? window.Take(window.Count - 1).TakeLast(5).ToList() : window;
            btcByT.TryGetValue(latest.OpenTime, out var btcPct);

            var snapshot = new MarketSnapshot
            {
                Symbol = symbol,
                LastPrice = latest.Close,
                SpreadPercent = 0.05m,
                QuoteVolume24h = 50_000_000m,
                VolumeRatio1m = IndicatorCalculator.VolumeRatio(window, period),
                VolumeRatio5m = IndicatorCalculator.VolumeRatioWindow(window, 5, period),
                TakerBuyRatio = IndicatorCalculator.TakerBuyRatio(latest),
                PriceChange1mPercent = IndicatorCalculator.PriceChangePercent(latest),
                PriceChange5mPercent = IndicatorCalculator.PriceChangeWindowPercent(window, 5),
                OpenInterestChange5mPercent = IndicatorCalculator.OpenInterestChangePercent(
                    oiWindow,
                    TimeSpan.FromMinutes(15)),
                TradeCountRatio = IndicatorCalculator.TradeCountRatio(window, period),
                FundingRate = 0m,
                BtcChange1mPercent = btcPct,
                Atr = atr,
                SwingHigh = swingHigh,
                SwingLow = swingLow,
                BrokeLocalResistance = latest.Close > prior.Max(c => c.High),
                BrokeLocalSupport = latest.Close < prior.Min(c => c.Low),
                HasGaplessHistory = !IndicatorCalculator.HasMissingClosedCandles(
                    window,
                    Math.Min(20, window.Count),
                    step)
            };

            var evaluated = _detection.Evaluate(snapshot, options)
                .Where(s => s.Side is SignalSide.Long or SignalSide.Short)
                .Where(s => s.Score.Total >= options.Alerts.MinScoreToAlert)
                .OrderByDescending(s => s.Score.Total)
                .FirstOrDefault();

            if (evaluated is null)
            {
                continue;
            }

            var entryBar = candles[i + 1];
            var slip = 0.0002m;
            var entry = evaluated.Side == SignalSide.Long
                ? entryBar.Open * (1 + slip)
                : entryBar.Open * (1 - slip);

            list.Add(new RawSignal
            {
                Symbol = symbol,
                Side = evaluated.Side,
                Score = evaluated.Score.Total,
                EntryIdx = i + 1,
                EntryTime = entryBar.OpenTime,
                Entry = entry,
                StopLoss = evaluated.StopLoss,
                TakeProfit2 = evaluated.TakeProfit2
            });
            lastSig = i;
        }

        return list;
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
        IReadOnlyList<string> symbols)
    {
        const decimal feeRate = 0.0004m;
        const decimal slippage = 0.0002m;
        const int maxOpen = 3;
        const decimal dailyLossLimit = 0.02m;

        var equity = startEquity;
        var peak = equity;
        var maxDd = 0m;
        var trades = new List<BacktestTradeDto>();
        var open = new List<OpenPos>();
        var indexed = candlesBySym.ToDictionary(
            kv => kv.Key,
            kv => kv.Value.Select((c, i) => (i, c)).ToDictionary(x => x.c.OpenTime, x => x),
            StringComparer.OrdinalIgnoreCase);
        var timeline = candlesBySym.Values.SelectMany(c => c.Select(x => x.OpenTime)).Distinct().OrderBy(t => t).ToList();
        var sigQ = allSignals.OrderBy(s => s.EntryTime).ThenByDescending(s => s.Score).ToList();
        var sigI = 0;
        DateOnly? currentDay = null;
        var dayStart = equity;

        foreach (var t in timeline)
        {
            var day = DateOnly.FromDateTime(t.UtcDateTime);
            if (currentDay is null || day != currentDay)
            {
                currentDay = day;
                dayStart = equity;
            }

            var still = new List<OpenPos>();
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
                    if (bar.Low <= pos.Stop)
                    {
                        reason = "SL";
                        exitPx = pos.Stop * (1 - slippage);
                    }
                    else if (bar.High >= pos.Tp2)
                    {
                        reason = "TP2";
                        exitPx = pos.Tp2 * (1 - slippage);
                    }
                    else if (idx - pos.EntryIdx >= timeStopBars)
                    {
                        reason = "TIME";
                        exitPx = bar.Close * (1 - slippage);
                    }
                }
                else
                {
                    if (bar.High >= pos.Stop)
                    {
                        reason = "SL";
                        exitPx = pos.Stop * (1 + slippage);
                    }
                    else if (bar.Low <= pos.Tp2)
                    {
                        reason = "TP2";
                        exitPx = pos.Tp2 * (1 + slippage);
                    }
                    else if (idx - pos.EntryIdx >= timeStopBars)
                    {
                        reason = "TIME";
                        exitPx = bar.Close * (1 + slippage);
                    }
                }

                if (reason is null || exitPx is null)
                {
                    still.Add(pos);
                    continue;
                }

                var raw = pos.Side == SignalSide.Long
                    ? (exitPx.Value - pos.Entry) * pos.Qty
                    : (pos.Entry - exitPx.Value) * pos.Qty;
                var fees = (pos.Entry + exitPx.Value) * pos.Qty * feeRate;
                var pnl = raw - fees;
                equity += pnl;
                peak = Math.Max(peak, equity);
                if (peak > 0)
                {
                    maxDd = Math.Max(maxDd, (peak - equity) / peak);
                }

                var risk = Math.Abs(pos.Entry - pos.Stop) * pos.Qty;
                trades.Add(new BacktestTradeDto
                {
                    Symbol = pos.Symbol,
                    Side = pos.Side.ToString().ToUpperInvariant(),
                    EntryTime = pos.EntryTime.ToString("O"),
                    ExitTime = t.ToString("O"),
                    Entry = pos.Entry,
                    Exit = exitPx.Value,
                    Pnl = pnl,
                    PnlR = risk > 0 ? pnl / risk : 0,
                    Reason = reason,
                    Score = pos.Score
                });
            }

            open = still;
            var dailyLoss = dayStart > 0 ? (dayStart - equity) / dayStart : 0m;
            while (sigI < sigQ.Count && sigQ[sigI].EntryTime <= t)
            {
                var s = sigQ[sigI++];
                if (s.EntryTime != t || open.Count >= maxOpen || dailyLoss >= dailyLossLimit)
                {
                    continue;
                }

                if (open.Any(p => p.Symbol.Equals(s.Symbol, StringComparison.OrdinalIgnoreCase)))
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

                open.Add(new OpenPos
                {
                    Symbol = s.Symbol,
                    Side = s.Side,
                    Entry = s.Entry,
                    Stop = s.StopLoss,
                    Tp2 = s.TakeProfit2,
                    Qty = notional / s.Entry,
                    EntryIdx = s.EntryIdx,
                    EntryTime = s.EntryTime,
                    Score = s.Score
                });
            }
        }

        foreach (var pos in open)
        {
            if (!candlesBySym.TryGetValue(pos.Symbol, out var cs) || cs.Count == 0)
            {
                continue;
            }

            var bar = cs[^1];
            var exitPx = bar.Close;
            var raw = pos.Side == SignalSide.Long
                ? (exitPx - pos.Entry) * pos.Qty
                : (pos.Entry - exitPx) * pos.Qty;
            var fees = (pos.Entry + exitPx) * pos.Qty * feeRate;
            var pnl = raw - fees;
            equity += pnl;
            var risk = Math.Abs(pos.Entry - pos.Stop) * pos.Qty;
            trades.Add(new BacktestTradeDto
            {
                Symbol = pos.Symbol,
                Side = pos.Side.ToString().ToUpperInvariant(),
                EntryTime = pos.EntryTime.ToString("O"),
                ExitTime = bar.OpenTime.ToString("O"),
                Entry = pos.Entry,
                Exit = exitPx,
                Pnl = pnl,
                PnlR = risk > 0 ? pnl / risk : 0,
                Reason = "EOD",
                Score = pos.Score
            });
        }

        var wins = trades.Where(t => t.Pnl > 0).ToList();
        var losses = trades.Where(t => t.Pnl <= 0).ToList();
        var grossWin = wins.Sum(t => t.Pnl);
        var grossLoss = Math.Abs(losses.Sum(t => t.Pnl));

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
            ProfitFactor = grossLoss > 0 ? grossWin / grossLoss : (grossWin > 0 ? 99m : 0m),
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
            TradeList = trades.OrderByDescending(t => t.ExitTime).Take(100).ToList(),
            Assumptions = new
            {
                usesCurrentRadarFilters = true,
                minScore = options.Alerts.MinScoreToAlert,
                volumeRatio1mMin = options.Detection.VolumeRatio1mMin,
                volumeRatio5mMin = options.Detection.VolumeRatio5mMin,
                takerBuyLongMin = options.Detection.TakerBuyRatioLongMin,
                takerBuyShortMax = options.Detection.TakerBuyRatioShortMax,
                oiChange5mMin = options.Detection.OpenInterestChange5mMin,
                tradeCountRatioMin = options.Detection.TradeCountRatioMin,
                timeStopMinutes = options.Risk.TimeStopMinutes,
                exitRule = "TP2 (2R) or SL or time-stop",
                note = "Paper simulation on Binance public history using live Radar filter settings."
            }
        };
    }

    private async Task<List<string>> PickSymbolsAsync(int limit, CancellationToken ct)
    {
        var info = await _binance.GetUsdtPerpetualsAsync(ct);
        var tickers = await _binance.Get24hTickersAsync(ct);
        var vol = tickers.ToDictionary(
            t => t.Symbol,
            t => decimal.TryParse(t.QuoteVolume, NumberStyles.Any, CultureInfo.InvariantCulture, out var v) ? v : 0m,
            StringComparer.OrdinalIgnoreCase);

        var radar = _radar.CurrentValue.Universe;
        var exclude = new HashSet<string>(Exclude, StringComparer.OrdinalIgnoreCase);
        foreach (var x in radar.ExcludeSymbols)
        {
            exclude.Add(x);
        }

        var mid = info
            .Where(s => !exclude.Contains(s.Symbol))
            .Select(s => new { s.Symbol, Vol = vol.GetValueOrDefault(s.Symbol) })
            .Where(x => x.Vol >= 1_000_000m && x.Vol <= 800_000_000m)
            .OrderByDescending(x => x.Vol)
            .Select(x => x.Symbol)
            .Take(limit)
            .ToList();

        return mid.Count > 0
            ? mid
            : info.Where(s => !exclude.Contains(s.Symbol)).Select(s => s.Symbol).Take(limit).ToList();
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
        return clone;
    }

    private void SetProgress(string message)
    {
        lock (_gate)
        {
            _status.Progress = message;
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
        Error = s.Error,
        StartedAt = s.StartedAt,
        FinishedAt = s.FinishedAt,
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
        public decimal StopLoss { get; set; }
        public decimal TakeProfit2 { get; set; }
    }

    private sealed class OpenPos
    {
        public string Symbol { get; set; } = "";
        public SignalSide Side { get; set; }
        public decimal Entry { get; set; }
        public decimal Stop { get; set; }
        public decimal Tp2 { get; set; }
        public decimal Qty { get; set; }
        public int EntryIdx { get; set; }
        public DateTimeOffset EntryTime { get; set; }
        public int Score { get; set; }
    }
}

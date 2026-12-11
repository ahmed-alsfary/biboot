using Biboot.Radar.Domain.Entities;
using Biboot.Radar.Domain.Options;
using Biboot.Radar.Infrastructure.Binance;
using Biboot.Radar.Infrastructure.Services;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

// Cache-only bakeoff runner (no API / Binance / Postgres).
var days = 30;
for (var i = 0; i < args.Length - 1; i++)
{
    if (args[i] is "--days" or "-d" && int.TryParse(args[i + 1], out var d))
    {
        days = d;
    }
}

var services = new ServiceCollection();
services.AddLogging();
services.AddSingleton<IOptionsMonitor<RadarOptions>>(new StaticOptionsMonitor(new RadarOptions()));
services.AddSingleton<IBinanceRestClient, NoopBinanceRestClient>();
services.AddSingleton<IServiceScopeFactory, NoopScopeFactory>();
services.AddSingleton<IFilterBacktestService, FilterBacktestService>();

await using var sp = services.BuildServiceProvider();
var bt = sp.GetRequiredService<IFilterBacktestService>();

var req = new BacktestRunRequest
{
    Days = days,
    SymbolCount = 0,
    Capital = 1000m,
    Interval = "5m",
    SlippageBps = 20m,
    RunBakeoff = true
};

if (!bt.TryStart(req, out var msg))
{
    Console.Error.WriteLine("START_FAILED: " + msg);
    return 1;
}

Console.WriteLine("Bakeoff started: " + msg);
while (true)
{
    var st = bt.GetStatus();
    Console.WriteLine($"{st.State} | {st.Phase} | {st.Percent}% | {st.Progress}");
    if (st.State is "completed" or "failed")
    {
        if (st.State == "failed")
        {
            Console.Error.WriteLine("ERROR: " + st.Error);
            return 2;
        }

        var r = st.Result;
        if (r is not null)
        {
            Console.WriteLine($"best trades={r.Trades} WR={r.WinRatePct:0.0}% PF={r.ProfitFactor:0.00} growth={r.GrowthPct:0.0}% DD={r.MaxDrawdownPct:0.0}%");
            Console.WriteLine($"equity {r.StartEquity:0.##} → {r.EndEquity:0.##}");
        }

        foreach (var candidate in new[]
                 {
                     Path.GetFullPath(Path.Combine("artifacts", "backtests", "swing_long_bakeoff.md")),
                     Path.GetFullPath(Path.Combine("artifacts", "swing_long_bakeoff.md")),
                     Path.Combine(AppContext.BaseDirectory, "..", "..", "..", "..", "..", "artifacts", "backtests", "swing_long_bakeoff.md")
                 })
        {
            var report = Path.GetFullPath(candidate);
            if (!File.Exists(report)) continue;
            Console.WriteLine();
            Console.WriteLine(File.ReadAllText(report));
            break;
        }

        return 0;
    }

    await Task.Delay(2000);
}

file sealed class StaticOptionsMonitor(RadarOptions value) : IOptionsMonitor<RadarOptions>
{
    public RadarOptions CurrentValue => value;
    public RadarOptions Get(string? name) => value;
    public IDisposable? OnChange(Action<RadarOptions, string?> listener) => null;
}

file sealed class NoopScopeFactory : IServiceScopeFactory
{
    public IServiceScope CreateScope() => new NoopScope();

    private sealed class NoopScope : IServiceScope
    {
        public IServiceProvider ServiceProvider { get; } = new ServiceCollection().BuildServiceProvider();
        public void Dispose() { }
    }
}

file sealed class NoopBinanceRestClient : IBinanceRestClient
{
    public Task<IReadOnlyList<ExchangeSymbol>> GetUsdtPerpetualsAsync(CancellationToken ct)
        => Task.FromResult<IReadOnlyList<ExchangeSymbol>>([]);

    public Task<IReadOnlyList<Ticker24h>> Get24hTickersAsync(CancellationToken ct)
        => Task.FromResult<IReadOnlyList<Ticker24h>>([]);

    public Task<OrderBookDepth?> GetDepthAsync(string symbol, CancellationToken ct)
        => Task.FromResult<OrderBookDepth?>(null);

    public Task<IReadOnlyList<CandleBar>> GetKlinesAsync(string symbol, string interval, int limit, CancellationToken ct)
        => Task.FromResult<IReadOnlyList<CandleBar>>([]);

    public Task<IReadOnlyList<CandleBar>> GetKlinesRangeAsync(
        string symbol, string interval, DateTimeOffset start, DateTimeOffset end, CancellationToken ct)
        => Task.FromResult<IReadOnlyList<CandleBar>>([]);

    public Task<IReadOnlyList<OpenInterestSnapshot>> GetOpenInterestHistoryAsync(
        string symbol, string period, DateTimeOffset start, DateTimeOffset end, CancellationToken ct)
        => Task.FromResult<IReadOnlyList<OpenInterestSnapshot>>([]);

    public Task<OpenInterestSnapshot?> GetOpenInterestAsync(string symbol, CancellationToken ct)
        => Task.FromResult<OpenInterestSnapshot?>(null);

    public Task<FundingRateSnapshot?> GetLatestFundingAsync(string symbol, CancellationToken ct)
        => Task.FromResult<FundingRateSnapshot?>(null);

    public Task<PositioningSnapshot?> GetPositioningAsync(string symbol, CancellationToken ct)
        => Task.FromResult<PositioningSnapshot?>(null);
}

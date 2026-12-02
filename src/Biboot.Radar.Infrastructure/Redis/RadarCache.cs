using System.Text.Json;
using Biboot.Radar.Domain.Entities;
using Biboot.Radar.Domain.Scoring;
using StackExchange.Redis;

namespace Biboot.Radar.Infrastructure.Redis;

public interface IRadarCache
{
    Task SetUniverseAsync(IReadOnlyList<SymbolUniverseEntry> symbols, CancellationToken ct);
    Task<IReadOnlyList<SymbolUniverseEntry>> GetUniverseAsync(CancellationToken ct);
    Task PublishSignalAsync(EvaluatedSignal signal, CancellationToken ct);
    Task SetLiveSignalsAsync(IReadOnlyList<RadarSignal> signals, CancellationToken ct);
    Task<IReadOnlyList<RadarSignal>> GetLiveSignalsAsync(CancellationToken ct);
    Task<bool> TryAcquireAlertCooldownAsync(string symbol, TimeSpan cooldown, CancellationToken ct);
}

public sealed class RadarCache : IRadarCache
{
    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase
    };

    private readonly IConnectionMultiplexer _mux;

    public RadarCache(IConnectionMultiplexer mux)
    {
        _mux = mux;
    }

    private IDatabase Db => _mux.GetDatabase();

    public async Task SetUniverseAsync(IReadOnlyList<SymbolUniverseEntry> symbols, CancellationToken ct)
    {
        var payload = JsonSerializer.Serialize(symbols, JsonOptions);
        await Db.StringSetAsync("radar:universe", payload, TimeSpan.FromMinutes(10));
    }

    public async Task<IReadOnlyList<SymbolUniverseEntry>> GetUniverseAsync(CancellationToken ct)
    {
        var value = await Db.StringGetAsync("radar:universe");
        if (value.IsNullOrEmpty)
        {
            return [];
        }

        return JsonSerializer.Deserialize<List<SymbolUniverseEntry>>((string)value!, JsonOptions) ?? [];
    }

    public async Task PublishSignalAsync(EvaluatedSignal signal, CancellationToken ct)
    {
        var payload = JsonSerializer.Serialize(signal, JsonOptions);
        await _mux.GetSubscriber().PublishAsync(RedisChannel.Literal("radar:signals"), payload);
    }

    public async Task SetLiveSignalsAsync(IReadOnlyList<RadarSignal> signals, CancellationToken ct)
    {
        var payload = JsonSerializer.Serialize(signals, JsonOptions);
        await Db.StringSetAsync("radar:live-signals", payload, TimeSpan.FromMinutes(30));
    }

    public async Task<IReadOnlyList<RadarSignal>> GetLiveSignalsAsync(CancellationToken ct)
    {
        var value = await Db.StringGetAsync("radar:live-signals");
        if (value.IsNullOrEmpty)
        {
            return [];
        }

        return JsonSerializer.Deserialize<List<RadarSignal>>((string)value!, JsonOptions) ?? [];
    }

    public async Task<bool> TryAcquireAlertCooldownAsync(string symbol, TimeSpan cooldown, CancellationToken ct)
    {
        var key = $"radar:alert-cd:{symbol.ToUpperInvariant()}";
        return await Db.StringSetAsync(key, "1", cooldown, When.NotExists);
    }
}

public sealed class InMemoryRadarCache : IRadarCache
{
    private readonly object _gate = new();
    private List<SymbolUniverseEntry> _universe = [];
    private List<RadarSignal> _signals = [];
    private readonly Dictionary<string, DateTimeOffset> _cooldowns = new(StringComparer.OrdinalIgnoreCase);

    public Task SetUniverseAsync(IReadOnlyList<SymbolUniverseEntry> symbols, CancellationToken ct)
    {
        lock (_gate)
        {
            _universe = symbols.ToList();
        }

        return Task.CompletedTask;
    }

    public Task<IReadOnlyList<SymbolUniverseEntry>> GetUniverseAsync(CancellationToken ct)
    {
        lock (_gate)
        {
            return Task.FromResult<IReadOnlyList<SymbolUniverseEntry>>(_universe.ToList());
        }
    }

    public Task PublishSignalAsync(EvaluatedSignal signal, CancellationToken ct) => Task.CompletedTask;

    public Task SetLiveSignalsAsync(IReadOnlyList<RadarSignal> signals, CancellationToken ct)
    {
        lock (_gate)
        {
            _signals = signals.ToList();
        }

        return Task.CompletedTask;
    }

    public Task<IReadOnlyList<RadarSignal>> GetLiveSignalsAsync(CancellationToken ct)
    {
        lock (_gate)
        {
            return Task.FromResult<IReadOnlyList<RadarSignal>>(_signals.ToList());
        }
    }

    public Task<bool> TryAcquireAlertCooldownAsync(string symbol, TimeSpan cooldown, CancellationToken ct)
    {
        lock (_gate)
        {
            var now = DateTimeOffset.UtcNow;
            if (_cooldowns.TryGetValue(symbol, out var until) && until > now)
            {
                return Task.FromResult(false);
            }

            _cooldowns[symbol] = now.Add(cooldown);
            return Task.FromResult(true);
        }
    }
}

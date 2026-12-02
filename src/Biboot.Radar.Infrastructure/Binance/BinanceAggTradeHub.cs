using System.Collections.Concurrent;
using System.Net.WebSockets;
using System.Text;
using System.Text.Json;
using Biboot.Radar.Domain.Options;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace Biboot.Radar.Infrastructure.Binance;

public interface IBinanceAggTradeHub
{
    Task SyncSubscriptionsAsync(IReadOnlyCollection<string> symbols, CancellationToken ct);
    bool TryGetLastPrice(string symbol, out decimal price);
}

public sealed class BinanceAggTradeHub : IBinanceAggTradeHub, IAsyncDisposable
{
    private const int StreamsPerConnection = 100;

    private readonly BinanceOptions _options;
    private readonly ILogger<BinanceAggTradeHub> _logger;
    private readonly ConcurrentDictionary<string, decimal> _lastPrices = new(StringComparer.OrdinalIgnoreCase);
    private readonly SemaphoreSlim _gate = new(1, 1);
    private readonly List<SocketSession> _sessions = [];
    private HashSet<string> _subscribed = new(StringComparer.OrdinalIgnoreCase);

    public BinanceAggTradeHub(IOptions<BinanceOptions> options, ILogger<BinanceAggTradeHub> logger)
    {
        _options = options.Value;
        _logger = logger;
    }

    public bool TryGetLastPrice(string symbol, out decimal price) =>
        _lastPrices.TryGetValue(symbol, out price);

    public async Task SyncSubscriptionsAsync(IReadOnlyCollection<string> symbols, CancellationToken ct)
    {
        await _gate.WaitAsync(ct);
        try
        {
            var next = symbols
                .Select(s => s.ToLowerInvariant())
                .Distinct(StringComparer.OrdinalIgnoreCase)
                .OrderBy(s => s)
                .ToHashSet(StringComparer.OrdinalIgnoreCase);

            if (next.SetEquals(_subscribed) && _sessions.Count > 0 && _sessions.All(s => s.Socket.State == WebSocketState.Open))
            {
                return;
            }

            await StopInternalAsync();
            _subscribed = next;
            if (_subscribed.Count == 0)
            {
                return;
            }

            var batches = _subscribed
                .Chunk(StreamsPerConnection)
                .Select(chunk => chunk.ToList())
                .ToList();

            foreach (var batch in batches)
            {
                var streams = string.Join("/", batch.Select(s => $"{s}@aggTrade"));
                var url = $"{_options.WsBaseUrl.TrimEnd('/')}/stream?streams={streams}";
                var socket = new ClientWebSocket();
                await socket.ConnectAsync(new Uri(url), ct);
                var linked = CancellationTokenSource.CreateLinkedTokenSource(ct);
                var session = new SocketSession(socket, linked);
                session.ReceiveTask = Task.Run(() => ReceiveLoopAsync(session, linked.Token), CancellationToken.None);
                _sessions.Add(session);
            }

            _logger.LogInformation(
                "Subscribed to {Count} aggTrade streams across {Connections} sockets",
                _subscribed.Count,
                _sessions.Count);
        }
        finally
        {
            _gate.Release();
        }
    }

    private async Task ReceiveLoopAsync(SocketSession session, CancellationToken ct)
    {
        var buffer = new byte[16 * 1024];
        while (!ct.IsCancellationRequested && session.Socket.State == WebSocketState.Open)
        {
            using var ms = new MemoryStream();
            WebSocketReceiveResult result;
            do
            {
                result = await session.Socket.ReceiveAsync(buffer, ct);
                if (result.MessageType == WebSocketMessageType.Close)
                {
                    return;
                }

                ms.Write(buffer, 0, result.Count);
            } while (!result.EndOfMessage);

            var json = Encoding.UTF8.GetString(ms.ToArray());
            try
            {
                using var doc = JsonDocument.Parse(json);
                if (!doc.RootElement.TryGetProperty("data", out var data))
                {
                    continue;
                }

                var trade = data.Deserialize<AggTradeEvent>();
                if (trade is null || string.IsNullOrWhiteSpace(trade.Symbol))
                {
                    continue;
                }

                if (decimal.TryParse(trade.Price, System.Globalization.NumberStyles.Any,
                        System.Globalization.CultureInfo.InvariantCulture, out var price))
                {
                    _lastPrices[trade.Symbol] = price;
                }
            }
            catch (Exception ex)
            {
                _logger.LogDebug(ex, "Failed parsing aggTrade payload");
            }
        }
    }

    private async Task StopInternalAsync()
    {
        foreach (var session in _sessions)
        {
            try
            {
                await session.Cts.CancelAsync();
            }
            catch
            {
                // ignored
            }
        }

        foreach (var session in _sessions)
        {
            if (session.ReceiveTask is not null)
            {
                try
                {
                    await Task.WhenAny(session.ReceiveTask, Task.Delay(1000));
                }
                catch
                {
                    // ignored
                }
            }

            try
            {
                if (session.Socket.State == WebSocketState.Open)
                {
                    await session.Socket.CloseAsync(WebSocketCloseStatus.NormalClosure, "restart", CancellationToken.None);
                }
            }
            catch
            {
                // ignored
            }

            session.Socket.Dispose();
            session.Cts.Dispose();
        }

        _sessions.Clear();
    }

    public async ValueTask DisposeAsync()
    {
        await _gate.WaitAsync();
        try
        {
            await StopInternalAsync();
        }
        finally
        {
            _gate.Release();
            _gate.Dispose();
        }
    }

    private sealed class SocketSession(ClientWebSocket socket, CancellationTokenSource cts)
    {
        public ClientWebSocket Socket { get; } = socket;
        public CancellationTokenSource Cts { get; } = cts;
        public Task? ReceiveTask { get; set; }
    }
}

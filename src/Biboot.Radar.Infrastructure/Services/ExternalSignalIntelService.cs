using System.Collections.Concurrent;
using System.Globalization;
using System.Text.RegularExpressions;
using Biboot.Radar.Domain.Enums;
using Biboot.Radar.Domain.Options;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace Biboot.Radar.Infrastructure.Services;

public sealed record ExternalSignalHit(
    string Symbol,
    SignalSide Side,
    DateTimeOffset OpenedAt,
    string Source,
    string Note);

public interface IExternalSignalIntelService
{
    Task RefreshAsync(CancellationToken ct = default);
    (int Conviction, string Note) GetConviction(string symbol, SignalSide preferredSide);
    IReadOnlyList<ExternalSignalHit> RecentHits { get; }
}

/// <summary>
/// Best-effort scrape/enrichment from public BeforePump track record (and mirrors).
/// Used only as an additive conviction boost — never as sole entry trigger.
/// </summary>
public sealed class ExternalSignalIntelService : IExternalSignalIntelService
{
    private static readonly Regex CsvLine = new(
        @"^(?<sym>[A-Z0-9]+)USDT?,(?<dir>LONG|SHORT),(?<opened>[^,]+)",
        RegexOptions.IgnoreCase | RegexOptions.Compiled);

    private static readonly Regex HtmlRow = new(
        @"\b(?<sym>[A-Z0-9]{2,15})USDT\b[\s\S]{0,120}?\b(?<dir>LONG|SHORT)\b",
        RegexOptions.IgnoreCase | RegexOptions.Compiled);

    private readonly IHttpClientFactory _httpFactory;
    private readonly IOptionsMonitor<RadarOptions> _radar;
    private readonly ILogger<ExternalSignalIntelService> _logger;
    private readonly ConcurrentDictionary<string, List<ExternalSignalHit>> _bySymbol = new(StringComparer.OrdinalIgnoreCase);
    private DateTimeOffset _lastRefresh = DateTimeOffset.MinValue;
    private readonly object _gate = new();

    public ExternalSignalIntelService(
        IHttpClientFactory httpFactory,
        IOptionsMonitor<RadarOptions> radar,
        ILogger<ExternalSignalIntelService> logger)
    {
        _httpFactory = httpFactory;
        _radar = radar;
        _logger = logger;
    }

    public IReadOnlyList<ExternalSignalHit> RecentHits
    {
        get
        {
            lock (_gate)
            {
                return _bySymbol.Values.SelectMany(x => x).OrderByDescending(x => x.OpenedAt).Take(200).ToList();
            }
        }
    }

    public async Task RefreshAsync(CancellationToken ct = default)
    {
        if (!_radar.CurrentValue.Detection.EnableExternalIntelScrape)
        {
            return;
        }

        if (DateTimeOffset.UtcNow - _lastRefresh < TimeSpan.FromMinutes(20))
        {
            return;
        }

        var client = _httpFactory.CreateClient(nameof(ExternalSignalIntelService));
        client.Timeout = TimeSpan.FromSeconds(25);
        client.DefaultRequestHeaders.UserAgent.ParseAdd("BibootRadar/1.0 (+local research)");

        var hits = new List<ExternalSignalHit>();
        foreach (var url in new[]
                 {
                     "https://beforepump.com/track-record/export.csv",
                     "https://beforepump.com/track-record/",
                     "https://beforepump.com/methodology/"
                 })
        {
            try
            {
                using var resp = await client.GetAsync(url, ct);
                if (!resp.IsSuccessStatusCode)
                {
                    continue;
                }

                var body = await resp.Content.ReadAsStringAsync(ct);
                if (url.EndsWith(".csv", StringComparison.OrdinalIgnoreCase))
                {
                    hits.AddRange(ParseCsv(body));
                }
                else
                {
                    hits.AddRange(ParseHtml(body));
                }

                if (hits.Count > 0)
                {
                    break;
                }
            }
            catch (Exception ex)
            {
                _logger.LogDebug(ex, "External intel fetch failed for {Url}", url);
            }
        }

        lock (_gate)
        {
            _bySymbol.Clear();
            foreach (var hit in hits
                         .Where(h => h.OpenedAt >= DateTimeOffset.UtcNow.AddDays(-45))
                         .GroupBy(h => h.Symbol, StringComparer.OrdinalIgnoreCase)
                         .SelectMany(g => g.OrderByDescending(x => x.OpenedAt).Take(5)))
            {
                var list = _bySymbol.GetOrAdd(hit.Symbol, _ => []);
                list.Add(hit);
            }

            _lastRefresh = DateTimeOffset.UtcNow;
        }

        _logger.LogInformation("External intel loaded {Count} BeforePump hits across {Symbols} symbols",
            hits.Count,
            _bySymbol.Count);
    }

    public (int Conviction, string Note) GetConviction(string symbol, SignalSide preferredSide)
    {
        symbol = symbol.Trim().ToUpperInvariant();
        if (!symbol.EndsWith("USDT", StringComparison.OrdinalIgnoreCase))
        {
            symbol += "USDT";
        }

        if (!_bySymbol.TryGetValue(symbol, out var list) || list.Count == 0)
        {
            // also try base without suffix already handled
            return (0, string.Empty);
        }

        var recent = list
            .Where(h => h.OpenedAt >= DateTimeOffset.UtcNow.AddDays(-14))
            .OrderByDescending(h => h.OpenedAt)
            .ToList();
        if (recent.Count == 0)
        {
            return (0, string.Empty);
        }

        var same = recent.Count(h => h.Side == preferredSide || preferredSide == SignalSide.Watch);
        var opposite = recent.Count(h => preferredSide is SignalSide.Long or SignalSide.Short && h.Side != preferredSide);
        if (same == 0 && opposite == 0)
        {
            same = recent.Count;
        }

        var conviction = Math.Clamp(same * 3 - opposite * 2, 0, 10);
        if (conviction <= 0)
        {
            return (0, string.Empty);
        }

        var last = recent[0];
        return (conviction, $"BeforePump {last.Side} {last.OpenedAt:MM-dd}");
    }

    private static IEnumerable<ExternalSignalHit> ParseCsv(string body)
    {
        using var reader = new StringReader(body);
        string? line;
        var headerSkipped = false;
        while ((line = reader.ReadLine()) is not null)
        {
            if (!headerSkipped)
            {
                headerSkipped = true;
                if (line.Contains("symbol", StringComparison.OrdinalIgnoreCase) ||
                    line.Contains("direction", StringComparison.OrdinalIgnoreCase))
                {
                    continue;
                }
            }

            var parts = line.Split(',');
            if (parts.Length < 3)
            {
                continue;
            }

            var sym = NormalizeSymbol(parts[0]);
            if (sym is null)
            {
                var m = CsvLine.Match(line);
                if (!m.Success)
                {
                    continue;
                }

                sym = NormalizeSymbol(m.Groups["sym"].Value);
                if (sym is null) continue;
                var side = ParseSide(m.Groups["dir"].Value);
                if (side is null) continue;
                if (!DateTimeOffset.TryParse(m.Groups["opened"].Value, CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal, out var opened))
                {
                    opened = DateTimeOffset.UtcNow.AddDays(-7);
                }

                yield return new ExternalSignalHit(sym, side.Value, opened, "BeforePump", "track CSV");
                continue;
            }

            var dir = ParseSide(parts[1]);
            if (dir is null)
            {
                continue;
            }

            if (!DateTimeOffset.TryParse(parts[2].Trim('"'), CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal, out var ts))
            {
                ts = DateTimeOffset.UtcNow.AddDays(-7);
            }

            yield return new ExternalSignalHit(sym, dir.Value, ts, "BeforePump", "track CSV");
        }
    }

    private static IEnumerable<ExternalSignalHit> ParseHtml(string html)
    {
        foreach (Match m in HtmlRow.Matches(html))
        {
            var sym = NormalizeSymbol(m.Groups["sym"].Value);
            var side = ParseSide(m.Groups["dir"].Value);
            if (sym is null || side is null)
            {
                continue;
            }

            yield return new ExternalSignalHit(sym, side.Value, DateTimeOffset.UtcNow.AddDays(-3), "BeforePump", "track HTML");
        }
    }

    private static string? NormalizeSymbol(string raw)
    {
        var s = raw.Trim().Trim('"').ToUpperInvariant();
        if (string.IsNullOrWhiteSpace(s) || s.Length < 3)
        {
            return null;
        }

        if (!s.EndsWith("USDT", StringComparison.Ordinal))
        {
            s += "USDT";
        }

        return Regex.IsMatch(s, "^[A-Z0-9]+USDT$") ? s : null;
    }

    private static SignalSide? ParseSide(string raw)
    {
        var v = raw.Trim().Trim('"').ToUpperInvariant();
        return v switch
        {
            "LONG" or "BUY" => SignalSide.Long,
            "SHORT" or "SELL" => SignalSide.Short,
            _ => null
        };
    }
}

using System.Text.Json;
using Biboot.Radar.Domain.Entities;
using Biboot.Radar.Domain.Services;
using Biboot.Radar.Infrastructure.Persistence;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;

namespace Biboot.Radar.Infrastructure.Services;

public interface IRadarActivityService
{
    Task InfoAsync(string source, string message, CancellationToken ct = default);
    Task WarnAsync(string source, string message, CancellationToken ct = default);
    Task ErrorAsync(string source, string message, CancellationToken ct = default);
    Task UpdateStatusAsync(Action<RadarRuntimeStatus> mutate, CancellationToken ct = default);
    Task<RadarRuntimeStatus> GetStatusAsync(CancellationToken ct = default);
    Task<IReadOnlyList<ActivityLogEntry>> GetLogsAsync(int limit = 100, CancellationToken ct = default);
}

public sealed class RadarActivityService : IRadarActivityService
{
    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase
    };

    private readonly IServiceScopeFactory _scopeFactory;
    private readonly ILogger<RadarActivityService> _logger;
    private readonly object _gate = new();
    private RadarRuntimeStatus _status = new();

    public RadarActivityService(IServiceScopeFactory scopeFactory, ILogger<RadarActivityService> logger)
    {
        _scopeFactory = scopeFactory;
        _logger = logger;
    }

    public Task InfoAsync(string source, string message, CancellationToken ct = default) =>
        WriteAsync("info", source, message, ct);

    public Task WarnAsync(string source, string message, CancellationToken ct = default) =>
        WriteAsync("warn", source, message, ct);

    public Task ErrorAsync(string source, string message, CancellationToken ct = default) =>
        WriteAsync("error", source, message, ct);

    public async Task UpdateStatusAsync(Action<RadarRuntimeStatus> mutate, CancellationToken ct = default)
    {
        RadarRuntimeStatus snapshot;
        lock (_gate)
        {
            mutate(_status);
            _status.UpdatedAt = DateTimeOffset.UtcNow;
            _status.LastHeartbeatAt = _status.UpdatedAt;
            snapshot = Clone(_status);
        }

        try
        {
            using var scope = _scopeFactory.CreateScope();
            var db = scope.ServiceProvider.GetRequiredService<RadarDbContext>();
            var row = await db.Settings.FirstOrDefaultAsync(x => x.Key == "runtime_status", ct);
            var json = JsonSerializer.Serialize(snapshot, JsonOptions);
            if (row is null)
            {
                db.Settings.Add(new RadarSetting
                {
                    Key = "runtime_status",
                    Value = json,
                    UpdatedAt = snapshot.UpdatedAt
                });
            }
            else
            {
                row.Value = json;
                row.UpdatedAt = snapshot.UpdatedAt;
            }

            await db.SaveChangesAsync(ct);
        }
        catch (Exception ex)
        {
            _logger.LogDebug(ex, "Failed persisting runtime status");
        }
    }

    public async Task<RadarRuntimeStatus> GetStatusAsync(CancellationToken ct = default)
    {
        try
        {
            using var scope = _scopeFactory.CreateScope();
            var db = scope.ServiceProvider.GetRequiredService<RadarDbContext>();
            var row = await db.Settings.AsNoTracking()
                .FirstOrDefaultAsync(x => x.Key == "runtime_status", ct);
            if (row is not null)
            {
                var parsed = JsonSerializer.Deserialize<RadarRuntimeStatus>(row.Value, JsonOptions);
                if (parsed is not null)
                {
                    return parsed;
                }
            }
        }
        catch (Exception ex)
        {
            _logger.LogDebug(ex, "Failed reading runtime status");
        }

        lock (_gate)
        {
            return Clone(_status);
        }
    }

    public async Task<IReadOnlyList<ActivityLogEntry>> GetLogsAsync(int limit = 100, CancellationToken ct = default)
    {
        var take = Math.Clamp(limit, 1, 300);
        using var scope = _scopeFactory.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<RadarDbContext>();
        return await db.ActivityLogs
            .AsNoTracking()
            .OrderByDescending(x => x.CreatedAt)
            .ThenByDescending(x => x.Id)
            .Take(take)
            .ToListAsync(ct);
    }

    private async Task WriteAsync(string level, string source, string message, CancellationToken ct)
    {
        switch (level)
        {
            case "error":
                _logger.LogError("[{Source}] {Message}", source, message);
                break;
            case "warn":
                _logger.LogWarning("[{Source}] {Message}", source, message);
                break;
            default:
                _logger.LogInformation("[{Source}] {Message}", source, message);
                break;
        }

        try
        {
            using var scope = _scopeFactory.CreateScope();
            var db = scope.ServiceProvider.GetRequiredService<RadarDbContext>();
            db.ActivityLogs.Add(new ActivityLogEntry
            {
                CreatedAt = DateTimeOffset.UtcNow,
                Level = level,
                Source = source,
                Message = message
            });
            await db.SaveChangesAsync(ct);

            // Keep table bounded.
            var cutoff = DateTimeOffset.UtcNow.AddHours(-12);
            var old = await db.ActivityLogs
                .Where(x => x.CreatedAt < cutoff)
                .OrderBy(x => x.Id)
                .Take(200)
                .ToListAsync(ct);
            if (old.Count > 0)
            {
                db.ActivityLogs.RemoveRange(old);
                await db.SaveChangesAsync(ct);
            }

            var overflow = await db.ActivityLogs.CountAsync(ct) - 500;
            if (overflow > 0)
            {
                var trim = await db.ActivityLogs
                    .OrderBy(x => x.Id)
                    .Take(overflow)
                    .ToListAsync(ct);
                db.ActivityLogs.RemoveRange(trim);
                await db.SaveChangesAsync(ct);
            }
        }
        catch (Exception ex)
        {
            _logger.LogDebug(ex, "Failed persisting activity log");
        }
    }

    private static RadarRuntimeStatus Clone(RadarRuntimeStatus s) => new()
    {
        UpdatedAt = s.UpdatedAt,
        LastHeartbeatAt = s.LastHeartbeatAt,
        LastUniverseAt = s.LastUniverseAt,
        LastCandleCollectAt = s.LastCandleCollectAt,
        LastOpenInterestAt = s.LastOpenInterestAt,
        LastFundingAt = s.LastFundingAt,
        LastScanAt = s.LastScanAt,
        Phase = s.Phase,
        UniverseCandidates = s.UniverseCandidates,
        TradableSymbols = s.TradableSymbols,
        LastScanSymbols = s.LastScanSymbols,
        LastScanCandidates = s.LastScanCandidates,
        LastScanPersisted = s.LastScanPersisted,
        LastScanAlerts = s.LastScanAlerts,
        Detail = s.Detail
    };
}

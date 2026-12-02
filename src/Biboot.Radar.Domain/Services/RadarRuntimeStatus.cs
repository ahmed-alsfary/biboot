namespace Biboot.Radar.Domain.Services;

public sealed class RadarRuntimeStatus
{
    public DateTimeOffset UpdatedAt { get; set; } = DateTimeOffset.UtcNow;
    public DateTimeOffset? LastHeartbeatAt { get; set; }
    public DateTimeOffset? LastUniverseAt { get; set; }
    public DateTimeOffset? LastCandleCollectAt { get; set; }
    public DateTimeOffset? LastOpenInterestAt { get; set; }
    public DateTimeOffset? LastFundingAt { get; set; }
    public DateTimeOffset? LastScanAt { get; set; }
    public string Phase { get; set; } = "starting";
    public int UniverseCandidates { get; set; }
    public int TradableSymbols { get; set; }
    public int LastScanSymbols { get; set; }
    public int LastScanSnapshots { get; set; }
    public int LastScanCandidates { get; set; }
    public int LastScanPersisted { get; set; }
    public int LastScanAlerts { get; set; }
    public int LastScanCooldownBlocked { get; set; }
    public string LastScanSummary { get; set; } = string.Empty;
    public string Detail { get; set; } = string.Empty;
    /// <summary>When false, worker skips pump/dump collection + scanning to save resources.</summary>
    public bool EngineEnabled { get; set; } = true;
    public bool IsHealthy =>
        LastHeartbeatAt is not null &&
        DateTimeOffset.UtcNow - LastHeartbeatAt < TimeSpan.FromMinutes(2);
}

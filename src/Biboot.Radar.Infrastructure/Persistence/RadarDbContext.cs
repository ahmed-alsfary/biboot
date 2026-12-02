using Biboot.Radar.Domain.Entities;
using Microsoft.EntityFrameworkCore;

namespace Biboot.Radar.Infrastructure.Persistence;

public sealed class RadarDbContext : DbContext
{
    public RadarDbContext(DbContextOptions<RadarDbContext> options) : base(options)
    {
    }

    public DbSet<SymbolUniverseEntry> SymbolUniverse => Set<SymbolUniverseEntry>();
    public DbSet<CandleBar> Candles => Set<CandleBar>();
    public DbSet<OpenInterestSnapshot> OpenInterestSnapshots => Set<OpenInterestSnapshot>();
    public DbSet<FundingRateSnapshot> FundingRates => Set<FundingRateSnapshot>();
    public DbSet<PositioningSnapshot> PositioningSnapshots => Set<PositioningSnapshot>();
    public DbSet<RadarSignal> Signals => Set<RadarSignal>();
    public DbSet<AlertNotification> Notifications => Set<AlertNotification>();
    public DbSet<ActivityLogEntry> ActivityLogs => Set<ActivityLogEntry>();
    public DbSet<RadarSetting> Settings => Set<RadarSetting>();
    public DbSet<RadarBotTrade> BotTrades => Set<RadarBotTrade>();

    protected override void OnModelCreating(ModelBuilder modelBuilder)
    {
        modelBuilder.Entity<SymbolUniverseEntry>(e =>
        {
            e.ToTable("symbol_universe");
            e.HasKey(x => x.Symbol);
            e.Property(x => x.Symbol).HasMaxLength(32);
            e.Property(x => x.BaseAsset).HasMaxLength(32);
            e.Property(x => x.QuoteAsset).HasMaxLength(16);
            e.Property(x => x.ContractType).HasMaxLength(32);
            e.Property(x => x.Status).HasMaxLength(32);
            e.HasIndex(x => x.IsTradable);
        });

        modelBuilder.Entity<CandleBar>(e =>
        {
            e.ToTable("candles");
            e.HasKey(x => x.Id);
            e.Property(x => x.Id).ValueGeneratedOnAdd();
            e.Property(x => x.Symbol).HasMaxLength(32);
            e.Property(x => x.Interval).HasMaxLength(8);
            e.HasIndex(x => new { x.Symbol, x.Interval, x.OpenTime }).IsUnique();
            e.HasIndex(x => x.OpenTime);
        });

        modelBuilder.Entity<OpenInterestSnapshot>(e =>
        {
            e.ToTable("open_interest_snapshots");
            e.HasKey(x => x.Id);
            e.Property(x => x.Id).ValueGeneratedOnAdd();
            e.Property(x => x.Symbol).HasMaxLength(32);
            e.HasIndex(x => new { x.Symbol, x.CapturedAt });
        });

        modelBuilder.Entity<FundingRateSnapshot>(e =>
        {
            e.ToTable("funding_rates");
            e.HasKey(x => x.Id);
            e.Property(x => x.Id).ValueGeneratedOnAdd();
            e.Property(x => x.Symbol).HasMaxLength(32);
            e.HasIndex(x => new { x.Symbol, x.FundingTime }).IsUnique();
        });

        modelBuilder.Entity<PositioningSnapshot>(e =>
        {
            e.ToTable("positioning_snapshots");
            e.HasKey(x => x.Id);
            e.Property(x => x.Id).ValueGeneratedOnAdd();
            e.Property(x => x.Symbol).HasMaxLength(32);
            e.HasIndex(x => new { x.Symbol, x.CapturedAt });
        });

        modelBuilder.Entity<RadarSignal>(e =>
        {
            e.ToTable("signals");
            e.HasKey(x => x.Id);
            e.Property(x => x.Id).ValueGeneratedOnAdd();
            e.Property(x => x.Symbol).HasMaxLength(32);
            e.Property(x => x.Reason).HasMaxLength(512);
            e.HasIndex(x => x.CreatedAt);
            e.HasIndex(x => new { x.Symbol, x.CreatedAt });
            e.HasIndex(x => x.Score);
            e.HasIndex(x => new { x.AlertCreated, x.Outcome, x.CreatedAt });
        });

        modelBuilder.Entity<AlertNotification>(e =>
        {
            e.ToTable("notifications");
            e.HasKey(x => x.Id);
            e.Property(x => x.Id).ValueGeneratedOnAdd();
            e.Property(x => x.Symbol).HasMaxLength(32);
            e.Property(x => x.Title).HasMaxLength(160);
            e.Property(x => x.Body).HasMaxLength(1000);
            e.HasIndex(x => x.CreatedAt);
            e.HasIndex(x => x.IsRead);
            e.HasIndex(x => new { x.IsRead, x.CreatedAt });
            e.HasIndex(x => new { x.SignalId, x.IsResult });
        });

        modelBuilder.Entity<ActivityLogEntry>(e =>
        {
            e.ToTable("activity_logs");
            e.HasKey(x => x.Id);
            e.Property(x => x.Id).ValueGeneratedOnAdd();
            e.Property(x => x.Level).HasMaxLength(16);
            e.Property(x => x.Source).HasMaxLength(64);
            e.Property(x => x.Message).HasMaxLength(1000);
            e.HasIndex(x => x.CreatedAt);
        });

        modelBuilder.Entity<RadarSetting>(e =>
        {
            e.ToTable("radar_settings");
            e.HasKey(x => x.Key);
            e.Property(x => x.Key).HasMaxLength(128);
            e.Property(x => x.Value).HasMaxLength(4000);
        });

        modelBuilder.Entity<RadarBotTrade>(e =>
        {
            e.ToTable("bot_trades");
            e.HasKey(x => x.Id);
            e.Property(x => x.Id).ValueGeneratedOnAdd();
            e.Property(x => x.Symbol).HasMaxLength(32);
            e.Property(x => x.Side).HasMaxLength(8);
            e.Property(x => x.EntryOrderId).HasMaxLength(64);
            e.Property(x => x.StopOrderId).HasMaxLength(64);
            e.Property(x => x.TakeProfitOrderId).HasMaxLength(64);
            e.Property(x => x.ScaleStage).HasMaxLength(16);
            e.Property(x => x.StrategyKind).HasMaxLength(48);
            e.Property(x => x.Status).HasMaxLength(16);
            e.HasIndex(x => x.OpenedAt);
            e.HasIndex(x => new { x.IsAuto, x.OpenedAt });
            e.HasIndex(x => new { x.Symbol, x.OpenedAt });
            e.HasIndex(x => x.Status);
        });
    }
}

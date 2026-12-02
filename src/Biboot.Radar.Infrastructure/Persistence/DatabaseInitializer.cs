using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;

namespace Biboot.Radar.Infrastructure.Persistence;

public static class DatabaseInitializer
{
    public static async Task InitializeAsync(IServiceProvider services, CancellationToken ct = default)
    {
        using var scope = services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<RadarDbContext>();
        var logger = scope.ServiceProvider.GetRequiredService<ILogger<RadarDbContext>>();

        await db.Database.EnsureCreatedAsync(ct);
        await EnsureSchemaPatchesAsync(db, logger, ct);

        // Best-effort Timescale hypertables; ignore if extension unavailable.
        try
        {
            await db.Database.ExecuteSqlRawAsync("CREATE EXTENSION IF NOT EXISTS timescaledb CASCADE;", ct);
            await TryHypertableAsync(db, """SELECT create_hypertable('candles', 'OpenTime', if_not_exists => TRUE, migrate_data => TRUE);""", "candles", logger, ct);
            await TryHypertableAsync(db, """SELECT create_hypertable('open_interest_snapshots', 'CapturedAt', if_not_exists => TRUE, migrate_data => TRUE);""", "open_interest_snapshots", logger, ct);
            await TryHypertableAsync(db, """SELECT create_hypertable('funding_rates', 'FundingTime', if_not_exists => TRUE, migrate_data => TRUE);""", "funding_rates", logger, ct);
            await TryHypertableAsync(db, """SELECT create_hypertable('signals', 'CreatedAt', if_not_exists => TRUE, migrate_data => TRUE);""", "signals", logger, ct);
            await TryHypertableAsync(db, """SELECT create_hypertable('notifications', 'CreatedAt', if_not_exists => TRUE, migrate_data => TRUE);""", "notifications", logger, ct);
        }
        catch (Exception ex)
        {
            logger.LogWarning(ex, "TimescaleDB setup skipped (extension may be unavailable)");
        }
    }

    private static async Task EnsureSchemaPatchesAsync(RadarDbContext db, ILogger logger, CancellationToken ct)
    {
        try
        {
            await db.Database.ExecuteSqlRawAsync(
                """
                CREATE TABLE IF NOT EXISTS activity_logs (
                    "Id" BIGSERIAL PRIMARY KEY,
                    "CreatedAt" TIMESTAMPTZ NOT NULL,
                    "Level" VARCHAR(16) NOT NULL,
                    "Source" VARCHAR(64) NOT NULL,
                    "Message" VARCHAR(1000) NOT NULL
                );
                CREATE INDEX IF NOT EXISTS "IX_activity_logs_CreatedAt" ON activity_logs ("CreatedAt");

                CREATE TABLE IF NOT EXISTS notifications (
                    "Id" BIGSERIAL PRIMARY KEY,
                    "SignalId" BIGINT NULL,
                    "Symbol" VARCHAR(32) NOT NULL,
                    "Side" INTEGER NOT NULL,
                    "Kind" INTEGER NOT NULL,
                    "Tier" INTEGER NOT NULL,
                    "Score" INTEGER NOT NULL,
                    "Title" VARCHAR(160) NOT NULL,
                    "Body" VARCHAR(1000) NOT NULL,
                    "Entry" NUMERIC NOT NULL,
                    "StopLoss" NUMERIC NOT NULL,
                    "TakeProfit1" NUMERIC NOT NULL,
                    "TakeProfit2" NUMERIC NOT NULL,
                    "TakeProfit3" NUMERIC NOT NULL,
                    "IsRead" BOOLEAN NOT NULL DEFAULT FALSE,
                    "CreatedAt" TIMESTAMPTZ NOT NULL
                );

                ALTER TABLE signals ADD COLUMN IF NOT EXISTS "AlertCreated" BOOLEAN NOT NULL DEFAULT FALSE;
                ALTER TABLE signals ADD COLUMN IF NOT EXISTS "Outcome" INTEGER NOT NULL DEFAULT 0;
                ALTER TABLE signals ADD COLUMN IF NOT EXISTS "ExitPrice" NUMERIC NULL;
                ALTER TABLE signals ADD COLUMN IF NOT EXISTS "ResolvedAt" TIMESTAMPTZ NULL;
                ALTER TABLE signals ADD COLUMN IF NOT EXISTS "OutcomeNotified" BOOLEAN NOT NULL DEFAULT FALSE;

                ALTER TABLE notifications ADD COLUMN IF NOT EXISTS "Outcome" INTEGER NOT NULL DEFAULT 0;
                ALTER TABLE notifications ADD COLUMN IF NOT EXISTS "ExitPrice" NUMERIC NULL;
                ALTER TABLE notifications ADD COLUMN IF NOT EXISTS "ResolvedAt" TIMESTAMPTZ NULL;
                ALTER TABLE notifications ADD COLUMN IF NOT EXISTS "IsResult" BOOLEAN NOT NULL DEFAULT FALSE;

                CREATE TABLE IF NOT EXISTS positioning_snapshots (
                    "Id" BIGSERIAL PRIMARY KEY,
                    "Symbol" VARCHAR(32) NOT NULL,
                    "GlobalLongAccount" NUMERIC NOT NULL DEFAULT 0,
                    "GlobalShortAccount" NUMERIC NOT NULL DEFAULT 0,
                    "GlobalLongShortRatio" NUMERIC NOT NULL DEFAULT 0,
                    "TopTraderLongShortRatio" NUMERIC NOT NULL DEFAULT 0,
                    "TopTraderPositionRatio" NUMERIC NOT NULL DEFAULT 0,
                    "TakerBuySellRatio" NUMERIC NOT NULL DEFAULT 0,
                    "CapturedAt" TIMESTAMPTZ NOT NULL
                );
                CREATE INDEX IF NOT EXISTS "IX_positioning_snapshots_Symbol_CapturedAt"
                    ON positioning_snapshots ("Symbol", "CapturedAt");
                """,
                ct);
        }
        catch (Exception ex)
        {
            logger.LogWarning(ex, "Schema patch skipped");
        }
    }

    private static async Task TryHypertableAsync(
        RadarDbContext db,
        string sql,
        string table,
        ILogger logger,
        CancellationToken ct)
    {
        try
        {
            await db.Database.ExecuteSqlRawAsync(sql, ct);
        }
        catch (Exception ex)
        {
            logger.LogDebug(ex, "Hypertable creation skipped for {Table}", table);
        }
    }
}

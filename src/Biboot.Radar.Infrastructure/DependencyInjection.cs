using Biboot.Radar.Domain.Options;
using Biboot.Radar.Infrastructure.Binance;
using Biboot.Radar.Infrastructure.Persistence;
using Biboot.Radar.Infrastructure.Redis;
using Biboot.Radar.Infrastructure.Services;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using StackExchange.Redis;

namespace Biboot.Radar.Infrastructure;

public static class DependencyInjection
{
    public static IServiceCollection AddRadarInfrastructure(this IServiceCollection services, IConfiguration configuration)
    {
        services.Configure<RadarOptions>(configuration.GetSection(RadarOptions.SectionName));
        services.Configure<BinanceOptions>(configuration.GetSection(BinanceOptions.SectionName));
        services.Configure<RedisOptions>(configuration.GetSection(RedisOptions.SectionName));

        var connectionString = configuration.GetConnectionString("Radar")
                               ?? "Host=localhost;Port=5432;Database=biboot_radar;Username=radar;Password=radar";

        services.AddDbContext<RadarDbContext>(options =>
            options.UseNpgsql(connectionString));

        services.AddHttpClient<IBinanceRestClient, BinanceRestClient>();
        services.AddHttpClient(nameof(ExternalSignalIntelService));
        services.AddSingleton<IBinanceAggTradeHub, BinanceAggTradeHub>();
        services.AddSingleton<IExternalSignalIntelService, ExternalSignalIntelService>();

        var redisConnection = configuration.GetSection(RedisOptions.SectionName)["ConnectionString"]
                              ?? "localhost:6379";
        var useInMemoryCache = configuration.GetValue("Radar:UseInMemoryCache", false);

        if (useInMemoryCache)
        {
            services.AddSingleton<IRadarCache, InMemoryRadarCache>();
        }
        else
        {
            services.AddSingleton<IConnectionMultiplexer>(_ =>
                ConnectionMultiplexer.Connect(redisConnection));
            services.AddSingleton<IRadarCache, RadarCache>();
        }

        services.AddSingleton<IRadarActivityService, RadarActivityService>();
        services.AddSingleton<ISymbolAnalysisService, SymbolAnalysisService>();
        services.AddScoped<IUniverseFilterService, UniverseFilterService>();
        services.AddSingleton<IMarketDataCollectorService, MarketDataCollectorService>();
        services.AddSingleton<ISignalScanService, SignalScanService>();
        services.AddSingleton<ISignalOutcomeService, SignalOutcomeService>();
        services.AddSingleton<IFilterBacktestService, FilterBacktestService>();

        return services;
    }
}

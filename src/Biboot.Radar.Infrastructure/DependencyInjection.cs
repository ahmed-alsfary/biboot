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
        services.Configure<TradingOptions>(configuration.GetSection(TradingOptions.SectionName));
        services.Configure<RedisOptions>(configuration.GetSection(RedisOptions.SectionName));

        var connectionString = configuration.GetConnectionString("Radar")
                               ?? "Host=localhost;Port=5432;Database=biboot_radar;Username=radar;Password=radar";

        services.AddDbContext<RadarDbContext>(options =>
            options.UseNpgsql(connectionString));

        services.AddHttpClient<IBinanceRestClient, BinanceRestClient>();
        services.AddHttpClient(nameof(BinanceFuturesTradeClient));
        services.AddHttpClient(nameof(ExternalSignalIntelService));
        services.AddHttpClient(nameof(CoinLabAnalysisService), client =>
        {
            client.BaseAddress = new Uri("https://fapi.binance.com/");
            client.Timeout = TimeSpan.FromSeconds(45);
            client.DefaultRequestHeaders.TryAddWithoutValidation("User-Agent", "biboot-coin-lab");
        });
        services.AddSingleton<ICoinLabAnalysisService, CoinLabAnalysisService>();
        services.AddSingleton<IBinanceAggTradeHub, BinanceAggTradeHub>();
        services.AddSingleton<IBinanceFuturesTradeClient, BinanceFuturesTradeClient>();
        services.AddSingleton<IExternalSignalIntelService, ExternalSignalIntelService>();
        services.AddSingleton<ITradeExecutionService, TradeExecutionService>();
        services.AddSingleton<ITradeKpiService, TradeKpiService>();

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
        services.AddSingleton<ICandleCacheDownloadService, CandleCacheDownloadService>();
        services.AddSingleton<IFlowScanService, FlowScanService>();

        return services;
    }
}

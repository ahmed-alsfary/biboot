using Biboot.Radar.Infrastructure;
using Biboot.Radar.Infrastructure.Persistence;
using Biboot.Radar.Worker.Workers;

var builder = Host.CreateApplicationBuilder(args);

builder.Services.AddRadarInfrastructure(builder.Configuration);
builder.Services.AddHostedService<RadarOrchestratorWorker>();

var host = builder.Build();

await DatabaseInitializer.InitializeAsync(host.Services);

await host.RunAsync();

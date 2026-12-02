using Azure.Messaging.ServiceBus;
using HackerNewsBestStories.Data;
using HackerNewsBestStories.Data.Repositories;
using Microsoft.EntityFrameworkCore;
using HackerNewsBestStories.Worker;

var builder = Host.CreateApplicationBuilder(args);
builder.Services.AddSingleton(_ => new ServiceBusClient(
    builder.Configuration.GetConnectionString("ServiceBus")
    ?? throw new InvalidOperationException("ServiceBus connection required")));
var postgresConnection = builder.Configuration.GetConnectionString("Postgres")
    ?? throw new InvalidOperationException("Postgres connection required");
builder.Services.AddDbContextFactory<HackerNewsDbContext>(options => options.UseNpgsql(postgresConnection));
builder.Services.AddSingleton<IRankingRepository, RankingRepository>();
builder.Services.AddHostedService<SnapshotWorker>();
await builder.Build().RunAsync();

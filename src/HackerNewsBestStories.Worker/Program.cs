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
using var host = builder.Build();
// Run schema migrations once before starting the message consumer.
// Deploy a single migration-running Worker instance (EF Core 8).
var factory = host.Services.GetRequiredService<IDbContextFactory<HackerNewsDbContext>>();
await using (var context = await factory.CreateDbContextAsync())
{
    await context.Database.MigrateAsync();
}
await host.RunAsync();

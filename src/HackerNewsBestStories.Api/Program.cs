using HackerNewsBestStories.Data;
using HackerNewsBestStories.Api.Security;
using Microsoft.OpenApi;
using HackerNewsBestStories.Data.Repositories;
using Microsoft.EntityFrameworkCore;
using Azure.Messaging.ServiceBus;
using HackerNewsBestStories.Api.Options;
using HackerNewsBestStories.Api.Services;
using Microsoft.Extensions.Options;
using StackExchange.Redis;

var builder = WebApplication.CreateBuilder(args);

builder.Services.AddControllers();
builder.Services.AddSingleton<TimeProvider>(TimeProvider.System);
builder.Services.AddEndpointsApiExplorer();
builder.Services.AddSwaggerGen(options =>
{
    options.OperationFilter<RankingHeadersFilter>();
    options.AddSecurityDefinition("Bearer", new OpenApiSecurityScheme
    {
        Type = SecuritySchemeType.Http,
        Scheme = "bearer",
        BearerFormat = "JWT"
    });
    options.AddSecurityRequirement(document => new OpenApiSecurityRequirement
    {
        [new OpenApiSecuritySchemeReference("Bearer", document)] = []
    });
});
builder.Services.AddRankingAuthentication(builder.Configuration);
builder.Services.AddHealthChecks();

builder.Services
    .AddOptions<HackerNewsOptions>()
    .Bind(builder.Configuration.GetSection(HackerNewsOptions.SectionName))
    .Validate(options => options.CacheSeconds > 0, "CacheSeconds must be positive.")
    .Validate(options => options.MaxStaleSeconds >= 0, "MaxStaleSeconds must not be negative.")
    .Validate(options => options.RefreshRetrySeconds > 0, "RefreshRetrySeconds must be positive.")
    .Validate(options => options.MaxConcurrency > 0, "MaxConcurrency must be positive.")
    .Validate(options => options.TimeoutSeconds > 0, "TimeoutSeconds must be positive.")
    .Validate(options => options.MaxRequestedStories > 0, "MaxRequestedStories must be positive.")
    .Validate(options => options.RefreshRetryWithDataSeconds > 0 && options.RefreshLeaseSeconds > 0,
        "Distributed refresh intervals must be positive.")
    .ValidateOnStart();

builder.Services.AddHttpClient(HackerNewsClient.ClientName, (serviceProvider, client) =>
{
    var options = serviceProvider.GetRequiredService<IOptions<HackerNewsOptions>>().Value;

    client.BaseAddress = new Uri(options.BaseUrl);
    client.Timeout = TimeSpan.FromSeconds(options.TimeoutSeconds);
});

builder.Services.AddSingleton<IConnectionMultiplexer>(_ =>
    ConnectionMultiplexer.Connect(builder.Configuration["Redis:ConnectionString"]
        ?? "localhost:6379,abortConnect=false"));
builder.Services.AddSingleton<IRedisSnapshotStore, RedisSnapshotStore>();
var postgresConnection = builder.Configuration.GetConnectionString("Postgres");
if (!string.IsNullOrWhiteSpace(postgresConnection))
{
    builder.Services.AddDbContextFactory<HackerNewsDbContext>(options => options.UseNpgsql(postgresConnection));
    builder.Services.AddSingleton<IRankingRepository, RankingRepository>();
    builder.Services.AddSingleton<IPostgresSnapshotStore, PostgresSnapshotStore>();
}
var busConnection = builder.Configuration.GetConnectionString("ServiceBus");
if (!string.IsNullOrWhiteSpace(busConnection))
{
    builder.Services.AddSingleton(_ => new ServiceBusClient(busConnection));
    builder.Services.AddSingleton<ISnapshotPublisher, SnapshotPublisher>();
}

builder.Services.AddSingleton<IHackerNewsClient, HackerNewsClient>();
builder.Services.AddSingleton<IBestStoriesService, BestStoriesService>();

var app = builder.Build();

if (app.Environment.IsDevelopment())
{
    app.UseSwagger();
    app.UseSwaggerUI();
}

app.UseAuthentication();
app.UseAuthorization();

app.MapHealthChecks("/health/live").AllowAnonymous();
app.MapHealthChecks("/health/ready").AllowAnonymous();
app.MapControllers();

app.Run();

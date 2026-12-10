using Microsoft.AspNetCore.RateLimiting;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Options;
using SportsData.Api.Domain;
using SportsData.Api.Infrastructure;
using SportsData.Api.Providers;
using SportsData.Api.Services;
using System.Threading.RateLimiting;

var builder = WebApplication.CreateBuilder(args);
var feed = builder.Configuration.GetSection("Feed").Get<FeedOptions>() ?? new();
var simulation = string.Equals(feed.Mode, "Simulation", StringComparison.OrdinalIgnoreCase);
if (!simulation && !string.Equals(feed.Mode, "Live", StringComparison.OrdinalIgnoreCase)) throw new InvalidOperationException("Feed:Mode must be Simulation or Live");
if (feed.PollSeconds < 30 || feed.SimulationPollSeconds < 2 || feed.TimeoutSeconds < 1 || feed.StaleAfterSeconds < 1 || feed.FailureThreshold < 1 || feed.CircuitSeconds < 1) throw new InvalidOperationException("Invalid feed timing configuration");
if (!simulation && string.IsNullOrWhiteSpace(feed.ApiFootballKey) && string.IsNullOrWhiteSpace(feed.FootballDataKey)) throw new InvalidOperationException("Live mode requires at least one API key");
builder.Services.Configure<FeedOptions>(builder.Configuration.GetSection("Feed"));
builder.Services.AddOpenApi();
builder.Services.AddProblemDetails();
builder.Services.AddRateLimiter(o => { o.RejectionStatusCode = 429; o.AddFixedWindowLimiter("api", opt => { opt.PermitLimit = 300; opt.Window = TimeSpan.FromMinutes(1); opt.QueueLimit = 0; opt.AutoReplenishment = true; }); });
var sql = string.Equals(builder.Configuration["Storage:Provider"], "SqlServer", StringComparison.OrdinalIgnoreCase);
if (sql)
{
    var cs = builder.Configuration.GetConnectionString("Sports") ?? throw new InvalidOperationException("SQL connection string missing");
    builder.Services.AddDbContextFactory<SportsDb>(o => o.UseSqlServer(cs, s => s.EnableRetryOnFailure(3)));
    builder.Services.AddSingleton<IMatchStore, SqlMatchStore>();
}
else builder.Services.AddSingleton<IMatchStore, MemoryMatchStore>();
if (string.Equals(builder.Configuration["Cache:Provider"], "Redis", StringComparison.OrdinalIgnoreCase))
    builder.Services.AddStackExchangeRedisCache(o => { o.Configuration = builder.Configuration["Cache:Connection"] ?? "localhost:6379,abortConnect=false"; o.InstanceName = "SportsData:"; });
else builder.Services.AddDistributedMemoryCache();
builder.Services.AddSingleton<SnapshotCache>();
builder.Services.AddSingleton<ProviderMonitor>();
builder.Services.AddSingleton<SimulationControl>();
if (simulation)
{
    builder.Services.AddSingleton<IFeedProvider>(sp => new SimulationProvider(sp.GetRequiredService<SimulationControl>(), false));
    builder.Services.AddSingleton<IFeedProvider>(sp => new SimulationProvider(sp.GetRequiredService<SimulationControl>(), true));
}
else
{
    builder.Services.AddHttpClient<ApiFootballProvider>(c => { c.BaseAddress = new("https://v3.football.api-sports.io/"); c.Timeout = Timeout.InfiniteTimeSpan; });
    builder.Services.AddHttpClient<FootballDataProvider>(c => { c.BaseAddress = new("https://api.football-data.org/v4/"); c.Timeout = Timeout.InfiniteTimeSpan; });
    builder.Services.AddSingleton<IFeedProvider>(sp => sp.GetRequiredService<ApiFootballProvider>());
    builder.Services.AddSingleton<IFeedProvider>(sp => sp.GetRequiredService<FootballDataProvider>());
}
builder.Services.AddSingleton<IngestionEngine>();
builder.Services.AddHostedService<PollWorker>();
var app = builder.Build();
if (sql)
{
    // Development bootstrap only; migrations and a least-privilege login are recommended for production.
    var factory = app.Services.GetRequiredService<IDbContextFactory<SportsDb>>();
    for (var attempt = 1; ; attempt++)
    {
        try { await using var db = await factory.CreateDbContextAsync(); await db.Database.EnsureCreatedAsync(); break; }
        catch when (attempt < 15) { app.Logger.LogWarning("Waiting for SQL Server (attempt {Attempt})", attempt); await Task.Delay(3000); }
    }
}
app.UseExceptionHandler();
app.UseDefaultFiles(); app.UseStaticFiles();
app.UseRateLimiter();
app.MapOpenApi();
app.UseSwaggerUI(o => o.SwaggerEndpoint("/openapi/v1.json", "SportsData API v1"));
app.MapGet("/health/live", () => Results.Ok(new { status = "alive" }));
app.MapGet("/health", async (IMatchStore store, SnapshotCache cache, IngestionEngine engine, CancellationToken ct) =>
{
    bool database; try { database = await store.CheckAsync(ct); } catch when (!ct.IsCancellationRequested) { database = false; }
    var cached = await cache.CheckAsync(ct); var ready = database && engine.Status.LastSuccess.HasValue;
    return Results.Json(new { status = ready ? (cached ? "healthy" : "degraded") : "not ready", database, cache = cached, storageProvider = sql ? "SQL Server" : "Memory", feed = engine.Status }, statusCode: ready ? 200 : 503);
});
var api = app.MapGroup("/api").RequireRateLimiting("api");
api.MapGet("/system", (IngestionEngine engine, ProviderMonitor monitor, SnapshotCache cache) => new { poll = engine.Status, providers = monitor.Read(), cache = cache.Metrics, storage = sql ? "SQL Server" : "Memory", simulation });
api.MapGet("/providers/status", (ProviderMonitor monitor) => monitor.Read());
api.MapGet("/matches", async (IngestionEngine engine, CancellationToken ct) => await engine.ReadAsync(ct));
api.MapGet("/matches/live", async (IngestionEngine engine, CancellationToken ct) =>
{
    var all = await engine.ReadAsync(ct); var live = all.Where(m => Normalization.IsLive(m.Match.Status)).ToArray();
    return live.Length == 0 && (engine.Status.State is "Unavailable" or "Starting" or "Storage error") ? Results.Json(new { error = "No live snapshot available", feed = engine.Status }, statusCode: 503) : Results.Ok(live);
});
api.MapGet("/matches/history", async (IngestionEngine engine, string? league, int? page, int? pageSize, CancellationToken ct) =>
{
    var size = Math.Clamp(pageSize ?? 25, 1, 100); var p = Math.Clamp(page ?? 1, 1, 100000); var all = (await engine.ReadAsync(ct)).Where(m => m.Match.Status == "FINISHED" && (league is null || string.Equals(m.Match.League, league, StringComparison.OrdinalIgnoreCase))).OrderByDescending(m => m.Match.Kickoff).ToArray();
    return Results.Ok(new { page = p, pageSize = size, total = all.Length, items = all.Skip((p - 1) * size).Take(size) });
});
api.MapGet("/matches/{id}", async (string id, IngestionEngine engine, CancellationToken ct) => { var item = (await engine.ReadAsync(ct)).FirstOrDefault(m => m.Match.Id == id); return item is null ? Results.NotFound() : Results.Ok(item); });
api.MapGet("/matches/{id}/events", async (string id, IngestionEngine engine, CancellationToken ct) => { var item = (await engine.ReadAsync(ct)).FirstOrDefault(m => m.Match.Id == id); return item is null ? Results.NotFound() : Results.Ok(new { matchId = id, events = item.Match.Events, available = item.Match.Events is not null, isStale = item.EventsStale, observedAt = item.Match.EventsObservedAt, coverage = "Provider-dependent; may be partial" }); });
api.MapGet("/leagues", async (IngestionEngine engine, CancellationToken ct) =>
    feed.Leagues.Concat((await engine.ReadAsync(ct)).Select(v => v.Match.League)).Distinct(StringComparer.OrdinalIgnoreCase).OrderBy(x => x, StringComparer.OrdinalIgnoreCase).ToArray());
// Only simulation exposes mutating actions. The compose port is loopback-bound by default.
if (simulation)
{
    api.MapGet("/demo/state", (SimulationControl control) => control.Read());
    api.MapPost("/demo/{action}", async (string action, SimulationControl control, IngestionEngine engine, ProviderMonitor monitor, CancellationToken ct) =>
    {
        if (action is not ("primary-down" or "primary-up" or "backup-down" or "backup-up" or "goal")) return Results.BadRequest(new { error = "Unknown demo action" });
        var result = await engine.PollAsync(ct, () => { control.Apply(action); if (action == "primary-up") monitor.Reset("Simulated primary"); if (action == "backup-up") monitor.Reset("Simulated backup"); });
        return Results.Ok(result);
    });
}
app.Run();
public partial class Program { }

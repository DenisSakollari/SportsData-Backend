using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Caching.Distributed;
using SportsData.Api.Domain;
namespace SportsData.Api.Infrastructure;

public static class WireJson
{
    public static readonly JsonSerializerOptions Options = new(JsonSerializerDefaults.Web);
}
public sealed class MemoryMatchStore : IMatchStore
{
    private readonly object gate = new();
    private readonly Dictionary<string, MatchSnapshot> matches = new();
    private readonly Dictionary<(string, string), string> mappings = new();
    public Task<MatchSnapshot?> FindAsync(string id, CancellationToken ct) { lock (gate) return Task.FromResult(matches.GetValueOrDefault(id)); }
    public Task<string?> ResolveIdAsync(string provider, string externalId, CancellationToken ct) { lock (gate) return Task.FromResult(mappings.GetValueOrDefault((provider, externalId))); }
    public Task SaveAsync(IReadOnlyList<MatchSnapshot> items, CancellationToken ct)
    { lock (gate) foreach (var m in items) { matches[m.Id] = m; mappings[(m.Provider, m.ExternalId)] = m.Id; } return Task.CompletedTask; }
    public Task<IReadOnlyList<MatchSnapshot>> ListAsync(CancellationToken ct) { lock (gate) return Task.FromResult<IReadOnlyList<MatchSnapshot>>(matches.Values.OrderByDescending(m => m.Kickoff).ToArray()); }
    public Task<bool> CheckAsync(CancellationToken ct) => Task.FromResult(true);
}
public sealed class MatchRow
{
    public string Id { get; set; } = "";
    public string League { get; set; } = "";
    public string Status { get; set; } = "";
    public DateTimeOffset Kickoff { get; set; }
    public bool IsSimulated { get; set; }
    public string SnapshotJson { get; set; } = "";
}
public sealed class ProviderMapping
{
    public string Provider { get; set; } = "";
    public string ExternalId { get; set; } = "";
    public string MatchId { get; set; } = "";
}
public sealed class SportsDb(DbContextOptions<SportsDb> options) : DbContext(options)
{
    public DbSet<MatchRow> Matches => Set<MatchRow>();
    public DbSet<ProviderMapping> ProviderMappings => Set<ProviderMapping>();
    protected override void OnModelCreating(ModelBuilder b)
    {
        b.Entity<MatchRow>().HasKey(x => x.Id);
        b.Entity<MatchRow>().Property(x => x.Id).HasMaxLength(32);
        b.Entity<MatchRow>().Property(x => x.League).HasMaxLength(100);
        b.Entity<MatchRow>().Property(x => x.Status).HasMaxLength(20);
        b.Entity<MatchRow>().HasIndex(x => new { x.IsSimulated, x.Status, x.Kickoff });
        b.Entity<ProviderMapping>().HasKey(x => new { x.Provider, x.ExternalId });
        b.Entity<ProviderMapping>().Property(x => x.Provider).HasMaxLength(64);
        b.Entity<ProviderMapping>().Property(x => x.ExternalId).HasMaxLength(128);
        b.Entity<ProviderMapping>().Property(x => x.MatchId).HasMaxLength(32);
        b.Entity<ProviderMapping>().HasOne<MatchRow>().WithMany().HasForeignKey(x => x.MatchId);
    }
}
public sealed class SqlMatchStore(IDbContextFactory<SportsDb> factory) : IMatchStore
{
    private static MatchSnapshot Decode(MatchRow row) => JsonSerializer.Deserialize<MatchSnapshot>(row.SnapshotJson, WireJson.Options) ?? throw new InvalidDataException("Invalid persisted snapshot");
    public async Task<MatchSnapshot?> FindAsync(string id, CancellationToken ct)
    { await using var db = await factory.CreateDbContextAsync(ct); var row = await db.Matches.AsNoTracking().SingleOrDefaultAsync(x => x.Id == id, ct); return row is null ? null : Decode(row); }
    public async Task<string?> ResolveIdAsync(string provider, string externalId, CancellationToken ct)
    { await using var db = await factory.CreateDbContextAsync(ct); return await db.ProviderMappings.AsNoTracking().Where(x => x.Provider == provider && x.ExternalId == externalId).Select(x => x.MatchId).SingleOrDefaultAsync(ct); }
    public async Task SaveAsync(IReadOnlyList<MatchSnapshot> items, CancellationToken ct)
    {
        if (items.Count == 0) return;
        await using var db = await factory.CreateDbContextAsync(ct);
        // One SaveChanges transaction; single ingestion writer. External mappings remain stable across polls.
        foreach (var m in items)
        {
            var row = await db.Matches.FindAsync(new object?[] { m.Id }, ct);
            if (row is null) { row = new() { Id = m.Id }; db.Matches.Add(row); }
            row.League = m.League; row.Status = m.Status; row.Kickoff = m.Kickoff; row.IsSimulated = m.IsSimulated;
            row.SnapshotJson = JsonSerializer.Serialize(m, WireJson.Options);
            var map = await db.ProviderMappings.FindAsync(new object?[] { m.Provider, m.ExternalId }, ct);
            if (map is null) db.ProviderMappings.Add(new() { Provider = m.Provider, ExternalId = m.ExternalId, MatchId = m.Id });
            else if (map.MatchId != m.Id) throw new InvalidDataException("Conflicting provider match mapping");
        }
        await db.SaveChangesAsync(ct);
    }
    public async Task<IReadOnlyList<MatchSnapshot>> ListAsync(CancellationToken ct)
    { await using var db = await factory.CreateDbContextAsync(ct); return (await db.Matches.AsNoTracking().OrderByDescending(x => x.Kickoff).ToListAsync(ct)).Select(Decode).ToArray(); }
    public async Task<bool> CheckAsync(CancellationToken ct)
    { await using var db = await factory.CreateDbContextAsync(ct); return await db.Database.CanConnectAsync(ct); }
}
public sealed class SnapshotCache(IDistributedCache cache, IMatchStore store, IConfiguration config, ILogger<SnapshotCache> log)
{
    private readonly string key = "sports:v1:" + (config["Feed:Mode"] ?? "Simulation").ToLowerInvariant();
    private long hits, misses, errors;
    public object Metrics => new { hits = Interlocked.Read(ref hits), misses = Interlocked.Read(ref misses), errors = Interlocked.Read(ref errors), provider = config["Cache:Provider"] ?? "Memory" };
    private bool Mode(MatchSnapshot m) => m.IsSimulated == !string.Equals(config["Feed:Mode"], "Live", StringComparison.OrdinalIgnoreCase);
    public async Task<IReadOnlyList<MatchSnapshot>> ReadAsync(CancellationToken ct)
    {
        try
        {
            var value = await cache.GetStringAsync(key, ct);
            if (value is not null && JsonSerializer.Deserialize<MatchSnapshot[]>(value, WireJson.Options) is { } snapshots)
            { Interlocked.Increment(ref hits); return snapshots; }
        }
        catch (Exception ex) when (!ct.IsCancellationRequested) { Interlocked.Increment(ref errors); log.LogWarning("Cache read failed ({Type}); reading storage", ex.GetType().Name); }
        Interlocked.Increment(ref misses);
        return (await store.ListAsync(ct)).Where(Mode).ToArray();
    }
    public async Task RefreshAsync(CancellationToken ct)
    {
        try
        {
            var items = (await store.ListAsync(ct)).Where(Mode).ToArray();
            await cache.SetStringAsync(key, JsonSerializer.Serialize(items, WireJson.Options), new DistributedCacheEntryOptions { AbsoluteExpirationRelativeToNow = TimeSpan.FromSeconds(Math.Max(60, (config.GetValue<int>("Feed:PollSeconds", 1800) + 60))) }, ct);
        }
        catch (Exception ex) when (!ct.IsCancellationRequested) { Interlocked.Increment(ref errors); log.LogWarning("Cache refresh failed ({Type})", ex.GetType().Name); try { await cache.RemoveAsync(key, ct); } catch when (!ct.IsCancellationRequested) { } }
    }
    public async Task<bool> CheckAsync(CancellationToken ct)
    { try { await cache.SetStringAsync(key + ":health", "ok", new DistributedCacheEntryOptions { AbsoluteExpirationRelativeToNow = TimeSpan.FromSeconds(15) }, ct); return true; } catch when (!ct.IsCancellationRequested) { return false; } }
}

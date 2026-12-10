using System.Diagnostics;
using Microsoft.Extensions.Options;
using SportsData.Api.Domain;
using SportsData.Api.Infrastructure;
using SportsData.Api.Providers;
namespace SportsData.Api.Services;

public sealed class ProviderMonitor
{
    private readonly object gate = new();
    private readonly Dictionary<string, ProviderStatus> states = new();
    public void Register(IFeedProvider p) { lock (gate) states[p.Name] = new(p.Name, p.Enabled ? "Ready" : "Disabled", 0, 0, 0, null, null, null, null); }
    public IReadOnlyList<ProviderStatus> Read() { lock (gate) return states.Values.ToArray(); }
    public bool CanTry(string name, DateTimeOffset now) { lock (gate) return states[name].State != "Disabled" && (states[name].RetryAfter is not { } retry || retry <= now); }
    public void Reset(string name) { lock (gate) if (states.TryGetValue(name, out var s)) states[name] = s with { State = "Ready", ConsecutiveFailures = 0, RetryAfter = null, LastError = null }; }
    public void Succeed(string name, long ms, DateTimeOffset now)
    { lock (gate) { var s = states[name]; states[name] = s with { State = "Healthy", Requests = s.Requests + 1, ConsecutiveFailures = 0, LastLatencyMs = ms, LastSuccess = now, RetryAfter = null, LastError = null }; } }
    public void Fail(string name, long ms, DateTimeOffset now, string error, TimeSpan? delay, int threshold, int circuitSeconds)
    { lock (gate) { var s = states[name]; var count = s.ConsecutiveFailures + 1; var cooldown = delay ?? (count >= threshold ? TimeSpan.FromSeconds(circuitSeconds) : (TimeSpan?)null); states[name] = s with { State = cooldown.HasValue ? "Circuit open" : "Failed", Requests = s.Requests + 1, Failures = s.Failures + 1, ConsecutiveFailures = count, LastLatencyMs = ms, RetryAfter = cooldown.HasValue ? now + cooldown.Value : null, LastError = error }; } }
}
public sealed class IngestionEngine
{
    private readonly IReadOnlyList<IFeedProvider> providers;
    private readonly FeedOptions options;
    private readonly IMatchStore store;
    private readonly SnapshotCache cache;
    private readonly ProviderMonitor monitor;
    private readonly ILogger<IngestionEngine> log;
    private readonly SemaphoreSlim gate = new(1, 1);
    private PollStatus status;
    public IngestionEngine(IEnumerable<IFeedProvider> providers, IOptions<FeedOptions> options, IMatchStore store, SnapshotCache cache, ProviderMonitor monitor, ILogger<IngestionEngine> log)
    {
        this.providers = providers.ToArray(); this.options = options.Value; this.store = store; this.cache = cache; this.monitor = monitor; this.log = log;
        status = new(this.options.Mode, null, null, null, "Starting", 0, 0, null);
        foreach (var p in this.providers) monitor.Register(p);
    }
    public PollStatus Status => Volatile.Read(ref status);
    private void Update(PollStatus s) => Volatile.Write(ref status, s);
    public async Task<PollStatus> PollAsync(CancellationToken ct, Action? beforePoll = null)
    {
        await gate.WaitAsync(ct);
        try
        {
            beforePoll?.Invoke();
            var started = DateTimeOffset.UtcNow; var old = Status; var rejected = 0;
            foreach (var provider in providers)
            {
                if (!monitor.CanTry(provider.Name, DateTimeOffset.UtcNow)) continue;
                var timer = Stopwatch.StartNew(); FeedBatch batch;
                var fallback = provider != providers.FirstOrDefault();
                var missingLive = 0;
                try
                {
                    using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
                    timeout.CancelAfter(TimeSpan.FromSeconds(options.TimeoutSeconds));
                    batch = await provider.FetchAsync(started, timeout.Token);
                    var relevant = (batch.Simulated ? batch.Matches.Where(m => options.Leagues.Contains(Normalization.League(m.League), StringComparer.OrdinalIgnoreCase)) : batch.Matches).ToArray();
                    var invalid = relevant.Count(m => !Normalization.Valid(m)); rejected += invalid;
                    if (invalid > 0)
                    {
                        if (batch.Simulated || invalid == relevant.Length) throw new FeedException($"Rejected {invalid} invalid match records");
                        log.LogWarning("Rejected {Count} invalid match records; retaining valid fixtures", invalid);
                        relevant = relevant.Where(Normalization.Valid).ToArray();
                    }
                    batch = batch with { Matches = relevant };
                    // Missing previously live fixtures on the same UTC day may mean partial feed coverage.
                    // Do not declare such a batch healthy when the other provider might cover the fixtures.
                    var prior = (await store.ListAsync(ct)).Where(m => m.IsSimulated == batch.Simulated && Normalization.IsLive(m.Status) && m.Kickoff.UtcDateTime.Date == started.UtcDateTime.Date).ToArray();
                    var ids = new HashSet<string>();
                    foreach (var m in relevant) ids.Add(await store.ResolveIdAsync(provider.Name, m.ExternalId, ct) ?? Normalization.MatchId(m, batch.Simulated));
                    missingLive = prior.Count(m => !ids.Contains(m.Id));
                    // Simulation requires equivalent feeds. Real providers can have different subscriptions.
                    // For the primary, only require continuity of its own live fixtures; backup-only
                    // fixtures must not prevent primary recovery.
                    if (batch.Simulated && missingLive > 0 || !batch.Simulated && !fallback && prior.Any(m => m.Provider == provider.Name && !ids.Contains(m.Id)))
                        throw new FeedException("Feed omitted previously live fixtures; attempting backup");
                    if (missingLive > 0) log.LogWarning("Provider {Provider}: {Count} previously live fixtures not covered; retaining them as stale", provider.Name, missingLive);
                }
                catch (Exception ex) when (!ct.IsCancellationRequested && (ex is FeedException or HttpRequestException or OperationCanceledException or System.Text.Json.JsonException))
                {
                    var error = ex is FeedException ? ex.Message : ex is OperationCanceledException ? "Request timeout" : ex is HttpRequestException ? "Network request failed" : "Invalid JSON";
                    monitor.Fail(provider.Name, timer.ElapsedMilliseconds, DateTimeOffset.UtcNow, error, (ex as FeedException)?.RetryAfter, options.FailureThreshold, options.CircuitSeconds);
                    log.LogWarning("Provider {Provider}: {Reason}", provider.Name, error); continue;
                }
                var observed = DateTimeOffset.UtcNow;
                monitor.Succeed(provider.Name, timer.ElapsedMilliseconds, observed);
                var updates = new Dictionary<string, MatchSnapshot>();
                foreach (var m in batch.Matches)
                {
                    var id = await store.ResolveIdAsync(provider.Name, m.ExternalId, ct) ?? Normalization.MatchId(m, batch.Simulated);
                    var previous = updates.GetValueOrDefault(id) ?? await store.FindAsync(id, ct);
                    var merged = Normalization.Merge(m, provider.Name, batch.Simulated, observed, previous, id);
                    if (!ReferenceEquals(previous, merged)) updates[id] = merged;
                }
                await store.SaveAsync(updates.Values.ToArray(), ct);
                await cache.RefreshAsync(ct);
                var state = fallback ? "Failover" : missingLive > 0 ? "Partial coverage" : "Healthy";
                var message = fallback ? "Backup feed may have different coverage or delay" : null;
                if (batch.Matches.Count == 0 && !batch.Simulated) message = (message is null ? "" : message + ". ") + "Provider responded but returned no fixtures";
                if (missingLive > 0) message = (message is null ? "" : message + ". ") + $"{missingLive} previously live fixtures not covered; retained as stale";
                if (rejected > 0) message = (message is null ? "" : message + ". ") + $"Skipped {rejected} invalid records";
                Update(new(options.Mode, provider.Name, observed, started, state, batch.Matches.Count, rejected, message));
                log.LogInformation("Poll completed: {Provider}, {Count} fixtures, {State}", provider.Name, batch.Matches.Count, Status.State);
                return Status;
            }
            Update(new(options.Mode, null, old.LastSuccess, started, "Unavailable", 0, rejected, "No usable provider; retaining last known snapshots"));
            return Status;
        }
        catch (Exception ex) when (!ct.IsCancellationRequested)
        { log.LogError("Ingestion failed ({Type})", ex.GetType().Name); Update(Status with { State = "Storage error", ActiveProvider = null, LastAttempt = DateTimeOffset.UtcNow, Message = "Ingestion or storage operation failed" }); return Status; }
        finally { gate.Release(); }
    }
    public async Task<IReadOnlyList<MatchView>> ReadAsync(CancellationToken ct)
    {
        var now = DateTimeOffset.UtcNow; var s = Status;
        var degraded = s.State is "Unavailable" or "Storage error" or "Starting";
        var stale = string.Equals(options.Mode, "Live", StringComparison.OrdinalIgnoreCase) ? options.StaleAfterSeconds : Math.Max(options.SimulationPollSeconds * 3, 30);
        return (await cache.ReadAsync(ct)).Select(m => Normalization.View(m, now, stale, degraded || (s.LastAttempt is { } attempt && m.ObservedAt < attempt))).ToArray();
    }
}
public sealed class PollWorker(IngestionEngine engine, IOptions<FeedOptions> options, ILogger<PollWorker> log) : BackgroundService
{
    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        var cfg = options.Value; var interval = string.Equals(cfg.Mode, "Live", StringComparison.OrdinalIgnoreCase) ? cfg.PollSeconds : cfg.SimulationPollSeconds;
        log.LogInformation("Polling every {Seconds}s in {Mode} mode", interval, cfg.Mode);
        while (!stoppingToken.IsCancellationRequested)
        {
            await engine.PollAsync(stoppingToken);
            await Task.Delay(TimeSpan.FromSeconds(interval), stoppingToken);
        }
    }
}

using Microsoft.Extensions.Caching.Memory;
using System.Text.Json;
using Microsoft.Extensions.Caching.Distributed;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using SportsData.Api.Domain;
using SportsData.Api.Infrastructure;
using SportsData.Api.Providers;
using SportsData.Api.Services;
using Xunit;

namespace SportsData.Tests;

public class BackendTests
{
    static readonly DateTimeOffset Now = new(2026, 1, 1, 20, 0, 0, TimeSpan.Zero);
    static FeedMatch Fixture() => new("1", "Serie A", "Inter", "Juventus", Now, "2H", 2, 1, 67, [new(12, null, "Goal", "Inter", "Test", null)], Now);
    [Fact]
    public void CanonicalIdMatchesProviderAliases()
    {
        var a = Fixture(); var b = a with { ExternalId = "99", League = "SA", Home = "FC Internazionale Milano", Away = "Juventus FC", Status = "IN_PLAY" };
        Assert.Equal(Normalization.MatchId(a, false), Normalization.MatchId(b, false));
        Assert.NotEqual(Normalization.MatchId(a, false), Normalization.MatchId(a, true));
    }
    [Theory]
    [InlineData("2H", "LIVE")]
    [InlineData("HT", "HALFTIME")]
    [InlineData("FINISHED", "FINISHED")]
    [InlineData("TIMED", "SCHEDULED")]
    [InlineData("PST", "POSTPONED")]
    public void StatusMaps(string raw, string expected) => Assert.Equal(expected, Normalization.Status(raw));
    [Fact] public void RejectNegativeScore() => Assert.False(Normalization.Valid(Fixture() with { HomeScore = -1 }));
    [Fact] public void RejectMissingLiveScore() => Assert.False(Normalization.Valid(Fixture() with { AwayScore = null }));
    [Fact] public void RejectInvalidEvents() => Assert.False(Normalization.Valid(Fixture() with { Events = [new(-1, null, "Goal", "Inter", null, null)] }));
    [Fact]
    public void OldTimestampDoesNotOverwriteNewScore()
    { var old = Normalization.Merge(Fixture(), "A", false, Now, null); Assert.Same(old, Normalization.Merge(Fixture() with { HomeScore = 1, SourceUpdatedAt = Now.AddMinutes(-1) }, "B", false, Now.AddSeconds(1), old)); }
    [Fact]
    public void FinishedMatchDoesNotReopen()
    { var old = Normalization.Merge(Fixture() with { Status = "FT" }, "A", false, Now, null); Assert.Same(old, Normalization.Merge(Fixture(), "B", false, Now, old)); }
    [Fact]
    public void MissingEventsRetainPriorTimelineAndMarkStale()
    { var old = Normalization.Merge(Fixture(), "A", false, Now, null); var next = Normalization.Merge(Fixture() with { Events = null }, "B", false, Now.AddSeconds(1), old); Assert.Single(next.Events!); Assert.True(Normalization.View(next, Now.AddSeconds(1), 60, false).EventsStale); }
    [Fact]
    public void OutageMarksLiveDataStale()
    { var m = Normalization.Merge(Fixture(), "A", false, Now, null); Assert.True(Normalization.View(m, Now, 60, true).IsStale); Assert.True(Normalization.View(m, Now.AddMinutes(2), 60, false).IsStale); }
    [Fact]
    public void UnknownTimestampIsNotVerified()
    { var m = Normalization.Merge(Fixture() with { SourceUpdatedAt = null }, "A", false, Now, null); Assert.False(Normalization.View(m, Now, 60, false).FreshnessVerified); }
    [Fact]
    public void ApiFootballAdapterParsesFixture()
    {
        using var doc = JsonDocument.Parse("""{"errors":[],"paging":{"total":1},"response":[{"fixture":{"id":8,"date":"2026-01-01T20:00:00Z","status":{"short":"2H","elapsed":67}},"league":{"id":135,"name":"Serie A"},"teams":{"home":{"name":"Inter"},"away":{"name":"Juventus"}},"goals":{"home":2,"away":1},"events":[{"time":{"elapsed":12},"type":"Goal","team":{"name":"Inter"},"player":{"name":"Example"}}]}]}""");
        var m = Assert.Single(ApiFootballProvider.Parse(doc.RootElement).Matches); Assert.True(Normalization.Valid(m)); Assert.Equal(2, m.HomeScore); Assert.Single(m.Events!);
    }
    [Fact]
    public void ApiFootballAcceptsAdditionalCompetitionsAndDisambiguatesNames()
    {
        using var doc = JsonDocument.Parse("""{"errors":[],"response":[{"fixture":{"id":1,"date":"2026-01-01T20:00:00Z","status":{"short":"NS"}},"league":{"id":999,"name":"Premier League","country":"Example"},"teams":{"home":{"name":"Home"},"away":{"name":"Away"}},"goals":{"home":null,"away":null}}]}""");
        var m = Assert.Single(ApiFootballProvider.Parse(doc.RootElement).Matches);
        Assert.Equal("Example - Premier League", m.League);
        Assert.True(Normalization.Valid(m));
    }
    [Fact]
    public void ApiFootballRejectsApplicationErrorEvenWhenHttp200()
    { using var doc = JsonDocument.Parse("""{"errors":{"requests":"quota reached"},"response":[]}"""); Assert.Throws<FeedException>(() => ApiFootballProvider.Parse(doc.RootElement)); }
    [Fact]
    public void FootballDataParsesDifferentSchema()
    { using var doc = JsonDocument.Parse("""{"matches":[{"id":99,"competition":{"code":"SA"},"utcDate":"2026-01-01T20:00:00Z","lastUpdated":"2026-01-01T20:30:00Z","status":"IN_PLAY","homeTeam":{"name":"FC Internazionale Milano"},"awayTeam":{"name":"Juventus FC"},"score":{"fullTime":{"home":2,"away":1}}}]}"""); var m = Assert.Single(FootballDataProvider.Parse(doc.RootElement).Matches); Assert.True(Normalization.Valid(m)); Assert.Null(m.Events); Assert.Equal("Inter", Normalization.Team(m.Home)); }
    [Fact]
    public void CircuitOpensAndRecovers()
    { var monitor = new ProviderMonitor(); var p = new SimulationProvider(new(), false); monitor.Register(p); monitor.Fail(p.Name, 12, Now, "503", null, 1, 90); Assert.False(monitor.CanTry(p.Name, Now)); Assert.True(monitor.CanTry(p.Name, Now.AddSeconds(91))); monitor.Succeed(p.Name, 10, Now.AddSeconds(91)); Assert.Equal("Healthy", Assert.Single(monitor.Read()).State); }
    [Fact]
    public async Task SimulationEndToEndFailoverAndCache()
    {
        var control = new SimulationControl(); var providers = new IFeedProvider[] { new SimulationProvider(control, false), new SimulationProvider(control, true) };
        var store = new MemoryMatchStore(); var config = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?> { { "Feed:Mode", "Simulation" } }).Build();
        var cache = new SnapshotCache(new MemoryDistributedCache(Options.Create(new MemoryDistributedCacheOptions())), store, config, NullLogger<SnapshotCache>.Instance);
        var monitor = new ProviderMonitor(); var engine = new IngestionEngine(providers, Options.Create(new FeedOptions()), store, cache, monitor, NullLogger<IngestionEngine>.Instance);
        Assert.Equal("Healthy", (await engine.PollAsync(default)).State);
        var before = await engine.ReadAsync(default); Assert.Equal(4, before.Count);
        control.Apply("primary-down"); Assert.Equal("Failover", (await engine.PollAsync(default)).State);
        var after = await engine.ReadAsync(default); Assert.Equal(before.Select(x => x.Match.Id).OrderBy(x => x), after.Select(x => x.Match.Id).OrderBy(x => x));
        control.Apply("goal"); await engine.PollAsync(default); Assert.Equal(3, (await engine.ReadAsync(default)).Single(x => x.Match.Home == "Inter").Match.HomeScore);
        control.Apply("backup-down"); Assert.Equal("Unavailable", (await engine.PollAsync(default)).State); Assert.All((await engine.ReadAsync(default)).Where(x => Normalization.IsLive(x.Match.Status)), x => Assert.True(x.IsStale));
        control.Apply("primary-up"); monitor.Reset(providers[0].Name); Assert.Equal("Healthy", (await engine.PollAsync(default)).State);
    }
    private sealed class TestFeed(string name, params FeedMatch[] matches) : IFeedProvider
    {
        public string Name => name;
        public bool Enabled => true;
        public bool Down { get; set; }
        public FeedMatch[] Matches { get; set; } = matches;
        public Task<FeedBatch> FetchAsync(DateTimeOffset now, CancellationToken ct)
        {
            if (Down) throw new FeedException("Provider HTTP 403");
            return Task.FromResult(new FeedBatch(Matches));
        }
    }
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task LiveFailoverRetainsUncoveredFixturesAsStale(bool emptyBackup)
    {
        var now = DateTimeOffset.UtcNow;
        var shared = Fixture() with { Kickoff = now, SourceUpdatedAt = null, Events = null };
        var onlyPrimary = shared with { ExternalId = "2", League = "Syria - Premier League", Home = "Jaish", Away = "Other" };
        var primary = new TestFeed("Primary", shared, onlyPrimary);
        var backup = new TestFeed("Backup", shared with { ExternalId = "99", League = "SA", Home = "FC Internazionale Milano", Away = "Juventus FC", Status = "IN_PLAY" });
        if (emptyBackup) backup.Matches = [];
        var store = new MemoryMatchStore();
        var config = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?> { { "Feed:Mode", "Live" } }).Build();
        var cache = new SnapshotCache(new MemoryDistributedCache(Options.Create(new MemoryDistributedCacheOptions())), store, config, NullLogger<SnapshotCache>.Instance);
        var monitor = new ProviderMonitor();
        var engine = new IngestionEngine(new IFeedProvider[] { primary, backup }, Options.Create(new FeedOptions { Mode = "Live" }), store, cache, monitor, NullLogger<IngestionEngine>.Instance);
        Assert.Equal("Healthy", (await engine.PollAsync(default)).State);
        await Task.Delay(20);
        primary.Down = true;
        var poll = await engine.PollAsync(default);
        Assert.Equal("Failover", poll.State);
        Assert.Equal("Backup", poll.ActiveProvider);
        Assert.Equal(emptyBackup ? 0 : 1, poll.Received);
        var views = await engine.ReadAsync(default);
        Assert.Equal(2, views.Count);
        Assert.True(views.Single(v => v.Match.Home == "Jaish").IsStale);
        var covered = views.Single(v => v.Match.Home == "Inter");
        Assert.Equal(emptyBackup, covered.IsStale);
        Assert.Equal(emptyBackup ? "Primary" : "Backup", covered.Match.Provider);
        primary.Down = false;
        Assert.Equal("Healthy", (await engine.PollAsync(default)).State);
        Assert.All(await engine.ReadAsync(default), v => Assert.False(v.IsStale));
    }
    [Fact]
    public void FootballDataRejectsMissingMatchArray()
    { using var doc = JsonDocument.Parse("""{"message":"not a match feed"}"""); Assert.Throws<FeedException>(() => FootballDataProvider.Parse(doc.RootElement)); }
    [Fact]
    public void FootballDataMapsAdditionalLeague()
    { using var doc = JsonDocument.Parse("""{"matches":[{"id":3,"competition":{"code":"PD","name":"Primera Division"},"utcDate":"2026-01-01T20:00:00Z","status":"TIMED","homeTeam":{"name":"A"},"awayTeam":{"name":"B"}}]}"""); Assert.Equal("Spain - La Liga", Assert.Single(FootballDataProvider.Parse(doc.RootElement).Matches).League); }

}

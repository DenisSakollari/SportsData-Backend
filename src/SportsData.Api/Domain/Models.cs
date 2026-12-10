using System.Security.Cryptography;
using System.Text;
using System.Text.RegularExpressions;
using System.Globalization;

namespace SportsData.Api.Domain;

public sealed record MatchEvent(int Minute, int? Extra, string Type, string Team, string? Player, string? Detail);
public sealed record FeedMatch(string ExternalId, string League, string Home, string Away, DateTimeOffset Kickoff,
    string Status, int? HomeScore, int? AwayScore, int? Minute, IReadOnlyList<MatchEvent>? Events,
    DateTimeOffset? SourceUpdatedAt = null);
public sealed record MatchSnapshot(string Id, string League, string Home, string Away, DateTimeOffset Kickoff,
    string Status, int? HomeScore, int? AwayScore, int? Minute, IReadOnlyList<MatchEvent>? Events,
    string Provider, string ExternalId, DateTimeOffset ObservedAt, DateTimeOffset? SourceUpdatedAt,
    DateTimeOffset? EventsObservedAt, bool IsSimulated);
public sealed record MatchView(MatchSnapshot Match, bool IsStale, bool FreshnessVerified, bool EventsStale, double AgeSeconds);
public sealed record FeedBatch(IReadOnlyList<FeedMatch> Matches, bool Simulated = false);
public sealed record ProviderStatus(string Name, string State, int ConsecutiveFailures, long Requests, long Failures,
    long? LastLatencyMs, DateTimeOffset? LastSuccess, DateTimeOffset? RetryAfter, string? LastError);
public sealed record PollStatus(string Mode, string? ActiveProvider, DateTimeOffset? LastSuccess,
    DateTimeOffset? LastAttempt, string State, int Received, int Rejected, string? Message);
public sealed class FeedOptions
{
    public string Mode { get; set; } = "Simulation";
    public int PollSeconds { get; set; } = 1800;
    public bool EnrichEvents { get; set; } = true;
    public int SimulationPollSeconds { get; set; } = 15;
    public int StaleAfterSeconds { get; set; } = 2100;
    public int TimeoutSeconds { get; set; } = 12;
    public int FailureThreshold { get; set; } = 2;
    public int CircuitSeconds { get; set; } = 90;
    public string ApiFootballKey { get; set; } = "";
    public string FootballDataKey { get; set; } = "";
    public string[] Leagues { get; set; } = ["Serie A", "Premier League", "UEFA Champions League"];
}
public interface IFeedProvider
{
    string Name { get; }
    bool Enabled { get; }
    Task<FeedBatch> FetchAsync(DateTimeOffset now, CancellationToken ct);
}
public interface IMatchStore
{
    Task<MatchSnapshot?> FindAsync(string id, CancellationToken ct);
    Task<string?> ResolveIdAsync(string provider, string externalId, CancellationToken ct);
    Task SaveAsync(IReadOnlyList<MatchSnapshot> matches, CancellationToken ct);
    Task<IReadOnlyList<MatchSnapshot>> ListAsync(CancellationToken ct);
    Task<bool> CheckAsync(CancellationToken ct);
}
public static class Normalization
{
    private static readonly Dictionary<string, string> Aliases = new(StringComparer.OrdinalIgnoreCase)
    {
        ["inter"] = "Inter",
        ["inter milan"] = "Inter",
        ["fc internazionale milano"] = "Inter",
        ["internazionale"] = "Inter",
        ["internazionale milano"] = "Inter",
        ["juventus"] = "Juventus",
        ["juventus fc"] = "Juventus",
        ["milan"] = "AC Milan",
        ["ac milan"] = "AC Milan",
        ["ssc napoli"] = "Napoli",
        ["napoli"] = "Napoli",
        ["as roma"] = "Roma",
        ["roma"] = "Roma",
        ["ss lazio"] = "Lazio",
        ["lazio"] = "Lazio",
        ["atalanta bc"] = "Atalanta",
        ["atalanta"] = "Atalanta",
        ["acf fiorentina"] = "Fiorentina",
        ["fiorentina"] = "Fiorentina",
        ["manchester city fc"] = "Manchester City",
        ["manchester city"] = "Manchester City",
        ["manchester united fc"] = "Manchester United",
        ["manchester united"] = "Manchester United",
        ["arsenal fc"] = "Arsenal",
        ["arsenal"] = "Arsenal",
        ["liverpool fc"] = "Liverpool",
        ["liverpool"] = "Liverpool",
        ["chelsea fc"] = "Chelsea",
        ["chelsea"] = "Chelsea",
        ["tottenham hotspur fc"] = "Tottenham",
        ["tottenham"] = "Tottenham",
        ["tottenham hotspur"] = "Tottenham",
        ["real madrid cf"] = "Real Madrid",
        ["real madrid"] = "Real Madrid",
        ["fc barcelona"] = "Barcelona",
        ["barcelona"] = "Barcelona",
        ["fc bayern munchen"] = "Bayern Munich",
        ["bayern munich"] = "Bayern Munich",
        ["bayern munchen"] = "Bayern Munich",
        ["paris saint germain fc"] = "Paris Saint-Germain",
        ["paris saint germain"] = "Paris Saint-Germain",
        ["psg"] = "Paris Saint-Germain"
    };
    public static string Key(string value)
    {
        var clean = string.Concat(value.Normalize(NormalizationForm.FormD).Where(c => CharUnicodeInfo.GetUnicodeCategory(c) != UnicodeCategory.NonSpacingMark));
        return Regex.Replace(clean.ToLowerInvariant(), "[^a-z0-9]+", " ").Trim();
    }
    public static string Team(string value) => Aliases.TryGetValue(Key(value), out var alias) ? alias : value.Trim();
    public static string League(string value) => Key(value) switch
    { "serie a" or "sa" => "Serie A", "premier league" or "pl" => "Premier League", "uefa champions league" or "champions league" or "cl" => "UEFA Champions League", _ => value.Trim() };
    public static string Status(string value) => value.ToUpperInvariant() switch
    {
        "1H" or "2H" or "ET" or "LIVE" or "IN_PLAY" or "EXTRA_TIME" or "PENALTY_SHOOTOUT" or "P" => "LIVE",
        "HT" or "BT" or "PAUSED" => "HALFTIME",
        "FT" or "AET" or "PEN" or "FINISHED" or "AWD" or "AWARDED" or "WO" => "FINISHED",
        "NS" or "TBD" or "SCHEDULED" or "TIMED" => "SCHEDULED",
        "PST" or "POSTPONED" => "POSTPONED",
        "CANC" or "CANCELLED" or "ABD" => "CANCELLED",
        "SUSP" or "INT" or "SUSPENDED" => "SUSPENDED",
        _ => "UNKNOWN"
    };
    public static bool IsLive(string status) => status is "LIVE" or "HALFTIME";
    public static string MatchId(FeedMatch match, bool simulated)
    {
        // Same-day competition/team mapping. No fuzzy identity guesses. Provider IDs persist separately.
        var canonical = $"{(simulated ? "demo" : "real")}|{Key(League(match.League))}|{Key(Team(match.Home))}|{Key(Team(match.Away))}|{match.Kickoff.UtcDateTime:yyyy-MM-dd}";
        return Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(canonical)))[..24].ToLowerInvariant();
    }
    public static bool Valid(FeedMatch m) => !string.IsNullOrWhiteSpace(m.ExternalId) && m.ExternalId.Length <= 128 && !string.IsNullOrWhiteSpace(m.Home)
        && !string.IsNullOrWhiteSpace(m.Away) && !string.IsNullOrWhiteSpace(m.League) && m.League.Length <= 100 && m.Kickoff.Year >= 2000
        && Key(Team(m.Home)) != Key(Team(m.Away)) && Status(m.Status) != "UNKNOWN"
        && (m.HomeScore is null or >= 0 and <= 99) && (m.AwayScore is null or >= 0 and <= 99)
        && (m.Minute is null or >= 0 and <= 150) && (!IsLive(Status(m.Status)) && Status(m.Status) != "FINISHED" || m.HomeScore.HasValue && m.AwayScore.HasValue)
        && (m.Events is null || m.Events.All(e => (e.Minute is >= 0 and <= 150) && (e.Extra is null or >= 0 and <= 30) && !string.IsNullOrWhiteSpace(e.Type) && !string.IsNullOrWhiteSpace(e.Team)));
    public static MatchSnapshot Merge(FeedMatch m, string provider, bool simulated, DateTimeOffset observed, MatchSnapshot? old, string? id = null)
    {
        var status = Status(m.Status);
        // Don't roll back a completed fixture or a timestamped newer source update.
        if (old is not null && ((old.Status == "FINISHED" && status != "FINISHED") ||
            (old.SourceUpdatedAt.HasValue && m.SourceUpdatedAt.HasValue && m.SourceUpdatedAt < old.SourceUpdatedAt))) return old;
        // A delayed backup can also have no source timestamp. Avoid an obvious clock regression.
        if (old is not null && old.Provider != provider && IsLive(old.Status) && (status == "SCHEDULED" ||
            (IsLive(status) && old.Minute.HasValue && m.Minute.HasValue && m.Minute < old.Minute))) return old;
        var events = m.Events?.Select(e => e with { Team = Team(e.Team) }).Distinct().OrderBy(e => e.Minute).ThenBy(e => e.Extra).ToArray();
        return new(id ?? MatchId(m, simulated), League(m.League), Team(m.Home), Team(m.Away), m.Kickoff.ToUniversalTime(), status,
            m.HomeScore, m.AwayScore, m.Minute, events ?? old?.Events, provider, m.ExternalId, observed,
            m.SourceUpdatedAt, events is not null ? observed : old?.EventsObservedAt, simulated);
    }
    public static MatchView View(MatchSnapshot m, DateTimeOffset now, int staleSeconds, bool degraded)
    {
        var age = Math.Max(0, (now - (m.SourceUpdatedAt ?? m.ObservedAt)).TotalSeconds);
        var stale = IsLive(m.Status) && (degraded || age > staleSeconds);
        var eventsStale = m.EventsObservedAt is null || (IsLive(m.Status) && (stale || (now - m.EventsObservedAt.Value).TotalSeconds > staleSeconds || m.EventsObservedAt != m.ObservedAt));
        return new(m, stale, m.SourceUpdatedAt.HasValue, eventsStale, Math.Round(age, 1));
    }
}

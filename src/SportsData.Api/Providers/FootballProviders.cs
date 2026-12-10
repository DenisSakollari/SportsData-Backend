using System.Net;
using System.Text.Json;
using Microsoft.Extensions.Options;
using SportsData.Api.Domain;

namespace SportsData.Api.Providers;

public sealed class FeedException(string message, TimeSpan? retryAfter = null) : Exception(message)
{
    public TimeSpan? RetryAfter { get; } = retryAfter;
}
public static class JsonFeed
{
    public static JsonElement At(this JsonElement element, string key) => element.ValueKind == JsonValueKind.Object && element.TryGetProperty(key, out var v) ? v : default;
    public static string? Text(this JsonElement e, string key) => e.At(key).ValueKind == JsonValueKind.String ? e.At(key).GetString() : null;
    public static int? Int(this JsonElement e, string key) => e.At(key).ValueKind == JsonValueKind.Number && e.At(key).TryGetInt32(out var i) ? i : null;
    public static DateTimeOffset? Date(this JsonElement e, string key) => DateTimeOffset.TryParse(e.Text(key), out var d) ? d.ToUniversalTime() : null;
    public static string Id(this JsonElement e, string key) => e.At(key).ValueKind switch { JsonValueKind.Number => e.At(key).GetRawText(), JsonValueKind.String => e.Text(key) ?? "", _ => "" };
    public static JsonElement[] Array(this JsonElement e, string key) => e.At(key).ValueKind == JsonValueKind.Array ? e.At(key).EnumerateArray().ToArray() : throw new FeedException("Provider returned an invalid response envelope");
    public static bool HasErrors(JsonElement errors) => errors.ValueKind switch { JsonValueKind.Array => errors.GetArrayLength() > 0, JsonValueKind.Object => errors.EnumerateObject().Any(), JsonValueKind.String => !string.IsNullOrWhiteSpace(errors.GetString()), _ => false };
    public static async Task<JsonDocument> GetAsync(HttpClient client, string url, string header, string key, CancellationToken ct, bool unfold = false)
    {
        using var req = new HttpRequestMessage(HttpMethod.Get, url);
        req.Headers.Add(header, key);
        if (unfold) req.Headers.Add("X-Unfold-Goals", "true");
        using var response = await client.SendAsync(req, HttpCompletionOption.ResponseHeadersRead, ct);
        if (!response.IsSuccessStatusCode)
        {
            var retry = response.Headers.RetryAfter;
            TimeSpan? delay = retry?.Delta ?? (retry?.Date is { } date ? date - DateTimeOffset.UtcNow : (TimeSpan?)null);
            throw new FeedException($"Provider HTTP {(int)response.StatusCode}", delay ?? (response.StatusCode == HttpStatusCode.TooManyRequests ? TimeSpan.FromMinutes(15) : null));
        }
        await using var stream = await response.Content.ReadAsStreamAsync(ct);
        return await JsonDocument.ParseAsync(stream, cancellationToken: ct);
    }
}
public sealed class ApiFootballProvider(HttpClient client, IOptions<FeedOptions> options) : IFeedProvider
{
    public string Name => "API-Football";
    public bool Enabled => !string.IsNullOrWhiteSpace(options.Value.ApiFootballKey);
    public async Task<FeedBatch> FetchAsync(DateTimeOffset now, CancellationToken ct)
    {
        // One daily-fixtures request per poll includes completed games, avoiding missing full-time transitions.
        using var doc = await JsonFeed.GetAsync(client, $"fixtures?date={now.UtcDateTime:yyyy-MM-dd}&timezone=UTC", "x-apisports-key", options.Value.ApiFootballKey, ct);
        var batch = Parse(doc.RootElement);
        if (!options.Value.EnrichEvents) return batch;
        // One extra request for up to 20 live/completed fixtures; default cadence budgets 96 calls/day maximum.
        var ids = batch.Matches.Where(m => Normalization.IsLive(Normalization.Status(m.Status)) || Normalization.Status(m.Status) == "FINISHED").OrderByDescending(m => Normalization.IsLive(Normalization.Status(m.Status))).Select(m => m.ExternalId).Where(id => id.All(char.IsAsciiDigit) && id.Length > 0).Take(20).ToArray();
        if (ids.Length == 0) return batch;
        using var details = await JsonFeed.GetAsync(client, "fixtures?ids=" + string.Join("-", ids), "x-apisports-key", options.Value.ApiFootballKey, ct);
        var enriched = Parse(details.RootElement).Matches.ToDictionary(m => m.ExternalId);
        return batch with { Matches = batch.Matches.Select(m => enriched.GetValueOrDefault(m.ExternalId) ?? m).ToArray() };
    }
    private static string LeagueLabel(JsonElement league)
    {
        var name = league.Text("name") ?? "";
        var country = league.Text("country");
        // Preserve canonical names for the three shared provider competitions.
        if (league.Int("id") is 135 or 39 or 2) return name;
        return string.IsNullOrWhiteSpace(name) || string.IsNullOrWhiteSpace(country) || country == "World" ? name : $"{country} - {name}";
    }
    public static FeedBatch Parse(JsonElement root)
    {
        if (JsonFeed.HasErrors(root.At("errors"))) throw new FeedException("API-Football returned an application error", TimeSpan.FromMinutes(15));
        if ((root.At("paging").Int("total") ?? 1) > 1) throw new FeedException("Paginated response not supported; narrow provider query");
        var matches = root.Array("response").Select(r =>
        {
            var f = r.At("fixture"); var status = f.At("status"); var teams = r.At("teams"); var goals = r.At("goals");
            // This endpoint may omit event detail depending on coverage. Null means unavailable, not zero events.
            var events = r.At("events").ValueKind == JsonValueKind.Array ? r.Array("events").Select(e => new MatchEvent(e.At("time").Int("elapsed") ?? -1, e.At("time").Int("extra"), e.Text("type") ?? "", e.At("team").Text("name") ?? "", e.At("player").Text("name"), e.Text("detail"))).ToArray() : null;
            return new FeedMatch(f.Id("id"), LeagueLabel(r.At("league")), teams.At("home").Text("name") ?? "", teams.At("away").Text("name") ?? "", f.Date("date") ?? default, status.Text("short") ?? "", goals.Int("home"), goals.Int("away"), status.Int("elapsed"), events);
        }).ToArray();
        return new(matches);
    }
}
public sealed class FootballDataProvider(HttpClient client, IOptions<FeedOptions> options) : IFeedProvider
{
    public string Name => "Football-Data.org";
    public bool Enabled => !string.IsNullOrWhiteSpace(options.Value.FootballDataKey);
    public async Task<FeedBatch> FetchAsync(DateTimeOffset now, CancellationToken ct)
    {
        using var doc = await JsonFeed.GetAsync(client, $"matches?dateFrom={now.UtcDateTime:yyyy-MM-dd}&dateTo={now.UtcDateTime.AddDays(1):yyyy-MM-dd}", "X-Auth-Token", options.Value.FootballDataKey, ct, true);
        return Parse(doc.RootElement);
    }
    private static string LeagueLabel(JsonElement competition)
    {
        var code = competition.Text("code");
        return code switch
        {
            "SA" => "Serie A",
            "PL" => "Premier League",
            "CL" => "UEFA Champions League",
            "PD" => "Spain - La Liga",
            "BL1" => "Germany - Bundesliga",
            "FL1" => "France - Ligue 1",
            "DED" => "Netherlands - Eredivisie",
            "PPL" => "Portugal - Primeira Liga",
            "ELC" => "England - Championship",
            "BSA" => "Brazil - Serie A",
            "WC" => "World Cup",
            "EC" => "Euro Championship",
            "EL" => "UEFA Europa League",
            _ => competition.Text("name") ?? code ?? ""
        };
    }
    public static FeedBatch Parse(JsonElement root)
    {
        if (root.At("matches").ValueKind != JsonValueKind.Array) throw new FeedException("Football-Data.org response did not contain a match list");
        var matches = root.Array("matches").Select(r =>
        {
            var score = r.At("score").At("fullTime");
            // Goals are partial timeline coverage; don't present them as a complete event feed.
            var events = new List<MatchEvent>();
            var hasEvents = false;
            foreach (var (key, type) in new[] { ("goals", "Goal"), ("bookings", "Card"), ("substitutions", "subst") })
            {
                if (r.At(key).ValueKind != JsonValueKind.Array) continue;
                hasEvents = true;
                foreach (var e in r.Array(key)) events.Add(new(e.Int("minute") ?? -1, e.Int("injuryTime"), type, e.At("team").Text("name") ?? "", e.At("scorer").Text("name") ?? e.At("player").Text("name") ?? e.At("playerIn").Text("name"), e.Text("type") ?? e.Text("card")));
            }
            var competition = r.At("competition");
            return new FeedMatch(r.Id("id"), LeagueLabel(competition), r.At("homeTeam").Text("name") ?? "", r.At("awayTeam").Text("name") ?? "", r.Date("utcDate") ?? default, r.Text("status") ?? "", score.Int("home"), score.Int("away"), r.Int("minute"), hasEvents ? events : null, r.Date("lastUpdated"));
        }).ToArray();
        return new(matches);
    }
}

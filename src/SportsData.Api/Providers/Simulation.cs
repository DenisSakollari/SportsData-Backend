using SportsData.Api.Domain;
namespace SportsData.Api.Providers;

public sealed record SimulationState(bool PrimaryDown, bool BackupDown, int Minute, int HomeScore, int AwayScore, IReadOnlyList<MatchEvent> Events);
public sealed class SimulationControl
{
    private readonly object gate = new();
    private SimulationState state = new(false, false, 67, 2, 1, [new(12, null, "Goal", "Inter", "Demo striker", null), new(32, null, "Goal", "Juventus", "Demo forward", null), new(55, null, "Goal", "Inter", "Demo midfielder", null)]);
    public SimulationState Read() { lock (gate) return state; }
    public bool Apply(string action)
    {
        lock (gate)
        {
            state = action switch
            {
                "primary-down" => state with { PrimaryDown = true },
                "primary-up" => state with { PrimaryDown = false },
                "backup-down" => state with { BackupDown = true },
                "backup-up" => state with { BackupDown = false },
                "goal" when state.Minute < 89 && state.HomeScore < 99 => state with { Minute = state.Minute + 1, HomeScore = state.HomeScore + 1, Events = [.. state.Events, new(state.Minute + 1, null, "Goal", "Inter", "Demo striker", null)] },
                _ => state
            };
            return action is "primary-down" or "primary-up" or "backup-down" or "backup-up" or "goal";
        }
    }
}
public sealed class SimulationProvider(SimulationControl control, bool backup) : IFeedProvider
{
    public string Name => backup ? "Simulated backup" : "Simulated primary";
    public bool Enabled => true;
    public async Task<FeedBatch> FetchAsync(DateTimeOffset now, CancellationToken ct)
    {
        await Task.Delay(backup ? 85 : 45, ct);
        var s = control.Read();
        if (backup ? s.BackupDown : s.PrimaryDown) throw new FeedException("Simulated HTTP 503");
        var today = new DateTimeOffset(now.UtcDateTime.Date, TimeSpan.Zero);
        var day = today.ToString("yyyyMMdd");
        return new([
            new((backup?"b-101":"a-1")+day,backup?"SA":"Serie A",backup?"FC Internazionale Milano":"Inter",backup?"Juventus FC":"Juventus",today.AddHours(19),backup?"IN_PLAY":"2H",s.HomeScore,s.AwayScore,s.Minute,s.Events,now),
            new((backup?"b-102":"a-2")+day,backup?"PL":"Premier League",backup?"Arsenal FC":"Arsenal",backup?"Liverpool FC":"Liverpool",today.AddHours(17),backup?"PAUSED":"HT",1,1,45,[new(15,null,"Goal","Arsenal","Demo forward",null),new(38,null,"Goal","Liverpool","Demo midfielder",null)],now),
            new((backup?"b-103":"a-3")+day,backup?"CL":"UEFA Champions League",backup?"Real Madrid CF":"Real Madrid",backup?"FC Bayern München":"Bayern Munich",today.AddHours(21),backup?"TIMED":"NS",null,null,null,null,now),
            new((backup?"b-104":"a-4")+day,backup?"SA":"Serie A",backup?"SSC Napoli":"Napoli",backup?"AS Roma":"Roma",today.AddHours(13),backup?"FINISHED":"FT",2,0,90,[new(21,null,"Goal","Napoli","Demo forward",null),new(73,null,"Goal","Napoli","Demo midfielder",null)],now)
        ], true);
    }
}

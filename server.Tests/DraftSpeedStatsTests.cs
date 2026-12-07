using System.Net.Http.Json;
using System.Text.Json;
using DraftLeague.Web.Data;
using DraftLeague.Web.Models;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;

namespace DraftLeague.Web.Tests;

/// <summary>
/// The Drafters card on Draft Stats: each coach's median time on the clock, over hand
/// seeded turns in a past and a current season so every median has one right answer.
/// </summary>
public class DraftSpeedStatsTests : IAsyncLifetime
{
    private const string Me = "me-coach";
    private const string Fast = "fast-coach";
    private const string Slow = "slow-coach";
    private const string MyName = "Me";
    private const string FastName = "Fast";
    private const string SlowName = "Slow";
    private const string SlowOldName = "Slow Old";
    private const string AllSeasons = "all";
    private static readonly TimeSpan PastSeasonAge = TimeSpan.FromDays(400);
    private static readonly DateTimeOffset T0 = new(2026, 11, 1, 12, 0, 0, TimeSpan.Zero);

    private readonly DraftLeagueFactory _factory = new();
    private int _pastId;
    private int _emptyId;
    private int _currentId;

    public async Task InitializeAsync()
    {
        using var scope = _factory.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
        await db.Leagues.ExecuteDeleteAsync();

        var empty = new League { Name = "Empty", OwnerId = "owner", Imported = true, CreatedAt = DateTimeOffset.UtcNow - PastSeasonAge * 2 };
        var past = new League { Name = "Past", OwnerId = "owner", Imported = true, CreatedAt = DateTimeOffset.UtcNow - PastSeasonAge };
        var current = new League { Name = "Current", OwnerId = "owner" };
        db.Leagues.AddRange(empty, past, current);
        await db.SaveChangesAsync();
        (_emptyId, _pastId, _currentId) = (empty.Id, past.Id, current.Id);

        var me = new Team { LeagueId = current.Id, Name = MyName, CoachName = MyName, CoachId = Me };
        var fast = new Team { LeagueId = current.Id, Name = FastName, CoachName = FastName, CoachId = Fast };
        var slow = new Team { LeagueId = current.Id, Name = SlowName, CoachName = SlowName, CoachId = Slow };
        var oldSlow = new Team { LeagueId = past.Id, Name = SlowOldName, CoachName = SlowOldName, CoachId = Slow };
        var emptyTeam = new Team { LeagueId = empty.Id, Name = FastName, CoachName = FastName, CoachId = Fast };
        db.Teams.AddRange(me, fast, slow, oldSlow, emptyTeam);
        var draft = new Draft { LeagueId = current.Id, State = DraftState.Complete };
        var oldDraft = new Draft { LeagueId = past.Id, State = DraftState.Complete };
        var emptyDraft = new Draft { LeagueId = empty.Id, State = DraftState.Complete };
        db.Drafts.AddRange(draft, oldDraft, emptyDraft);
        await db.SaveChangesAsync();

        db.Picks.AddRange(
            Picked(draft, fast, current, 1, null, T0 + Seconds(10)),
            Picked(draft, me, current, 2, null, T0 + Seconds(70)),
            Picked(draft, fast, current, 3, T0 + Seconds(3670), T0 + Seconds(3700)),
            Picked(draft, me, current, 4, T0 + Seconds(3700), T0 + Seconds(3820)),
            Picked(draft, slow, current, 5, T0 + Seconds(3820), T0 + Seconds(11020)),
            Picked(draft, fast, current, 6, T0 + Seconds(11020), T0 + Seconds(99999), reroll: true),
            Picked(oldDraft, oldSlow, past, 1, T0, T0 + Seconds(10)),
            Picked(oldDraft, oldSlow, past, 2, T0 + Seconds(500), T0 + Seconds(20)),
            Picked(emptyDraft, emptyTeam, empty, 1, null, T0));
        db.DraftSkips.Add(new DraftSkip
        {
            DraftId = draft.Id, TeamId = slow.Id, AfterPickNumber = 2,
            TurnStartedAt = T0 + Seconds(70), MadeAt = T0 + Seconds(3670),
        });
        await db.SaveChangesAsync();
    }

    public async Task DisposeAsync() => await ((IAsyncLifetime)_factory).DisposeAsync();

    private static TimeSpan Seconds(double s) => TimeSpan.FromSeconds(s);

    private static Pick Picked(Draft draft, Team team, League league, int number, DateTimeOffset? started, DateTimeOffset made, bool reroll = false) =>
        new()
        {
            DraftId = draft.Id, TeamId = team.Id, PickNumber = number, Tier = Tier.C,
            PokemonEntry = new PokemonEntry { LeagueId = league.Id, Name = $"Mon {number}", Tier = Tier.C, Sprite = $"mon{number}", DexNumber = number },
            TurnStartedAt = started, MadeAt = made, WasReroll = reroll,
        };

    private sealed record Row(string Name, int Turns, double MedianSeconds, bool Mine);

    private async Task<List<Row>> DraftersAsync(string query)
    {
        var client = await _factory.SignedInAsAsync(Me);
        var stats = await client.GetFromJsonAsync<JsonElement>($"/api/draft-stats{query}");
        return stats.GetProperty("drafters").EnumerateArray()
            .Select(d => new Row(
                d.GetProperty("name").GetString()!,
                d.GetProperty("turns").GetInt32(),
                d.GetProperty("medianSeconds").GetDouble(),
                d.GetProperty("mine").GetBoolean()))
            .ToList();
    }

    [Fact]
    public async Task The_current_season_ranks_coaches_by_median_turn_fastest_first()
    {
        var drafters = await DraftersAsync("");

        Assert.Equal(
            [new Row(FastName, 1, 30, false), new Row(MyName, 2, 90, true), new Row(SlowName, 2, 5400, false)],
            drafters);
    }

    [Fact]
    public async Task A_past_season_leaves_out_a_turn_that_ends_before_it_starts()
    {
        var drafters = await DraftersAsync($"?season={_pastId}");

        Assert.Equal([new Row(SlowOldName, 1, 10, false)], drafters);
    }

    [Fact]
    public async Task A_season_whose_only_turn_has_no_start_lists_nobody()
    {
        Assert.Empty(await DraftersAsync($"?season={_emptyId}"));
    }

    [Fact]
    public async Task All_seasons_pool_each_coachs_turns_under_their_newest_name()
    {
        var drafters = await DraftersAsync($"?season={AllSeasons}");

        Assert.Equal(
            [new Row(FastName, 1, 30, false), new Row(MyName, 2, 90, true), new Row(SlowName, 3, 3600, false)],
            drafters);
    }

    [Fact]
    public async Task Each_drafter_carries_the_coach_and_season_of_the_name_shown()
    {
        var client = await _factory.SignedInAsAsync(Me);
        var all = await client.GetFromJsonAsync<JsonElement>($"/api/draft-stats?season={AllSeasons}");
        var past = await client.GetFromJsonAsync<JsonElement>($"/api/draft-stats?season={_pastId}");

        Assert.Equal([(Fast, _currentId), (Me, _currentId), (Slow, _currentId)], Links(all));
        Assert.Equal([(Slow, _pastId)], Links(past));
    }

    private static List<(string CoachId, int LeagueId)> Links(JsonElement stats) =>
        stats.GetProperty("drafters").EnumerateArray()
            .Select(d => (d.GetProperty("coachId").GetString()!, d.GetProperty("leagueId").GetInt32()))
            .ToList();

    [Fact]
    public async Task A_timed_out_auto_skip_still_counts_as_a_turn_on_the_clock()
    {
        using (var scope = _factory.Services.CreateScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
            await db.DraftSkips.ExecuteUpdateAsync(s => s.SetProperty(k => k.WasAuto, true));
        }

        var drafters = await DraftersAsync("");

        Assert.Equal(
            [new Row(FastName, 1, 30, false), new Row(MyName, 2, 90, true), new Row(SlowName, 2, 5400, false)],
            drafters);
    }
}

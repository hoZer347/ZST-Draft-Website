using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using DraftLeague.Web.Data;
using DraftLeague.Web.Models;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;

namespace DraftLeague.Web.Tests;

/// <summary>
/// The scoreboard endpoint: team standings (sorted W-L, KO diff, wins, KOs) and
/// per-mon stat leaders (presence, +/-, healing, damage ratio). The leaders come
/// from the stored PokemonStat rows. The standings take KO diff and Faints from each
/// game's faint counts and KOs from the teams' credited Kills. Seeds known values
/// straight into the DB so every ranking and tiebreak is hand-checkable.
/// </summary>
public class ScoreboardTests : IAsyncLifetime
{
    private readonly DraftLeagueFactory _factory = new();
    public Task InitializeAsync() => Task.CompletedTask;
    public async Task DisposeAsync() => await ((IAsyncLifetime)_factory).DisposeAsync();

    private int _pickNo;

    private Team AddTeam(AppDbContext db, League league, string name, int wins, int losses, int battleTurns = 100)
    {
        var team = new Team
        {
            LeagueId = league.Id, Name = name, CoachName = name, CoachId = name,
            Wins = wins, Losses = losses, BattleTurns = battleTurns,
        };
        db.Teams.Add(team);
        return team;
    }

    // A played game: the scoreboard reads KO diff and Faints off the faint lines, so
    // that is all the stored log needs. Home is p1. The result only has to be
    // something other than Pending (the endpoint skips those); the standings' W-L
    // comes from the seeded Team record, not from these games.
    private void AddGame(AppDbContext db, League league, Team home, Team away, int homeFaints, int awayFaints,
        int? playoffRound = null)
    {
        var log = string.Join("\n",
            Enumerable.Repeat("|faint|p1a: Home", homeFaints)
                .Concat(Enumerable.Repeat("|faint|p2a: Away", awayFaints)));
        db.Matches.Add(new Match
        {
            LeagueId = league.Id, HomeTeam = home, AwayTeam = away, Week = 1,
            Result = homeFaints <= awayFaints ? MatchResult.HomeWin : MatchResult.AwayWin,
            ReplayLog = log, ReplayHomeSide = "p1", PlayoffRound = playoffRound,
        });
    }

    // dealt/taken go into the "direct" buckets and heal into HpHealed (ally heal);
    // the endpoint sums direct+indirect for dealt/taken and ranks healing on
    // HpHealed alone (non-self team healing), so these become the values it ranks
    // on. HpRecovered is set alongside to prove it is NOT counted as healing.
    private Pick AddMon(AppDbContext db, Draft draft, League league, Team team, string name,
        int k, int d, int activeTurns, double dealt, double taken, double heal, int gp = 1)
    {
        var entry = new PokemonEntry
        {
            LeagueId = league.Id, Name = name, Tier = Tier.C,
            Sprite = name.ToLowerInvariant(), DraftedByTeamId = team.Id,
        };
        db.Pokemon.Add(entry);
        var pick = new Pick { DraftId = draft.Id, PickNumber = ++_pickNo, TeamId = team.Id, PokemonEntry = entry, Tier = Tier.C };
        db.Picks.Add(pick);
        db.PokemonStats.Add(new PokemonStat
        {
            Pick = pick, GamesPlayed = gp, Kills = k, Deaths = d, ActiveTurns = activeTurns,
            DamageDealtDirect = dealt, DamageTakenDirect = taken,
            HpHealed = heal,
            // Self-recovery that must be excluded from the healing leaderboard: a big
            // constant on every mon so, if it ever leaked in, the ranking would change.
            HpRecovered = 1000,
        });
        return pick;
    }

    private async Task<(int leagueId, Draft draft, League league)> NewLeagueAsync(AppDbContext db)
    {
        var league = new League { Name = "SB", OwnerId = "owner" };
        db.Leagues.Add(league);
        await db.SaveChangesAsync();
        var draft = new Draft { LeagueId = league.Id };
        db.Drafts.Add(draft);
        await db.SaveChangesAsync();
        return (league.Id, draft, league);
    }

    private async Task<JsonElement> ScoreboardAsync(int leagueId)
    {
        var client = await _factory.SignedInAsAsync("viewer");
        var res = await client.GetAsync($"/api/leagues/{leagueId}/scoreboard");
        Assert.Equal(HttpStatusCode.OK, res.StatusCode);
        return await res.Content.ReadFromJsonAsync<JsonElement>();
    }

    [Fact]
    public async Task Standings_sort_by_recordDiff_then_koDiff_then_wins_then_totalKos()
    {
        int leagueId;
        using (var scope = _factory.Services.CreateScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
            var (id, draft, league) = await NewLeagueAsync(db);
            leagueId = id;

            // Engineered so the label order == the expected finish order, each step
            // decided by exactly one tiebreak:
            var t1 = AddTeam(db, league, "T1", wins: 5, losses: 1); // recordDiff 4 -> 1st outright
            var t2 = AddTeam(db, league, "T2", wins: 4, losses: 2); // rd 2, koDiff 6, wins 4
            var t3 = AddTeam(db, league, "T3", wins: 3, losses: 1); // rd 2, koDiff 6, wins 3, totalKos 10
            var t4 = AddTeam(db, league, "T4", wins: 3, losses: 1); // rd 2, koDiff 6, wins 3, totalKos 8
            var t5 = AddTeam(db, league, "T5", wins: 3, losses: 1); // rd 2, koDiff 3 (lower)
            var t6 = AddTeam(db, league, "T6", wins: 0, losses: 0); // rd 0, no games at all
            await db.SaveChangesAsync();

            // T1 is everyone else's opponent, so their KO totals are exactly the mons T1
            // lost to them, each credited as a kill: T2 6-0, T3 10-4, T4 8-2, T5 5-2.
            // That leaves T1 on 8-29, last on KO differential and still 1st, because
            // record differential outranks it.
            AddGame(db, league, t1, t2, homeFaints: 6, awayFaints: 0);
            AddGame(db, league, t1, t3, homeFaints: 6, awayFaints: 4);
            AddGame(db, league, t1, t3, homeFaints: 4, awayFaints: 0);
            AddGame(db, league, t1, t4, homeFaints: 6, awayFaints: 2);
            AddGame(db, league, t1, t4, homeFaints: 2, awayFaints: 0);
            AddGame(db, league, t1, t5, homeFaints: 5, awayFaints: 2);
            // t6 has no games at all.
            foreach (var (team, k, d) in new[] { (t1, 8, 29), (t2, 6, 0), (t3, 10, 4), (t4, 8, 2), (t5, 5, 2) })
                AddMon(db, draft, league, team, team.CoachName, k, d, activeTurns: 0, dealt: 0, taken: 0, heal: 0);
            await db.SaveChangesAsync();
        }

        var sb = await ScoreboardAsync(leagueId);
        var standings = sb.GetProperty("standings").EnumerateArray().ToList();

        Assert.Equal(
            new[] { "T1", "T2", "T3", "T4", "T5", "T6" },
            standings.Select(s => s.GetProperty("trainer").GetString()).ToArray());

        // Spot-check the numbers behind the ordering.
        Assert.Equal(4, standings[0].GetProperty("recordDiff").GetInt32());
        Assert.Equal(6, standings[1].GetProperty("koDiff").GetInt32());
        Assert.Equal(4, standings[1].GetProperty("wins").GetInt32());
        Assert.Equal(-21, standings[0].GetProperty("koDiff").GetInt32()); // worst KO diff, still 1st
        Assert.Equal(10, standings[2].GetProperty("totalKos").GetInt32()); // T3 beats T4 on totalKos
        Assert.Equal(4, standings[2].GetProperty("totalFaints").GetInt32()); // T3: KOs 10, faints 4
        Assert.Equal(8, standings[3].GetProperty("totalKos").GetInt32());
        Assert.Equal(2, standings[3].GetProperty("totalFaints").GetInt32()); // T4: KOs 8, faints 2
        Assert.Equal(3, standings[4].GetProperty("koDiff").GetInt32());

        // A team with no games still appears, at the bottom, all zeros.
        Assert.Equal("T6", standings[5].GetProperty("trainer").GetString());
        Assert.Equal(0, standings[5].GetProperty("totalKos").GetInt32());
        Assert.Equal(0, standings[5].GetProperty("recordDiff").GetInt32());
    }

    [Fact]
    public async Task Leaders_rank_top_five_mons_per_category_with_their_trainer()
    {
        int leagueId;
        using (var scope = _factory.Services.CreateScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
            var (id, draft, league) = await NewLeagueAsync(db);
            leagueId = id;

            var solo = AddTeam(db, league, "Solo", wins: 0, losses: 0, battleTurns: 100);
            await db.SaveChangesAsync();

            //         name  k  d  active dealt taken heal    presence  +/-  ratio  heal
            AddMon(db, draft, league, solo, "m1", 10, 1, 90, 200, 100, 50); // .90   9    2.0    50
            AddMon(db, draft, league, solo, "m2", 8, 2, 80, 150, 50, 40);   // .80   6    3.0    40
            AddMon(db, draft, league, solo, "m3", 6, 6, 70, 50, 0, 30);     // .70   0    51.0   30  (ratio now (d+1)/(t+1))
            AddMon(db, draft, league, solo, "m4", 4, 1, 60, 100, 200, 20);  // .60   3    0.5    20
            AddMon(db, draft, league, solo, "m5", 2, 5, 50, 10, 100, 10);   // .50  -3    0.1    10
            AddMon(db, draft, league, solo, "m6", 1, 1, 40, 0, 0, 5);       // .40   0    0      5
            await db.SaveChangesAsync();
        }

        var sb = await ScoreboardAsync(leagueId);
        var leaders = sb.GetProperty("leaders");

        string[] Names(string cat) => leaders.GetProperty(cat).EnumerateArray()
            .Select(e => e.GetProperty("pokemon").GetString()!).ToArray();

        // Presence = activeTurns / teamTurns; m6 (.40) is cut by the top-5.
        Assert.Equal(new[] { "m1", "m2", "m3", "m4", "m5" }, Names("presence"));
        // +/- = KOs - deaths. Every participant is ranked (0s and negatives show
        // their value); the 0/0 tie (m3 vs m6) breaks on KOs (m3 has more), and
        // m5 (-3) is 6th so the top-5 is m1,m2,m4,m3,m6.
        Assert.Equal(new[] { "m1", "m2", "m4", "m3", "m6" }, Names("plusMinus"));
        // Healing = ally heal (HpHealed) only, NOT self-recovery. Each mon also has
        // HpRecovered = 1000; the top healer's value being exactly 50 (its HpHealed)
        // proves that self-recovery is excluded.
        Assert.Equal(new[] { "m1", "m2", "m3", "m4", "m5" }, Names("healing"));
        Assert.Equal(50.0, leaders.GetProperty("healing").EnumerateArray().First().GetProperty("value").GetDouble(), 3);
        // Damage ratio = (dealt+1)/(taken+1). m3 (51/1=51) leads; m6 (0 dealt, 0 taken
        // -> 1/1=1.0) now ranks above m4 (101/201) and m5 (11/101). Top-5 drops m5.
        Assert.Equal(new[] { "m3", "m2", "m1", "m6", "m4" }, Names("damageRatio"));

        var topPres = leaders.GetProperty("presence").EnumerateArray().First();
        Assert.Equal(0.90, topPres.GetProperty("value").GetDouble(), 3);
        Assert.Equal("Solo", topPres.GetProperty("trainer").GetString()); // trainer travels with the mon
        Assert.Equal("Solo", topPres.GetProperty("coachId").GetString());

        // The +1 smoothing gives a finite ratio even when a mon took no damage.
        var ratios = leaders.GetProperty("damageRatio").EnumerateArray().ToList();
        Assert.Equal(51.0, ratios[0].GetProperty("value").GetDouble(), 3);        // m3: (50+1)/(0+1)
        Assert.Equal(151.0 / 51.0, ratios[1].GetProperty("value").GetDouble(), 3); // m2: (150+1)/(50+1)

        Assert.Equal(9, leaders.GetProperty("plusMinus").EnumerateArray().First().GetProperty("value").GetDouble());
    }

    [Fact]
    public async Task Standings_diff_counts_self_KOs_but_KOs_column_does_not()
    {
        int leagueId;
        using (var scope = _factory.Services.CreateScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
            var (id, draft, league) = await NewLeagueAsync(db);
            leagueId = id;

            var win = AddTeam(db, league, "Winner", wins: 1, losses: 0);
            var lose = AddTeam(db, league, "Loser", wins: 0, losses: 1);
            await db.SaveChangesAsync();

            // The loser lost 3 mons but only 2 to an attack; the third blew itself up, so
            // the scraper credits the winner with 2 Kills and books a self-KO instead. The
            // differential still reads the 3-1 the game finished on, but KOs stays at 2.
            AddGame(db, league, win, lose, homeFaints: 1, awayFaints: 3);
            AddMon(db, draft, league, win, "w1", k: 2, d: 1, activeTurns: 0, dealt: 0, taken: 0, heal: 0);
            AddMon(db, draft, league, lose, "l1", k: 1, d: 3, activeTurns: 0, dealt: 0, taken: 0, heal: 0);
            await db.SaveChangesAsync();
        }

        var standings = (await ScoreboardAsync(leagueId)).GetProperty("standings").EnumerateArray().ToList();

        Assert.Equal("Winner", standings[0].GetProperty("trainer").GetString());
        Assert.Equal(2, standings[0].GetProperty("totalKos").GetInt32());   // the self-KO is not the winner's
        Assert.Equal(1, standings[0].GetProperty("totalFaints").GetInt32());
        Assert.Equal(3, standings[1].GetProperty("totalFaints").GetInt32()); // but it is still the loser's faint
        Assert.Equal(2, standings[0].GetProperty("koDiff").GetInt32());     // +2, not the +1 kill credit gives
        Assert.Equal(-2, standings[1].GetProperty("koDiff").GetInt32());    // and the two sides mirror
    }

    [Fact]
    public async Task Playoff_games_and_stats_are_left_out()
    {
        int leagueId;
        using (var scope = _factory.Services.CreateScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
            var (id, draft, league) = await NewLeagueAsync(db);
            leagueId = id;

            var a = AddTeam(db, league, "A", wins: 1, losses: 0, battleTurns: 30);
            var b = AddTeam(db, league, "B", wins: 0, losses: 1, battleTurns: 30);
            a.PlayoffBattleTurns = 20;
            b.PlayoffBattleTurns = 20;
            await db.SaveChangesAsync();

            AddGame(db, league, a, b, homeFaints: 1, awayFaints: 2);
            AddGame(db, league, a, b, homeFaints: 6, awayFaints: 0, playoffRound: 1);
            var a1 = AddMon(db, draft, league, a, "a1", k: 2, d: 7, activeTurns: 25, dealt: 0, taken: 0, heal: 0, gp: 2);
            AddMon(db, draft, league, b, "b1", k: 7, d: 2, activeTurns: 25, dealt: 0, taken: 0, heal: 0, gp: 2);
            var playoffOnly = AddMon(db, draft, league, b, "b2", k: 3, d: 0, activeTurns: 10, dealt: 0, taken: 0, heal: 0);
            db.PlayoffStats.Add(new PlayoffStat { Pick = a1, GamesPlayed = 1, Kills = 0, Deaths = 6, ActiveTurns = 20 });
            db.PlayoffStats.Add(new PlayoffStat
            {
                Pick = db.Picks.Local.Single(p => p.PokemonEntry.Name == "b1"),
                GamesPlayed = 1, Kills = 3, Deaths = 0, ActiveTurns = 15,
            });
            db.PlayoffStats.Add(new PlayoffStat { Pick = playoffOnly, GamesPlayed = 1, Kills = 3, ActiveTurns = 10 });
            await db.SaveChangesAsync();
        }

        var sb = await ScoreboardAsync(leagueId);
        var standings = sb.GetProperty("standings").EnumerateArray().ToList();

        Assert.Equal("A", standings[0].GetProperty("trainer").GetString());
        Assert.Equal(1, standings[0].GetProperty("koDiff").GetInt32());
        Assert.Equal(1, standings[0].GetProperty("totalFaints").GetInt32());
        Assert.Equal(2, standings[0].GetProperty("totalKos").GetInt32());
        Assert.Equal(4, standings[1].GetProperty("totalKos").GetInt32());

        var plusMinus = sb.GetProperty("leaders").GetProperty("plusMinus").EnumerateArray().ToList();
        Assert.Equal(new[] { "b1", "a1" }, plusMinus.Select(e => e.GetProperty("pokemon").GetString()).ToArray());
        Assert.Equal(2, plusMinus[0].GetProperty("value").GetDouble());
        Assert.Equal(1, plusMinus[1].GetProperty("value").GetDouble());

        var presence = sb.GetProperty("leaders").GetProperty("presence").EnumerateArray().ToList();
        Assert.Equal(1.0, presence[0].GetProperty("value").GetDouble(), 3);
        Assert.Equal(0.5, presence[1].GetProperty("value").GetDouble(), 3);
        Assert.Equal(1, standings[0].GetProperty("mvp").GetProperty("faints").GetInt32());
    }

    [Fact]
    public async Task Unknown_league_is_404()
    {
        var client = await _factory.SignedInAsAsync("viewer");
        var res = await client.GetAsync("/api/leagues/999999/scoreboard");
        Assert.Equal(HttpStatusCode.NotFound, res.StatusCode);
    }

    [Fact]
    public async Task Scoreboard_requires_authentication()
    {
        var res = await _factory.CreateClient().GetAsync("/api/leagues/1/scoreboard");
        Assert.Equal(HttpStatusCode.Unauthorized, res.StatusCode);
    }

    [Fact]
    public async Task Scoreboard_reports_the_callers_own_team_for_highlighting()
    {
        int leagueId, myTeamId;
        using (var scope = _factory.Services.CreateScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
            var (id, _, league) = await NewLeagueAsync(db);
            leagueId = id;
            // AddTeam sets CoachId == the name, so signing in as "mine" owns this team.
            var mine = AddTeam(db, league, "mine", wins: 1, losses: 0);
            AddTeam(db, league, "other", wins: 0, losses: 1);
            await db.SaveChangesAsync();
            myTeamId = mine.Id;
        }

        // The owning coach sees their team id; a viewer with no team sees null.
        var owner = await _factory.SignedInAsAsync("mine");
        var asOwner = await (await owner.GetAsync($"/api/leagues/{leagueId}/scoreboard")).Content.ReadFromJsonAsync<JsonElement>();
        Assert.Equal(myTeamId, asOwner.GetProperty("myTeamId").GetInt32());

        var viewer = await _factory.SignedInAsAsync("nobody");
        var asViewer = await (await viewer.GetAsync($"/api/leagues/{leagueId}/scoreboard")).Content.ReadFromJsonAsync<JsonElement>();
        Assert.Equal(JsonValueKind.Null, asViewer.GetProperty("myTeamId").ValueKind);
    }
}

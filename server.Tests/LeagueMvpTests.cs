using System.Net.Http.Json;
using System.Text.Json;
using DraftLeague.Web.Data;
using DraftLeague.Web.Models;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;

namespace DraftLeague.Web.Tests;

/// <summary>
/// The season's best mon across every team, by the rule the team MVP uses: KO
/// differential, then win rate, then KOs, then the lower tier. Every team page
/// names it so the card can carry the league MVP stamp.
/// </summary>
public sealed class LeagueMvpTests : DraftScenarioBase
{
    private const string Home = "100000000000000021";
    private const string Away = "100000000000000022";
    private const string Viewer = "100000000000000023";

    private sealed record Line(string Mon, Tier Tier, int Games, int K, int D, int W, int L);

    private async Task<Dictionary<string, int>> SeedAsync(params (string Coach, Line Line)[] picks)
    {
        using var scope = Factory.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
        var league = await db.Leagues.Include(l => l.Draft).OrderByDescending(l => l.CreatedAt).FirstAsync();
        var teams = new Dictionary<string, Team>();
        var made = new Dictionary<string, Pick>();
        var pickNumber = 0;
        foreach (var (coach, line) in picks)
        {
            if (!teams.TryGetValue(coach, out var team))
            {
                team = new Team { LeagueId = league.Id, Name = coach, CoachId = coach, CoachName = coach };
                teams[coach] = team;
                db.Teams.Add(team);
            }
            var entry = await db.Pokemon.FirstOrDefaultAsync(e => e.LeagueId == league.Id && e.Name == line.Mon)
                ?? new PokemonEntry { LeagueId = league.Id, Name = line.Mon };
            entry.Tier = line.Tier;
            var pick = new Pick
            {
                DraftId = league.Draft!.Id,
                Team = team,
                PickNumber = ++pickNumber,
                Tier = line.Tier,
                PokemonEntry = entry,
                Stat = new PokemonStat { GamesPlayed = line.Games, Kills = line.K, Deaths = line.D, Wins = line.W, Losses = line.L },
            };
            made[line.Mon] = pick;
            db.Picks.Add(pick);
        }
        await db.SaveChangesAsync();
        return made.ToDictionary(p => p.Key, p => p.Value.Id);
    }

    private async Task<int?> LeagueMvpOnTeamPageAsync(string coach)
    {
        var client = await Factory.SignedInAsAsync(Viewer);
        var team = await client.GetFromJsonAsync<JsonElement>($"/api/players/{coach}/team");
        return IntOrNull(team, "leagueMvpPickId");
    }

    [Fact]
    public async Task Every_team_page_names_the_best_ko_differential_in_the_season()
    {
        var ids = await SeedAsync(
            (Home, new Line("Raichu", Tier.B, 3, 5, 1, 2, 1)),
            (Home, new Line("Pikachu", Tier.C, 3, 2, 2, 1, 2)),
            (Away, new Line("Gengar", Tier.A, 3, 6, 1, 3, 0)),
            (Away, new Line("Haunter", Tier.C, 3, 1, 0, 3, 0)));

        Assert.Equal(ids["Gengar"], await LeagueMvpOnTeamPageAsync(Home));
        Assert.Equal(ids["Gengar"], await LeagueMvpOnTeamPageAsync(Away));
    }

    [Fact]
    public async Task A_tie_on_ko_differential_goes_to_win_rate_then_kos_then_the_lower_tier()
    {
        var byWinRate = await SeedAsync(
            (Home, new Line("Raichu", Tier.B, 4, 4, 1, 2, 2)),
            (Away, new Line("Gengar", Tier.B, 4, 4, 1, 3, 1)));
        Assert.Equal(byWinRate["Gengar"], await LeagueMvpOnTeamPageAsync(Home));
    }

    [Fact]
    public async Task A_tie_on_win_rate_goes_to_kos_then_the_lower_tier()
    {
        var ids = await SeedAsync(
            (Home, new Line("Raichu", Tier.S, 2, 5, 2, 1, 1)),
            (Away, new Line("Gengar", Tier.S, 2, 4, 1, 1, 1)),
            (Away, new Line("Haunter", Tier.C, 2, 4, 1, 1, 1)));
        Assert.Equal(ids["Raichu"], await LeagueMvpOnTeamPageAsync(Away));
    }

    [Fact]
    public async Task A_full_tie_goes_to_the_lower_tier()
    {
        var ids = await SeedAsync(
            (Home, new Line("Raichu", Tier.S, 2, 4, 1, 1, 1)),
            (Away, new Line("Haunter", Tier.C, 2, 4, 1, 1, 1)));
        Assert.Equal(ids["Haunter"], await LeagueMvpOnTeamPageAsync(Home));
    }

    [Fact]
    public async Task A_rerolled_out_mon_still_counts()
    {
        var ids = await SeedAsync(
            (Home, new Line("Raichu", Tier.B, 3, 7, 0, 3, 0)),
            (Away, new Line("Gengar", Tier.A, 3, 2, 1, 2, 1)));
        using (var scope = Factory.Services.CreateScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
            var row = await db.Picks.SingleAsync(p => p.Id == ids["Raichu"]);
            row.ReplacedAt = DateTimeOffset.UtcNow;
            await db.SaveChangesAsync();
        }
        Assert.Equal(ids["Raichu"], await LeagueMvpOnTeamPageAsync(Away));
    }

    [Fact]
    public async Task No_league_mvp_until_a_mon_has_played()
    {
        await SeedAsync(
            (Home, new Line("Raichu", Tier.B, 0, 0, 0, 0, 0)),
            (Away, new Line("Gengar", Tier.A, 0, 0, 0, 0, 0)));
        Assert.Null(await LeagueMvpOnTeamPageAsync(Home));
    }
}

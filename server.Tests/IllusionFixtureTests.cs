using System.Text.Json;
using DraftLeague.Web.Models;
using DraftLeague.Web.Services;

namespace DraftLeague.Web.Tests;

/// <summary>
/// Real battles played by the engine with a Zorua or Zoroark on the teams
/// (battle-server/scripts/illusion-fixtures.js), each with the truth of who really
/// entered at every switch and drag. They hold what a hand-written log cannot:
/// Neutralizing Gas, Gastro Acid, Skill Swap, Worry Seed, Trace, Imposter, Baton
/// Pass, Dragon Tail, Roar, Revival Blessing, megas, Regenerator and Natural Cure,
/// in singles and doubles, with and without team preview.
/// </summary>
public class IllusionFixtureTests
{
    private const string FixtureFile = "illusion-games.json";
    private const string VerifiedLine = "|" + IllusionResolver.Marker + "|";

    private sealed record Game(string Format, string Exact, string Public, string?[] Truth);

    private static readonly Lazy<List<Game>> Games = new(() =>
        JsonSerializer.Deserialize<List<Game>>(
            File.ReadAllText(Path.Combine(AppContext.BaseDirectory, "Fixtures", FixtureFile)),
            new JsonSerializerOptions { PropertyNameCaseInsensitive = true })!);

    private static bool IsEntry(string line) =>
        line.StartsWith("|switch|", StringComparison.Ordinal) || line.StartsWith("|drag|", StringComparison.Ordinal);

    /// <summary>The log as our battle server stores it: verified, with a marker after each disguised entry.</summary>
    private static string Marked(string log, string?[] truth)
    {
        var marked = new List<string> { VerifiedLine };
        var entry = 0;
        foreach (var line in log.Split('\n'))
        {
            marked.Add(line);
            if (!IsEntry(line)) continue;
            if (truth[entry] is { } real) marked.Add($"{VerifiedLine}{line.Split('|')[2]}|{real}, L50");
            entry++;
        }
        return string.Join('\n', marked);
    }

    /// <summary>What the resolver says of each switch and drag, in log order: the real species or null.</summary>
    private static string?[] Resolved(string log)
    {
        var lines = log.Split('\n');
        var found = IllusionResolver.DisguisedEntries(lines);
        return [.. Enumerable.Range(0, lines.Length).Where(at => IsEntry(lines[at])).Select(at => found.GetValueOrDefault(at))];
    }

    [Fact]
    public void The_fixture_holds_disguised_entries_in_every_format()
    {
        Assert.NotEmpty(Games.Value);
        foreach (var format in Games.Value.GroupBy(game => game.Format))
            Assert.Contains(format, game => game.Truth.Any(real => real is not null));
    }

    [Fact]
    public void A_marked_log_resolves_to_exactly_the_truth()
    {
        foreach (var game in Games.Value)
        {
            Assert.Equal(game.Truth, Resolved(Marked(game.Exact, game.Truth)));
            Assert.Equal(game.Truth, Resolved(Marked(game.Public, game.Truth)));
        }
    }

    [Fact]
    public void An_unmarked_log_never_names_the_wrong_mon()
    {
        var named = 0;
        foreach (var (game, at) in Games.Value.Select((game, at) => (game, at)))
            foreach (var log in new[] { game.Exact, game.Public })
            {
                var resolved = Resolved(log);
                for (var entry = 0; entry < resolved.Length; entry++)
                {
                    if (resolved[entry] is null) continue;
                    Assert.True(resolved[entry] == game.Truth[entry], $"game {at} entry {entry}: said {resolved[entry]}, was {game.Truth[entry] ?? "the mon shown"}");
                    named++;
                }
            }
        Assert.True(named > 0, "the search found no disguise at all");
    }

    [Fact]
    public void Stripping_the_markers_gives_back_the_log_the_game_wrote()
    {
        foreach (var game in Games.Value)
        {
            Assert.Equal(game.Exact, IllusionResolver.StripMarkers(Marked(game.Exact, game.Truth)));
            Assert.Same(game.Exact, IllusionResolver.StripMarkers(game.Exact));
        }
    }

    [Fact]
    public void A_marked_battle_credits_only_the_mons_that_really_entered()
    {
        foreach (var (game, at) in Games.Value.Select((game, at) => (game, at)))
        {
            var bySide = new Dictionary<string, Dictionary<string, Pick>>();
            var names = new Dictionary<Pick, string>();
            Pick Resolve(string side, string species)
            {
                if (!bySide.TryGetValue(side, out var picks)) bySide[side] = picks = [];
                if (ReplayStatsScraper.ResolveInMap(picks, species) is { } known) return known;
                var pick = picks[ReplayStatsScraper.BaseId(species)] = new Pick { Id = names.Count + 1 };
                names[pick] = side + " " + species;
                return pick;
            }

            var stats = ReplayStatsScraper.Scrape(Marked(game.Exact, game.Truth), Resolve).Stats;
            var lines = game.Exact.Split('\n');
            var firstTurn = Array.FindIndex(lines, line => line.StartsWith("|turn|", StringComparison.Ordinal));
            var entries = Enumerable.Range(0, lines.Length).Where(line => IsEntry(lines[line]))
                .Select((line, entry) => (line, pick: Resolve(lines[line].Split('|')[2][..2], game.Truth[entry] ?? lines[line].Split('|')[3].Split(',')[0])))
                .ToList();
            var entered = entries.Select(entry => entry.pick).ToHashSet();
            var leads = entries.Where(entry => entry.line < firstTurn).Select(entry => entry.pick).ToHashSet();

            foreach (var pick in entered)
                Assert.True(stats.ContainsKey(pick), $"game {at}: {names[pick]} entered and has no stats");
            foreach (var (pick, stat) in stats)
            {
                Assert.True(stat.Started == leads.Contains(pick), $"game {at}: {names[pick]} started {stat.Started}");
                Assert.True(stat.StartTurn > 0 == entered.Contains(pick), $"game {at}: {names[pick]} start turn {stat.StartTurn}");
                if (entered.Contains(pick)) continue;
                var touched = stat.ActiveTurns + stat.Kills + stat.Deaths + stat.Crits + stat.AlliesKoed + stat.SelfKos
                    + stat.Dealt + stat.Taken + stat.TakenSelf + stat.Recovered + stat.Healed + stat.HealedEnemy
                    + stat.DealtAllyDirect + stat.DealtAllyIndirect + stat.HealedAllyIndirect + stat.HealedEnemyIndirect;
                Assert.True(touched == 0 && !stat.Finished && !stat.Terastallized, $"game {at}: {names[pick]} never entered and has stats");
            }
        }
    }
}

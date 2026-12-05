using DraftLeague.Web.Models;
using DraftLeague.Web.Services;

namespace DraftLeague.Web.Tests;

public class MonStatTotalsStartTurnTests
{
    private const int Turns = 10;

    private static ReplayStatsScraper.GameStat Entered(int turn) => new() { StartTurn = turn };

    [Fact]
    public void Each_entered_game_adds_its_start_turn_and_one_game()
    {
        var totals = new PokemonStat();
        totals.Add(Entered(1), Turns, true, +1);
        totals.Add(Entered(8), Turns, false, +1);

        Assert.Equal((9, 2), (totals.StartTurnTotal, totals.StartTurnGames));
    }

    [Fact]
    public void A_benched_game_counts_as_played_but_not_toward_the_start_turn()
    {
        var totals = new PokemonStat();
        totals.Add(Entered(3), Turns, true, +1);
        totals.Add(new ReplayStatsScraper.GameStat(), Turns, true, +1);

        Assert.Equal(2, totals.GamesPlayed);
        Assert.Equal((3, 1), (totals.StartTurnTotal, totals.StartTurnGames));
    }

    [Fact]
    public void Backing_a_game_out_removes_its_start_turn()
    {
        var totals = new PlayoffStat();
        totals.Add(Entered(2), Turns, true, +1);
        totals.Add(Entered(5), Turns, true, +1);
        totals.Add(Entered(5), Turns, true, -1);

        Assert.Equal((2, 1), (totals.StartTurnTotal, totals.StartTurnGames));
    }
}

using DraftLeague.Web.Services;

namespace DraftLeague.Web.Tests;

public class ScraperStartTurnTests
{
    private const string Header = """
        |player|p1|Alice|1|
        |player|p2|Bob|2|
        |poke|p1|Pikachu|item
        |poke|p1|Snorlax|item
        |poke|p1|Blissey|item
        |poke|p2|Gengar|item
        |poke|p2|Skarmory|item
        |start
        |switch|p1a: Pikachu|Pikachu|100/100
        |switch|p2a: Gengar|Gengar|100/100

        """;

    private static (ReplayStatsScraper.Result Result, Dictionary<string, DraftLeague.Web.Models.Pick> Picks) Run(
        int quietTurns,
        string log
    ) => ReplayLogRunner.Run(Header + QuietTurns(quietTurns) + log);

    private static string QuietTurns(int count) =>
        string.Concat(Enumerable.Range(1, count).Select(t => $"|turn|{t}\n|upkeep\n"));

    [Fact]
    public void A_lead_enters_on_turn_one()
    {
        const string log = """
            |turn|1
            |move|p1a: Pikachu|Thunderbolt|p2a: Gengar
            |-damage|p2a: Gengar|0 fnt
            |faint|p2a: Gengar
            |win|Alice
            """;

        var run = Run(0, log);
        Assert.Equal(1, run.Of("Pikachu").StartTurn);
        Assert.Equal(1, run.Of("Gengar").StartTurn);
    }

    [Fact]
    public void A_benched_mon_has_no_start_turn()
    {
        Assert.Equal(0, Run(3, "|win|Alice\n").Of("Snorlax").StartTurn);
    }

    [Fact]
    public void A_switch_during_turn_eight_enters_on_turn_eight()
    {
        const string log = """
            |turn|8
            |switch|p1a: Snorlax|Snorlax|100/100
            |upkeep
            |turn|9
            |win|Alice
            """;

        Assert.Equal(8, Run(7, log).Of("Snorlax").StartTurn);
    }

    [Fact]
    public void A_replacement_for_a_faint_at_the_end_of_turn_seven_enters_on_turn_eight()
    {
        const string log = """
            |turn|7
            |move|p2a: Gengar|Shadow Ball|p1a: Pikachu
            |-damage|p1a: Pikachu|0 fnt
            |faint|p1a: Pikachu
            |upkeep
            |switch|p1a: Snorlax|Snorlax|100/100
            |turn|8
            |win|Alice
            """;

        Assert.Equal(8, Run(6, log).Of("Snorlax").StartTurn);
    }

    [Fact]
    public void A_pivot_replacement_enters_on_the_turn_of_the_pivot()
    {
        const string log = """
            |turn|3
            |move|p1a: Pikachu|U-turn|p2a: Gengar
            |-damage|p2a: Gengar|60/100
            |switch|p1a: Snorlax|Snorlax|100/100
            |upkeep
            |turn|4
            |win|Alice
            """;

        Assert.Equal(3, Run(2, log).Of("Snorlax").StartTurn);
    }

    [Fact]
    public void A_dragged_out_mon_enters_on_the_turn_it_was_dragged()
    {
        const string log = """
            |turn|4
            |move|p2a: Gengar|Whirlwind|p1a: Pikachu
            |drag|p1a: Blissey|Blissey|100/100
            |upkeep
            |turn|5
            |win|Alice
            """;

        Assert.Equal(4, Run(3, log).Of("Blissey").StartTurn);
    }

    [Fact]
    public void A_mon_that_comes_back_in_keeps_its_first_entry_turn()
    {
        const string log = """
            |turn|1
            |switch|p1a: Snorlax|Snorlax|100/100
            |upkeep
            |turn|2
            |switch|p1a: Pikachu|Pikachu|100/100
            |upkeep
            |turn|3
            |switch|p1a: Snorlax|Snorlax|100/100
            |upkeep
            |turn|4
            |win|Alice
            """;

        var run = Run(0, log);
        Assert.Equal(1, run.Of("Pikachu").StartTurn);
        Assert.Equal(1, run.Of("Snorlax").StartTurn);
    }

    private const string IllusionLog = """
        |player|p1|Alice|1|
        |player|p2|Bob|2|
        |poke|p1|Pikachu|item
        |poke|p1|Zoroark|item
        |poke|p2|Gengar|item
        |start
        |switch|p1a: Pikachu|Pikachu|100/100
        |switch|p2a: Gengar|Gengar|100/100
        |turn|1
        |upkeep
        |turn|2
        |switch|p1a: Pikachu|Pikachu|100/100
        |upkeep
        |turn|3
        |move|p2a: Gengar|Shadow Ball|p1a: Pikachu
        |replace|p1a: Zoroark|Zoroark|100/100
        |-end|p1a: Zoroark|Illusion
        |upkeep
        |turn|4
        |win|Alice
        """;

    [Fact]
    public void An_illusion_reveal_hands_the_entry_to_the_illusion_user()
    {
        var run = ReplayLogRunner.Run(IllusionLog);
        Assert.Equal(1, run.Of("Pikachu").StartTurn);
        Assert.True(run.Of("Pikachu").Started);
        Assert.Equal(2, run.Of("Zoroark").StartTurn);
        Assert.False(run.Of("Zoroark").Started);
    }

    private const string IllusionLeadLog = """
        |player|p1|Alice|1|
        |player|p2|Bob|2|
        |poke|p1|Pikachu|item
        |poke|p1|Zoroark|item
        |poke|p2|Gengar|item
        |start
        |switch|p1a: Pikachu|Pikachu|100/100
        |switch|p2a: Gengar|Gengar|100/100
        |turn|1
        |move|p2a: Gengar|Shadow Ball|p1a: Pikachu
        |replace|p1a: Zoroark|Zoroark|100/100
        |-end|p1a: Zoroark|Illusion
        |upkeep
        |turn|2
        |win|Alice
        """;

    [Fact]
    public void A_disguised_lead_credits_the_lead_to_the_illusion_user()
    {
        var run = ReplayLogRunner.Run(IllusionLeadLog);
        Assert.Equal(0, run.Of("Pikachu").StartTurn);
        Assert.False(run.Of("Pikachu").Started);
        Assert.Equal(1, run.Of("Zoroark").StartTurn);
        Assert.True(run.Of("Zoroark").Started);
    }
}

namespace DraftLeague.Web.Tests;

/// <summary>
/// Illusion (Zorua, Zoroark and their Hisuian forms): the mon enters under a
/// teammate's name, and every stat from that entry on must still land on the real
/// mon. The first half reads logs our own battle server marked, the second half
/// logs with no markers, where the scraper has to work it out or leave it alone.
/// </summary>
public class ScraperIllusionTests
{
    private const string Verified = "|zstillusion|\n";

    // Zoroark-Hisui leads as Gengar, knocks out Snorlax and is never revealed.
    private const string NeverRevealed = """
        |player|p1|Alice|1|
        |player|p2|Bob|2|
        |poke|p1|Zoroark-Hisui, L50|
        |poke|p1|Gengar, L50|
        |poke|p2|Snorlax|
        |poke|p2|Blissey|
        |start
        |switch|p1a: Gengar|Gengar, L50|100/100
        |zstillusion|p1a: Gengar|Zoroark-Hisui, L50
        |switch|p2a: Snorlax|Snorlax|100/100
        |turn|1
        |move|p1a: Gengar|Hyper Voice|p2a: Snorlax
        |-crit|p2a: Snorlax
        |-damage|p2a: Snorlax|60/100
        |-terastallize|p1a: Gengar|Ghost
        |turn|2
        |move|p1a: Gengar|Hyper Voice|p2a: Snorlax
        |-damage|p2a: Snorlax|0 fnt
        |faint|p2a: Snorlax
        |switch|p2a: Blissey|Blissey|100/100
        |turn|3
        |-message|Bob forfeited.
        |win|Alice
        """;

    [Fact]
    public void A_marked_disguise_is_credited_as_the_real_mon_from_its_first_turn()
    {
        var run = ReplayLogRunner.Run(Verified + NeverRevealed);
        var zoroark = run.Of("Zoroark-Hisui");
        Assert.Equal(100, zoroark.DealtDirect, 2);
        Assert.Equal(1, zoroark.Kills);
        Assert.Equal(1, zoroark.Crits);
        Assert.Equal(3, zoroark.ActiveTurns);
        Assert.True(zoroark.Started);
        Assert.Equal(1, zoroark.StartTurn);
        Assert.True(zoroark.Terastallized);
        Assert.True(zoroark.Finished);
    }

    [Fact]
    public void The_mon_it_posed_as_gets_nothing_but_its_team_preview_row()
    {
        var run = ReplayLogRunner.Run(Verified + NeverRevealed);
        var gengar = run.Of("Gengar");
        Assert.True(run.Result.Stats.ContainsKey(run.Picks["gengar"]));
        Assert.Equal(0, gengar.Dealt, 2);
        Assert.Equal(0, gengar.Kills);
        Assert.Equal(0, gengar.ActiveTurns);
        Assert.False(gengar.Started);
        Assert.Equal(0, gengar.StartTurn);
        Assert.False(gengar.Terastallized);
        Assert.False(gengar.Finished);
    }

    // Zoroark comes in as Gengar on turn 2 and leaves unrevealed; the real Gengar
    // first enters as the replacement after turn 3.
    private const string LateEntries = """
        |zstillusion|
        |player|p1|Alice|1|
        |player|p2|Bob|2|
        |poke|p1|Pikachu|
        |poke|p1|Zoroark|
        |poke|p1|Gengar|
        |poke|p2|Snorlax|
        |start
        |switch|p1a: Pikachu|Pikachu|100/100
        |switch|p2a: Snorlax|Snorlax|100/100
        |turn|1
        |upkeep
        |turn|2
        |switch|p1a: Gengar|Gengar|100/100
        |zstillusion|p1a: Gengar|Zoroark
        |upkeep
        |turn|3
        |switch|p1a: Pikachu|Pikachu|100/100
        |move|p2a: Snorlax|Body Slam|p1a: Pikachu
        |-damage|p1a: Pikachu|0 fnt
        |faint|p1a: Pikachu
        |upkeep
        |switch|p1a: Gengar|Gengar|100/100
        |turn|4
        |win|Alice
        """;

    [Fact]
    public void The_start_turn_is_the_real_mons_entry_and_the_disguise_keeps_its_own()
    {
        var run = ReplayLogRunner.Run(LateEntries);
        Assert.Equal(1, run.Of("Pikachu").StartTurn);
        Assert.Equal(2, run.Of("Zoroark").StartTurn);
        Assert.Equal(4, run.Of("Gengar").StartTurn);
        Assert.False(run.Of("Zoroark").Started);
    }

    [Fact]
    public void A_marker_names_the_mon_even_without_the_verified_line()
    {
        var run = ReplayLogRunner.Run(NeverRevealed);
        Assert.Equal(100, run.Of("Zoroark-Hisui").DealtDirect, 2);
        Assert.Equal(0, run.Of("Gengar").DealtDirect, 2);
    }

    [Fact]
    public void Without_a_marker_or_a_contradiction_the_mon_shown_keeps_the_credit()
    {
        var unmarked = string.Join('\n', NeverRevealed.Split('\n').Where(line => !line.StartsWith("|zstillusion|")));
        var run = ReplayLogRunner.Run(unmarked);
        Assert.Equal(100, run.Of("Gengar").DealtDirect, 2);
        Assert.Equal(0, run.Of("Zoroark-Hisui").DealtDirect, 2);
    }

    // Zoroark leaves poison, rocks and a Future Sight behind while posing as Slowbro,
    // then the real Slowbro comes in and all three keep ticking.
    private const string DelayedEffects = """
        |zstillusion|
        |player|p1|Alice|1|
        |player|p2|Bob|2|
        |poke|p1|Zoroark|
        |poke|p1|Slowbro|
        |poke|p2|Snorlax|
        |poke|p2|Blissey|
        |start
        |switch|p1a: Slowbro|Slowbro|100/100
        |zstillusion|p1a: Slowbro|Zoroark
        |switch|p2a: Snorlax|Snorlax|100/100
        |turn|1
        |move|p1a: Slowbro|Toxic|p2a: Snorlax
        |-status|p2a: Snorlax|tox
        |-damage|p2a: Snorlax|94/100 tox|[from] psn
        |turn|2
        |move|p1a: Slowbro|Stealth Rock|p2a: Snorlax
        |-sidestart|p2: Bob|move: Stealth Rock
        |-damage|p2a: Snorlax|82/100 tox|[from] psn
        |turn|3
        |move|p1a: Slowbro|Future Sight|p2a: Snorlax
        |-start|p1a: Slowbro|move: Future Sight
        |-damage|p2a: Snorlax|64/100 tox|[from] psn
        |turn|4
        |switch|p1a: Slowbro|Slowbro|100/100
        |switch|p2a: Blissey|Blissey|100/100
        |-damage|p2a: Blissey|88/100|[from] Stealth Rock
        |turn|5
        |move|p1a: Slowbro|Slack Off|p1a: Slowbro
        |-end|p2a: Blissey|move: Future Sight
        |-damage|p2a: Blissey|58/100
        |turn|6
        |win|Alice
        """;

    [Fact]
    public void Poison_hazards_and_a_future_attack_set_while_disguised_stay_the_real_mons()
    {
        var run = ReplayLogRunner.Run(DelayedEffects);
        Assert.Equal(48, run.Of("Zoroark").DealtIndirect, 2);
        Assert.Equal(30, run.Of("Zoroark").DealtDirect, 2);
        Assert.Equal(0, run.Of("Slowbro").Dealt, 2);
        Assert.Equal(4, run.Of("Zoroark").ActiveTurns);
        Assert.Equal(2, run.Of("Slowbro").ActiveTurns);
    }

    // Zoroark faints as Gengar with nothing revealing it, then the real Gengar enters.
    private const string FaintsDisguised = """
        |player|p1|Alice|1|
        |player|p2|Bob|2|
        |poke|p1|Zoroark|
        |poke|p1|Gengar|
        |poke|p2|Snorlax|
        |start
        |switch|p1a: Gengar|Gengar|100/100
        |zstillusion|p1a: Gengar|Zoroark
        |switch|p2a: Snorlax|Snorlax|100/100
        |turn|1
        |move|p2a: Snorlax|Crunch|p1a: Gengar
        |-damage|p1a: Gengar|0 fnt
        |faint|p1a: Gengar
        |switch|p1a: Gengar|Gengar|100/100
        |turn|2
        |move|p1a: Gengar|Shadow Ball|p2a: Snorlax
        |-damage|p2a: Snorlax|70/100
        |turn|3
        |win|Alice
        """;

    [Fact]
    public void A_mon_that_faints_disguised_takes_the_death_and_the_real_one_enters_fresh()
    {
        var run = ReplayLogRunner.Run(Verified + FaintsDisguised);
        Assert.Equal(1, run.Of("Zoroark").Deaths);
        Assert.Equal(100, run.Of("Zoroark").TakenDirect, 2);
        Assert.True(run.Of("Zoroark").Started);
        Assert.Equal(0, run.Of("Gengar").Deaths);
        Assert.Equal(0, run.Of("Gengar").Taken, 2);
        Assert.Equal(30, run.Of("Gengar").DealtDirect, 2);
        Assert.False(run.Of("Gengar").Started);
        Assert.True(run.Of("Gengar").Finished);
        Assert.Equal(1, run.Of("Snorlax").Kills);
    }

    // Both coaches bring one, a forced switch drags one in disguised, and Ally Switch
    // moves a disguised mon across its side.
    private const string DoublesBothSides = """
        |zstillusion|
        |gametype|doubles
        |player|p1|Alice|1|
        |player|p2|Bob|2|
        |poke|p1|Zoroark|
        |poke|p1|Porygon2|
        |poke|p1|Gengar|
        |poke|p2|Zoroark-Hisui|
        |poke|p2|Tyranitar|
        |poke|p2|Blissey|
        |start
        |switch|p1a: Gengar|Gengar|100/100
        |zstillusion|p1a: Gengar|Zoroark
        |switch|p1b: Porygon2|Porygon2|100/100
        |switch|p2a: Tyranitar|Tyranitar|100/100
        |switch|p2b: Blissey|Blissey|100/100
        |turn|1
        |move|p1b: Porygon2|Ally Switch|p1b: Porygon2
        |swap|p1b: Porygon2|0|[from] move: Ally Switch
        |move|p1b: Gengar|Dark Pulse|p2b: Blissey
        |-damage|p2b: Blissey|80/100
        |move|p2a: Tyranitar|Rock Slide|p1b: Gengar|[spread] p1a,p1b
        |-damage|p1a: Porygon2|70/100
        |-damage|p1b: Gengar|50/100
        |replace|p1b: Zoroark|Zoroark
        |-end|p1b: Zoroark|Illusion
        |turn|2
        |move|p1a: Porygon2|Dragon Tail|p2b: Blissey
        |-damage|p2b: Blissey|70/100
        |drag|p2b: Blissey|Blissey|100/100
        |zstillusion|p2b: Blissey|Zoroark-Hisui
        |move|p2b: Blissey|Hyper Voice|p1a: Porygon2|[spread] p1a,p1b
        |-damage|p1a: Porygon2|40/100
        |-damage|p1b: Zoroark|0 fnt
        |faint|p1b: Zoroark
        |turn|3
        |win|Bob
        """;

    [Fact]
    public void Both_sides_can_hold_one_through_a_swap_a_drag_and_a_reveal()
    {
        var run = ReplayLogRunner.Run(DoublesBothSides);
        var (zoroark, hisui) = (run.Of("Zoroark"), run.Of("Zoroark-Hisui"));
        Assert.Equal(20, zoroark.DealtDirect, 2);
        Assert.Equal(100, zoroark.TakenDirect, 2);
        Assert.Equal(1, zoroark.Deaths);
        Assert.True(zoroark.Started);
        Assert.Equal(80, hisui.DealtDirect, 2);
        Assert.Equal(1, hisui.Kills);
        Assert.False(hisui.Started);
        Assert.True(hisui.Finished);
        Assert.Equal(0, run.Of("Gengar").Dealt + run.Of("Gengar").Taken, 2);
        Assert.Equal(30, run.Of("Blissey").TakenDirect, 2);
        Assert.Equal(0, run.Of("Blissey").DealtDirect, 2);
    }

    // No markers from here on. The hit that breaks the Illusion comes before the
    // |replace|, which carries no HP: the mon keeps the HP it had under the disguise.
    private const string RevealedByAHit = """
        |player|p1|Alice|1|
        |player|p2|Bob|2|
        |poke|p1|Zoroark|
        |poke|p1|Gengar|
        |poke|p2|Snorlax|
        |start
        |switch|p1a: Gengar|Gengar|100/100
        |switch|p2a: Snorlax|Snorlax|100/100
        |turn|1
        |move|p1a: Gengar|Dark Pulse|p2a: Snorlax
        |-damage|p2a: Snorlax|60/100
        |move|p2a: Snorlax|Toxic|p1a: Gengar
        |-status|p1a: Gengar|tox
        |-damage|p1a: Gengar|94/100 tox|[from] psn
        |turn|2
        |move|p2a: Snorlax|Body Slam|p1a: Gengar
        |-damage|p1a: Gengar|54/100 tox
        |replace|p1a: Zoroark|Zoroark
        |-end|p1a: Zoroark|Illusion
        |-damage|p1a: Zoroark|42/100 tox|[from] psn
        |turn|3
        |move|p2a: Snorlax|Body Slam|p1a: Zoroark
        |-damage|p1a: Zoroark|12/100 tox
        |-damage|p1a: Zoroark|0 fnt|[from] psn
        |faint|p1a: Zoroark
        |win|Bob
        """;

    [Fact]
    public void A_reveal_credits_everything_before_it_to_the_real_mon()
    {
        var run = ReplayLogRunner.Run(RevealedByAHit);
        Assert.Equal(40, run.Of("Zoroark").DealtDirect, 2);
        Assert.True(run.Of("Zoroark").Started);
        Assert.Equal(3, run.Of("Zoroark").ActiveTurns);
        Assert.Equal(0, run.Of("Gengar").Dealt + run.Of("Gengar").Taken, 2);
        Assert.False(run.Of("Gengar").Started);
    }

    [Fact]
    public void A_reveal_keeps_the_hp_and_the_poisoner_from_before_it()
    {
        var run = ReplayLogRunner.Run(RevealedByAHit);
        Assert.Equal(70, run.Of("Zoroark").TakenDirect, 2);
        Assert.Equal(30, run.Of("Zoroark").TakenIndirect, 2);
        Assert.Equal(70, run.Of("Snorlax").DealtDirect, 2);
        Assert.Equal(30, run.Of("Snorlax").DealtIndirect, 2);
        Assert.Equal(1, run.Of("Snorlax").Kills);
        Assert.Equal(1, run.Of("Zoroark").Deaths);
    }

    // Neutralizing Gas breaks a lead's Illusion before turn 1.
    [Fact]
    public void A_lead_revealed_before_turn_one_is_the_starter()
    {
        var run = ReplayLogRunner.Run("""
            |player|p1|Alice|1|
            |player|p2|Bob|2|
            |poke|p1|Zoroark-Hisui|
            |poke|p1|Gengar|
            |poke|p2|Weezing-Galar|
            |start
            |switch|p1a: Gengar|Gengar|100/100
            |switch|p2a: Weezing|Weezing-Galar|100/100
            |-ability|p2a: Weezing|Neutralizing Gas
            |replace|p1a: Zoroark|Zoroark-Hisui
            |-end|p1a: Zoroark|Illusion
            |turn|1
            |win|Alice
            """);
        Assert.True(run.Of("Zoroark-Hisui").Started);
        Assert.Equal(1, run.Of("Zoroark-Hisui").ActiveTurns);
        Assert.False(run.Of("Gengar").Started);
        Assert.Equal(0, run.Of("Gengar").ActiveTurns);
    }

    // "Gengar" leaves at 40%, comes back at 100%, then comes back at 40% and mega
    // evolves. Only the real Gengar can mega evolve, so the full-HP visit was Zoroark.
    private const string ProvenByHp = """
        |start
        |switch|p1a: Gengar|Gengar|100/100
        |switch|p2a: Blissey|Blissey|100/100
        |turn|1
        |move|p2a: Blissey|Seismic Toss|p1a: Gengar
        |-damage|p1a: Gengar|40/100
        |turn|2
        |switch|p1a: Snorlax|Snorlax|100/100
        |turn|3
        |switch|p1a: Gengar|Gengar|100/100
        |move|p1a: Gengar|Dark Pulse|p2a: Blissey
        |-damage|p2a: Blissey|70/100
        |turn|4
        |switch|p1a: Snorlax|Snorlax|100/100
        |turn|5
        |switch|p1a: Gengar|Gengar|40/100
        |detailschange|p1a: Gengar|Gengar-Mega
        |-mega|p1a: Gengar|Gengar|Gengarite
        |move|p1a: Gengar|Shadow Ball|p2a: Blissey
        |-damage|p2a: Blissey|20/100
        |turn|6
        |switch|p1a: Zoroark|Zoroark|100/100
        |turn|7
        |win|Alice
        """;

    private const string Preview = """
        |player|p1|Alice|1|
        |player|p2|Bob|2|
        |poke|p1|Zoroark|
        |poke|p1|Gengar|
        |poke|p1|Snorlax|
        |poke|p2|Blissey|

        """;

    [Fact]
    public void A_visit_only_the_illusion_mon_could_have_made_is_credited_to_it()
    {
        var run = ReplayLogRunner.Run(Preview + ProvenByHp);
        Assert.Equal(30, run.Of("Zoroark").DealtDirect, 2);
        Assert.Equal(50, run.Of("Gengar").DealtDirect, 2);
        Assert.Equal(60, run.Of("Gengar").TakenDirect, 2);
        Assert.True(run.Of("Gengar").Started);
        Assert.False(run.Of("Zoroark").Started);
    }

    [Fact]
    public void Without_team_preview_nothing_is_worked_out()
    {
        var run = ReplayLogRunner.Run(ProvenByHp);
        Assert.Equal(0, run.Of("Zoroark").DealtDirect, 2);
        Assert.Equal(80, run.Of("Gengar").DealtDirect, 2);
    }

    // A mon that fainted cannot come back, so one of the two "Gengar" was Zoroark,
    // and the mega evolution says which.
    private const string FaintedComesBack = """
        |player|p1|Alice|1|
        |player|p2|Bob|2|
        |poke|p1|Zoroark|
        |poke|p1|Gengar|
        |poke|p1|Pawmot|
        |poke|p2|Snorlax|
        |start
        |switch|p1a: Gengar|Gengar|100/100
        |switch|p2a: Snorlax|Snorlax|100/100
        |turn|1
        |move|p1a: Gengar|Dark Pulse|p2a: Snorlax
        |-damage|p2a: Snorlax|60/100
        |move|p2a: Snorlax|Crunch|p1a: Gengar
        |-damage|p1a: Gengar|0 fnt
        |faint|p1a: Gengar
        |switch|p1a: Pawmot|Pawmot|100/100
        |turn|2
        |move|p1a: Pawmot|REVIVAL|p1a: Pawmot
        |turn|3
        |switch|p1a: Gengar|Gengar|100/100
        |detailschange|p1a: Gengar|Gengar-Mega
        |-mega|p1a: Gengar|Gengar|Gengarite
        |turn|4
        |win|Alice
        """;

    [Fact]
    public void A_fainted_mon_coming_back_was_the_illusion_mon_the_first_time()
    {
        var run = ReplayLogRunner.Run(FaintedComesBack.Replace("REVIVAL", "Protect"));
        Assert.Equal(1, run.Of("Zoroark").Deaths);
        Assert.Equal(40, run.Of("Zoroark").DealtDirect, 2);
        Assert.True(run.Of("Zoroark").Started);
        Assert.Equal(0, run.Of("Gengar").Deaths);
        Assert.True(run.Of("Gengar").Finished);
    }

    [Fact]
    public void Revival_blessing_lets_a_fainted_mon_back_so_nothing_is_worked_out()
    {
        var run = ReplayLogRunner.Run(FaintedComesBack.Replace("REVIVAL", "Revival Blessing"));
        Assert.Equal(0, run.Of("Zoroark").Deaths);
        Assert.Equal(1, run.Of("Gengar").Deaths);
    }

    // Under Neutralizing Gas the engine sends Zoroark in still wearing its last
    // disguise, even when that teammate has fainted since.
    [Fact]
    public void A_stale_disguise_of_a_fainted_teammate_is_still_the_illusion_mon()
    {
        var run = ReplayLogRunner.Run("""
            |player|p1|Alice|1|
            |player|p2|Bob|2|
            |poke|p1|Zoroark|
            |poke|p1|Oranguru|
            |poke|p2|Weezing-Galar|
            |start
            |switch|p1a: Zoroark|Zoroark|100/100
            |switch|p2a: Weezing|Weezing-Galar|100/100
            |-ability|p2a: Weezing|Neutralizing Gas
            |turn|1
            |move|p2a: Weezing|Strange Steam|p1a: Zoroark
            |-damage|p1a: Zoroark|60/100
            |turn|2
            |switch|p1a: Oranguru|Oranguru|100/100
            |move|p2a: Weezing|Strange Steam|p1a: Oranguru
            |-damage|p1a: Oranguru|0 fnt
            |faint|p1a: Oranguru
            |switch|p1a: Oranguru|Oranguru|60/100
            |turn|3
            |move|p1a: Oranguru|Dark Pulse|p2a: Weezing
            |-damage|p2a: Weezing|50/100
            |turn|4
            |win|Alice
            """);
        Assert.Equal(50, run.Of("Zoroark").DealtDirect, 2);
        Assert.True(run.Of("Zoroark").Finished);
        Assert.Equal(0, run.Of("Oranguru").DealtDirect, 2);
        Assert.Equal(1, run.Of("Oranguru").Deaths);
        Assert.False(run.Of("Oranguru").Finished);
    }

    // Two readings fit (either visit could be the Zoroark), so neither is chosen.
    [Fact]
    public void Two_stories_that_both_fit_leave_the_log_as_shown()
    {
        var unmarked = string.Join('\n', FaintsDisguised.Split('\n').Where(line => !line.StartsWith("|zstillusion|")));
        var run = ReplayLogRunner.Run(unmarked);
        Assert.Equal(0, run.Of("Zoroark").Deaths);
        Assert.Equal(1, run.Of("Gengar").Deaths);
        Assert.Equal(30, run.Of("Gengar").DealtDirect, 2);
    }

    // A disguised mon copies moves freely with Transform or Mimic, but otherwise
    // five different moves under one name means two mons used it.
    [Fact]
    public void Five_moves_under_one_name_give_the_extra_visit_to_the_illusion_mon()
    {
        var run = ReplayLogRunner.Run("""
            |player|p1|Alice|1|
            |player|p2|Bob|2|
            |poke|p1|Zoroark|
            |poke|p1|Gengar|
            |poke|p1|Snorlax|
            |poke|p2|Blissey|
            |start
            |switch|p1a: Gengar|Gengar|100/100
            |switch|p2a: Blissey|Blissey|100/100
            |turn|1
            |move|p1a: Gengar|Shadow Ball|p2a: Blissey
            |-damage|p2a: Blissey|90/100
            |turn|2
            |move|p1a: Gengar|Sludge Bomb|p2a: Blissey
            |-damage|p2a: Blissey|80/100
            |turn|3
            |move|p1a: Gengar|Thunderbolt|p2a: Blissey
            |-damage|p2a: Blissey|70/100
            |turn|4
            |move|p1a: Gengar|Focus Blast|p2a: Blissey
            |-damage|p2a: Blissey|60/100
            |detailschange|p1a: Gengar|Gengar-Mega
            |-mega|p1a: Gengar|Gengar|Gengarite
            |turn|5
            |switch|p1a: Snorlax|Snorlax|100/100
            |turn|6
            |switch|p1a: Gengar|Gengar|100/100
            |move|p1a: Gengar|Flamethrower|p2a: Blissey
            |-damage|p2a: Blissey|35/100
            |turn|7
            |win|Alice
            """);
        Assert.Equal(25, run.Of("Zoroark").DealtDirect, 2);
        Assert.Equal(40, run.Of("Gengar").DealtDirect, 2);
    }
}

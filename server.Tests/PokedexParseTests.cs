using DraftLeague.Web.Data;
using DraftLeague.Web.Models;
using DraftLeague.Web.Services;

namespace DraftLeague.Web.Tests;

/// <summary>
/// The sheet parser keeps every named mon whatever its tier, the tier letter maps
/// onto the pokédex tiers, and the Teambuilder's tiers are built from the pokédex.
/// </summary>
public class PokedexParseTests
{
    private const string Header =
        "Dex,Tier,Pokemon,Raw (Showdown),HP,Atk,Def,SpA,SpD,Spe,Type I,Type II,Ability I,Ability II,Hidden Ability";

    private static string Csv(params string[] rows) => string.Join("\n", [Header, .. rows]);

    [Fact]
    public void Every_named_row_is_kept_whatever_its_tier()
    {
        var rows = Pokedex.ParseCsv(Csv(
            "94,A,Gengar,gengar,60,65,60,130,75,110,Ghost,Poison,Cursed Body,,",
            "150,X,Mewtwo,mewtwo,106,110,90,154,90,130,Psychic,,Pressure,,Unnerve",
            "19,Z,Rattata,rattata,30,56,35,25,35,72,Normal,,Run Away,Guts,Hustle",
            "491,?,M-Darkrai,darkraimega,70,90,90,135,90,125,Dark,,Bad Dreams,,",
            "25,,Pikachu,pikachu,35,55,40,50,50,90,Electric,,Static,,Lightning Rod",
            "0,S,,blank,1,1,1,1,1,1,,,,,"));

        Assert.Equal(["Gengar", "Mewtwo", "Rattata", "M-Darkrai", "Pikachu"], rows.Select(r => r.Name));
        Assert.Equal(["A", "X", "Z", "?", ""], rows.Select(r => r.Tier));
    }

    [Theory]
    [InlineData("S", PokedexTier.S)]
    [InlineData("A", PokedexTier.A)]
    [InlineData("B", PokedexTier.B)]
    [InlineData("C", PokedexTier.C)]
    [InlineData("X", PokedexTier.X)]
    [InlineData("Z", PokedexTier.Z)]
    [InlineData(" x ", PokedexTier.X)]
    [InlineData("z", PokedexTier.Z)]
    [InlineData("?", PokedexTier.Untiered)]
    [InlineData("", PokedexTier.Untiered)]
    [InlineData("D", PokedexTier.Untiered)]
    public void Sheet_tier_maps_to_a_pokedex_tier(string sheet, PokedexTier expected)
    {
        var row = new PokemonRow("Gengar", 94, sheet, "gengar", 60, 65, 60, 130, 75, 110,
            "Ghost", "Poison", "Cursed Body", null, null);

        Assert.Equal(expected, row.PokedexTier);
    }

    [Fact]
    public void Only_pool_tiers_map_into_the_pool()
    {
        Assert.Equal(
            [Tier.S, Tier.A, Tier.B, Tier.C, null, null, null],
            Enum.GetValues<PokedexTier>().Select(t => t.ToPoolTier()));
        Assert.All(Enum.GetValues<Tier>(), t => Assert.Equal(t, t.ToPokedexTier().ToPoolTier()));
    }

    [Fact]
    public void Parsed_profile_reaches_the_pokedex_entry()
    {
        var row = Pokedex.ParseCsv(Csv("491,?,M-Darkrai,darkraimega,70,90,90,135,90,125,Dark,,Bad Dreams,,")).Single();

        var entry = row.ToPokedexEntry(7, row.PokedexTier);

        Assert.Equal((7, "M-Darkrai", PokedexTier.Untiered, "darkraimega", 491), (entry.LeagueId, entry.Name, entry.Tier, entry.Sprite, entry.DexNumber));
        Assert.Equal((70, 135, 125, "Dark", "Bad Dreams"), (entry.Hp, entry.SpAtk, entry.Speed, entry.Type1, entry.Ability1));
    }

    [Theory]
    [InlineData("Mr. Mime", "mrmime")]
    [InlineData("Farfetch’d", "farfetchd")]
    [InlineData("Porygon-Z", "porygonz")]
    [InlineData("  ", "")]
    [InlineData(null, "")]
    public void Ids_follow_showdown(string? name, string id) =>
        Assert.Equal(id, TeambuilderTiers.ToId(name));

    [Fact]
    public void Teambuilder_tiers_use_the_sprite_id_sorted_and_skip_untiered()
    {
        var tiers = TeambuilderTiers.Build(
        [
            Entry("Gengar", "gengar", PokedexTier.A),
            Entry("M-Darkrai", "darkraimega", PokedexTier.Untiered),
            Entry("Mewtwo", "mewtwo", PokedexTier.X),
            Entry("Alolan Raichu", "raichu-alola", PokedexTier.B),
            Entry("Rattata", null, PokedexTier.Z),
        ]);

        Assert.Equal(
            [new("gengar", "A"), new("mewtwo", "X"), new("raichualola", "B"), new("rattata", "Z")],
            tiers.ToList());
    }

    [Fact]
    public void A_duplicate_id_takes_the_last_row()
    {
        var tiers = TeambuilderTiers.Build([Entry("Gengar", "gengar", PokedexTier.A), Entry("Gengar-2", "Gengar", PokedexTier.C)]);

        Assert.Equal("C", Assert.Single(tiers).Value);
    }

    private static PokedexEntry Entry(string name, string? sprite, PokedexTier tier) =>
        new() { Name = name, Sprite = sprite, Tier = tier };
}

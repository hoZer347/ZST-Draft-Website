using DraftLeague.Web.Data;
using DraftLeague.Web.Models;
using DraftLeague.Web.Services;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;

namespace DraftLeague.Web.Tests;

/// <summary>
/// A mon's sprite slug belongs to the mon, not the season. A past season drafted or imported
/// while the sheet still had a wrong slug (Rotom-Fan pointing at plain Rotom, Gourgeist at its
/// Small size) shows the current pokédex's slug once the sheet is synced or the server boots.
/// </summary>
public sealed class PoolSpritesTests
{
    private const string RotomFan = "Rotom-Fan";
    private const string RotomWash = "Rotom-Wash";
    private const string Gourgeist = "Gourgeist";
    private const string Ditto = "Ditto";
    private const string DittoSlug = "ditto";
    private static readonly TimeSpan PastSeasonAge = TimeSpan.FromDays(400);

    private static readonly (int Dex, string Tier, string Name, string Sprite, int Hp)[] Sheet =
    [
        (479, "B", RotomFan, "rotom-fan", 50),
        (479, "A", RotomWash, "rotom-wash", 50),
        (711, "C", Gourgeist, "gourgeist", 65),
    ];

    private static readonly (string Name, string Sprite)[] Stale =
    [
        (RotomFan, "rotom"),
        (RotomWash, "rotom-wash"),
        (Gourgeist, "gourgeist-small"),
        (Ditto, DittoSlug),
    ];

    [Fact]
    public async Task A_sheet_sync_gives_every_past_season_the_current_sprite()
    {
        var factory = new SheetFactory { Sheet = SheetFactory.Csv(Sheet) };
        try
        {
            var (pastId, currentId) = await InDbAsync(factory, db => SeedAsync(db, withCurrentPokedex: false));

            using (var scope = factory.Services.CreateScope())
                Assert.True((await scope.ServiceProvider.GetRequiredService<PokedexSync>().RefreshAsync(currentId)).Ok);

            await AssertAlignedAsync(factory, pastId, currentId);
        }
        finally
        {
            await ((IAsyncLifetime)factory).DisposeAsync();
        }
    }

    [Fact]
    public async Task Booting_gives_every_past_season_the_current_sprite()
    {
        var seeded = new DraftLeagueFactory();
        var (pastId, currentId) = await InDbAsync(seeded, db => SeedAsync(db, withCurrentPokedex: true));
        await ((WebApplicationFactory<Program>)seeded).DisposeAsync();
        SqliteConnection.ClearAllPools();

        var booted = new DraftLeagueFactory { DbPath = seeded.DbPath };
        try
        {
            await AssertAlignedAsync(booted, pastId, currentId);
        }
        finally
        {
            await ((IAsyncLifetime)booted).DisposeAsync();
            await ((IAsyncLifetime)seeded).DisposeAsync();
        }
    }

    [Fact]
    public async Task Aligning_twice_changes_nothing_the_second_time()
    {
        var factory = new DraftLeagueFactory();
        try
        {
            await InDbAsync(factory, db => SeedAsync(db, withCurrentPokedex: true));

            var first = await InDbAsync(factory, db => PoolSprites.AlignAsync(db));
            var second = await InDbAsync(factory, db => PoolSprites.AlignAsync(db));

            Assert.True(first > 0);
            Assert.Equal(0, second);
        }
        finally
        {
            await ((IAsyncLifetime)factory).DisposeAsync();
        }
    }

    private static async Task<T> InDbAsync<T>(
        DraftLeagueFactory factory,
        Func<AppDbContext, Task<T>> work)
    {
        using var scope = factory.Services.CreateScope();
        return await work(scope.ServiceProvider.GetRequiredService<AppDbContext>());
    }

    private static async Task<(int PastId, int CurrentId)> SeedAsync(
        AppDbContext db,
        bool withCurrentPokedex)
    {
        await db.Leagues.ExecuteDeleteAsync();
        var past = new League { Name = "Past", OwnerId = "owner", CreatedAt = DateTimeOffset.UtcNow - PastSeasonAge, Imported = true };
        var current = new League { Name = "Current", OwnerId = "owner" };
        db.Leagues.AddRange(past, current);
        await db.SaveChangesAsync();
        db.Drafts.AddRange(new Draft { LeagueId = past.Id }, new Draft { LeagueId = current.Id });

        foreach (var (name, sprite) in Stale)
        {
            db.Pokemon.Add(new PokemonEntry { LeagueId = past.Id, Name = name, Sprite = sprite, Tier = Tier.B });
            db.Pokedex.Add(new PokedexEntry { LeagueId = past.Id, Name = name, Sprite = sprite, Tier = PokedexTier.B });
        }
        if (withCurrentPokedex)
            foreach (var mon in Sheet)
                db.Pokedex.Add(new PokedexEntry { LeagueId = current.Id, Name = mon.Name, Sprite = mon.Sprite, Tier = PokedexTier.B });
        await db.SaveChangesAsync();
        return (past.Id, current.Id);
    }

    private static Task AssertAlignedAsync(
        DraftLeagueFactory factory,
        int pastId,
        int currentId) =>
        InDbAsync(factory, async db =>
        {
            var slugs = await db.Pokedex.Where(e => e.LeagueId == currentId).ToDictionaryAsync(e => e.Name, e => e.Sprite);
            var pool = await db.Pokemon.Where(p => p.LeagueId == pastId).Select(p => new { p.Name, p.Sprite }).ToListAsync();
            var pokedex = await db.Pokedex.Where(e => e.LeagueId == pastId).Select(e => new { e.Name, e.Sprite }).ToListAsync();
            var rows = pool.Concat(pokedex).ToList();

            Assert.Equal(Sheet.Length, slugs.Count);
            Assert.All(rows.Where(r => slugs.ContainsKey(r.Name)), r => Assert.Equal(slugs[r.Name], r.Sprite));
            Assert.All(rows.Where(r => r.Name == Ditto), r => Assert.Equal(DittoSlug, r.Sprite));
            return true;
        });
}

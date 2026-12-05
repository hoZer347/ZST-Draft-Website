using DraftLeague.Web.Data;
using DraftLeague.Web.Models;
using Microsoft.EntityFrameworkCore;

namespace DraftLeague.Web.Services;

/// <summary>
/// Re-pulls a league's pokédex from the source Google Sheet and materialises its
/// draft pool from it. Called when a draft is started, so new mons and stat fixes
/// take effect on the next draft without a redeploy.
///
/// The sheet supplies each mon's profile and the list of mons; the site owns the
/// tiers. Pokédex rows are upserted by name, an existing row takes the sheet's
/// profile but never its tier, and a mon new to the sheet starts Untiered (or at
/// its pool tier, or, the first time a league is synced, at the sheet's tier).
/// The pool (<see cref="PokemonEntry"/>) is then rebuilt from the S/A/B/C pokédex
/// rows without ever touching DraftedByTeamId: a re-sync must not un-draft a mon.
/// The local supplement (pokemon-extra.json) is merged in for mons the sheet
/// doesn't carry. An imported season is frozen and never synced.
/// </summary>
public class PokedexSync(
    AppDbContext db,
    HttpClient http,
    IConfiguration config,
    TeambuilderTiers teambuilderTiers,
    ILogger<PokedexSync> log)
{
    /// <summary>
    /// Outcome of a sync. Ok is false when the pool was left untouched (no sheet
    /// configured, unreachable, or empty), so a caller that shows the result can
    /// tell "nothing changed" apart from "nothing happened".
    /// </summary>
    public record Result(bool Ok, int Changed, string? Error = null);

    /// <returns>How many rows were added, updated or removed, and whether the sync ran at all.</returns>
    public async Task<Result> RefreshAsync(int leagueId, CancellationToken ct = default)
    {
        if (await Seasons.IsImportedAsync(db, leagueId, ct))
            return new Result(false, 0, Seasons.ImportedError);

        var failure = "";
        IReadOnlyList<PokemonRow> rows = [];
        var url = config["Pokedex:SheetCsvUrl"];
        if (string.IsNullOrWhiteSpace(url))
        {
            log.LogInformation("Pokédex sync skipped: no sheet URL configured");
            failure = "No source sheet is configured";
        }
        else
        {
            try
            {
                var csv = await http.GetStringAsync(url, ct);
                rows = Pokedex.Merge(Pokedex.ParseCsv(csv), Pokedex.LoadExtra());
            }
            catch (Exception ex)
            {
                // Never block a draft on the sheet being unreachable or malformed,
                // the existing pool is still perfectly playable.
                log.LogWarning(ex, "Pokédex sync: could not fetch/parse the sheet; keeping the existing pool");
                failure = "Could not read the source sheet";
            }
            if (failure.Length == 0 && rows.Count == 0)
            {
                log.LogWarning("Pokédex sync: sheet had no rows; keeping the existing pool");
                failure = "The source sheet had no draftable rows";
            }
        }

        if (failure.Length > 0)
        {
            if (!await db.Pokedex.AnyAsync(p => p.LeagueId == leagueId, ct))
            {
                var seeded = await SeedFromPoolAsync(leagueId, ct);
                if (seeded > 0) await RequestTeambuilderRefreshAsync(leagueId, ct);
            }
            return new Result(false, 0, failure);
        }

        var dex = await db.Pokedex
            .Where(p => p.LeagueId == leagueId)
            .ToDictionaryAsync(p => p.Name, StringComparer.Ordinal, ct);
        var pool = await db.Pokemon
            .Where(p => p.LeagueId == leagueId)
            .ToDictionaryAsync(p => p.Name, StringComparer.Ordinal, ct);
        var bootstrap = dex.Count == 0;

        int added = 0, updated = 0;
        foreach (var row in rows)
        {
            if (dex.TryGetValue(row.Name, out var entry))
            {
                row.CopyInto(entry);
                if (db.Entry(entry).State == EntityState.Modified) updated++;
            }
            else
            {
                var tier = pool.TryGetValue(row.Name, out var poolRow) ? poolRow.Tier.ToPokedexTier()
                    : bootstrap ? row.PokedexTier
                    : PokedexTier.Untiered;
                dex[row.Name] = row.ToPokedexEntry(leagueId, tier);
                db.Pokedex.Add(dex[row.Name]);
                added++;
            }
        }

        // A mon the sheet no longer lists leaves the pokédex, unless the draft still
        // holds it (see ProtectedPool): such a mon keeps a pokédex row built from its
        // pool row, so the tier list still shows it.
        var keep = rows.Select(r => r.Name).ToHashSet(StringComparer.Ordinal);
        foreach (var held in await ProtectedPool(db, leagueId).ToListAsync(ct))
        {
            keep.Add(held.Name);
            if (dex.ContainsKey(held.Name)) continue;
            dex[held.Name] = FromPoolRow(held);
            db.Pokedex.Add(dex[held.Name]);
            added++;
        }

        var removed = 0;
        foreach (var gone in dex.Values.Where(p => !keep.Contains(p.Name)).ToList())
        {
            db.Pokedex.Remove(gone);
            removed++;
        }
        await db.SaveChangesAsync(ct);

        var pooled = await MaterialisePoolAsync(leagueId, null, ct);
        await PoolSprites.AlignAsync(db, ct);

        log.LogInformation("Pokédex sync: {Added} added, {Updated} updated, {Removed} removed, {Pool} pool rows changed for league {League}",
            added, updated, removed, pooled, leagueId);
        await RequestTeambuilderRefreshAsync(leagueId, ct);
        return new Result(true, added + updated + removed + pooled);
    }

    /// <summary>
    /// Pool rows the draft still holds: already drafted (DraftedByTeamId, and
    /// belt-and-braces any mon with a Pick), or currently OFFERED to whoever is on the
    /// clock. Picks and OfferedOptions hold an ON DELETE CASCADE foreign key to Pokemon,
    /// so deleting one of these rows would silently take draft state with it, and a
    /// mid-season ban must never rewrite history or yank an option out from under a
    /// coach mid-pick.
    /// </summary>
    public static IQueryable<PokemonEntry> ProtectedPool(AppDbContext db, int leagueId) =>
        db.Pokemon.Where(p => p.LeagueId == leagueId
            && (p.DraftedByTeamId != null
                || db.Picks.Any(pick => pick.PokemonEntryId == p.Id)
                || db.OfferedOptions.Any(o => o.PokemonEntryId == p.Id)));

    /// <summary>
    /// Brings the pool in line with the pokédex: every S/A/B/C row is upserted into
    /// the pool (profile and tier, never DraftedByTeamId), and a pool row whose name has
    /// no S/A/B/C pokédex row is deleted unless the draft holds it (<see cref="ProtectedPool"/>).
    /// <paramref name="names"/> limits the work to those mons; null means the whole league.
    /// </summary>
    /// <returns>How many pool rows were added, updated or removed.</returns>
    public async Task<int> MaterialisePoolAsync(
        int leagueId,
        IReadOnlyCollection<string>? names,
        CancellationToken ct = default)
    {
        var dexQuery = db.Pokedex.Where(p => p.LeagueId == leagueId);
        var poolQuery = db.Pokemon.Where(p => p.LeagueId == leagueId);
        if (names is not null)
        {
            dexQuery = dexQuery.Where(p => names.Contains(p.Name));
            poolQuery = poolQuery.Where(p => names.Contains(p.Name));
        }
        var dex = await dexQuery.ToListAsync(ct);
        var pool = await poolQuery.ToDictionaryAsync(p => p.Name, StringComparer.Ordinal, ct);

        int added = 0, updated = 0, removed = 0;
        var draftable = new HashSet<string>(StringComparer.Ordinal);
        foreach (var entry in dex)
        {
            var tier = entry.Tier.ToPoolTier();
            if (tier is null) continue;
            draftable.Add(entry.Name);
            if (pool.TryGetValue(entry.Name, out var row))
            {
                row.Tier = tier.Value;
                row.CopyProfile(entry);
                if (db.Entry(row).State == EntityState.Modified) updated++;
            }
            else
            {
                var created = new PokemonEntry { LeagueId = leagueId, Name = entry.Name, Tier = tier.Value };
                created.CopyProfile(entry);
                db.Pokemon.Add(created);
                added++;
            }
        }

        var held = (await ProtectedPool(db, leagueId).Select(p => p.Name).ToListAsync(ct)).ToHashSet(StringComparer.Ordinal);
        foreach (var (name, row) in pool)
        {
            if (draftable.Contains(name) || held.Contains(name)) continue;
            db.Pokemon.Remove(row);
            removed++;
        }

        await db.SaveChangesAsync(ct);
        return added + updated + removed;
    }

    /// <summary>Tells the Teambuilder its tiers changed when the league is the current season (only its tiers reach the Teambuilder).</summary>
    public async Task RequestTeambuilderRefreshAsync(int leagueId, CancellationToken ct = default)
    {
        if (await Seasons.CurrentIdAsync(db, ct) == leagueId) teambuilderTiers.Request();
    }

    /// <summary>Seeds a league's empty pokédex from its own pool, leaving the pool and the sheet untouched.</summary>
    /// <returns>How many pokédex rows were added.</returns>
    public async Task<int> SeedFromPoolAsync(int leagueId, CancellationToken ct)
    {
        var pool = await db.Pokemon.Where(p => p.LeagueId == leagueId).ToListAsync(ct);
        db.Pokedex.AddRange(pool.Select(FromPoolRow));
        await db.SaveChangesAsync(ct);
        return pool.Count;
    }

    private static PokedexEntry FromPoolRow(PokemonEntry p)
    {
        var entry = new PokedexEntry { LeagueId = p.LeagueId, Name = p.Name, Tier = p.Tier.ToPokedexTier() };
        entry.CopyProfile(p);
        return entry;
    }
}

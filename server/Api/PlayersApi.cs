using System.Security.Claims;
using System.Security.Cryptography;
using System.Text;
using DraftLeague.Web.Data;
using DraftLeague.Web.Models;
using DraftLeague.Web.Services;
using Microsoft.EntityFrameworkCore;

namespace DraftLeague.Web.Api;

/// <summary>
/// The roster the frontend renders down the left: every player known to the
/// league. These are the real user rows, one per person created on their first
/// Discord login (plus any synthetic coaches a simulation created).
/// </summary>
public static class PlayersApi
{
    public record PlayerDto(string DiscordId, string Username, string? AvatarUrl, bool IsAdmin, string Source);

    public static void MapPlayersApi(this WebApplication app, string? corsPolicy = null)
    {
        var g = app.MapGroup("/api/players").RequireAuthorization();
        if (corsPolicy is not null) g.RequireCors(corsPolicy);

        g.MapGet("/", async (AppDbContext db, CancellationToken ct) =>
        {
            // The reserved admin oversees the league without appearing as a
            // player, UNLESS they've opted in by readying up or already hold a
            // team, in which case they're a coach like anyone else and belong in
            // the roster.
            var adminPlays =
                await db.DraftParticipants.AnyAsync(p => p.DiscordId == AuthApi.AdminDiscordId
                                                         && p.Draft.LeagueId == Seasons.IdsNewestFirst(db).First(), ct)
                || await Seasons.CurrentTeams(db).AnyAsync(t => t.CoachId == AuthApi.AdminDiscordId, ct);

            var players = await db.Users
                .Where(u => u.DiscordId != AuthApi.AdminDiscordId || adminPlays)
                .Select(u => new
                {
                    u.DiscordId,
                    u.Username,
                    u.AvatarHash,
                    u.IsAdmin,
                    // Inlined rather than a helper call so EF can translate it.
                    Source = u.DiscordId.StartsWith("coach-") ? "dummy" : "discord",
                })
                .ToListAsync(ct);

            return Results.Ok(players
                .Select(u => new PlayerDto(
                    u.DiscordId, u.Username, AuthApi.AvatarUrl(u.DiscordId, u.AvatarHash), u.IsAdmin, u.Source))
                .OrderByDescending(p => p.Source == "discord")
                .ThenBy(p => p.Username, StringComparer.OrdinalIgnoreCase));
        });

        // Remove a player. Admin-only, this deletes a real account, same class of
        // destructive op as the admin draft controls.
        g.MapDelete("/{discordId}", async (
            string discordId, ClaimsPrincipal me, AppDbContext db, IDraftNotifier notifier, CancellationToken ct) =>
        {
            // Deleting the account you're signed in as would strand this session
            // on a user row that no longer exists.
            if (discordId == me.DiscordId())
                return Results.BadRequest(new { error = "You can't remove yourself." });

            var user = await db.Users.FirstOrDefaultAsync(u => u.DiscordId == discordId, ct);
            if (user is null) return Results.NotFound();

            // Devices, notifications and preferences key on the Discord id as a
            // plain string, not a foreign key, so deleting the User doesn't
            // cascade to them, clear them explicitly. Refresh tokens do cascade
            // (they hold the User's int id), so removing the user ends every
            // session. Teams keep their CoachId string; a reclaim re-links it.
            await db.DeviceRegistrations.Where(d => d.UserId == discordId).ExecuteDeleteAsync(ct);
            await db.NotificationPreferences.Where(n => n.UserId == discordId).ExecuteDeleteAsync(ct);
            await db.Notifications.Where(n => n.UserId == discordId).ExecuteDeleteAsync(ct);

            db.Users.Remove(user);
            await db.SaveChangesAsync(ct);
            await notifier.PlayersChangedAsync(ct); // roster shrank, refresh everyone
            return Results.NoContent();
        }).RequireAuthorization(p => p.RequireRole("admin"));

        // A player's full drafted team, with each mon's battle profile, the
        // team page opens this when you click a name in the roster. Empty until
        // that player has a team (created at Start) and has drafted.
        // `season` is a league id; omitted, the current season.
        g.MapGet("/{discordId}/team", async (string discordId, string? season, AppDbContext db, CancellationToken ct) =>
        {
            var leagueId = await Seasons.LeagueIdAsync(db, season, ct);
            if (leagueId is null && !string.IsNullOrEmpty(season))
                return Results.NotFound();
            var user = await db.Users.FirstOrDefaultAsync(u => u.DiscordId == discordId, ct);
            var team = await db.Teams.FirstOrDefaultAsync(t => t.LeagueId == leagueId && t.CoachId == discordId, ct);
            var banner = BannersApi.ToDto(await db.CoachBanners.FirstOrDefaultAsync(b => b.CoachId == discordId, ct));
            var avatarUrl = (await ScheduleApi.CoachAvatarsAsync(db, [discordId], ct))[discordId];

            if (team is null)
                return Results.Ok(new
                {
                    discordId,
                    username = user?.Username ?? discordId,
                    avatarUrl,
                    banner,
                    teamId = (int?)null,
                    leagueMvpPickId = (int?)null,
                    mons = Array.Empty<object>(),
                    replaced = Array.Empty<object>(),
                });

            // Mons rerolled out stay listed apart, with the stats they earned for the team.
            var picks = await db.Picks
                .Where(p => p.TeamId == team.Id)
                .OrderBy(p => p.PokemonEntry.Tier).ThenBy(p => p.PickNumber)
                .Select(p => new
                {
                    pickId = p.Id,
                    nickname = db.PickCustoms.Where(c => c.PickId == p.Id).Select(c => c.Nickname).FirstOrDefault(),
                    customSprite = db.PickCustoms.Where(c => c.PickId == p.Id).Select(c => c.SpriteFile == null ? null : PickCustomsApi.SpriteRoute + c.SpriteFile).FirstOrDefault(),
                    p.PickNumber,
                    p.WasReroll,
                    replaced = p.ReplacedAt != null,
                    tier = p.PokemonEntry.Tier.ToString(),
                    slot = p.Tier.ToString(),
                    p.TeraType,
                    p.PokemonEntry.Name,
                    p.PokemonEntry.DexNumber,
                    p.PokemonEntry.Sprite,
                    p.PokemonEntry.Hp,
                    p.PokemonEntry.Atk,
                    p.PokemonEntry.Def,
                    p.PokemonEntry.SpAtk,
                    p.PokemonEntry.SpDef,
                    p.PokemonEntry.Speed,
                    p.PokemonEntry.Type1,
                    p.PokemonEntry.Type2,
                    p.PokemonEntry.Ability1,
                    p.PokemonEntry.Ability2,
                    p.PokemonEntry.HiddenAbility,
                    // Battle stats scraped from the season's replays (null until scored).
                    stats = p.Stat == null ? null : new
                    {
                        gp = p.Stat.GamesPlayed,
                        k = p.Stat.Kills,
                        d = p.Stat.Deaths,
                        w = p.Stat.Wins,
                        l = p.Stat.Losses,
                        dealt = p.Stat.DamageDealtDirect + p.Stat.DamageDealtIndirect,
                        dealtDirect = p.Stat.DamageDealtDirect, dealtIndirect = p.Stat.DamageDealtIndirect,
                        taken = p.Stat.DamageTakenDirect + p.Stat.DamageTakenIndirect,
                        takenDirect = p.Stat.DamageTakenDirect, takenIndirect = p.Stat.DamageTakenIndirect,
                        takenSelf = p.Stat.DamageTakenSelf,
                        recovered = p.Stat.HpRecovered,
                        healed = p.Stat.HpHealed,
                        crits = p.Stat.Crits,
                        startTurnTotal = p.Stat.StartTurnTotal,
                        startTurnGames = p.Stat.StartTurnGames,
                        activeTurns = p.Stat.ActiveTurns, // for Presence = active / team turns
                    },
                })
                .ToListAsync(ct);

            return Results.Ok(new
            {
                discordId,
                username = team.CoachName,
                avatarUrl,
                banner,
                teamId = (int?)team.Id,
                teamTurns = team.BattleTurns, // Presence denominator for every mon
                leagueMvpPickId = await LeagueMvpPickIdAsync(db, team.LeagueId, ct),
                mons = picks.Where(p => !p.replaced),
                replaced = picks.Where(p => p.replaced),
            });
        });

        // A season's coaches, for the Teams page roster. Past seasons' coaches may have
        // no User row, so the names come from the teams. `season` as above.
        var seasonTeams = app.MapGet("/api/teams", async (string? season, AppDbContext db, CancellationToken ct) =>
        {
            var leagueId = await Seasons.LeagueIdAsync(db, season, ct);
            if (leagueId is null && !string.IsNullOrEmpty(season))
                return Results.NotFound();
            var teams = await db.Teams
                .Where(t => t.LeagueId == leagueId)
                .Select(t => new { t.CoachId, t.CoachName })
                .ToListAsync(ct);
            var avatars = await ScheduleApi.CoachAvatarsAsync(db, teams.Select(t => t.CoachId), ct);
            return Results.Ok(teams
                .OrderBy(t => t.CoachName, StringComparer.OrdinalIgnoreCase)
                .Select(t => new { discordId = t.CoachId, username = t.CoachName, avatarUrl = avatars[t.CoachId] }));
        }).RequireAuthorization();
        if (corsPolicy is not null) seasonTeams.RequireCors(corsPolicy);

        // Server-to-server: the Showdown battle server's team validator calls this at
        // validation time to enforce that a coach only battles with their drafted
        // roster (see battle-server/showdown-config/custom-formats.js). Keyed by the
        // Showdown user id (lowercase-alphanumeric of the coach's ShowdownName), so no
        // JWT, it isn't the browser calling. `found:false` (not 404) means no coach
        // claims that Showdown name, the validator rejects.
        var roster = app.MapGet("/api/showdown/roster/{user}", async (
            string user, string? key, AppDbContext db, IConfiguration config, CancellationToken ct) =>
        {
            var wanted = ShowdownId(user);
            if (wanted.Length == 0) return Results.Ok(new { found = false });

            // Identify the coach by their Showdown name if they've set one, otherwise
            // fall back to their site (Discord) username. Both sides are normalised to
            // a Showdown id (lowercased, punctuation stripped), so a site name like
            // ".hozer" matches the Showdown login "hozer" with no explicit ShowdownName.
            // Matched in memory (the roster is tiny, and toID has no SQL translation).
            var users = await db.Users
                .Select(u => new { u.DiscordId, u.Username, u.ShowdownName })
                .ToListAsync(ct);
            var coach = users.FirstOrDefault(u => u.ShowdownName != null && ShowdownId(u.ShowdownName) == wanted)
                     ?? users.FirstOrDefault(u => ShowdownId(u.Username) == wanted);
            if (coach is null) return Results.Ok(new { found = false });

            var team = await Seasons.CurrentTeams(db).FirstOrDefaultAsync(t => t.CoachId == coach.DiscordId, ct);
            if (team is null) return Results.Ok(new { found = false });

            // The teambuilder passes the coach's RerollEngine.RosterKey to see their own
            // accepted swap before the round completes; the validator never does, so
            // battles keep the applied roster.
            var pending = (await db.RerollEntries
                .Where(e => key != null && e.TeamId == team.Id && e.Decision == RerollDecision.Accepted
                         && e.Reroll.State == RerollState.Running)
                .Select(e => new
                {
                    e.RerollId,
                    e.DroppedPickId,
                    mon = e.Offered.Where(o => o.Chosen).Select(o => new
                    {
                        tier = o.Tier.ToString(),
                        tera = o.TeraType,
                        name = o.PokemonEntry.Name,
                        slug = o.PokemonEntry.Sprite,
                        nickname = (string?)null,
                    }).First(),
                })
                .ToListAsync(ct))
                .Where(e => CryptographicOperations.FixedTimeEquals(
                    Encoding.UTF8.GetBytes(key!), Encoding.UTF8.GetBytes(RerollEngine.RosterKey(config["Jwt:Key"]!, e.RerollId, team.Id))))
                .ToList();
            var dropped = pending.Select(e => e.DroppedPickId).ToList();

            var mons = await db.Picks
                .Where(p => p.TeamId == team.Id && p.ReplacedAt == null && !dropped.Contains(p.Id))
                .Select(p => new
                {
                    tier = p.Tier.ToString(),
                    tera = p.TeraType,
                    name = p.PokemonEntry.Name,
                    // The sprite slug distinguishes mega / regional formes (e.g.
                    // "charizard-megay"); the validator resolves it against the dex.
                    slug = p.PokemonEntry.Sprite,
                    nickname = db.PickCustoms.Where(c => c.PickId == p.Id).Select(c => c.Nickname).FirstOrDefault(),
                })
                .ToListAsync(ct);
            mons.AddRange(pending.Select(e => e.mon));

            return Results.Ok(new { found = true, showdownName = coach.ShowdownName ?? coach.Username, mons });
        });
        if (corsPolicy is not null) roster.RequireCors(corsPolicy);

        // Every mon owned by ANY coach this season, for the Scrims teambuilder picker
        // (scrims let you bring any drafted mon, not just your own), with each C-tier
        // pick's drafted Tera type, which the teambuilder and the Scrims validator stamp
        // on. Anonymous + CORS like the per-coach roster: only public draft data, no
        // secret. Scoped to the current draft so a past season's picks don't leak in.
        var seasonRoster = app.MapGet("/api/showdown/season-roster", async (AppDbContext db, CancellationToken ct) =>
        {
            var draft = await Seasons.CurrentDraftAsync(db, ct);
            if (draft is null) return Results.Ok(new { mons = Array.Empty<object>() });
            var mons = await db.Picks
                .Where(p => p.DraftId == draft.Id && p.ReplacedAt == null)
                .Select(p => new
                {
                    tier = p.Tier.ToString(),
                    tera = p.TeraType,
                    name = p.PokemonEntry.Name,
                    slug = p.PokemonEntry.Sprite,
                })
                .ToListAsync(ct);
            return Results.Ok(new { mons });
        });
        if (corsPolicy is not null) seasonRoster.RequireCors(corsPolicy);

        // The pool the Random ZST team generator draws from: every mon drafted in any
        // season (replaced picks included), tiered by its most recent season, plus every
        // stored team paste, newest league first, with the trainer, season and week (or playoff
        // round name) of each game it was brought to. Each mon says whether it is Tera-barred
        // (megas, Shedinja), which Random ZST honours. Anonymous + CORS: public draft data.
        var randomPool = app.MapGet("/api/showdown/random-pool", async (AppDbContext db, CancellationToken ct) =>
        {
            var picks = await db.Picks
                .OrderByDescending(p => p.Draft.League.CreatedAt)
                .ThenByDescending(p => p.Draft.LeagueId)
                .ThenByDescending(p => p.Id)
                .Select(p => new
                {
                    p.PokemonEntry.Sprite,
                    p.PokemonEntry.Name,
                    p.Tier,
                })
                .ToListAsync(ct);
            var recentTiers = await PokemonTiers.MostRecentAsync(db, ct);
            var mons = new List<object>();
            var seen = new HashSet<string>();
            foreach (var p in picks)
            {
                var key = string.IsNullOrEmpty(p.Sprite) ? p.Name : p.Sprite.ToLowerInvariant();
                if (seen.Add(key))
                {
                    var tier = recentTiers.TryGetValue(p.Name, out var recent) ? recent : p.Tier;
                    mons.Add(new { slug = key, name = p.Name, tier = tier.ToString(), teraBarred = DraftEngine.TeraBarred(p.Name, p.Sprite) });
                }
            }

            var pastes = await RandomPoolPastes.ListAsync(db, ct);

            return Results.Ok(new { mons, pastes });
        });
        if (corsPolicy is not null) randomPool.RequireCors(corsPolicy);
    }

    /// <summary>
    /// The season's best mon across every team, rerolled-out ones included, by the
    /// team MVP rule (pickMvp in pool-logic.js): KO differential, win rate, KOs, then
    /// the lower tier. Null until a mon has played.
    /// </summary>
    private static async Task<int?> LeagueMvpPickIdAsync(AppDbContext db, int leagueId, CancellationToken ct)
    {
        var lines = await db.Picks
            .Where(p => p.Team.LeagueId == leagueId && p.Stat != null && p.Stat.GamesPlayed > 0)
            .Select(p => new { p.Id, p.Stat!.Kills, p.Stat.Deaths, p.Stat.Wins, p.Stat.Losses, p.PokemonEntry.Tier })
            .ToListAsync(ct);
        return lines
            .OrderByDescending(l => l.Kills - l.Deaths)
            .ThenByDescending(l => l.Wins + l.Losses == 0 ? 0 : (double)l.Wins / (l.Wins + l.Losses))
            .ThenByDescending(l => l.Kills)
            .ThenByDescending(l => l.Tier)
            .ThenBy(l => l.Id)
            .Select(l => (int?)l.Id)
            .FirstOrDefault();
    }

    /// <summary>Showdown's user/species id form: lowercase, alphanumerics only.</summary>
    private static string ShowdownId(string? s)
    {
        if (string.IsNullOrEmpty(s)) return "";
        Span<char> buf = stackalloc char[s.Length];
        var n = 0;
        foreach (var c in s)
            if (char.IsLetterOrDigit(c)) buf[n++] = char.ToLowerInvariant(c);
        return new string(buf[..n]);
    }
}

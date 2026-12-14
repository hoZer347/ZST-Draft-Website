using System.Security.Claims;
using System.Text;
using DraftLeague.Web.Api;
using DraftLeague.Web.Data;
using DraftLeague.Web.Hubs;
using DraftLeague.Web.Services;
using Microsoft.AspNetCore.Authentication.JwtBearer;
using Microsoft.AspNetCore.HttpOverrides;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.FileProviders;
using Microsoft.IdentityModel.Tokens;

var builder = WebApplication.CreateBuilder(args);

builder.Services.AddRazorPages();
builder.Services.AddSignalR();

// The frontend is served by Netlify on another origin, so every call from the
// browser is cross-origin and blocked without this. AllowCredentials is what
// SignalR's WebSocket handshake needs, and it forbids AllowAnyOrigin, hence
// the explicit list.
const string CorsPolicy = "frontend";
var allowedOrigins = builder.Configuration.GetSection("Cors:Origins").Get<string[]>()
    ?? ["http://localhost:8000", "https://zst-league.netlify.app"];

builder.Services.AddCors(o => o.AddPolicy(CorsPolicy, p => p
    .WithOrigins(allowedOrigins)
    .AllowAnyHeader()
    .AllowAnyMethod()
    .AllowCredentials()));

builder.Services.AddDbContext<AppDbContext>(o =>
    o.UseSqlite(builder.Configuration.GetConnectionString("Default")
                ?? "Data Source=draftleague.db"));

// ── auth ────────────────────────────────────────────────────────────────
// In Development we generate a key so the app runs with no setup, but PERSIST it
// to a gitignored file so it survives restarts. The local dev server restarts
// constantly (watchdog + IDE rebuilds); a fresh key each time invalidated every
// access token, which logged coaches straight back out. Production still refuses
// to start without a real key rather than sign with something guessable.
var jwtKey = builder.Configuration["Jwt:Key"];
if (string.IsNullOrWhiteSpace(jwtKey))
{
    if (!builder.Environment.IsDevelopment())
        throw new InvalidOperationException(
            "Jwt:Key must be configured outside Development. See AUTH_SETUP.md.");

    var keyFile = Path.Combine(builder.Environment.ContentRootPath, ".dev-jwt-key");
    if (File.Exists(keyFile))
    {
        jwtKey = File.ReadAllText(keyFile).Trim();
    }
    if (string.IsNullOrWhiteSpace(jwtKey))
    {
        jwtKey = Convert.ToBase64String(System.Security.Cryptography.RandomNumberGenerator.GetBytes(32));
        try { File.WriteAllText(keyFile, jwtKey); } catch { /* fall back to per-run key */ }
    }
    builder.Configuration["Jwt:Key"] = jwtKey;
}

// Shared secret for the Showdown server's auto-report endpoint (/api/showdown/report).
// Persisted to a gitignored file next to the battle-server so this app and the
// Showdown chat plugin agree on it without committing a secret. Created on first run.
if (string.IsNullOrWhiteSpace(builder.Configuration["Showdown:ReportSecret"]))
{
    try
    {
        var secretFile = Path.GetFullPath(
            Path.Combine(builder.Environment.ContentRootPath, "..", "battle-server", ".report-secret"));
        var secret = File.Exists(secretFile) ? File.ReadAllText(secretFile).Trim() : "";
        if (string.IsNullOrWhiteSpace(secret) && Directory.Exists(Path.GetDirectoryName(secretFile)!))
        {
            secret = Convert.ToHexString(System.Security.Cryptography.RandomNumberGenerator.GetBytes(24));
            File.WriteAllText(secretFile, secret);
        }
        if (!string.IsNullOrWhiteSpace(secret)) builder.Configuration["Showdown:ReportSecret"] = secret;
    }
    catch { /* no battle-server dir → auto-report simply stays off */ }
}

builder.Services.AddAuthentication(JwtBearerDefaults.AuthenticationScheme)
    .AddJwtBearer(o =>
    {
        o.TokenValidationParameters = new TokenValidationParameters
        {
            ValidateIssuer = true,
            ValidateAudience = true,
            ValidateLifetime = true,
            ValidateIssuerSigningKey = true,
            ValidIssuer = builder.Configuration["Jwt:Issuer"] ?? "draft-league",
            ValidAudience = builder.Configuration["Jwt:Audience"] ?? "draft-league",
            IssuerSigningKey = new SymmetricSecurityKey(Encoding.UTF8.GetBytes(jwtKey)),
            // Default is 5 minutes of slack, which keeps expired tokens working
            // well past their stated lifetime.
            ClockSkew = TimeSpan.FromSeconds(30),
        };

        o.Events = new JwtBearerEvents
        {
            OnMessageReceived = ctx =>
            {
                // Browsers can't set headers on a WebSocket handshake, so
                // SignalR passes the token as a query param instead. Only
                // honour it for hub paths.
                var token = ctx.Request.Query["access_token"];
                if (!string.IsNullOrEmpty(token) &&
                    ctx.HttpContext.Request.Path.StartsWithSegments("/hubs"))
                {
                    ctx.Token = token;
                }
                return Task.CompletedTask;
            },
        };
    });

builder.Services.AddAuthorization();

builder.Services.AddScoped<TokenService>();
builder.Services.AddHttpClient<IDiscordAuth, DiscordAuth>();

// Development-only services: the season simulator (a typed HttpClient, since it
// fetches Showdown replays) and the headless battle runner.
if (builder.Environment.IsDevelopment())
{
    builder.Services.AddHttpClient<SeasonSimulator>(c => c.Timeout = TimeSpan.FromSeconds(20));
    builder.Services.AddScoped<RandomSeasonSimulator>();
    builder.Services.AddScoped<NodeBattleSimulator>();
}

builder.Services.AddSingleton<TeambuilderTiers>();
builder.Services.AddSingleton<IBanCatalog, NodeBanCatalog>();
builder.Services.AddHttpClient(TeambuilderTiers.Client, c => c.Timeout = TimeSpan.FromSeconds(10));
builder.Services.AddScoped<DraftEngine>();
builder.Services.AddScoped<RerollEngine>();
builder.Services.AddSingleton<Evolutions>();
builder.Services.AddScoped<IDraftNotifier, DraftNotifier>();

// Pulls the draft pool from the source sheet when a draft starts. Typed client
// with a short timeout so a slow sheet can't hang the start request.
builder.Services.AddHttpClient<PokedexSync>(c => c.Timeout = TimeSpan.FromSeconds(15));

// Fetches Showdown replays to score reported matches. Short timeout so a slow
// replay host can't hang the submit request.
builder.Services.AddHttpClient<ReplayScorer>(c => c.Timeout = TimeSpan.FromSeconds(15));
builder.Services.AddScoped<MatchStatsRecorder>();
builder.Services.AddScoped<SeasonHistoryImporter>();

// Showdown's sprite CDN can take 20s on a cold sprite, so sprites are served from a
// disk cache that fills itself at startup.
builder.Services.AddHttpClient(SpriteCache.Client, c => c.Timeout = TimeSpan.FromSeconds(30));
builder.Services.AddSingleton<SpriteCache>();
builder.Services.AddHostedService(sp => sp.GetRequiredService<SpriteCache>());
// Refreshes coaches' Discord username and avatar hash from Discord's API (bot token).
builder.Services.AddHttpClient(DiscordProfileSync.Client, c => c.Timeout = TimeSpan.FromSeconds(15));
builder.Services.AddSingleton<DiscordProfileSync>();
builder.Services.AddHostedService(sp => sp.GetRequiredService<DiscordProfileSync>());
// Reminds coaches of their draft turn and upcoming matches (off unless Discord:Notify:Enabled).
builder.Services.Configure<DiscordNotifyOptions>(builder.Configuration.GetSection(DiscordNotifyOptions.Section));
builder.Services.TryAddSingleton(TimeProvider.System);
builder.Services.AddHttpClient(DiscordMessenger.Client, c => c.Timeout = TimeSpan.FromSeconds(15));
builder.Services.AddSingleton<IDiscordMessenger, DiscordMessenger>();
// Empties the Discord test guild once at startup, on a test run against a local stub only.
builder.Services.AddHttpClient(DiscordTestGuildClear.Client, c => c.Timeout = TimeSpan.FromSeconds(15));
builder.Services.TryAddSingleton(_ => DiscordLiveLeague.FromUserSecrets());
builder.Services.AddHostedService<DiscordTestGuildClear>();
builder.Services.AddSingleton<DiscordReminders>();
builder.Services.AddHostedService(sp => sp.GetRequiredService<DiscordReminders>());
// Random-team generator for the teambuilder "pre-build" option (best-effort;
// no-ops if the battle-server/Node isn't present).
builder.Services.AddScoped<NodeTeamGenerator>();
builder.Services.AddScoped<INotificationQueue, NotificationQueue>();

// Swap for an FCM-backed sender once credentials are configured, see PUSH_SETUP.md.
builder.Services.AddScoped<IPushSender, LoggingPushSender>();

builder.Services.AddHostedService<DraftClock>();
builder.Services.AddHostedService<PushDispatcher>();

// Daily 3am-ET season snapshot to a desktop folder. Singleton + hosted-service alias
// so a dev endpoint can also trigger a save on demand.
builder.Services.AddSingleton<SnapshotScheduler>();
builder.Services.AddHostedService(sp => sp.GetRequiredService<SnapshotScheduler>());

// Fly (and any reverse proxy) terminates TLS and forwards plain HTTP. Without
// this, UseHttpsRedirection sees scheme=http and redirects every request into
// an infinite loop. KnownNetworks/Proxies are cleared because the proxy's
// address inside Fly's private network isn't known ahead of time.
builder.Services.Configure<ForwardedHeadersOptions>(o =>
{
    o.ForwardedHeaders = ForwardedHeaders.XForwardedProto | ForwardedHeaders.XForwardedFor;
    o.KnownNetworks.Clear();
    o.KnownProxies.Clear();
});

var app = builder.Build();

// Force HTTPS for requests that reach us through the tunnel over plain http.
// The SPA derives its Discord OAuth redirect_uri from the page origin, so a page
// loaded over http://<domain> sends an http:// redirect_uri that isn't registered
// (only the https one is) and Discord answers "invalid redirect". Only proxied
// requests carry X-Forwarded-Proto, so this upgrades tunnel traffic while leaving
// direct http://localhost dev access alone. Runs before UseForwardedHeaders,
// which consumes the header.
app.Use(async (ctx, next) =>
{
    if (string.Equals(ctx.Request.Headers["X-Forwarded-Proto"], "http", StringComparison.OrdinalIgnoreCase))
    {
        ctx.Response.Redirect($"https://{ctx.Request.Host}{ctx.Request.Path}{ctx.Request.QueryString}");
        return;
    }
    await next();
});

app.UseForwardedHeaders();

// Dev convenience: create the schema on boot. Replace with migrations
// (dotnet ef database update) before this ever holds a real league.
using (var scope = app.Services.CreateScope())
{
    var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
    db.Database.EnsureCreated();
    SchemaPatcher.Apply(db);
    if (app.Environment.IsDevelopment()) await DevSeed.SeedAsync(db);
    await PoolSprites.AlignAsync(db);
    await StoredImages.SweepOrphansAsync(db, app.Configuration);
    foreach (var leagueId in await db.Leagues.Select(l => l.Id).ToListAsync())
        await Playoffs.SyncAsync(db, leagueId);
    scope.ServiceProvider.GetRequiredService<TeambuilderTiers>().Request();
}

if (!app.Environment.IsDevelopment())
{
    app.UseExceptionHandler("/Error");
    app.UseHsts();
}

// Serve the web/ SPA (the real UI) from the site root, so one self-hosted server
// hosts BOTH the frontend and the API on a single origin, no separate static
// host, and no CORS between them. web/ sits next to server/ in the repo.
var webRoot = Path.GetFullPath(Path.Combine(builder.Environment.ContentRootPath, "..", "web"));
if (Directory.Exists(webRoot))
{
    var webFiles = new PhysicalFileProvider(webRoot);
    app.UseDefaultFiles(new DefaultFilesOptions { FileProvider = webFiles });   // "/" -> index.html
    app.UseStaticFiles(new StaticFileOptions
    {
        FileProvider = webFiles,
        OnPrepareResponse = ctx =>
        {
            // index.html carries the ?v= cache-busters for every other asset, so it
            // MUST always be revalidated, otherwise a browser serves a stale copy
            // pointing at old asset versions and CSS/JS changes never appear. The
            // versioned assets themselves can be cached hard.
            var path = ctx.File.Name;
            ctx.Context.Response.Headers.CacheControl =
                path.EndsWith(".html", StringComparison.OrdinalIgnoreCase)
                    ? "no-cache, must-revalidate"
                    : "public, max-age=3600";
        },
    });
}
app.UseShowdownAssets();

app.UseHttpsRedirection();
app.UseRouting();

// Must sit between UseRouting and the endpoints, or preflight OPTIONS
// requests never get the headers and the browser blocks everything.
app.UseCors(CorsPolicy);

app.UseAuthentication();
app.UseAuthorization();

app.MapStaticAssets();
app.MapRazorPages().WithStaticAssets();
app.MapHub<DraftHub>("/hubs/draft").RequireCors(CorsPolicy);
app.MapAuthApi(CorsPolicy);
app.MapMobileApi(CorsPolicy);
app.MapRerollApi(CorsPolicy);
app.MapPlayersApi(CorsPolicy);
app.MapBannersApi(CorsPolicy);
app.MapPickCustomsApi(CorsPolicy);
app.MapScheduleApi(CorsPolicy);
app.MapPlayoffsApi(CorsPolicy);
app.MapPowerRankingsApi(CorsPolicy);
app.MapDraftStatsApi(CorsPolicy);
app.MapSeasonsApi(CorsPolicy);
app.MapPokedexApi(CorsPolicy);
app.MapBansApi(CorsPolicy);
app.MapPastesApi(CorsPolicy);
app.MapSpritesApi();
app.MapRuntimeConfigApi();

if (app.Environment.IsDevelopment())
{
    // Rebuild the league as a finished season from canned data + replays, so the
    // schedule/standings/team pages can be tested without drafting one by hand.
    // Admin-only and Development-only.
    app.MapPost("/dev/simulate-season", async (
        SeasonSimulator sim, PokedexSync sync, ClaimsPrincipal me, AppDbContext db, CancellationToken ct) =>
    {
        if (!await me.IsAdminAsync(db, ct)) return Results.Forbid();
        var draft = await Seasons.CurrentDraftAsync(db, ct);
        if (draft is null) return Results.NotFound();
        // Refresh the pool from the source sheet first, same as a real draft start,
        // so a simulated season reflects the latest tiers/stats.
        await sync.RefreshAsync(draft.LeagueId, ct);
        var result = await sim.SimulateAsync(draft.Id, ct);
        await Playoffs.SyncAsync(db, draft.LeagueId, ct);
        return Results.Ok(result);
    }).RequireAuthorization().RequireCors(CorsPolicy);

    // Rebuild the league as a finished season from PURELY RANDOM data, synthetic
    // teams, a random valid draft, random results/stats. No replays/network, so
    // it's instant. Optional ?teams= and ?seed= (seed makes it reproducible).
    // Admin-only and Development-only.
    app.MapPost("/dev/simulate-random-season", async (
        int? teams, int? seed, bool? real, RandomSeasonSimulator sim, PokedexSync sync, ClaimsPrincipal me, AppDbContext db, CancellationToken ct) =>
    {
        if (!await me.IsAdminAsync(db, ct)) return Results.Forbid();
        var draft = await Seasons.CurrentDraftAsync(db, ct);
        if (draft is null) return Results.NotFound();
        // Refresh the pool from the source sheet first, so the random draft picks
        // from the current tiers/stats.
        await sync.RefreshAsync(draft.LeagueId, ct);
        // Real headless Showdown battles by default (?real=false fabricates stats instead).
        var result = await sim.SimulateAsync(draft.Id, teams ?? 8, seed, real ?? true, ct);
        await Playoffs.SyncAsync(db, draft.LeagueId, ct);
        return Results.Ok(result);
    }).RequireAuthorization().RequireCors(CorsPolicy);

    // Finish the league as it stands (e.g. a copy of live data): battle every unplayed
    // regular-season game, then the playoffs, keeping teams, rosters and results.
    // Admin-only and Development-only.
    app.MapPost("/dev/play-out-season", async (
        RandomSeasonSimulator sim, ClaimsPrincipal me, AppDbContext db, CancellationToken ct) =>
    {
        if (!await me.IsAdminAsync(db, ct)) return Results.Forbid();
        var draft = await Seasons.CurrentDraftAsync(db, ct);
        if (draft is null) return Results.NotFound();
        return Results.Ok(new { recorded = await sim.PlayOutAsync(draft.Id, ct) });
    }).RequireAuthorization().RequireCors(CorsPolicy);

    // Full per-mon scrape of one match's stored replay log, plus the raw log, the
    // captured team pastes and the recorded score, for the bug-finding-tests skill:
    // an agent audits the scraper's attribution against the log this returns. Every
    // GameStat bucket is exposed (not the trimmed schedule strip), so the agent can
    // check damage/heal source+target and conservation totals.
    app.MapGet("/dev/match-scrape/{matchId:int}", async (int matchId, ClaimsPrincipal me, AppDbContext db, CancellationToken ct) =>
    {
        if (!await me.IsAdminAsync(db, ct)) return Results.Forbid();
        var m = await db.Matches.Include(x => x.HomeTeam).Include(x => x.AwayTeam)
            .FirstOrDefaultAsync(x => x.Id == matchId, ct);
        if (m is null) return Results.NotFound();
        if (string.IsNullOrEmpty(m.ReplayLog) || m.ReplayHomeSide is null)
            return Results.Ok(new { matchId, played = false });

        var picks = await db.Picks.Include(p => p.PokemonEntry)
            .Where(p => p.TeamId == m.HomeTeamId || p.TeamId == m.AwayTeamId).ToListAsync(ct);
        ReplayStatsScraper.Result scraped;
        try
        {
            scraped = ReplayStatsScraper.ScrapeGame(m.ReplayLog!, m.ReplayHomeSide, m.HomeTeamId, m.AwayTeamId, ReplayStatsScraper.PickMaps(picks));
        }
        catch (Exception ex) { return Results.Ok(new { matchId, scrapeError = ex.Message }); }

        var mons = scraped.Stats.Select(kv => new
        {
            pokemon = kv.Key.PokemonEntry.Name,
            team = kv.Key.TeamId == m.HomeTeamId ? "home" : "away",
            teamId = kv.Key.TeamId,
            tier = kv.Key.PokemonEntry.Tier.ToString(),
            kv.Value.Kills, kv.Value.Deaths, kv.Value.AlliesKoed, kv.Value.SelfKos, kv.Value.Crits, kv.Value.ActiveTurns, kv.Value.StartTurn,
            kv.Value.Started, kv.Value.Terastallized, kv.Value.Finished,
            kv.Value.DealtDirect, kv.Value.DealtIndirect, kv.Value.TakenDirect, kv.Value.TakenIndirect,
            kv.Value.TakenSelf, kv.Value.Recovered, kv.Value.Healed,
            kv.Value.DealtAllyDirect, kv.Value.DealtAllyIndirect, kv.Value.HealedEnemy,
        }).ToList();

        return Results.Ok(new
        {
            matchId = m.Id, m.Week, homeSide = m.ReplayHomeSide, played = true,
            home = m.HomeTeam.CoachName, away = m.AwayTeam.CoachName,
            result = m.Result.ToString(), m.HomeScore, m.AwayScore, turns = scraped.Turns,
            homeExport = m.HomeTeamExport, awayExport = m.AwayTeamExport,
            log = m.ReplayLog,
            uncredited = scraped.Uncredited,
            mons,
        });
    }).RequireAuthorization().RequireCors(CorsPolicy);

    // Trigger the daily snapshot now (it otherwise runs at 3am ET).
    app.MapPost("/dev/snapshot-now", async (SnapshotScheduler snapshots, ClaimsPrincipal me, AppDbContext db, CancellationToken ct) =>
    {
        if (!await me.IsAdminAsync(db, ct)) return Results.Forbid();
        var files = await snapshots.SaveAllAsync(ct);
        return Results.Ok(new { folder = snapshots.Folder, files });
    }).RequireAuthorization().RequireCors(CorsPolicy);

    // Force a pool re-sync from the source Google Sheet without starting a draft
    // or simulating, the quick way to make the tier list reflect sheet edits.
    app.MapPost("/dev/sync-pokedex", async (
        PokedexSync sync, ClaimsPrincipal me, AppDbContext db, CancellationToken ct) =>
    {
        if (!await me.IsAdminAsync(db, ct)) return Results.Forbid();
        var draft = await Seasons.CurrentDraftAsync(db, ct);
        if (draft is null) return Results.NotFound();
        var r = await sync.RefreshAsync(draft.LeagueId, ct);
        return Results.Ok(new { changed = r.Changed, ok = r.Ok, error = r.Error });
    }).RequireAuthorization().RequireCors(CorsPolicy);

    // Shortens the clock so auto-pick and warnings can be exercised without
    // sitting through a real five-minute pick. Development only, this would
    // let anyone skip a coach's turn.
    app.MapPost("/dev/drafts/{id:int}/expire", async (int id, int? teamId, AppDbContext db) =>
    {
        var d = await db.Drafts.FindAsync(id);
        if (d is null) return Results.NotFound();
        var running = await db.DraftSlots
            .Where(s => s.DraftId == id && s.Held && !s.Done && s.PickDeadline != null
                        && (teamId == null || s.TeamId == teamId))
            .ToListAsync();
        foreach (var s in running) s.PickDeadline = DateTimeOffset.UtcNow.AddSeconds(-1);
        await db.SaveChangesAsync();
        return Results.Ok();
    });

    // Mints a token for an account so the app can be driven on localhost without
    // standing up Discord. Development only, it is an auth bypass. Returns the full
    // user so the web "Sign in as" picker can store a session shaped like a real login.
    app.MapPost("/dev/token/{discordId}", async (string discordId, bool? admin, string? name, string? avatar, AppDbContext db, TokenService tokens, CancellationToken ct) =>
    {
        var user = await db.Users.FirstOrDefaultAsync(u => u.DiscordId == discordId, ct);
        if (user is null)
        {
            user = new DraftLeague.Web.Models.User
            {
                DiscordId = discordId,
                Username = string.IsNullOrWhiteSpace(name) ? discordId : name,
                AvatarHash = string.IsNullOrWhiteSpace(avatar) ? null : avatar,
                IsAdmin = admin ?? false,
            };
            db.Users.Add(user);
            await db.SaveChangesAsync(ct);
        }
        else
        {
            if (admin is not null)
                user.IsAdmin = admin.Value;
            if (!string.IsNullOrWhiteSpace(name))
                user.Username = name;
            if (!string.IsNullOrWhiteSpace(avatar))
                user.AvatarHash = avatar;
            await db.SaveChangesAsync(ct);
        }
        var pair = await tokens.IssueAsync(user, "dev");
        return Results.Ok(new
        {
            pair.AccessToken,
            pair.RefreshToken,
            pair.AccessExpiresAt,
            user.IsAdmin,
            user = await DraftLeague.Web.Api.AuthApi.BuildMeAsync(db, user, ct),
        });
    });

    // Existing accounts the localhost "Sign in as" picker can offer, the reserved
    // admin plus everyone a simulation created (or a real member who has logged in).
    // Development only, unauthenticated like /dev/token (both are the local bypass).
    app.MapGet("/dev/accounts", async (AppDbContext db, CancellationToken ct) =>
    {
        var accounts = await db.Users
            .OrderByDescending(u => u.IsAdmin)
            .ThenBy(u => u.Username)
            .Select(u => new { discordId = u.DiscordId, username = u.Username, u.IsAdmin })
            .ToListAsync(ct);
        return Results.Ok(accounts);
    });
}

app.Run();

// Top-level statements compile to an internal Program, which
// WebApplicationFactory<Program> can't reach. This exposes it so the tests can
// boot the real app rather than a stand-in.
public partial class Program;

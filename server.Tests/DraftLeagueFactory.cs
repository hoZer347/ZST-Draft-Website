using System.Net.Http.Headers;
using System.Net.Http.Json;
using DraftLeague.Web.Data;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;

namespace DraftLeague.Web.Tests;

/// <summary>
/// Boots the real app against a throwaway SQLite file.
///
/// Development is deliberate: it's what enables DevSeed, the /dev endpoints the
/// tests authenticate through, and the generated Jwt:Key. Running these against
/// Production config would fail at startup for want of a key.
/// </summary>
public class DraftLeagueFactory : WebApplicationFactory<Program>, IAsyncLifetime
{
    /// <summary>This instance's SQLite file, removed on dispose. Set it to an earlier instance's
    /// file to boot over that data.</summary>
    public string DbPath { get; init; } =
        Path.Combine(Path.GetTempPath(), $"draftleague-test-{Guid.NewGuid():N}.db");

    /// <summary>Where this instance's sprite cache writes, removed with the DB.</summary>
    public string SpriteDir { get; } =
        Path.Combine(Path.GetTempPath(), $"draftleague-test-sprites-{Guid.NewGuid():N}");

    /// <summary>This instance's data root, never the machine's real one: the history folder and
    /// the team pastes file live under it. Removed with the DB.</summary>
    public string DataDir { get; } =
        Path.Combine(Path.GetTempPath(), $"draftleague-test-data-{Guid.NewGuid():N}");

    /// <summary>Where this instance looks for past seasons to import. Empty until a test writes
    /// a season into it.</summary>
    public string HistoryDir => Path.Combine(DataDir, "seasons");

    /// <summary>Shared secret the /api/showdown/report tests send as X-Report-Secret.</summary>
    public const string ReportSecret = "test-report-secret";

    protected override void ConfigureWebHost(IWebHostBuilder builder)
    {
        builder.UseEnvironment("Development");

        // Tests must not reach out to the live Google Sheet on every draft start
        // (slow, flaky, offline in CI). Blank disables the pool sync.
        builder.ConfigureAppConfiguration(cfg =>
            cfg.AddInMemoryCollection(new Dictionary<string, string?>
            {
                ["Pokedex:SheetCsvUrl"] = "",
                ["Teambuilder:TiersRefreshUrl"] = "",
                // Lets the server-to-server /api/showdown/report path be exercised.
                ["Showdown:ReportSecret"] = ReportSecret,
                // Nor fill the sprite cache from Showdown's CDN at every boot.
                ["Sprites:Warm"] = "false",
                ["Sprites:CacheDir"] = SpriteDir,
                ["History:Root"] = HistoryDir,
                ["Snapshots:Dir"] = Path.Combine(DataDir, "snapshots"),
                // Development loads the server's user secrets, bot token included: never call Discord.
                ["Discord:BotToken"] = "",
            }));

        builder.ConfigureServices(services =>
        {
            // The app registers AppDbContext against the real draftleague.db.
            // Tests must never touch it, a stray write would corrupt the dev
            // data the app is running on.
            var descriptor = services.SingleOrDefault(
                d => d.ServiceType == typeof(DbContextOptions<AppDbContext>));
            if (descriptor is not null) services.Remove(descriptor);

            services.AddDbContext<AppDbContext>(o => o.UseSqlite($"Data Source={DbPath}"));
        });
    }

    public Task InitializeAsync() => Task.CompletedTask;

    async Task IAsyncLifetime.DisposeAsync()
    {
        await DisposeAsync();
        // SQLite pools connections; without this the file is still locked.
        Microsoft.Data.Sqlite.SqliteConnection.ClearAllPools();
        if (File.Exists(DbPath)) File.Delete(DbPath);
        if (Directory.Exists(SpriteDir)) Directory.Delete(SpriteDir, recursive: true);
        if (Directory.Exists(DataDir)) Directory.Delete(DataDir, recursive: true);
    }

    /// <summary>
    /// A client authenticated as a seeded coach, via the Development-only
    /// /dev/token endpoint, no Discord round trip.
    /// </summary>
    public async Task<HttpClient> SignedInAsAsync(string discordId, bool admin = false)
    {
        var client = CreateClient();
        var res = await client.PostAsync($"/dev/token/{discordId}?admin={admin}", null);
        res.EnsureSuccessStatusCode();

        var token = await res.Content.ReadFromJsonAsync<DevToken>();
        client.DefaultRequestHeaders.Authorization =
            new AuthenticationHeaderValue("Bearer", token!.AccessToken);
        return client;
    }

    public sealed record DevToken(string AccessToken, string RefreshToken, DateTimeOffset AccessExpiresAt, bool IsAdmin);
}

using DraftLeague.Web.Data;
using DraftLeague.Web.Models;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;

namespace DraftLeague.Web.Tests;

/// <summary>
/// The patcher brings a database built by an older model up to date: a table the
/// model added is created with its indexes, a column it added is appended, and an
/// index it added or redefined is built to match, with the existing rows kept.
/// </summary>
public class SchemaPatcherTests : IDisposable
{
    private readonly string _dbPath = Path.Combine(Path.GetTempPath(), $"draftleague-patch-{Guid.NewGuid():N}.db");

    public void Dispose()
    {
        SqliteConnection.ClearAllPools();
        if (File.Exists(_dbPath)) File.Delete(_dbPath);
    }

    private AppDbContext Open() =>
        new(new DbContextOptionsBuilder<AppDbContext>().UseSqlite($"Data Source={_dbPath}").Options);

    private static List<string> Names(AppDbContext db, string sql) =>
        db.Database.SqlQueryRaw<string>(sql).ToList();

    [Fact]
    public void Missing_tables_and_columns_are_added()
    {
        using (var db = Open())
        {
            db.Database.EnsureCreated();
            db.Leagues.Add(new() { Name = "Old", OwnerId = "owner" });
            db.SaveChanges();
            db.Database.ExecuteSqlRaw("DROP TABLE \"RerollOptions\"");
            db.Database.ExecuteSqlRaw("ALTER TABLE \"Picks\" DROP COLUMN \"WasReroll\"");
            db.Database.ExecuteSqlRaw("ALTER TABLE \"Leagues\" DROP COLUMN \"Description\"");
        }

        using (var db = Open())
        {
            SchemaPatcher.Apply(db);

            Assert.Contains("RerollOptions", Names(db, "SELECT name AS Value FROM sqlite_master WHERE type = 'table'"));
            Assert.Contains("IX_RerollOptions_RerollEntryId", Names(db, "SELECT name AS Value FROM sqlite_master WHERE type = 'index'"));
            Assert.Contains("WasReroll", Names(db, "SELECT name AS Value FROM pragma_table_info('Picks')"));
            Assert.Equal("Old", db.Leagues.Single().Name);
            Assert.Null(db.Leagues.Single().Description);

            SchemaPatcher.Apply(db);
        }
    }

    [Fact]
    public void An_existing_database_gains_the_coach_banners_table_and_keeps_its_rows()
    {
        using (var db = Open())
        {
            db.Database.EnsureCreated();
            db.Leagues.Add(new() { Name = "Live", OwnerId = "owner" });
            db.SaveChanges();
            db.Database.ExecuteSqlRaw("DROP TABLE \"CoachBanners\"");
        }

        using (var db = Open())
        {
            SchemaPatcher.Apply(db);

            Assert.Contains("CoachBanners", Names(db, "SELECT name AS Value FROM sqlite_master WHERE type = 'table'"));
            db.CoachBanners.Add(new() { CoachId = "coach", Title = "Title", ImageFile = "a.webp" });
            db.SaveChanges();
            Assert.Equal("Title", db.CoachBanners.Single().Title);
            Assert.Equal("Live", db.Leagues.Single().Name);
        }
    }

    [Fact]
    public void An_existing_database_gains_the_pick_customs_table_tied_to_its_picks()
    {
        int pickId;
        using (var db = Open())
        {
            db.Database.EnsureCreated();
            var league = new League { Name = "Live", OwnerId = "owner", Draft = new Draft() };
            var team = new Team { Name = "Team", CoachId = "coach", CoachName = "Coach" };
            league.Teams.Add(team);
            db.Leagues.Add(league);
            db.SaveChanges();
            var pick = new Pick
            {
                DraftId = league.Draft.Id, TeamId = team.Id, PickNumber = 1, Tier = Tier.B,
                PokemonEntry = new PokemonEntry { LeagueId = league.Id, Name = "Raichu", Tier = Tier.B },
            };
            db.Picks.Add(pick);
            db.SaveChanges();
            pickId = pick.Id;
            db.Database.ExecuteSqlRaw("DROP TABLE \"PickCustoms\"");
        }

        using (var db = Open())
        {
            SchemaPatcher.Apply(db);

            Assert.Contains("PickCustoms", Names(db, "SELECT name AS Value FROM sqlite_master WHERE type = 'table'"));
            db.PickCustoms.Add(new() { PickId = pickId, Nickname = "Sparky", SpriteFile = "a.webp" });
            db.SaveChanges();
            db.Database.ExecuteSqlRaw("PRAGMA foreign_keys = ON");
            db.Database.ExecuteSqlRaw("DELETE FROM \"Picks\"");
            Assert.Empty(db.PickCustoms.AsNoTracking().ToList());
            Assert.Equal("Live", db.Leagues.Single().Name);
        }
    }

    private static string? IndexSql(AppDbContext db, string name) =>
        db.Database.SqlQueryRaw<string>("SELECT sql AS Value FROM sqlite_master WHERE type = 'index' AND name = {0}", name)
            .ToList().SingleOrDefault();

    private static int SchemaVersion(AppDbContext db) =>
        db.Database.SqlQueryRaw<int>("SELECT schema_version AS Value FROM pragma_schema_version").ToList().Single();

    [Fact]
    public void An_index_the_model_redefined_is_rebuilt_to_match()
    {
        using (var db = Open())
        {
            db.Database.EnsureCreated();
            db.Database.ExecuteSqlRaw("DROP INDEX \"IX_Picks_PokemonEntryId\"");
            db.Database.ExecuteSqlRaw("CREATE UNIQUE INDEX \"IX_Picks_PokemonEntryId\" ON \"Picks\" (\"PokemonEntryId\")");
            var league = new League { Name = "Old", OwnerId = "owner", Draft = new Draft() };
            var team = new Team { Name = "Team", CoachId = "coach", CoachName = "Coach" };
            league.Teams.Add(team);
            db.Leagues.Add(league);
            db.SaveChanges();
            db.Picks.Add(new Pick
            {
                DraftId = league.Draft.Id, TeamId = team.Id, PickNumber = 1, Tier = Tier.C,
                PokemonEntry = new PokemonEntry { LeagueId = league.Id, Name = "Pikachu", Tier = Tier.C },
                ReplacedAt = DateTimeOffset.UtcNow,
            });
            db.SaveChanges();
        }

        using (var db = Open())
        {
            SchemaPatcher.Apply(db);

            Assert.Contains("\"ReplacedAt\" IS NULL", IndexSql(db, "IX_Picks_PokemonEntryId"));
            var retired = db.Picks.Single();
            Pick Again(int number) => new()
            {
                DraftId = retired.DraftId, TeamId = retired.TeamId, PokemonEntryId = retired.PokemonEntryId,
                PickNumber = number, Tier = Tier.C,
            };
            db.Picks.Add(Again(2));
            db.SaveChanges();
            db.Picks.Add(Again(3));
            Assert.Throws<DbUpdateException>(() => db.SaveChanges());
        }
    }

    [Fact]
    public void A_missing_index_is_created_and_one_the_model_does_not_know_is_left_alone()
    {
        using (var db = Open())
        {
            db.Database.EnsureCreated();
            db.Database.ExecuteSqlRaw("DROP INDEX \"IX_Picks_DraftId_PickNumber\"");
            db.Database.ExecuteSqlRaw("CREATE INDEX \"IX_Custom\" ON \"Teams\" (\"Name\")");
        }

        using (var db = Open())
        {
            SchemaPatcher.Apply(db);

            var indexes = Names(db, "SELECT name AS Value FROM sqlite_master WHERE type = 'index'");
            Assert.Contains("IX_Picks_DraftId_PickNumber", indexes);
            Assert.Contains("IX_Custom", indexes);
        }
    }

    [Fact]
    public void A_database_already_in_line_with_the_model_is_not_touched()
    {
        using var db = Open();
        db.Database.EnsureCreated();
        var before = SchemaVersion(db);

        SchemaPatcher.Apply(db);

        Assert.Equal(before, SchemaVersion(db));
    }
}

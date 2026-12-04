using DraftLeague.Web.Data;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;

namespace DraftLeague.Web.Tests;

/// <summary>
/// The patcher brings a database built by an older model up to date: a table the
/// model added is created with its indexes, and a column it added is appended,
/// with the existing rows kept.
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
}

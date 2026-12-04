using System.Data.Common;
using System.Text.RegularExpressions;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Metadata;

namespace DraftLeague.Web.Data;

/// <summary>
/// Brings an existing SQLite database up to the current model after EnsureCreated,
/// which only builds a schema from nothing. Creates missing tables (with their
/// indexes) from the model's own create script and adds missing columns, so a
/// model change ships without dropping the live league.
/// </summary>
public static partial class SchemaPatcher
{
    [GeneratedRegex("""^CREATE TABLE "(?<t>[^"]+)" """)]
    private static partial Regex CreateTable();

    [GeneratedRegex("""^CREATE (UNIQUE )?INDEX "[^"]+" ON "(?<t>[^"]+)" """)]
    private static partial Regex CreateIndex();

    public static void Apply(AppDbContext db)
    {
        var conn = db.Database.GetDbConnection();
        conn.Open();
        try
        {
            var existing = Query(conn, "SELECT name FROM sqlite_master WHERE type = 'table'", 0).ToHashSet();
            var created = new HashSet<string>();

            var statements = db.Database.GenerateCreateScript()
                .Split(';', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
            foreach (var sql in statements)
            {
                var table = CreateTable().Match(sql);
                if (table.Success && !existing.Contains(table.Groups["t"].Value))
                {
                    Execute(conn, sql);
                    created.Add(table.Groups["t"].Value);
                    continue;
                }
                var index = CreateIndex().Match(sql);
                if (index.Success && created.Contains(index.Groups["t"].Value)) Execute(conn, sql);
            }

            foreach (var entity in db.Model.GetEntityTypes())
            {
                var name = entity.GetTableName();
                if (name is null || !existing.Contains(name)) continue;

                var columns = Query(conn, $"PRAGMA table_info(\"{name}\")", 1).ToHashSet();
                var store = StoreObjectIdentifier.Table(name, entity.GetSchema());
                foreach (var prop in entity.GetProperties())
                {
                    var column = prop.GetColumnName(store);
                    if (column is null || columns.Contains(column)) continue;
                    Execute(conn, $"ALTER TABLE \"{name}\" ADD COLUMN \"{column}\" {prop.GetColumnType()}{DefaultClause(prop)}");
                }
            }
        }
        finally { conn.Close(); }
    }

    /// <summary>SQLite can only add a NOT NULL column with a default to fill the existing rows.</summary>
    private static string DefaultClause(IProperty prop)
    {
        if (prop.IsNullable) return "";
        return prop.ClrType == typeof(string) ? " NOT NULL DEFAULT ''" : " NOT NULL DEFAULT 0";
    }

    private static List<string> Query(DbConnection conn, string sql, int column)
    {
        using var cmd = conn.CreateCommand();
        cmd.CommandText = sql;
        using var reader = cmd.ExecuteReader();
        var values = new List<string>();
        while (reader.Read()) values.Add(reader.GetString(column));
        return values;
    }

    private static void Execute(DbConnection conn, string sql)
    {
        using var cmd = conn.CreateCommand();
        cmd.CommandText = sql;
        cmd.ExecuteNonQuery();
    }
}

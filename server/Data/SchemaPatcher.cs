using System.Data.Common;
using System.Text.RegularExpressions;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Metadata;

namespace DraftLeague.Web.Data;

/// <summary>
/// Brings an existing SQLite database up to the current model after EnsureCreated,
/// which only builds a schema from nothing. Creates missing tables (with their
/// indexes) from the model's own create script, adds missing columns, and creates
/// or recreates the model's indexes where the database lacks them or differs, so a
/// model change ships without dropping the live league.
/// </summary>
public static partial class SchemaPatcher
{
    [GeneratedRegex("""^CREATE TABLE "(?<t>[^"]+)" """)]
    private static partial Regex CreateTable();

    [GeneratedRegex("""^CREATE (UNIQUE )?INDEX "(?<n>[^"]+)" ON "(?<t>[^"]+)" """)]
    private static partial Regex CreateIndex();

    [GeneratedRegex(@"\s+")]
    private static partial Regex Whitespace();

    public static void Apply(AppDbContext db)
    {
        var conn = db.Database.GetDbConnection();
        conn.Open();
        try
        {
            var existing = Query(conn, "SELECT name FROM sqlite_master WHERE type = 'table'", 0).ToHashSet();

            var statements = db.Database.GenerateCreateScript()
                .Split(';', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
            foreach (var sql in statements)
            {
                var table = CreateTable().Match(sql);
                if (table.Success && !existing.Contains(table.Groups["t"].Value))
                    Execute(conn, sql);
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

            ReconcileIndexes(conn, statements);
        }
        finally { conn.Close(); }
    }

    /// <summary>
    /// Brings every index the model defines in line with the model: created when
    /// missing, dropped and recreated when its stored definition differs. Indexes
    /// the model does not define are left alone.
    /// </summary>
    private static void ReconcileIndexes(DbConnection conn, IEnumerable<string> statements)
    {
        var stored = QueryPairs(conn, "SELECT name, sql FROM sqlite_master WHERE type = 'index' AND sql IS NOT NULL");
        foreach (var sql in statements)
        {
            var index = CreateIndex().Match(sql);
            if (!index.Success) continue;

            var name = index.Groups["n"].Value;
            if (stored.TryGetValue(name, out var current))
            {
                if (NormaliseSql(current) == NormaliseSql(sql)) continue;
                Execute(conn, $"DROP INDEX \"{name}\"");
            }
            Execute(conn, sql);
        }
    }

    private static string NormaliseSql(string sql) => Whitespace().Replace(sql, " ").Trim();

    private static Dictionary<string, string> QueryPairs(DbConnection conn, string sql)
    {
        using var cmd = conn.CreateCommand();
        cmd.CommandText = sql;
        using var reader = cmd.ExecuteReader();
        var values = new Dictionary<string, string>();
        while (reader.Read()) values[reader.GetString(0)] = reader.GetString(1);
        return values;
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

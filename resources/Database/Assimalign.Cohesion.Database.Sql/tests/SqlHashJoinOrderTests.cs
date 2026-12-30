using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Threading.Tasks;

using Shouldly;
using Xunit;

using Assimalign.Cohesion.Database.Execution;

namespace Assimalign.Cohesion.Database.Sql.Tests;

/// <summary>
/// Reads the rows of hash joins without ORDER BY. SQL promises no order there. A join still gives the rows of one key in the order of their
/// table, and that order does not depend on whether the table fits into the memory of the statement.
/// </summary>
public sealed class SqlHashJoinOrderTests
{
    /// <summary>
    /// Joins a table to another one with many rows for each key, with rows whose key is NULL and with rows that have no partner.
    /// </summary>
    /// <param name="join">The words of the join.</param>
    /// <param name="condition">The condition of the join.</param>
    /// <param name="hasFiles">Whether the statement has little memory and a folder for temporary files.</param>
    /// <returns>A task representing the test.</returns>
    [Theory(DisplayName = "Cohesion Test [Sql] - Hash join order: the rows of one key come in the order in which their table is read")]
    [InlineData("JOIN", "b.k = a.k", false)]
    [InlineData("JOIN", "b.k = a.k", true)]
    [InlineData("LEFT JOIN", "b.k = a.k", false)]
    [InlineData("LEFT JOIN", "b.k = a.k", true)]
    [InlineData("LEFT JOIN", "b.k + 1 = a.k + 1", false)]
    [InlineData("LEFT JOIN", "b.k + 1 = a.k + 1", true)]
    [InlineData("FULL JOIN", "b.k = a.k", false)]
    [InlineData("FULL JOIN", "b.k = a.k", true)]
    [InlineData("FULL JOIN", "b.k + 1 = a.k + 1", false)]
    [InlineData("FULL JOIN", "b.k + 1 = a.k + 1", true)]
    public async Task Execute_ManyRowsPerKey_ShouldKeepTheOrderOfTheirTable(string join, string condition, bool hasFiles)
    {
        string? folder = hasFiles ? Directory.CreateTempSubdirectory("hash-join-order-").FullName : null;
        try
        {
            // Arrange
            var builder = SqlDatabaseEngine.CreateBuilder("hash-join-order");
            if (folder is not null)
            {
                builder.Options.StatementMemoryBudget = 262144;
                builder.Options.TempDirectory = folder;
            }
            await using var engine = await builder.BuildAsync();
            await using var session = await SeedAsync(engine);
            var outer = await RowsAsync(session, "SELECT id, k FROM a");
            var inner = await RowsAsync(session, "SELECT id, k FROM b");
            string sql = $"SELECT a.id, b.id, COALESCE(LENGTH(b.pad), 600) FROM a {join} b ON {condition}";

            // Act
            var rows = await RowsAsync(session, sql);
            string plan = string.Join('\n', (await RowsAsync(session, "EXPLAIN ANALYZE " + sql)).Select(static row => string.Join(' ', row)));

            // Assert
            plan.ShouldContain("HashJoin");
            plan.Contains("hash_status=spilled", StringComparison.Ordinal).ShouldBe(hasFiles, plan);
            rows.Select(static row => string.Join(',', row)).ShouldBe(Join(outer, inner, join));
        }
        finally
        {
            if (folder is not null) { Directory.Delete(folder, recursive: true); }
        }
    }

    // The rows of the first table in their order, each one with its partners in theirs.
    private static IEnumerable<string> Join(List<string[]> outer, List<string[]> inner, string join)
    {
        var partners = inner.Where(static row => row[1] != "NULL").ToLookup(static row => row[1], static row => row[0]);
        foreach (string[] row in outer)
        {
            foreach (string id in partners[row[1]]) { yield return $"{row[0]},{id},600"; }
            if (join != "JOIN" && !partners.Contains(row[1])) { yield return $"{row[0]},NULL,600"; }
        }
        if (join != "FULL JOIN") { yield break; }
        var keys = outer.Select(static row => row[1]).ToHashSet();
        foreach (string[] row in inner.Where(row => row[1] == "NULL" || !keys.Contains(row[1]))) { yield return $"NULL,{row[0]},600"; }
    }

    // The numbers fall while the tables grow, so the order of a table is not the order of its primary key.
    private static async Task<SqlDatabaseSession> SeedAsync(SqlDatabaseEngine engine)
    {
        var database = await engine.CreateDatabaseAsync("db");
        var session = await database.CreateSessionAsync();
        await session.ExecuteAsync("CREATE TABLE a (id INT PRIMARY KEY, k INT)");
        await session.ExecuteAsync("CREATE TABLE b (id INT PRIMARY KEY, k INT, pad VARCHAR(600))");
        await session.ExecuteAsync("INSERT INTO a SELECT 9000 - n, NULLIF(MOD(n * 7, 400), 5) FROM GENERATE_SERIES(1, 3000) AS s(n)");
        await session.ExecuteAsync("INSERT INTO b SELECT 5000 - n, CASE MOD(n, 13) WHEN 0 THEN NULL WHEN 1 THEN 500 ELSE MOD(n, 7) END, RPAD('b', 600, 'x') "
            + "FROM GENERATE_SERIES(1, 1000) AS s(n)");
        return session;
    }

    private static async Task<List<string[]>> RowsAsync(SqlDatabaseSession session, string sql)
    {
        await using var result = (DatabaseResultSet)await session.ExecuteAsync(sql);
        var rows = new List<string[]>();
        await foreach (var row in result.GetRowsAsync())
        {
            rows.Add([.. Enumerable.Range(0, row.FieldCount)
                .Select(column => Convert.ToString(row.GetValue(column) ?? "NULL", CultureInfo.InvariantCulture) ?? "NULL")]);
        }
        return rows;
    }
}

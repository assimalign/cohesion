using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Runtime.CompilerServices;
using System.Threading;
using System.Threading.Tasks;

using Shouldly;
using Xunit;

namespace Assimalign.Cohesion.Database.Sql.Tests;

using Assimalign.Cohesion.Database.Execution;
using Assimalign.Cohesion.Database.Sql.Internal;
using Assimalign.Cohesion.Database.Sql.Tests.TestObjects;
using Assimalign.Cohesion.Database.Types;

/// <summary>
/// Compares DISTINCT ON and SELECT ALL with a recorded PostgreSQL corpus.
/// </summary>
public sealed class SqlDistinctOnOracleTests
{
    /// <summary>
    /// Replays the recorded rows, key sets and conditions through the public SQL session.
    /// </summary>
    [Fact(DisplayName = "Cohesion Test [Sql] - DISTINCT ON: PostgreSQL rows, groups and planning refusals")]
    public async Task ExecuteAsync_RecordedPostgresCorpus_ShouldMatchRowsAndRefusals()
    {
        // Arrange
        string[] lines = File.ReadAllLines(FixturePath());
        lines[0].ShouldStartWith("# PostgreSQL 16.15 ");
        await using var engine = SqlDatabaseEngine.Create("distinct-on-oracle", new());
        var database = await engine.CreateDatabaseAsync("db", CancellationToken.None);
        await using var session = await database.CreateSessionAsync(CancellationToken.None);
        await SetupAsync(session, lines.Where(line => !line.StartsWith("# setup\tCREATE VIEW", StringComparison.Ordinal)));
        string[][] cases = lines.Where(line => !line.StartsWith('#')).Select(line => line.Split('\t')).ToArray();
        var differences = new List<string>();

        // Act
        foreach (var entry in cases.Where(entry => entry[0] != "view"))
        {
            string sql = entry[7];
            try
            {
                if (entry[4].Length == 0)
                {
                    (entry[1] == "00000").ShouldBe(entry[2].Length == 0);
                }
                if (entry[2].Length > 0)
                {
                    var diagnostic = await FailureAsync(session, sql);
                    diagnostic.Code.ShouldBe(entry[2]);
                    if (entry[3].Length > 0)
                    {
                        CheckMismatch(session, diagnostic, sql, entry[3]);
                        string explain = "EXPLAIN " + sql;
                        CheckMismatch(session, await FailureAsync(session, explain), explain, entry[3]);
                    }
                    continue;
                }

                var rows = await RowsAsync(session, sql);
                if (entry[0] is "keys1" or "keys2")
                {
                    // PostgreSQL can choose a different tied row, but both engines return each key once.
                    (await RowsAsync(session, sql)).ShouldBe(rows);
                    int width = entry[0] == "keys1" ? 1 : 2;
                    rows = rows.Select(row => string.Join(',', row.Split(',').Take(width))).ToList();
                }
                if (entry[0] is "keys1" or "keys2" or "multiset") { rows.Sort(StringComparer.Ordinal); }
                string.Join(';', rows).ShouldBe(entry[4].Length > 0 ? entry[6] : entry[5]);
                if (entry[0] == "all")
                {
                    string implicitSql = sql.Replace("SELECT ALL ", "SELECT ", StringComparison.Ordinal);
                    (await RowsAsync(session, implicitSql)).ShouldBe(rows);
                    (await RowsAsync(session, "EXPLAIN " + sql)).ShouldBe(await RowsAsync(session, "EXPLAIN " + implicitSql));
                }
            }
            catch (Exception error)
            {
                differences.Add(sql + "\n" + error.Message);
            }
        }

        // Assert
        cases.Length.ShouldBe(105);
        cases.Count(entry => entry[4].Length > 0).ShouldBe(12);
        differences.ShouldBeEmpty(string.Join("\n", differences));
    }

    /// <summary>
    /// Reads both view definitions and their PostgreSQL results from a reopened database.
    /// </summary>
    [Fact(DisplayName = "Cohesion Test [Sql] - DISTINCT ON: canonical view text and PostgreSQL rows survive reopen")]
    public async Task OpenDatabaseAsync_QuantifiedViews_ShouldPreserveCanonicalTextAndRows()
    {
        // Arrange
        string[] lines = File.ReadAllLines(FixturePath());
        var storage = new CrashCaptureSqlStorageStrategy();
        await using (var engine = SqlDatabaseEngine.Create("distinct-on-views", new() { StorageStrategy = storage }))
        {
            var database = await engine.CreateDatabaseAsync("db", CancellationToken.None);
            await using var session = await database.CreateSessionAsync(CancellationToken.None);
            await SetupAsync(session, lines);
        }

        // Act
        await using var reopened = SqlDatabaseEngine.Create("distinct-on-views", new() { StorageStrategy = storage.CaptureDurableImages() });
        var restored = await reopened.OpenDatabaseAsync("db", CancellationToken.None);
        await using var reader = await restored.CreateSessionAsync(CancellationToken.None);

        // Assert
        restored.Catalog.Views.Single(view => view.Name == "picked").Definition.ShouldStartWith("SELECT DISTINCT ON (", Case.Sensitive);
        restored.Catalog.Views.Single(view => view.Name == "kept").Definition.ShouldNotContain("SELECT ALL ", Case.Sensitive);
        foreach (var entry in lines.Where(line => line.StartsWith("view\t", StringComparison.Ordinal)).Select(line => line.Split('\t')))
        {
            string.Join(';', await RowsAsync(reader, entry[7])).ShouldBe(entry[5], entry[7]);
        }
        const string query = "SELECT k,id FROM kept ORDER BY id";
        var rows = await RowsAsync(reader, query);
        var plan = await RowsAsync(reader, "EXPLAIN " + query);
        var definition = restored.Catalog.Views.Single(view => view.Name == "kept").Definition;
        const string explicitDefault = "CREATE OR REPLACE VIEW kept AS SELECT ALL k,id FROM points";
        string implicitDefault = explicitDefault.Replace("SELECT ALL ", "SELECT ", StringComparison.Ordinal);
        (await DescribeDdlAsync(restored, explicitDefault)).ShouldBe(await DescribeDdlAsync(restored, implicitDefault));
        await reader.ExecuteAsync(implicitDefault, cancellationToken: CancellationToken.None);
        restored.Catalog.Views.Single(view => view.Name == "kept").Definition.ShouldBe(definition);
        (await RowsAsync(reader, query)).ShouldBe(rows);
        (await RowsAsync(reader, "EXPLAIN " + query)).ShouldBe(plan);
    }

    /// <summary>
    /// Verifies table-writing consumers and the plan description of their source query.
    /// </summary>
    /// <param name="modifier">The SELECT modifier.</param>
    /// <param name="expected">The ordered rows written by each consumer.</param>
    [Theory(DisplayName = "Cohesion Test [Sql] - SELECT sources: INSERT and CREATE TABLE AS consume first-of-group or all rows")]
    [InlineData("DISTINCT ON (k)", "1,7;2,4")]
    [InlineData("ALL", "1,7;1,2;2,4")]
    [InlineData("", "1,7;1,2;2,4")]
    public async Task ExecuteAsync_TableWritingSelectSource_ShouldDeliverQualifiedRows(string modifier, string expected)
    {
        // Arrange
        await using var engine = SqlDatabaseEngine.Create("distinct-on-source", new());
        var database = await engine.CreateDatabaseAsync("db", CancellationToken.None);
        await using var session = await database.CreateSessionAsync(CancellationToken.None);
        await session.ExecuteAsync("CREATE TABLE t(k INT,id INT)", cancellationToken: CancellationToken.None);
        await session.ExecuteAsync("INSERT INTO t VALUES (1,2),(2,4),(1,7)", cancellationToken: CancellationToken.None);
        await session.ExecuteAsync("CREATE TABLE target(k INT,id INT)", cancellationToken: CancellationToken.None);
        string select = $"SELECT {modifier} k,id FROM t ORDER BY k NULLS LAST,id DESC";
        const string output = " ORDER BY k NULLS LAST,id DESC";

        // Act
        await session.ExecuteAsync("INSERT INTO target " + select, cancellationToken: CancellationToken.None);
        await session.ExecuteAsync("CREATE TABLE copied AS " + select, cancellationToken: CancellationToken.None);

        // Assert
        string.Join(';', await RowsAsync(session, "SELECT k,id FROM target" + output)).ShouldBe(expected);
        string.Join(';', await RowsAsync(session, "SELECT k,id FROM copied" + output)).ShouldBe(expected);
        if (modifier == "ALL")
        {
            string implicitSelect = select.Replace("SELECT ALL ", "SELECT ", StringComparison.Ordinal);
            (await RowsAsync(session, "EXPLAIN " + select)).ShouldBe(await RowsAsync(session, "EXPLAIN " + implicitSelect));
            const string insert = "EXPLAIN INSERT INTO target ";
            (await RowsAsync(session, insert + select)).ShouldBe(await RowsAsync(session, insert + implicitSelect));
            const string create = "CREATE TABLE copied_again AS ";
            (await DescribeDdlAsync(database, create + select)).ShouldBe(await DescribeDdlAsync(database, create + implicitSelect));
            await session.ExecuteAsync(create + implicitSelect, cancellationToken: CancellationToken.None);
            (await RowsAsync(session, "SELECT k,id FROM copied_again" + output)).ShouldBe(await RowsAsync(session, "SELECT k,id FROM copied" + output));
        }
    }

    private static void CheckMismatch(SqlDatabaseSession session, Diagnostic diagnostic, string sql, string key)
    {
        diagnostic.Code.ShouldBe("CS01074");
        int orderStart = sql.IndexOf("ORDER BY ", StringComparison.Ordinal) + "ORDER BY ".Length;
        int start = sql.IndexOf(key, orderStart, StringComparison.Ordinal);
        diagnostic.Start.ShouldBe(start);
        diagnostic.End.ShouldBe(start + key.Length);
        session.LastStatementMetrics!.RecordsExamined.ShouldBe(0);
        session.LastStatementMetrics.IsPlanned.ShouldBeFalse();
    }

    private static async Task<Diagnostic> FailureAsync(SqlDatabaseSession session, string sql)
    {
        try
        {
            var result = await session.ExecuteAsync(sql, cancellationToken: CancellationToken.None);
            if (result is DatabaseResultSet rows) { await rows.DisposeAsync(); }
            result.Status.ShouldBe(DatabaseResultStatus.Error, sql);
            return result.Diagnostics.First();
        }
        catch (DatabaseException error)
        {
            return error.Diagnostics.First();
        }
    }

    private static async Task SetupAsync(SqlDatabaseSession session, IEnumerable<string> lines)
    {
        foreach (string line in lines.Where(line => line.StartsWith("# setup\t", StringComparison.Ordinal)))
        {
            (await session.ExecuteAsync(line[8..], cancellationToken: CancellationToken.None)).Status.ShouldBe(DatabaseResultStatus.Success);
        }
    }

    // SQL EXPLAIN accepts INSERT. CREATE TABLE AS and CREATE VIEW expose the same plan description internally.
    private static async Task<List<string>> DescribeDdlAsync(SqlDatabase database, string sql)
    {
        var plan = new SqlPlanner(database.Catalog, null, database.Definitions.Functions)
            .Plan(SqlQueryRequest.FromSql(sql).Statement.SqlExpression);
        await using var description = SqlPlanner.Describe(plan);
        return await ReadRowsAsync(description);
    }

    private static async Task<List<string>> RowsAsync(SqlDatabaseSession session, string sql)
    {
        var response = await session.ExecuteAsync(sql, cancellationToken: CancellationToken.None);
        response.Status.ShouldBe(DatabaseResultStatus.Success, sql + " " + string.Join(' ', response.Diagnostics.Select(d => d.Message)));
        await using var result = response.ShouldBeAssignableTo<DatabaseResultSet>();
        return await ReadRowsAsync(result);
    }

    private static async Task<List<string>> ReadRowsAsync(DatabaseResultSet result)
    {
        var rows = new List<string>();
        await foreach (var row in result.GetRowsAsync(CancellationToken.None))
        {
            rows.Add(string.Join(',', Enumerable.Range(0, row.FieldCount).Select(column =>
                row.IsNull(column) ? "NULL" : Convert.ToString(row.GetValue(column), CultureInfo.InvariantCulture))));
        }
        return rows;
    }

    private static string FixturePath([CallerFilePath] string source = "")
        => Path.Combine(Path.GetDirectoryName(source)!, "TestObjects", "DistinctOnPostgres16_15.tsv");
}

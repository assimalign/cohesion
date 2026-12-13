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

using Assimalign.Cohesion.Database.Execution;

namespace Assimalign.Cohesion.Database.Sql.Tests;

/// <summary>
/// Replays PostgreSQL 16 scripts in order, checking metadata even when a source is empty.
/// </summary>
public sealed class SqlTableFunctionOracleTests
{
    [Theory(DisplayName = "Cohesion Test [Sql] - FROM sources should match PostgreSQL 16 names, types, rows and errors")]
    [InlineData("GenerateSeriesPostgres16.sql", 152)]
    [InlineData("ValuesFromPostgres16.sql", 116)]
    [InlineData("TableFunctionsPostgres16.sql", 138)]
    public async Task ExecuteAsync_FromScript_ShouldMatchPostgres(string file, int queryCount)
    {
        // Arrange
        await using var engine = SqlDatabaseEngine.Create("from-oracle", new());
        var database = await engine.CreateDatabaseAsync("db", CancellationToken.None);
        await using var session = await database.CreateSessionAsync(CancellationToken.None);
        var queries = new HashSet<string>(StringComparer.Ordinal);
        var differences = new List<string>();

        // Act
        foreach (string line in File.ReadLines(FixturePath(file)))
        {
            if (line.Length == 0 || line.StartsWith("--", StringComparison.Ordinal)) { continue; }
            string[] parts = line.Split(" -- ", StringSplitOptions.None);
            parts.Length.ShouldBe(2, line);
            string sql = parts[0];
            if (sql.StartsWith("SELECT", StringComparison.Ordinal) || sql.StartsWith("WITH", StringComparison.Ordinal))
            {
                queries.Add(sql).ShouldBeTrue(sql);
            }

            // For errors the five-character PostgreSQL SQLSTATE precedes the local diagnostic.
            string expected = parts[1];
            if (expected.Length == 13 && expected[5..8] == " CS") { expected = expected[6..]; }
            string actual;
            try
            {
                var result = await session.ExecuteAsync(sql, cancellationToken: CancellationToken.None);
                actual = result switch
                {
                    DatabaseResultSet rows => await ReadAsync(rows),
                    { Status: DatabaseResultStatus.Error } => result.Diagnostics.ShouldHaveSingleItem().Code!,
                    _ when sql.StartsWith("INSERT", StringComparison.Ordinal) => result.AffectedCount.ToString(CultureInfo.InvariantCulture),
                    _ => "OK",
                };
            }
            catch (DatabaseException failure)
            {
                actual = failure.Diagnostics.ShouldHaveSingleItem().Code!;
                if (actual != expected) { actual += " " + failure.Message; }
            }
            if (actual != expected) { differences.Add($"{line}  got {actual}"); }
        }

        // Assert
        queries.Count.ShouldBe(queryCount);
        differences.ShouldBeEmpty();
    }

    private static async Task<string> ReadAsync(DatabaseResultSet set)
    {
        await using (set)
        {
            string fields = string.Join(',', set.Columns.Select(column => $"{column.Name}:{column.Type}"));
            var rows = new List<string>();
            await foreach (var row in set.GetRowsAsync(CancellationToken.None))
            {
                rows.Add(string.Join(',', Enumerable.Range(0, row.FieldCount).Select(i => Format(row.GetValue(i)))));
            }
            return fields + " => " + (rows.Count == 0 ? "empty" : string.Join(';', rows));
        }
    }

    private static string? Format(object? value) => value switch
    {
        null => "NULL",
        bool flag => flag ? "true" : "false",
        DateOnly date => date.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture),
        DateTime timestamp => timestamp.ToString("yyyy-MM-dd HH:mm:ss.fff", CultureInfo.InvariantCulture),
        decimal number => number.ToString("0.############################", CultureInfo.InvariantCulture),
        _ => Convert.ToString(value, CultureInfo.InvariantCulture),
    };

    private static string FixturePath(string file, [CallerFilePath] string source = "")
        => Path.Combine(Path.GetDirectoryName(source)!, "TestObjects", file);
}

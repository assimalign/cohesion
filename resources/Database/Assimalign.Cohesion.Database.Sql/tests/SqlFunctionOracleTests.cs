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
/// Executes the PostgreSQL 16 scripts in order, including probes of the old body after refused replacements.
/// </summary>
public sealed class SqlFunctionOracleTests
{
    [Theory(DisplayName = "Cohesion Test [Database.Sql] - SQL functions should match PostgreSQL 16 rows, attributes and errors")]
    [InlineData("FunctionReplacementPostgres16.sql", 300)]
    [InlineData("FunctionReadsPostgres16.sql", 238)]
    public async Task ExecuteAsync_FunctionScript_ShouldMatchPostgres(string file, int statementCount)
    {
        // Arrange
        await using var engine = SqlDatabaseEngine.Create("function-oracle", new());
        var database = await engine.CreateDatabaseAsync("db", CancellationToken.None);
        await using var session = await database.CreateSessionAsync(CancellationToken.None);
        int executed = 0;
        foreach (string line in File.ReadLines(FixturePath(file)))
        {
            if (line.Length == 0 || line.StartsWith("--", StringComparison.Ordinal)) { continue; }

            // The SQL-standard block contains a semicolon. Only the final comment separates the expected outcome.
            string[] parts = line.Split(" -- ", StringSplitOptions.None);
            parts.Length.ShouldBe(2, line);
            string sql = parts[0].Replace("provolatile,proisstrict FROM pg_proc WHERE proname=",
                "VOLATILITY,NULL_BEHAVIOR FROM COHESION_SCHEMA.FUNCTIONS WHERE FUNCTION_NAME=", StringComparison.Ordinal);
            string expected = parts[1];

            // Act / Assert
            try
            {
                string actual = await ExecuteAsync(session, sql);
                actual.ShouldBe(expected, sql);
            }
            catch (DatabaseException failure)
            {
                string? code = failure.Diagnostics.ShouldHaveSingleItem().Code;
                string? state = code switch
                {
                    "CS03304" or "CS03305" => "42P13",
                    "CS02046" => "21000",
                    _ => null,
                };
                $"{state} {code}".ShouldBe(expected, $"{sql}\n{failure.Message}");
            }
            executed++;
        }
        executed.ShouldBe(statementCount);
    }

    private static string FixturePath(string file, [CallerFilePath] string source = "")
        => Path.Combine(Path.GetDirectoryName(source)!, "TestObjects", file);

    private static async Task<string> ExecuteAsync(SqlDatabaseSession session, string sql)
    {
        var result = await session.ExecuteAsync(sql, cancellationToken: CancellationToken.None);
        result.Status.ShouldBe(DatabaseResultStatus.Success, sql);
        if (result is not DatabaseResultSet set)
        {
            return sql.StartsWith("CREATE", StringComparison.Ordinal)
                ? "OK"
                : result.AffectedCount.ToString(CultureInfo.InvariantCulture);
        }
        await using (set)
        {
            var rows = new List<string>();
            await foreach (var row in set.GetRowsAsync(CancellationToken.None))
            {
                rows.Add(string.Join(',', Enumerable.Range(0, row.FieldCount).Select(i => Field(row.GetValue(i)))));
            }
            return rows.Count == 0 ? "empty" : string.Join(';', rows);
        }
    }

    // Use the pg_proc spellings for the two metadata columns in the replacement corpus.
    private static string? Field(object? value) => value switch
    {
        null => "NULL",
        "IMMUTABLE" => "i",
        "STABLE" => "s",
        "VOLATILE" => "v",
        "RETURNS NULL ON NULL INPUT" => "t",
        "CALLED ON NULL INPUT" => "f",
        _ => Convert.ToString(value, CultureInfo.InvariantCulture),
    };
}

using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;

using Shouldly;
using Xunit;

using Assimalign.Cohesion.Database.Execution;
using Assimalign.Cohesion.Database.Types;

namespace Assimalign.Cohesion.Database.Sql.Tests;

public sealed partial class SqlCommonTypeTests
{
    [Fact(DisplayName = "Cohesion Test [Sql] - Common type expressions have the same metadata and values with and without GROUP BY")]
    public async Task Execute_CommonTypeExpressions_ShouldMatchRecordedResults()
    {
        // Arrange
        string root = AppContext.BaseDirectory;
        while (!Directory.Exists(Path.Combine(root, "resources", "Database"))) { root = Directory.GetParent(root)!.FullName; }
        string path = Path.Combine(root, "resources/Database/Assimalign.Cohesion.Database.Sql/tests/TestObjects/CommonTypesPostgres16.tsv");
        await using var engine = SqlPredicateExecutionTests.CreateEngine();
        await using var session = await (await engine.CreateDatabaseAsync("db")).CreateSessionAsync();
        await Execute(session, "CREATE TYPE mood AS ENUM ('low', 'high')");
        await Execute(session, "CREATE TABLE sample(k INT)");
        await Execute(session, "INSERT INTO sample VALUES (1)");

        // PostgreSQL supplies pg_typeof and the value or SQLSTATE for each pair.
        // The engine columns include its own public type names and diagnostic codes.
        int comparisons = 0;
        foreach (string line in File.ReadLines(path).Skip(1))
        {
            string[] fields = line.Split('\t');
            string type = fields[3], value = fields[4];
            var parameters = fields[0] == "-" ? null : new Dictionary<string, object?> { ["1"] = Parameter(fields[0]) };
            foreach (string grouping in new[] { "", " GROUP BY k" })
            {
                string sql = $"SELECT {fields[5]} FROM sample{grouping}";
                string context = $"{sql} ($1 {fields[0]}, PostgreSQL {fields[1]} {fields[2]})";
                if (type.StartsWith("CS", StringComparison.Ordinal))
                {
                    var failure = await Should.ThrowAsync<DatabaseException>(async () =>
                        await session.ExecuteAsync(sql, parameters, CancellationToken.None), context);
                    failure.Diagnostics.ShouldHaveSingleItem().Code.ShouldBe(type, context);
                }
                else
                {
                    await using var result = (DatabaseResultSet)await session.ExecuteAsync(sql, parameters, CancellationToken.None);
                    var column = result.Columns.ShouldHaveSingleItem();
                    var actual = column.Type == DatabaseType.Array ? $"Array[{column.ElementType}]" : column.Type.ToString();
                    actual.ShouldBe(type, context);
                    object? expected = column.Type == DatabaseType.Array
                        ? ArrayValue(column.ElementType, value) : OracleValue(column.Type, value);
                    int count = 0;
                    await foreach (var row in result.GetRowsAsync(CancellationToken.None))
                    {
                        row.GetValue(0).ShouldBe(expected, context);
                        count++;
                    }
                    count.ShouldBe(1, context);
                }
                comparisons++;
            }
        }
        comparisons.ShouldBe(1452);
    }

    private static object? Parameter(string type) => type switch
    {
        "smallint" => (short)8,
        "int" => 7,
        "bigint" => 2147483649L,
        "numeric" => 2.5m,
        "real" => 1.5f,
        "double precision" => 2.25d,
        "text" => "a",
        "boolean" => true,
        "unknown" => null,
        _ => throw new InvalidOperationException(type),
    };

    private static object? ArrayValue(DatabaseType? element, string value)
    {
        if (value == "<NULL>") { return null; }
        string[] items = value[1..^1].Split(',');
        return element switch
        {
            DatabaseType.Int32 => items.Select(item => item == "NULL" ? (int?)null : int.Parse(item, CultureInfo.InvariantCulture)).ToArray(),
            DatabaseType.Int64 => items.Select(item => item == "NULL" ? (long?)null : long.Parse(item, CultureInfo.InvariantCulture)).ToArray(),
            DatabaseType.String => items,
            _ => throw new InvalidOperationException(value),
        };
    }
}

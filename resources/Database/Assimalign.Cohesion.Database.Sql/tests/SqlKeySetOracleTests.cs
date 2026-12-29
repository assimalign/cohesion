using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;

using Shouldly;
using Xunit;

using static Assimalign.Cohesion.Database.Sql.Tests.SqlPartialIndexTests;

namespace Assimalign.Cohesion.Database.Sql.Tests;

[Collection(SqlTimingCollection.Name)]
public sealed class SqlKeySetOracleTests
{
    [Theory(DisplayName = "Cohesion Test [Sql] - Generated key sets agree with the same rows without indexes")]
    [InlineData(1101, 0)]
    [InlineData(1102, 1)]
    [InlineData(1103, 2)]
    [InlineData(1104, 3)]
    public async Task ExecuteAsync_GeneratedConditions_ShouldMatchScan(int seed, int direction)
    {
        // Arrange. The last key gives duplicate values a deterministic order in both directions.
        await using var engine = SqlDatabaseEngine.Create("keys-random", new());
        var database = await engine.CreateDatabaseAsync("db", CancellationToken.None);
        await using var session = await database.CreateSessionAsync(CancellationToken.None);
        var random = new Random(seed);
        string[] orders = ["ASC NULLS FIRST", "ASC NULLS LAST", "DESC NULLS FIRST", "DESC NULLS LAST"];
        string[] comparisons = ["=", "<>", "<", "<=", ">", ">="];
        await Execute(session, "CREATE TYPE mood AS ENUM ('zulu','blue','red')");
        int number = 0;
        foreach (var (type, values, extra) in Domains())
        {
            string table = "indexed" + number, plain = "plain" + number;
            string[] data = ["NULL", .. values, values[1], values[1], "NULL"];
            foreach (string name in new[] { table, plain })
            {
                await Execute(session, $"CREATE TABLE {name}(id INT,k {type},b INT,f BOOLEAN)");
                await Execute(session, $"INSERT INTO {name} VALUES" + string.Join(',', data.Select((v, i) =>
                    $"({i},{v},{(i % 4 == 0 ? "NULL" : (i % 3).ToString())},{(i % 5 == 0 ? "NULL" : i % 2 == 0 ? "TRUE" : "FALSE")})")));
            }
            int second = (direction + number) % 4;
            int third = number / 4 % 4;
            await Execute(session, $"CREATE UNIQUE INDEX ix{number} ON {table}(k {orders[direction]},b {orders[second]},id {orders[third]}) INCLUDE(f)");
            await Execute(session, $"CREATE INDEX flag{number} ON {table}(f {orders[second]})");
            await Execute(session, $"CREATE INDEX part{number} ON {table}(b {orders[direction]},id) WHERE f");
            number++;
            string[] choices = [.. data, .. extra];
            string Value() => choices[random.Next(choices.Length)];
            string Op() => comparisons[random.Next(comparisons.Length)];
            string Leaf() => random.Next(14) switch
            {
                0 => $"k IN ({Value()},{Value()},{Value()})",
                1 => $"k NOT IN ({Value()},{Value()})",
                2 => $"k BETWEEN SYMMETRIC {Value()} AND {Value()}",
                3 => $"k NOT BETWEEN {Value()} AND {Value()}",
                4 => $"k IS DISTINCT FROM {Value()}",
                5 => $"k IS NOT DISTINCT FROM {Value()}",
                6 => "k IS NULL",
                7 => "k IS NOT NULL",
                8 => $"b {Op()} ANY(ARRAY[1,2,NULL])",
                9 => $"b {Op()} ALL(ARRAY[0,1,2])",
                10 => $"f IS NOT {new[] { "TRUE", "FALSE", "UNKNOWN" }[random.Next(3)]}",
                11 => $"{Value()} {Op()} k",
                _ => $"k {Op()} {Value()}",
            };
            string Condition(int depth) => depth == 0 ? Leaf() : random.Next(7) switch
            {
                0 => $"NOT ({Condition(depth - 1)})",
                1 => $"({Condition(depth - 1)}) IS TRUE",
                2 => $"({Condition(depth - 1)}) IS NOT FALSE",
                3 => $"({Condition(depth - 1)}) IS UNKNOWN",
                4 => $"({Condition(depth - 1)}) OR ({Condition(depth - 1)})",
                _ => $"({Condition(depth - 1)}) AND ({Condition(depth - 1)})",
            };

            // Act and assert. Every query has a heap oracle, including DELETE before rollback.
            for (int i = 0; i < 32; i++)
            {
                string predicate = i switch
                {
                    0 => $"k IN ({values[0]},{values[1]})",
                    1 => $"k IN ({values[1]},{values[2]}) AND b IN (1,2)",
                    2 => $"(k={values[0]} AND b>0) OR (k={values[1]} AND b IS NULL)",
                    3 => $"f AND b IN (1,2)",
                    4 => $"k IS NOT DISTINCT FROM {values[1]}",
                    5 when type.StartsWith("TEXT", StringComparison.Ordinal) => "k LIKE 'Ÿ%' OR k ILIKE 'A%'",
                    5 when type.StartsWith("CHAR", StringComparison.Ordinal) => "k LIKE 'ab %'",
                    _ => Condition(random.Next(5)),
                };
                string cause = $"seed {seed}, {type}, {i}, {predicate}";
                try
                {
                    var expected = await Read(plain, predicate);
                    (await Read(table, predicate)).Order().ToArray().ShouldBe(expected.Order().ToArray(), cause);
                    foreach (bool reverse in new[] { false, true })
                    {
                        string suffix = $" ORDER BY k {orders[reverse ? 3 - direction : direction]}," +
                            $"b {orders[reverse ? 3 - second : second]},id {orders[reverse ? 3 - third : third]} LIMIT 4";
                        (await Read(table, predicate + suffix)).ShouldBe(await Read(plain, predicate + suffix), cause);
                    }
                    await using var transaction = await session.BeginTransactionAsync(CancellationToken.None);
                    var deleted = await Rows(session, $"DELETE FROM {table} WHERE {predicate} RETURNING id");
                    deleted.Select(row => (int)row[0]!).Order().ToArray().ShouldBe(expected.Order().ToArray(), cause);
                    await transaction.RollbackAsync(CancellationToken.None);
                }
                catch (Exception exception) { throw new InvalidOperationException(cause, exception); }
            }
        }

        async Task<int[]> Read(string table, string where)
            => (await Rows(session, $"SELECT id FROM {table} WHERE {where}")).Select(row => (int)row[0]!).ToArray();
    }

    private static IEnumerable<(string Type, string[] Values, string[] Extra)> Domains()
    {
        yield return ("TINYINT", ["-128", "0", "127"], ["-129", "128", "-0.5"]);
        yield return ("SMALLINT", ["-32768", "0", "32767"], ["-32769", "32768", "0.5"]);
        yield return ("INT", ["-2147483648", "1", "2147483647"], ["1.1", "3000000000"]);
        yield return ("BIGINT", ["-9223372036854775808", "0", "9223372036854775807"], ["-0.1", "1.5"]);
        yield return ("NUMERIC(5,2)", ["-999.99", "1.01", "999.99"], ["1.005", "1001", "-1001"]);
        yield return ("NUMERIC", ["-1", "0.1", "1.01"], ["CAST('0.1' AS REAL)", "CAST('0.1' AS DOUBLE PRECISION)"]);
        foreach (string type in new[] { "REAL", "DOUBLE PRECISION" })
        {
            yield return (type, [$"CAST('NaN' AS {type})", "CAST('-0' AS REAL)", "0", "-1.5", "0.1",
                $"CAST('Infinity' AS {type})", $"CAST('-Infinity' AS {type})"], ["0.0001", "CAST('NaN' AS REAL)"]);
        }
        yield return ("BOOLEAN", ["FALSE", "TRUE", "NULL"], []);
        yield return ("CHAR(5)", ["'ab'", "'ab c'", "'abc'"], ["'ab '", "'z'"]);
        foreach (string collation in new[] { "binary", "case_insensitive", "case_accent_insensitive" })
        { yield return ("TEXT COLLATE " + collation, ["'A'", "'á'", "'a'", "'Ÿ'", "'ÿ'", "'ŷ'", "'😀'"], ["''", "'a_'"]); }
        yield return ("BYTEA", ["X'00'", "X'FF00'", "X'FF'"], ["X'01'"]);
        yield return ("UUID", ["CAST('00000000-0000-0000-0000-000000000000' AS UUID)",
            "CAST('11111111-2222-3333-4444-555555555555' AS UUID)", "CAST('ffffffff-ffff-ffff-ffff-ffffffffffff' AS UUID)"], []);
        yield return ("DATE", ["DATE '2000-01-01'", "DATE '2001-01-01'", "DATE '2002-01-01'"],
            ["TIMESTAMP '2001-01-01 12:00:00'", "TIMESTAMPTZ '2001-01-01 01:00:00+01:00'"]);
        yield return ("TIME", ["TIME '00:00:00'", "TIME '11:00:01'", "TIME '23:59:59'"], []);
        yield return ("TIMESTAMP", ["TIMESTAMP '2000-01-01 00:00:00'", "TIMESTAMP '2001-01-01 00:00:00'",
            "TIMESTAMP '2001-01-01 01:00:00'"], ["DATE '2001-01-01'"]);
        yield return ("TIMESTAMPTZ", ["TIMESTAMPTZ '2000-01-01 00:00:00+00:00'", "TIMESTAMPTZ '2001-01-01 00:00:00+00:00'",
            "TIMESTAMPTZ '2001-01-01 01:00:00+01:00'"], ["DATE '2001-01-01'"]);
        yield return ("INTERVAL", ["INTERVAL '1 day'", "INTERVAL '1 hour'", "INTERVAL '2 days'"], []);
        yield return ("INT[]", ["ARRAY[1,2]", "ARRAY[1,3]", "ARRAY[NULL,3]"], ["ARRAY[1]"]);
        yield return ("REAL[]", ["ARRAY[CAST('NaN' AS REAL)]", "ARRAY[CAST('-0' AS REAL)]",
            "ARRAY[CAST('Infinity' AS REAL)]"], ["ARRAY[CAST('0' AS REAL)]"]);
        yield return ("VARCHAR(3)", ["'ab'", "'abc'", "'abd'"], ["'abcd'", "'a'"]);
        yield return ("mood", ["CAST('zulu' AS mood)", "CAST('blue' AS mood)", "CAST('red' AS mood)"], []);
        foreach (string type in new[] { "JSON", "JSONB" })
        { yield return (type, [$"CAST('1' AS {type})", $"CAST('2' AS {type})", $"CAST('10' AS {type})"], []); }
    }
}

using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;

using Shouldly;
using Xunit;

using Assimalign.Cohesion.Database.Execution;
using Assimalign.Cohesion.Database.Sql.Tests.TestObjects;

namespace Assimalign.Cohesion.Database.Sql.Tests;

/// <summary>
/// Derives the effects of each statement from the SQL rows of its join before the write.
/// </summary>
public sealed class SqlTargetOracleTests
{
    [Theory(DisplayName = "Cohesion Test [Sql] - Joined writes and locks agree with a SELECT over shuffled, nullable sources")]
    [InlineData(false, 65536)]
    [InlineData(true, 65536)]
    [InlineData(false, 67108864)]
    [InlineData(true, 67108864)]
    public async Task ExecuteAsync_ShuffledInputs_ShouldAgreeWithSelect(bool indexes, int memory)
    {
        // Arrange. All orders use the same seed and data. Row numbers are stable even
        // when there is no key. The joined columns have duplicates and NULLs.
        await using var engine = SqlDatabaseEngine.Create("target-oracle", new() { StatementMemoryBudget = memory });
        SqlExecutionBudget.UseDefaultParseLimit(engine);
        var db = await engine.CreateDatabaseAsync("db", CancellationToken.None);
        await using var session = await db.CreateSessionAsync(CancellationToken.None);
        var names = new[] { "t", "a", "b", "c" };
        foreach (string table in names)
        {
            await Execute($"CREATE TABLE {table}(id INT, k INT, v INT)");
            if (!indexes) { continue; }
            await Execute($"CREATE UNIQUE INDEX {table}_id ON {table}(id)");
            await Execute($"CREATE INDEX {table}_k ON {table}(k)");
        }
        for (int seed = 1714; seed < 1720; seed++)
        {
            var random = new Random(seed);
            foreach (string table in names)
            {
                await Execute($"DELETE FROM {table}");
                var values = Enumerable.Range(1, 7).Select(i =>
                    $"({i},{(i == 7 ? "NULL" : random.Next(1,5).ToString())},{random.Next(8)})");
                await Execute($"INSERT INTO {table} VALUES " + string.Join(",", values));
            }
            var initial = await Rows("SELECT id,v FROM t ORDER BY id");
            var byShape = new Dictionary<string, object?[][]>();
            foreach (var order in new[] { "a", "ab", "ba", "abc", "acb", "bac", "bca", "cab", "cba", "aB", "abC", "baC" })
            {
                string from = order[..1];
                foreach (char letter in order[1..])
                {
                    char next = char.ToLowerInvariant(letter);
                    string join = char.IsUpper(letter) ? "LEFT JOIN" : "JOIN";
                    from += $" {join} {next} ON {order[0]}.id={next}.id AND {next}.v>=1";
                    if (!char.IsUpper(letter)) { from += $" AND {order[0]}.v>=1"; }
                }
                // A FULL join supplies the unmatched rows too. Classify by the
                // non-null row numbers, independently of the internal presence cells.
                string source = order.Length == 1 ? from : $"({from})";
                const string on = "t.k=a.k AND a.v>=1";
                var pairs = await Rows($"SELECT t.id,t.v,a.id,a.v FROM t FULL JOIN {source} ON {on}");
                var matched = pairs.Where(r => r[0] is int && r[2] is int).ToArray();
                var selected = matched.Where(r => (int)r[1]! != 0).ToArray();
                string where = $"{on} AND t.v<>0";
                string reason = $"seed {seed}, indexes {indexes}, memory {memory}, source {from}";

                string shape = new(order.Order().ToArray());
                if (byShape.TryGetValue(shape, out var previous)) { Sorted(pairs).ShouldBe(previous, reason); }
                else { byShape.Add(shape, Sorted(pairs)); }

                // Act and assert. Roll back after every statement, including the
                // cardinality failures, and compare both the result and the stored rows.
                await Execute("BEGIN");
                var locked = await Rows($"SELECT t.id,t.v,a.id,a.v FROM t, {from} WHERE {where} FOR UPDATE OF t");
                Sorted(locked).ShouldBe(Sorted(selected), reason);
                await Execute("ROLLBACK");
                foreach (bool returning in new[] { false, true })
                {
                    await Check($"UPDATE t SET v=a.v FROM {from} WHERE {where}", selected.Select(r =>
                        new Change((int)r[0]!, (int)r[3]!, false)), returning, "CS05068");
                    await Check($"DELETE FROM t USING {from} WHERE {where}", selected.DistinctBy(r => r[0]).Select(r =>
                        new Change((int)r[0]!, (int)r[1]!, true)), returning, null);
                }
                for (int mask = 1; mask <= 7; mask++)
                {
                    string sql = $"MERGE INTO t USING {from} ON {on}";
                    var changes = new List<Change>();
                    if ((mask & 1) != 0)
                    {
                        sql += " WHEN MATCHED AND a.v=5 THEN DO NOTHING WHEN MATCHED AND a.v>2 THEN UPDATE SET v=a.v";
                        changes.AddRange(matched.Where(r => (int)r[3]! is > 2 and not 5)
                            .Select(r => new Change((int)r[0]!, (int)r[3]!, false)));
                    }
                    if ((mask & 2) != 0)
                    {
                        sql += " WHEN NOT MATCHED AND a.v<6 THEN INSERT VALUES(100+a.id,a.k,a.v)";
                        changes.AddRange(pairs.Where(r => r[0] is null && (int)r[3]! < 6)
                            .Select(r => new Change(100 + (int)r[2]!, (int)r[3]!, false)));
                    }
                    if ((mask & 4) != 0)
                    {
                        sql += " WHEN NOT MATCHED BY SOURCE AND t.v>1 THEN DELETE";
                        changes.AddRange(pairs.Where(r => r[2] is null && (int)r[1]! > 1)
                            .Select(r => new Change((int)r[0]!, (int)r[1]!, true)));
                    }
                    await Check(sql, changes, seed % 2 == 0, "CS05036");
                }

                async Task Check(string sql, IEnumerable<Change> changes, bool returning, string? duplicate)
                {
                    if (returning) { sql += " RETURNING t.id,t.v"; }
                    string context = $"{reason}, {sql}";
                    var expected = changes.OrderBy(c => c.Id).ToArray();
                    await Execute("BEGIN");
                    try
                    {
                        if (duplicate is not null && expected.GroupBy(c => c.Id).Any(g => g.Count() > 1))
                        {
                            var error = await Should.ThrowAsync<DatabaseException>(async () => await Execute(sql), context);
                            error.Diagnostics.ShouldHaveSingleItem().Code.ShouldBe(duplicate, context);
                            (await Rows("SELECT id,v FROM t ORDER BY id")).ShouldBe(initial, context);
                            return;
                        }
                        if (returning)
                        {
                            var rows = await Rows(sql);
                            rows.OrderBy(r => r[0]).ToArray().ShouldBe(expected.Select(c => new object?[] { c.Id,c.Value }).ToArray(), context);
                        }
                        else { (await Execute(sql)).AffectedCount.ShouldBe(expected.Length, context); }
                        var stored = initial.ToDictionary(r => (int)r[0]!, r => (int)r[1]!);
                        foreach (var change in expected)
                        {
                            if (change.Delete) { stored.Remove(change.Id); }
                            else { stored[change.Id] = change.Value; }
                        }
                        (await Rows("SELECT id,v FROM t ORDER BY id")).ShouldBe(stored.OrderBy(p => p.Key)
                            .Select(p => new object?[] { p.Key,p.Value }).ToArray(), context);
                    }
                    finally { await Execute("ROLLBACK"); }
                }
            }
        }

        static object?[][] Sorted(object?[][] rows) => rows.OrderBy(r => r[0]).ThenBy(r => r[2]).ToArray();
        Task<object?[][]> Rows(string sql) => SqlTargetReadTests.RowsAsync(session, sql);
        async Task<DatabaseResult> Execute(string sql) => await session.ExecuteAsync(sql, cancellationToken: CancellationToken.None);
    }

    private readonly record struct Change(int Id, int Value, bool Delete);
}

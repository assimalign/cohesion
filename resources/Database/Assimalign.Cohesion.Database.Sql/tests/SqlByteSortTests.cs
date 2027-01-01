using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;

using Shouldly;
using Xunit;

using Assimalign.Cohesion.Database.Sql.Internal;
using Assimalign.Cohesion.Database.Sql.Tests.TestObjects;
using Assimalign.Cohesion.Database.Types;

namespace Assimalign.Cohesion.Database.Sql.Tests;

public sealed class SqlByteSortTests
{
    [Theory(DisplayName = "Cohesion Test [Sql] - Seeded composite keys agree with value sorting through pagination and spill")]
    [InlineData(false, 33412)]
    [InlineData(true, 55821)]
    public async Task ExecuteAsync_MixedKeys_ShouldAgreeWithValueSort(bool files, int seed)
    {
        // Arrange
        const int count = 3200;
        await using var query = new SqlByteSortCase(files, files ? 196608 : 1 << 26);
        await query.SeedAsync(count);
        var random = new Random(seed);
        string[] terms =
        [
            "id", "k", "n", "v", "v COLLATE case_insensitive", "v COLLATE case_accent_insensitive",
            "CAST(v AS CHAR(70))", "CAST(k AS SMALLINT)", "CAST(k AS BIGINT)", "CAST(k AS REAL)",
            "CAST(n AS DOUBLE PRECISION)", "k > 5", "DATE '2020-01-01' + k", "TIME '01:23:00'",
            "TIMESTAMP '2020-01-01 01:23:00'", "TIMESTAMPTZ '2020-01-01 01:23:00+00'",
            "INTERVAL '1 day'", "X'00FF'", "CAST('12345678-0000-0000-0000-123456789abc' AS UUID)",
            "CAST('1' AS JSONB)", "CAST('true' AS JSON)", "ARRAY[k, NULL, id%3]", "NULL", "CAST(k AS TINYINT)",
        ];
        var counts = new[] { 0, 1, 3, 32, count - 1, count, count + 9 };
        int successes = 0;
        for (int i = 0; i < 2 * terms.Length; i++)
        {
            var keys = new List<string>();
            int width = random.Next(1, 4);
            for (int j = 0; j < width; j++)
            {
                string term = terms[j == 0 ? i % terms.Length : random.Next(terms.Length)];
                keys.Add(term + (random.Next(2) == 0 ? " ASC" : " DESC")
                    + (random.Next(2) == 0 ? " NULLS FIRST" : " NULLS LAST"));
            }
            string page = i < terms.Length ? "" : $" LIMIT {counts[i % counts.Length]} OFFSET {counts[random.Next(counts.Length)]}";
            string sql = $"SELECT id,k FROM t ORDER BY {string.Join(',', keys)}{page}";

            // Act
            var expected = await query.RunAsync(sql, force: true);
            var actual = await query.RunAsync(sql);

            // Assert
            actual.Matches(expected, sql);
            if (actual.Code is null) { successes++; }
        }
        successes.ShouldBeGreaterThan(terms.Length);
    }

    [Theory(DisplayName = "Cohesion Test [Sql] - Each ordered consumer keeps projection, key and error order")]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ExecuteAsync_Consumers_ShouldKeepStableWinners(bool files)
    {
        // Arrange
        await using var query = new SqlByteSortCase(files, files ? 262144 : 1 << 26);
        await query.SeedAsync(2400);
        string[] statements =
        [
            "SELECT DISTINCT v FROM t ORDER BY v",
            "SELECT DISTINCT ON (k) id FROM t ORDER BY k,n DESC,id",
            "SELECT k,SUM(id) FROM t GROUP BY k ORDER BY SUM(id) DESC,k",
            "SELECT k,COUNT(*) FROM t WHERE id<90 GROUP BY GROUPING SETS ((k),()) ORDER BY 2,1",
            "SELECT id FROM t WHERE id<11 UNION SELECT k FROM t WHERE id<20 ORDER BY 1 DESC",
            "SELECT t.id FROM t CROSS JOIN (SELECT 1 AS one) a ORDER BY t.k,t.n",
            "SELECT id,(SELECT b.id FROM t b WHERE b.k=a.k ORDER BY b.n,b.id LIMIT 1) FROM t a WHERE id<10 ORDER BY 2",
            "SELECT id FROM t WHERE id<10 ORDER BY k FOR UPDATE",
            "SELECT id FROM t ORDER BY k LIMIT 17 OFFSET 7",
            "SELECT id FROM t ORDER BY 1/(id-id)",
            "SELECT 1/(id-id) FROM t ORDER BY CAST('invalid' AS INT)",
        ];
        foreach (string sql in statements)
        {
            // Act
            var expected = await query.RunAsync(sql, force: true);
            var actual = await query.RunAsync(sql);

            // Assert
            actual.Matches(expected, sql);
            if (sql.Contains("1/(", StringComparison.Ordinal)) { expected.Code.ShouldNotBeNull(); }
            else { expected.Code.ShouldBeNull(sql); }
            if (sql.StartsWith("SELECT DISTINCT ON", StringComparison.Ordinal))
            { actual.Rows.Count.ShouldBe(12); }
        }
    }

    [Fact(DisplayName = "Cohesion Test [Sql] - INSERT SELECT preserves the order that assigns identity values")]
    public async Task ExecuteAsync_InsertSelect_ShouldKeepInputOrder()
    {
        // Arrange
        await using var query = new SqlByteSortCase(true, 262144);
        await query.SeedAsync(500);
        foreach (string name in new[] { "a", "b" })
        { await query.Session.ExecuteAsync($"CREATE TABLE {name}(pos INT GENERATED ALWAYS AS IDENTITY,id INT)"); }

        // Act
        query.Catalog.ForceValueSortForTest = true;
        await query.Session.ExecuteAsync("INSERT INTO a(id) SELECT id FROM t ORDER BY k,v");
        query.Catalog.ForceValueSortForTest = false;
        await query.Session.ExecuteAsync("INSERT INTO b(id) SELECT id FROM t ORDER BY k,v");
        var expected = await query.RunAsync("SELECT id FROM a ORDER BY pos");
        var actual = await query.RunAsync("SELECT id FROM b ORDER BY pos");

        // Assert
        actual.Matches(expected, "insert");
        actual.Rows.Count.ShouldBe(500);
    }

    [Theory(DisplayName = "Cohesion Test [Sql] - A late mixed number or unpaired surrogate keeps the earlier comparison keys")]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Add_UnexpectedValue_ShouldResumeComparisonWithoutReplayingRows(bool malformed)
    {
        // Arrange
        await using var query = new SqlByteSortCase(false, 1 << 20);
        await query.SeedAsync(1);
        var columns = new[]
        {
            SqlByteSortCase.Key(DatabaseType.Int32, slot: -1),
            SqlByteSortCase.Key(DatabaseType.String, slot: -1),
        };
        var metrics = new SqlStatementMetrics();
        using var collector = new SqlRowCollector(columns, null, null, null, default, metrics, 1 << 20, catalog: query.Catalog);
        object?[][] inputs = [[2, "b"], [2, "a"], [3, "c"], malformed ? [1, "\ud800"] : [1.5m, "z"]];

        // Act
        for (int i = 0; i < inputs.Length; i++)
        {
            var keys = collector.Keys();
            inputs[i].CopyTo(keys, 0);
            collector.Add([i], keys);
        }
        var rows = collector.Finish();

        // Assert
        rows.Select(row => (int)row[0]!).ShouldBe([3, 1, 0, 2]);
        metrics.HashMemoryBytes.ShouldBe(0);
    }

    [Theory(DisplayName = "Cohesion Test [Sql] - An unexpected value after the bound keeps the earliest ties in memory and in files")]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Add_UnexpectedValueAfterTheBound_ShouldKeepTheEarliestTies(bool files)
    {
        // Arrange. Each block of ties replaces an earlier one, until a fraction ends the byte comparison.
        const int bound = 1700, count = 4000, odd = 3001;
        int grant = files ? 196608 : 1 << 20;
        await using var query = new SqlByteSortCase(files, grant);
        await query.SeedAsync(1);
        var metrics = new SqlStatementMetrics();
        using var collector = new SqlRowCollector([SqlByteSortCase.Key(DatabaseType.Int32, slot: -1)], null,
            new SqlRowCount(null, "LIMIT", null, bound), null, default, metrics, grant, catalog: query.Catalog);

        // Act
        for (int i = 0; i < count; i++)
        {
            collector.HasSpilled.ShouldBe(files && i > odd);
            var keys = collector.Keys();
            keys[0] = i == odd ? Value(i) : (object)(int)Value(i);
            collector.Add([i], keys, query.Session);
        }
        var rows = new List<int>();
        if (files)
        {
            await using var result = collector.TakeSpilled([], 0, bound);
            await foreach (var row in result.GetRowsAsync()) { rows.Add(row.GetInt32(0)); }
        }
        else { rows.AddRange(collector.Finish().Select(row => (int)row[0]!)); }

        // Assert
        rows.ShouldBe(Enumerable.Range(0, count).OrderBy(Value).Take(bound));
        metrics.HashMemoryBytes.ShouldBe(0);
        query.AssertClean();

        static decimal Value(int i) => (count - i) / 97 - (i == odd ? 0.5m : 0);
    }
}

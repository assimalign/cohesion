using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading.Tasks;

using Shouldly;
using Xunit;

using Assimalign.Cohesion.Database.Execution;
using Assimalign.Cohesion.Database.Sql.Internal;
using Assimalign.Cohesion.Testing;

namespace Assimalign.Cohesion.Database.Sql.Tests;

[Collection(nameof(SqlDatabaseEventSourceCollection))]
public sealed partial class SqlWindowInputTests : IDisposable
{
    private readonly string _root = Path.Combine(Path.GetTempPath(), "window-input-" + Guid.NewGuid().ToString("N"));
    private const string count = "(SELECT COUNT(*) FROM l WHERE l.o_id=o.id)";
    private const string rank = "RANK() OVER(ORDER BY o.c)";
    private const string derived = "SELECT v.q,RANK() OVER(ORDER BY v.q) FROM ";

    public void Dispose()
    {
        if (Directory.Exists(_root)) { Directory.Delete(_root, true); }
    }

    private async Task<SqlDatabaseEngine> CreateAsync(long budget, bool files, long? fileQuota = null)
    {
        var builder = SqlDatabaseEngine.CreateBuilder("window-input");
        builder.Options.StatementMemoryBudget = budget;
        builder.Options.StatementTempSpaceQuota = fileQuota;
        if (files) { builder.Options.TempDirectory = _root; }
        return await builder.BuildAsync();
    }

    private static async Task SeedAsync(SqlDatabaseSession session)
    {
        await session.ExecuteAsync("CREATE TABLE o(id INT,c INT)");
        await session.ExecuteAsync("CREATE TABLE l(o_id INT,q INT)");
        await session.ExecuteAsync("INSERT INTO o VALUES " +
            string.Join(',', Enumerable.Range(0, 256).Select(i => $"({i},{i % 7})")));
        for (int i = 0; i < 32; i++)
        {
            await session.ExecuteAsync("INSERT INTO l VALUES " +
                string.Join(',', Enumerable.Range(0, 256).Select(k => $"({k},{(i + k) % 17})")));
        }
        await session.ExecuteAsync("CREATE INDEX by_order ON l(o_id)");
        await session.ExecuteAsync("CREATE FUNCTION observed(p INT) RETURNS INT VOLATILE RETURN p");
        await session.ExecuteAsync("CREATE VIEW line_counts AS SELECT q,COUNT(*) AS n FROM l GROUP BY q");
        await session.ExecuteAsync("CREATE FUNCTION line_count(p INT) RETURNS BIGINT STABLE " +
            "RETURN (SELECT COUNT(*) FROM l WHERE l.o_id=p)");
    }

    private static readonly string[] _queries =
    [
        $"SELECT {rank} FROM o WHERE {count}>50",
        $"SELECT o.id,RANK() OVER(ORDER BY {count}) FROM o",
        $"SELECT o.id,{count},{rank} FROM o",
        "SELECT RANK() OVER(ORDER BY v.n) FROM o CROSS JOIN LATERAL " +
            "(SELECT COUNT(*) AS n FROM l WHERE l.o_id=o.id) v",
        "SELECT v.q,RANK() OVER(ORDER BY v.n) FROM (SELECT q,COUNT(*) AS n FROM l GROUP BY q) v",
        derived + "(SELECT DISTINCT l.q FROM l) v",
        $"SELECT {rank} FROM o WHERE EXISTS(SELECT 1 FROM l WHERE l.o_id=o.id)",
        $"SELECT {rank} FROM o WHERE EXISTS(SELECT COUNT(*) FROM l WHERE l.o_id=o.id HAVING COUNT(*)>50)",
        $"SELECT {rank} FROM o WHERE o.c IN(SELECT q FROM l WHERE l.o_id=o.id)",
        $"SELECT {rank} FROM o WHERE o.c <= ALL(SELECT q FROM l WHERE l.o_id=o.id)",
        $"SELECT {rank} FROM o WHERE CARDINALITY(ARRAY(SELECT q FROM l WHERE l.o_id=o.id))=32",
        $"SELECT {rank} FROM o WHERE (SELECT q FROM l WHERE l.o_id=o.id ORDER BY q LIMIT 1)=0",
        $"SELECT {rank} FROM o WHERE (SELECT COUNT(*) OVER() FROM l WHERE l.o_id=o.id LIMIT 1)=32",
        $"SELECT {rank} FROM o WHERE (SELECT MIN(q) FROM l WHERE l.o_id=o.id GROUP BY o_id ORDER BY MIN(q) LIMIT 1)=0",
        $"SELECT {rank} FROM o WHERE (SELECT MAX(n) FROM (SELECT COUNT(*) OVER() AS n FROM l WHERE l.o_id=o.id) w)=32",
        "WITH v AS (SELECT id,c FROM o) SELECT RANK() OVER(ORDER BY v.c) FROM v " +
            "WHERE (SELECT COUNT(*) FROM l WHERE l.o_id=v.id)>0",
        derived + "(SELECT q FROM l WHERE o_id<32 UNION SELECT q FROM l WHERE o_id>=32 AND o_id<64) v",
        "WITH v AS (SELECT q,COUNT(*) AS n FROM l GROUP BY q) " + derived + "v",
        derived + "line_counts v",
        $"SELECT {rank} FROM o WHERE line_count(o.id)>0",
        "SELECT q,RANK() OVER(ORDER BY COUNT(*)) FROM l GROUP BY q",
        "SELECT q,RANK() OVER(ORDER BY COUNT(DISTINCT o_id%4)) FROM l GROUP BY q",
        derived + "(SELECT DISTINCT ON(q) q FROM l WHERE o_id<32 ORDER BY q) v",
        $"SELECT COUNT({count}) FILTER(WHERE {count}>0) OVER(PARTITION BY o.c) FROM o",
        $"SELECT RANK() OVER(PARTITION BY {count} ORDER BY o.id) FROM o",
        "SELECT q,COUNT(*),RANK() OVER(ORDER BY q) FROM l WHERE o_id<32 GROUP BY GROUPING SETS ((q),())",
        "SELECT q,SUM(observed(o_id)),RANK() OVER(ORDER BY q) FROM l WHERE o_id<32 GROUP BY q",
        "SELECT q,SUM((SELECT 1)),RANK() OVER(ORDER BY q) FROM l WHERE o_id<32 GROUP BY q",
        derived + "(SELECT DISTINCT ON(q) q FROM (SELECT q,COUNT(*) AS n FROM l GROUP BY q) g ORDER BY q) v",
        "SELECT RANK() OVER(ORDER BY o.id) FROM o WHERE " +
            "(SELECT COUNT(*) FROM (SELECT DISTINCT q FROM l WHERE l.o_id=o.id) d)>0",
        "SELECT COUNT(*) FILTER(WHERE o.c IN (SELECT q FROM l WHERE l.o_id=o.id)) OVER() FROM o",
        "SELECT LAG(CARDINALITY(ARRAY(SELECT q FROM l WHERE l.o_id=o.id))) OVER(ORDER BY id) FROM o",
    ];

    public static IEnumerable<object[]> Inputs()
    {
        foreach (string sql in _queries)
        {
            yield return [sql, false];
            yield return [sql, true];
        }
    }

    [Theory(DisplayName = "Cohesion Test [Sql] - Inner queries leave only completed rows and values at a window")]
    [MemberData(nameof(Inputs))]
    public async Task ExecuteAsync_SmallWindow_ShouldMatchLargeGrant(string sql, bool files)
    {
        // Arrange
        await using var reference = await CreateAsync(64L << 20, false);
        await using var limited = await CreateAsync(262144, files);
        await using var large = await (await reference.CreateDatabaseAsync("db")).CreateSessionAsync();
        await using var small = await (await limited.CreateDatabaseAsync("db")).CreateSessionAsync();
        await SeedAsync(large);
        await SeedAsync(small);

        // Act
        _output.WriteLine(sql);
        var expected = await ReadAsync(large, sql);
        var actual = await ReadAsync(small, sql);

        // Assert each row in encounter order, including duplicates.
        actual.Count.ShouldBe(expected.Count, sql);
        for (int i = 0; i < actual.Count; i++) { actual[i].ShouldBe(expected[i], sql); }
    }

    private static async Task<List<object?[]>> ReadAsync(SqlDatabaseSession session, string sql)
    {
        var rows = await SqlWindowRangeGroupsTests.RowsAsync(session, sql);
        var metrics = session.LastStatementMetrics.ShouldNotBeNull();
        metrics.HashMemoryBytes.ShouldBe(0, sql);
        metrics.PlainSelectMemoryBytes.ShouldBe(0, sql);
        return rows;
    }
}

using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;

using Shouldly;
using Xunit;

using Assimalign.Cohesion.Database.Execution;
using Assimalign.Cohesion.Database.Transactions;

namespace Assimalign.Cohesion.Database.Sql.Tests;

/// <summary>
/// Checks where a query stops by counting reads, candidate pairs and calls to volatile functions.
/// </summary>
public sealed class SqlQueryLimitTests
{
    private const string pair = "SELECT a.id,b.t FROM a JOIN b ON a.k=b.id";
    private const string left = "SELECT a.id,b.t FROM a LEFT JOIN b ON a.k=b.id";
    private const string three = "SELECT a.id,b.t,c.t FROM a JOIN b ON a.k=b.id JOIN a AS c ON c.id=b.k";
    private const string union = pair + " UNION ALL SELECT id,t FROM b";

    [Theory(DisplayName = "Cohesion Test [Sql] - LIMIT stops at the last requested row in plan order")]
    [InlineData("SELECT id,t FROM a LIMIT 10", 10, 0)]
    [InlineData(pair + " LIMIT 10", 20, 10)]
    [InlineData("SELECT a.id,b.t FROM a CROSS JOIN b WHERE a.id<=300 LIMIT 10", 11, 10)]
    [InlineData("SELECT a.id,b.t FROM a JOIN LATERAL (SELECT t FROM b WHERE b.k=a.k) AS b ON TRUE LIMIT 10", 20, 10)]
    [InlineData("SELECT a.id,d.y FROM a JOIN LATERAL (SELECT t FROM b WHERE b.k=a.k) AS x ON TRUE " +
        "JOIN LATERAL (SELECT x.t AS y) AS d ON TRUE LIMIT 10", 20, 20)]
    [InlineData("SELECT DISTINCT a.v,b.v FROM a JOIN b ON a.k=b.id LIMIT 10", 219, 19)]
    [InlineData("SELECT DISTINCT v FROM a LIMIT 10", 19, 0)]
    [InlineData("SELECT DISTINCT v FROM a LIMIT 10 OFFSET 3", 25, 0)]
    [InlineData("SELECT id FROM a UNION ALL SELECT id FROM b LIMIT 10", 10, 0)]
    [InlineData("(SELECT id FROM a LIMIT 3) UNION ALL SELECT id FROM b LIMIT 10 OFFSET 2", 12, 0)]
    [InlineData("(SELECT id FROM a LIMIT 90 OFFSET 1) UNION ALL SELECT id FROM b LIMIT 10", 11, 0)]
    [InlineData("SELECT DISTINCT id IN (SELECT id FROM b) FROM a LIMIT 1", 201, 0, 1)]
    [InlineData(left + " LIMIT 10", 20, 10)]
    [InlineData("SELECT a.id,b.t FROM a RIGHT JOIN b ON a.k=b.id LIMIT 10", 210, 10)]
    [InlineData("SELECT a.id,b.t FROM a FULL JOIN b ON a.k=b.id LIMIT 10", 210, 10)]
    [InlineData("SELECT a.id,b.t FROM (a JOIN b ON a.k=b.id) LIMIT 10", 20, 10)]
    [InlineData(three + " LIMIT 10", 30, 20)]
    [InlineData(pair + " LIMIT 10 OFFSET 5", 30, 15)]
    [InlineData("SELECT a.id,(SELECT c.t FROM b c WHERE c.id=a.id) FROM a JOIN b ON a.k=b.id LIMIT 10", 30, 10)]
    [InlineData(pair + " WHERE (SELECT c.t FROM b c WHERE c.id=a.id)>5 LIMIT 10", 45, 15)]
    [InlineData("SELECT DISTINCT a.v,(SELECT c.v FROM b c WHERE c.id=a.id) FROM a LIMIT 10", 38, 0)]
    [InlineData("SELECT DISTINCT a.v,(SELECT c.v FROM b c WHERE c.id=a.id) FROM a JOIN b ON a.k=b.id LIMIT 10", 238, 19)]
    public async Task ExecuteAsync_LimitedQuery_ShouldCloseInputs(string sql, long reads, long pairs, int count = 10)
    {
        // Arrange
        await using var engine = SqlDatabaseEngine.Create("limit", new());
        await using var session = await SeedAsync(engine);

        // Act
        var rows = await ReadAsync(session, sql);

        // Assert. Each v occurs twice. A hash needs all 200 build rows before its first probe.
        rows.Count.ShouldBe(count);
        var metrics = session.LastStatementMetrics.ShouldNotBeNull();
        metrics.RecordsExamined.ShouldBe(reads);
        metrics.JoinCandidatePairs.ShouldBe(pairs);
        metrics.HashMemoryBytes.ShouldBe(0);
        metrics.PlainSelectMemoryBytes.ShouldBe(0);
    }

    [Theory(DisplayName = "Cohesion Test [Sql] - An unordered join prices the requested rows before choosing its probes")]
    [InlineData(pair, 1)]
    [InlineData(left, 1)]
    [InlineData("SELECT a.id,b.t FROM a CROSS JOIN b WHERE a.k=b.id", 1)]
    [InlineData(three, 2)]
    [InlineData(union, 1)]
    public async Task ExecuteAsync_SmallPage_ShouldProbeInsteadOfBuilding(string sql, int steps)
    {
        // Arrange
        await using var engine = SqlDatabaseEngine.Create("limit-search", new());
        await using var session = await SeedAsync(engine);

        // Act / Assert
        await ReadAsync(session, sql);
        session.LastStatementMetrics!.JoinAccessPaths.ShouldBe(Enumerable.Repeat("join-hash", steps));
        await ReadAsync(session, sql + " LIMIT 10");
        var paths = session.LastStatementMetrics!.JoinAccessPaths.ShouldNotBeNull();
        paths.Count.ShouldBe(steps);
        paths.ShouldAllBe(path => path.StartsWith("join-seek:", StringComparison.Ordinal));
    }

    [Fact(DisplayName = "Cohesion Test [Sql] - A selective filter raises the share unless LEFT preserves the missing rows")]
    public async Task ExecuteAsync_FilteredInner_ShouldPriceThePreservedRows()
    {
        // Arrange
        await using var engine = SqlDatabaseEngine.Create("limit-filter", new());
        await using var session = await SeedAsync(engine);

        // Act / Assert
        (await ReadAsync(session, pair + " WHERE b.v=7 LIMIT 10")).Count.ShouldBe(2);
        session.LastStatementMetrics!.JoinAccessPaths.ShouldBe(["join-hash"]);
        (await ReadAsync(session, left + " AND b.v=7 LIMIT 10")).Count.ShouldBe(10);
        session.LastStatementMetrics!.JoinAccessPaths.ShouldHaveSingleItem().ShouldStartWith("join-seek:");
    }

    [Fact(DisplayName = "Cohesion Test [Sql] - A cache hit costs the new LIMIT and OFFSET parameters")]
    public async Task ExecuteAsync_CachedCounts_ShouldChooseAgain()
    {
        // Arrange
        await using var engine = SqlDatabaseEngine.Create("limit-cache", new());
        await using var session = await SeedAsync(engine);
        var hits = new List<bool>();
        session.Database.PlanCache.Planned = (_, hit) => hits.Add(hit);

        // Act / Assert
        foreach (var (take, skip) in new[] { (1, 0), (200, 0), (1, 0), (1, 199), (1, 0) })
        {
            var values = new Dictionary<string, object?> { ["take"] = take, ["skip"] = skip };
            var rows = await ReadAsync(session, pair + " LIMIT @take OFFSET @skip", values);
            rows.Count.ShouldBe(take);
            string method = session.LastStatementMetrics!.JoinAccessPaths.ShouldHaveSingleItem();
            if (take + skip == 1) { method.ShouldStartWith("join-seek:"); }
            else { method.ShouldBe("join-hash"); }
        }
        hits.ShouldBe([false, true, true, true, true]);
    }

    [Theory(DisplayName = "Cohesion Test [Sql] - LIMIT zero opens no relation and evaluates no row expression")]
    [InlineData(pair + " LIMIT 0")]
    [InlineData("SELECT DISTINCT 1/(id-1),nextval('s') FROM a WHERE 1/(id-1)>0 LIMIT 0")]
    [InlineData("SELECT nextval('s') FROM a ORDER BY 1/(id-1) LIMIT 0")]
    [InlineData("SELECT 1/(id-1),COUNT(*) FROM a GROUP BY id LIMIT 0")]
    [InlineData("SELECT SUM(1/(id-1)) OVER() FROM a LIMIT 0")]
    [InlineData("WITH RECURSIVE r(n) AS (SELECT 1 UNION ALL SELECT n+1 FROM r WHERE n<3) SELECT SUM(1/(n-1)) FROM r LIMIT 0")]
    [InlineData("SELECT * FROM (SELECT 1/(id-1) AS x FROM a) d LIMIT 0")]
    [InlineData("WITH d AS (SELECT 1/(id-1) AS x FROM a) SELECT x FROM d LIMIT @zero")]
    [InlineData("SELECT (SELECT 1/(id-1) FROM a) LIMIT 0")]
    [InlineData("SELECT (SELECT 1/(id-1) FROM a) LIMIT (SELECT 0)")]
    [InlineData("SELECT DISTINCT ON (id) id,1/(id-1) FROM a ORDER BY id LIMIT 0")]
    [InlineData("WITH d AS (SELECT 1/(id-1) AS x FROM a) SELECT x FROM d LIMIT 0")]
    [InlineData("WITH d AS (SELECT 1/(id-1) AS x FROM a) SELECT x FROM d LIMIT 0 OFFSET (SELECT 1)")]
    [InlineData("SELECT 1/(id-1) FROM a UNION ALL SELECT id FROM b LIMIT 0")]
    public async Task ExecuteAsync_ZeroCount_ShouldSkipInput(string sql)
    {
        // Arrange
        await using var engine = SqlDatabaseEngine.Create("limit-zero", new());
        await using var session = await SeedAsync(engine);

        // Act
        var rows = await ReadAsync(session, sql, new Dictionary<string, object?> { ["zero"] = 0 });

        // Assert
        rows.ShouldBeEmpty();
        session.LastStatementMetrics!.RecordsExamined.ShouldBe(0);
        session.LastStatementMetrics.JoinCandidatePairs.ShouldBe(0);
        (await ReadAsync(session, "SELECT nextval('s')")).ShouldBe([1L]);
    }

    [Fact(DisplayName = "Cohesion Test [Sql] - LIMIT zero validates OFFSET before any locking intent")]
    public async Task ExecuteAsync_ZeroCount_ShouldCheckOffsetWithoutLocking()
    {
        // Arrange
        await using var engine = SqlDatabaseEngine.Create("limit-lock", new());
        await using var session = await SeedAsync(engine);
        await using var transaction = await session.BeginTransactionAsync(CancellationToken.None);
        var locks = session.Database.Coordinator.LockManager;
        var probe = new TransactionSequence(ulong.MaxValue - 2);
        session.Database.Catalog.TryGetTable("dbo", "a", out var table).ShouldBeTrue();
        try
        {
            // Act / Assert
            (await ReadAsync(session, "SELECT id FROM a LIMIT 0 FOR UPDATE")).ShouldBeEmpty();
            locks.TryAcquire(probe, LockResource.Object(table.ObjectId), LockMode.Exclusive).ShouldBeTrue();
            var error = await Should.ThrowAsync<DatabaseException>(() => ReadAsync(session, "SELECT id FROM a LIMIT 0 OFFSET -1"));
            error.Diagnostics.ShouldContain(d => d.Code == "CS02018");
        }
        finally { locks.ReleaseAll(probe); }
    }

    [Theory(DisplayName = "Cohesion Test [Sql] - Only reached rows can fail and the first failure stops the reader")]
    [InlineData("SELECT 8/(a.id-@bad) FROM a JOIN b ON a.k=b.id WHERE nextval('s')>0 LIMIT 2")]
    [InlineData("SELECT 8/(a.id-@bad),JSON_VALUE('{\"k\":1}', '$.k' RETURNING INT) FROM a JOIN b ON a.k=b.id WHERE nextval('s')>0 LIMIT 2")]
    [InlineData("SELECT DISTINCT 8/(id-@bad) FROM a WHERE nextval('s')>0 LIMIT 2")]
    [InlineData("SELECT DISTINCT 8/(id-@bad),JSON_VALUE('{\"k\":1}', '$.k' RETURNING INT) FROM a WHERE nextval('s')>0 LIMIT 2")]
    [InlineData("SELECT 0 UNION ALL SELECT 8/(id-@bad) FROM a WHERE nextval('s')>0 LIMIT 3")]
    [InlineData("SELECT (SELECT 8/(id-@bad) FROM a WHERE nextval('s')>0)")]
    [InlineData("SELECT (SELECT 8/(a.id-@bad) FROM a JOIN b ON a.k=b.id WHERE nextval('s')>0)")]
    public async Task ExecuteAsync_FailureAtBoundary_ShouldEndAtFirstError(string sql)
    {
        // Arrange
        await using var engine = SqlDatabaseEngine.Create("limit-error", new());
        await using var session = await SeedAsync(engine);

        // Act / Assert. The scalar's second output is itself a cardinality error.
        var values = new Dictionary<string, object?> { ["bad"] = 3 };
        if (sql.StartsWith("SELECT (", StringComparison.Ordinal))
        {
            var error = await Should.ThrowAsync<DatabaseException>(() => ReadAsync(session, sql, values));
            error.Diagnostics.ShouldContain(d => d.Code == "CS02046");
        }
        else { (await ReadAsync(session, sql, values)).Count.ShouldBe(sql.StartsWith("SELECT 0", StringComparison.Ordinal) ? 3 : 2); }
        (await ReadAsync(session, "SELECT nextval('s')")).ShouldBe([3L]);
        values["bad"] = 1;
        var first = await Should.ThrowAsync<DatabaseException>(() => ReadAsync(session, sql, values));
        first.Diagnostics.ShouldContain(d => d.Code == "CS02001");
        (await ReadAsync(session, "SELECT nextval('s')")).ShouldBe([5L]);
    }

    [Theory(DisplayName = "Cohesion Test [Sql] - A filled UNION skips later operands")]
    [InlineData("SELECT 1 UNION ALL SELECT 1/0 LIMIT 1")]
    [InlineData("SELECT 1 UNION SELECT 1 UNION SELECT 2 UNION SELECT 1/0 LIMIT 1 OFFSET 1")]
    public async Task ExecuteAsync_FullUnion_ShouldSkipOperand(string sql)
    {
        // Arrange
        await using var engine = SqlDatabaseEngine.Create("limit-operands", new());
        await using var session = await SeedAsync(engine);

        // Act / Assert
        (await ReadAsync(session, sql)).ShouldBe([sql.Contains("ALL", StringComparison.Ordinal) ? 1 : 2]);
    }

    [Fact(DisplayName = "Cohesion Test [Sql] - The first pair calls nextval in WHERE and then in the output")]
    public async Task ExecuteAsync_LimitedSequence_ShouldDrawTwice()
    {
        // Arrange
        await using var engine = SqlDatabaseEngine.Create("limit-sequence", new());
        await using var session = await SeedAsync(engine);
        await session.ExecuteAsync("CREATE TABLE t(id INT)", cancellationToken: CancellationToken.None);
        await session.ExecuteAsync("INSERT INTO t VALUES (1),(2)", cancellationToken: CancellationToken.None);

        // Act
        var rows = await ReadAsync(session, "SELECT nextval('s') FROM t a CROSS JOIN t b WHERE nextval('s') > 0 LIMIT 1");

        // Assert
        rows.ShouldBe([2L]);
        session.LastStatementMetrics!.JoinCandidatePairs.ShouldBe(1);
        (await ReadAsync(session, "SELECT nextval('s')")).ShouldBe([3L]);
    }

    [Fact(DisplayName = "Cohesion Test [Sql] - A staged join counts only pairs that passed WHERE")]
    public async Task ExecuteAsync_StagedPage_ShouldCountMatches()
    {
        // Arrange
        await using var engine = SqlDatabaseEngine.Create("limit-stage", new());
        await using var session = await SeedAsync(engine);
        session.Database.Definitions.ForceSelectRetentionBasePath = true;

        // Act
        var rows = await ReadAsync(session, pair + " WHERE nextval('s')>5 LIMIT 2 OFFSET 1");

        // Assert
        rows.Count.ShouldBe(2);
        session.LastStatementMetrics!.JoinCandidatePairs.ShouldBe(8);
        (await ReadAsync(session, "SELECT nextval('s')")).ShouldBe([9L]);
    }

    [Theory(DisplayName = "Cohesion Test [Sql] - ANALYZE counts each opened input of a limited query")]
    [InlineData(pair + " LIMIT 10", 10, 10)]
    [InlineData("(SELECT id FROM a LIMIT 3) UNION ALL SELECT id FROM b LIMIT 10", 3, 7)]
    public async Task ExecuteAsync_AnalyzePage_ShouldReportReads(string sql, long first, long second)
    {
        // Arrange
        await using var engine = SqlDatabaseEngine.Create("limit-analysis", new());
        await using var session = await SeedAsync(engine);
        var reads = new List<object?>();

        // Act
        await using var result = (DatabaseResultSet)await session.ExecuteAsync("EXPLAIN ANALYZE " + sql,
            cancellationToken: CancellationToken.None);
        await foreach (var row in result.GetRowsAsync(CancellationToken.None))
        {
            if (row.GetValue(2) is "TableScan" or "IndexSeek" or "IndexOnlyScan") { reads.Add(row.GetValue(7)); }
        }

        // Assert
        reads.ShouldBe([first, second]);
    }

    private static async Task<SqlDatabaseSession> SeedAsync(SqlDatabaseEngine engine)
    {
        var database = await engine.CreateDatabaseAsync("db", CancellationToken.None);
        var session = await database.CreateSessionAsync(CancellationToken.None);
        foreach (string table in new[] { "a", "b" })
        {
            await session.ExecuteAsync($"CREATE TABLE {table}(id INT PRIMARY KEY,k INT,v INT,t INT)", cancellationToken: CancellationToken.None);
            await session.ExecuteAsync($"INSERT INTO {table} SELECT n,n,(n+1)/2,n FROM generate_series(1,200) AS g(n)", cancellationToken: CancellationToken.None);
        }
        await session.ExecuteAsync("CREATE INDEX bk ON b(k)", cancellationToken: CancellationToken.None);
        await session.ExecuteAsync("CREATE SEQUENCE s", cancellationToken: CancellationToken.None);
        return session;
    }

    private static async Task<List<object?>> ReadAsync(SqlDatabaseSession session, string sql,
        IReadOnlyDictionary<string, object?>? parameters = null)
    {
        await using var result = (DatabaseResultSet)await session.ExecuteAsync(sql, parameters, CancellationToken.None);
        var rows = new List<object?>();
        await foreach (var row in result.GetRowsAsync(CancellationToken.None)) { rows.Add(row.GetValue(0)); }
        return rows;
    }
}

using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;

using Shouldly;
using Xunit;

using Assimalign.Cohesion.Database.Execution;
using Assimalign.Cohesion.Database.Sql.Internal;
using Assimalign.Cohesion.Database.Types;

namespace Assimalign.Cohesion.Database.Sql.Tests;

[Collection(nameof(SqlDatabaseEventSourceCollection))]
public sealed partial class SqlPlanCacheTests
{
    private sealed record Outcome(DatabaseResultStatus Status, long Affected,
        (string Name, int Ordinal, DatabaseType Type, int? Length, bool Nullable)[] Columns,
        List<object?[]> Rows, string?[] Codes)
    {
        internal void Compare(Outcome expected)
        {
            Status.ShouldBe(expected.Status);
            Affected.ShouldBe(expected.Affected);
            Columns.ShouldBe(expected.Columns);
            Rows.Count.ShouldBe(expected.Rows.Count);
            for (int i = 0; i < Rows.Count; i++) { Rows[i].ShouldBe(expected.Rows[i]); }
            Codes.ShouldBe(expected.Codes);
        }
    }

    private static async Task<Outcome> ReadAsync(SqlDatabaseSession session, string sql,
        IReadOnlyDictionary<string, object?>? parameters = null, CancellationToken token = default)
    {
        try
        {
            var result = await session.ExecuteAsync(sql, parameters, token);
            var rows = new List<object?[]>();
            if (result is DatabaseResultSet set)
            {
                await using (set)
                {
                    await foreach (var row in set.GetRowsAsync(token))
                    {
                        rows.Add(Enumerable.Range(0, set.Columns.Count).Select(i => row.IsNull(i) ? null : row.GetValue(i)).ToArray());
                    }
                    return new(result.Status, result.AffectedCount,
                        set.Columns.Select(c => (c.Name, c.Ordinal, c.Type, c.MaxLength, c.IsNullable)).ToArray(),
                        rows, result.Diagnostics.Select(d => d.Code).ToArray());
                }
            }
            return new(result.Status, result.AffectedCount, [], rows, result.Diagnostics.Select(d => d.Code).ToArray());
        }
        catch (DatabaseException exception)
        {
            return new(DatabaseResultStatus.Error, 0, [], [], exception.Diagnostics.Select(d => d.Code).ToArray());
        }
    }

    private static async Task<Outcome> ReferenceAsync(SqlDatabaseSession session, string sql,
        IReadOnlyDictionary<string, object?>? parameters = null)
    {
        session.Database.PlanCache.Disabled = true;
        try { return await ReadAsync(session, sql, parameters); }
        finally { session.Database.PlanCache.Disabled = false; }
    }

    private static async Task ExecuteAsync(SqlDatabaseSession session, params string[] commands)
    {
        foreach (string sql in commands)
        {
            var result = await session.ExecuteAsync(sql, cancellationToken: CancellationToken.None);
            result.Status.ShouldBe(DatabaseResultStatus.Success, sql);
        }
    }

    private static async Task WarmAsync(SqlDatabaseSession session, string sql, IReadOnlyDictionary<string, object?>? parameters = null)
    {
        var hits = new List<bool>();
        session.Database.PlanCache.Planned = (_, hit) => hits.Add(hit);
        try
        {
            var cold = await ReadAsync(session, sql, parameters);
            cold.Status.ShouldBe(DatabaseResultStatus.Success, sql);
            (await ReadAsync(session, sql, parameters)).Compare(cold);
            hits.ShouldBe([false, true], sql);
        }
        finally { session.Database.PlanCache.Planned = null; }
    }

    // Exercise the same joins, generated expressions, function declarations and
    // idempotent writes as the individual execution suites. The DML updates the
    // existing value, so all three executions start with the same logical rows.
    [Theory(DisplayName = "Cohesion Test [Sql] - Cached and uncached SQL have identical metadata, rows, counts and codes (#1780)")]
    [InlineData("SELECT * FROM t WHERE id=1", true)]
    [InlineData("SELECT id FROM t WHERE id>0 ORDER BY id", true)]
    [InlineData("SELECT a.id,b.v FROM t a JOIN t b ON a.id=b.id ORDER BY a.id", true)]
    [InlineData("SELECT a.id,b.id,c.id FROM t a,t b,t c WHERE a.id=b.id AND b.id=c.id ORDER BY a.id", true)]
    [InlineData("SELECT DISTINCT v FROM t ORDER BY v", true)]
    [InlineData("SELECT a.id,b.id FROM t a LEFT JOIN t b ON a.id=b.id ORDER BY a.id", true)]
    [InlineData("SELECT id FROM t WHERE id IN (SELECT v FROM t) ORDER BY id")]
    [InlineData("SELECT id FROM t a WHERE EXISTS (SELECT 1 FROM t b WHERE b.v=a.id) ORDER BY id")]
    [InlineData("WITH u AS (SELECT id FROM t) SELECT id FROM u ORDER BY id")]
    [InlineData("SELECT id FROM t UNION SELECT v FROM t ORDER BY 1")]
    [InlineData("SELECT id,ROW_NUMBER() OVER(ORDER BY id) FROM t ORDER BY id", true)]
    [InlineData("SELECT v,COUNT(*) OVER (PARTITION BY GROUPING(v)) FROM t GROUP BY v ORDER BY v")]
    [InlineData("SELECT COUNT(*) FILTER (WHERE SUM(id)>1) OVER () FROM t GROUP BY v", false, true)]
    [InlineData("SELECT v,COUNT(*) FROM t GROUP BY GROUPING SETS ((v),()) ORDER BY v")]
    [InlineData("SELECT * FROM visible_rows ORDER BY id")]
    [InlineData("SELECT advance(id) FROM t ORDER BY id")]
    [InlineData("SELECT n FROM expand_rows(1)")]
    [InlineData("SELECT * FROM generated_values", true)]
    [InlineData("SELECT * FROM virtual_values", true)]
    [InlineData("SELECT id FROM t ORDER BY id LIMIT 1 OFFSET 1", true)]
    [InlineData("SELECT v,COUNT(*) FROM t GROUP BY v HAVING SUM(id)>1 ORDER BY v", true)]
    [InlineData("SELECT ABS(v-2),id+1 FROM t WHERE ABS(id)>1 ORDER BY id", true)]
    [InlineData("SELECT id FROM t WHERE id=1 FOR UPDATE")]
    [InlineData("MERGE INTO t USING (SELECT 1 AS id,2 AS n) s ON t.id=s.id WHEN MATCHED THEN UPDATE SET v=s.n RETURNING t.id,t.v")]
    [InlineData("INSERT INTO t VALUES (1,2) ON CONFLICT (id) DO UPDATE SET v=EXCLUDED.v RETURNING id,v")]
    [InlineData("EXPLAIN SELECT * FROM t WHERE id=1")]
    [InlineData("SELECT missing FROM t", false, true)]
    [InlineData("SELECT @missing FROM t", false, true)]
    public async Task ExecuteAsync_Corpus_ShouldMatchFreshPlanning(string sql, bool admitted = false, bool fails = false)
    {
        // Arrange
        await using var engine = SqlDatabaseEngine.Create("cache-differential", new());
        var database = await engine.CreateDatabaseAsync("db", CancellationToken.None);
        await using var session = await database.CreateSessionAsync(CancellationToken.None);
        await ExecuteAsync(session, "CREATE TABLE t(id INT PRIMARY KEY, v INT)", "INSERT INTO t VALUES (1,2),(2,2),(3,1)",
            "CREATE VIEW visible_rows AS SELECT id FROM t WHERE v=2",
            "CREATE FUNCTION advance(p INT) RETURNS INT RETURN p+1",
            "CREATE FUNCTION expand_rows(p INT) RETURNS TABLE(n INT) LANGUAGE SQL STABLE BEGIN ATOMIC SELECT p; END",
            "CREATE TABLE generated_values(n INT,g INT GENERATED ALWAYS AS (n+1) STORED)",
            "CREATE TABLE virtual_values(n INT,g INT GENERATED ALWAYS AS (n+1) VIRTUAL)",
            "INSERT INTO generated_values(n) VALUES (5)", "INSERT INTO virtual_values(n) VALUES (6)");
        var hits = 0;
        database.PlanCache.Planned = (_, hit) => { if (hit) { hits++; } };

        // Act
        var first = await ReadAsync(session, sql);
        var second = await ReadAsync(session, sql);
        var reference = await ReferenceAsync(session, sql);

        // Assert
        reference.Status.ShouldBe(fails ? DatabaseResultStatus.Error : DatabaseResultStatus.Success, sql);
        if (fails) { reference.Codes.ShouldNotBeEmpty(); }
        first.Compare(reference);
        second.Compare(reference);
        hits.ShouldBe(admitted ? 1 : 0);
    }

    [Fact(DisplayName = "Cohesion Test [Sql] - COPY query reopens its own stream and produces the same bytes (#1780)")]
    public async Task CopyToAsync_RepeatedQuery_ShouldMatchFreshPlanning()
    {
        // Arrange
        await using var engine = SqlDatabaseEngine.Create("cache-copy", new());
        var database = await engine.CreateDatabaseAsync("db", CancellationToken.None);
        await using var session = await database.CreateSessionAsync(CancellationToken.None);
        await ExecuteAsync(session, "CREATE TABLE t(id INT)", "INSERT INTO t VALUES (2),(1)");

        // Act
        var first = await CopyAsync();
        var second = await CopyAsync();
        database.PlanCache.Disabled = true;
        var reference = await CopyAsync();

        // Assert
        first.ShouldBe(reference);
        second.ShouldBe(reference);
        database.PlanCache.Count.ShouldBe(0);

        async Task<byte[]> CopyAsync()
        {
            using var destination = new MemoryStream();
            (await session.CopyToAsync("COPY (SELECT id FROM t ORDER BY id) TO STDOUT", destination, CancellationToken.None)).ShouldBe(2);
            return destination.ToArray();
        }
    }

    [Theory(DisplayName = "Cohesion Test [Sql] - Parameter slots separate exact types, NULL and missing bindings across sessions (#1780)")]
    [InlineData("SELECT @p AS x,@p AS y")]
    [InlineData("SELECT @p AS x,id FROM t WHERE id=1")]
    [InlineData("SELECT @p AS x,a.id FROM t a,t b,t c WHERE a.id=b.id AND b.id=c.id")]
    public async Task ExecuteAsync_ParameterTypeAndValue_ShouldUseCurrentBinding(string sql)
    {
        // Arrange
        await using var engine = SqlDatabaseEngine.Create("cache-parameters", new());
        var database = await engine.CreateDatabaseAsync("db", CancellationToken.None);
        await using var session = await database.CreateSessionAsync(CancellationToken.None);
        await using var other = await database.CreateSessionAsync(CancellationToken.None);
        await ExecuteAsync(session, "CREATE TABLE t(id INT PRIMARY KEY)", "INSERT INTO t VALUES(1),(2)");
        var hits = new List<bool>();
        database.PlanCache.Planned = (_, hit) => hits.Add(hit);
        object?[] values = [1, 2, 3L, 4L, null, null, "a", "different", 7];

        // Act
        for (int i = 0; i < values.Length; i++)
        {
            var parameters = new Dictionary<string, object?> { [i % 2 == 0 ? "p" : "$p"] = values[i] };
            var actual = await ReadAsync(i % 2 == 0 ? session : other, sql, parameters);
            actual.Compare(await ReferenceAsync(other, sql, parameters));
            actual.Rows.ShouldNotBeEmpty();
            foreach (var row in actual.Rows) { row[0].ShouldBe(values[i]); }
        }

        // Assert
        hits.ShouldBe([false, true, false, true, false, true, false, true, true]);
        var missing = await ReadAsync(session, sql);
        missing.Status.ShouldBe(DatabaseResultStatus.Error);
        missing.Compare(await ReferenceAsync(session, sql));
        (await ReadAsync(session, sql, new Dictionary<string, object?> { ["P"] = 9 })).Compare(missing);
    }

    [Theory(DisplayName = "Cohesion Test [Sql] - Parameterized queries with extra scopes bypass the cache")]
    [InlineData("SELECT id FROM t WHERE id IN (SELECT id FROM t WHERE id=@p)")]
    [InlineData("SELECT ROW_NUMBER() OVER(ORDER BY id) FROM t WHERE id>=@p")]
    [InlineData("WITH x AS (SELECT id FROM t WHERE id>@p) SELECT id FROM x")]
    public async Task ExecuteAsync_SpecializedParameter_ShouldBypass(string sql)
    {
        // Arrange
        await using var engine = SqlDatabaseEngine.Create("cache-specialized", new());
        var database = await engine.CreateDatabaseAsync("db", CancellationToken.None);
        await using var session = await database.CreateSessionAsync(CancellationToken.None);
        await ExecuteAsync(session, "CREATE TABLE t(id INT PRIMARY KEY)", "INSERT INTO t VALUES(1),(2)");

        // Act
        foreach (int value in new[] { 1, 2, 1 })
        {
            var parameters = new Dictionary<string, object?> { ["p"] = value };
            var actual = await ReadAsync(session, sql, parameters);
            actual.Status.ShouldBe(DatabaseResultStatus.Success);
            actual.Compare(await ReferenceAsync(session, sql, parameters));
        }

        // Assert
        database.PlanCache.Count.ShouldBe(0);
    }

    [Fact(DisplayName = "Cohesion Test [Sql] - Transaction clocks and sequence calls keep their execution lifetime (#1780)")]
    public async Task ExecuteAsync_ClockAndSequence_ShouldBypass()
    {
        // Arrange
        var clock = new ScalarClock(DateTimeOffset.UnixEpoch);
        await using var engine = SqlDatabaseEngine.Create("cache-volatile", new() { TimeProvider = clock });
        var database = await engine.CreateDatabaseAsync("db", CancellationToken.None);
        await using var session = await database.CreateSessionAsync(CancellationToken.None);
        await ExecuteAsync(session, "CREATE SEQUENCE s");
        const string time = "SELECT CURRENT_TIMESTAMP, now()";
        const string sequence = "SELECT nextval('s')";

        // Act
        var first = await ReadAsync(session, time);
        clock.Instant = clock.Instant.AddDays(1);
        var second = await ReadAsync(session, time);
        var one = await ReadAsync(session, sequence);
        var two = await ReadAsync(session, sequence);

        // Assert
        second.Compare(await ReferenceAsync(session, time));
        first.Rows.Single()[0].ShouldNotBe(second.Rows.Single()[0]);
        one.Rows.Single()[0].ShouldBe(1L);
        two.Rows.Single()[0].ShouldBe(2L);
        database.PlanCache.Count.ShouldBe(0);
        await ExecuteAsync(session, "ALTER SEQUENCE s RESTART WITH 2");
        two.Compare(await ReferenceAsync(session, sequence));
    }

    [Fact(DisplayName = "Cohesion Test [Sql] - CTAS binds its own source even with a warm ordinary SELECT (#1780)")]
    public async Task ExecuteAsync_CreateTableAs_ShouldBindIndependently()
    {
        // Arrange
        await using var engine = SqlDatabaseEngine.Create("cache-ctas", new());
        var database = await engine.CreateDatabaseAsync("db", CancellationToken.None);
        await using var session = await database.CreateSessionAsync(CancellationToken.None);
        await ExecuteAsync(session, "CREATE TABLE t(id INT)", "INSERT INTO t VALUES(1)");
        const string source = "SELECT * FROM t";
        const string command = "CREATE TABLE copy AS " + source;
        await WarmAsync(session, source);
        bool consulted = false;
        database.PlanCache.BeforeValidation = () => consulted = true;

        // Act
        var copy = await ReadAsync(session, command);
        var rows = await ReferenceAsync(session, "SELECT * FROM copy");
        await ExecuteAsync(session, "DROP TABLE copy");
        var reference = await ReferenceAsync(session, command);

        // Assert
        copy.Affected.ShouldBe(1);
        copy.Compare(reference);
        rows.Compare(await ReferenceAsync(session, "SELECT * FROM copy"));
        consulted.ShouldBeFalse();
    }
}

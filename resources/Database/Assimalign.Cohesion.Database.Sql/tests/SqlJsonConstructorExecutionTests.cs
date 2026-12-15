using System;
using System.Linq;
using System.Text;
using System.Threading;
using System.Threading.Tasks;

using Assimalign.Cohesion.Database.Execution;
using Assimalign.Cohesion.Database.Sql.Internal;
using Assimalign.Cohesion.Database.Sql.Tests.TestObjects;
using Assimalign.Cohesion.Database.Storage.Tests.TestObjects;

using Shouldly;
using Xunit;

namespace Assimalign.Cohesion.Database.Sql.Tests;

[Collection(nameof(SqlDatabaseEventSourceCollection))]
public sealed class SqlJsonConstructorExecutionTests
{
    [Fact(DisplayName = "Cohesion Test [Sql] - JSON constructors and aggregates survive reopening in SQL definitions")]
    public async Task OpenDatabaseAsync_JsonConstructorDefinitions_ShouldPreserveCanonicalSql()
    {
        var storage = new CrashCaptureSqlStorageStrategy();
        const string predicate = "JSON_OBJECT('n' VALUE n RETURNING JSONB)->>'n' = '2'";
        string?[] stored;
        await using (var engine = SqlDatabaseEngine.Create("json-definitions", new() { StorageStrategy = storage }))
        {
            var database = await engine.CreateDatabaseAsync("db");
            await using var session = await database.CreateSessionAsync();
            await session.ExecuteAsync("""
                CREATE FUNCTION make_object(k TEXT, v INT) RETURNS JSONB IMMUTABLE
                RETURN JSON_OBJECT(k VALUE v NULL ON NULL WITH UNIQUE KEYS RETURNING JSONB)
                """);
            await session.ExecuteAsync("""
                CREATE TABLE docs(
                  n INT, item JSONB DEFAULT JSON_OBJECT('default' : 3 RETURNING JSONB),
                  stored JSONB GENERATED ALWAYS AS (JSONB_BUILD_OBJECT('n', n)) STORED,
                  computed JSON GENERATED ALWAYS AS (JSON_ARRAY(n NULL ON NULL RETURNING JSON)) VIRTUAL,
                  CONSTRAINT positive_n CHECK (JSON_ARRAY(n > 0 RETURNING JSONB)->>0 = 'true'))
                """);
            await session.ExecuteAsync($"CREATE UNIQUE INDEX selected_n ON docs(n) WHERE {predicate}");
            await session.ExecuteAsync("""
                CREATE VIEW doc_summary AS
                SELECT JSON_ARRAYAGG(stored ORDER BY n DESC RETURNING JSONB) AS items,
                       JSON_OBJECTAGG(n : item WITH UNIQUE KEYS RETURNING JSONB) AS defaults,
                       JSON_ARRAY(SELECT n FROM docs ORDER BY n RETURNING JSONB) AS ordered
                FROM docs
                """);
            await session.ExecuteAsync("INSERT INTO docs(n) VALUES (2), (1)");
            stored = Definitions(database);
            stored.ShouldAllBe(sql => sql != null && sql.Contains("JSON", StringComparison.Ordinal));
        }

        await using var reopened = SqlDatabaseEngine.Create("json-definitions", new() { StorageStrategy = storage.CaptureDurableImages() });
        var restored = await reopened.OpenDatabaseAsync("db");
        await using var reader = await restored.CreateSessionAsync();
        Definitions(restored).ShouldBe(stored);
        var row = (await SqlPredicateExecutionTests.RowsAsync(reader, $"""
            SELECT item->>'default', stored->>'n', computed->>0, make_object('n',n)->>'n', TO_JSONB(n)::TEXT
            FROM docs WHERE {predicate}
            """)).ShouldHaveSingleItem();
        row.ShouldBe(new object?[] { "3", "2", "2", "2", "2" });
        var summary = (await SqlPredicateExecutionTests.RowsAsync(reader, "SELECT items::TEXT, defaults::TEXT, ordered::TEXT FROM doc_summary")).ShouldHaveSingleItem();
        summary.ShouldBe(new object?[] { """[{"n": 2}, {"n": 1}]""", """{"1": {"default": 3}, "2": {"default": 3}}""", "[1, 2]" });
        var correlated = await SqlPredicateExecutionTests.RowsAsync(reader, """
            SELECT d.n, JSON_ARRAY(SELECT x.n FROM docs x WHERE x.n<=d.n ORDER BY x.n RETURNING TEXT)
            FROM docs d ORDER BY d.n
            """);
        correlated.Select(result => result[1]).ShouldBe(new object?[] { "[1]", "[1, 2]" });
        await reader.ExecuteAsync("INSERT INTO docs(n) VALUES (1)");
        await Should.ThrowAsync<DatabaseException>(async () => await reader.ExecuteAsync("INSERT INTO docs(n) VALUES (2)"));
        await Should.ThrowAsync<DatabaseException>(async () => await reader.ExecuteAsync("INSERT INTO docs(n) VALUES (-1)"));

        static string?[] Definitions(SqlDatabase database)
        {
            database.Catalog.TryGetTable("dbo", "docs", out var table).ShouldBeTrue();
            return [
                table.FindColumn("item")!.DefaultLiteral,
                table.FindColumn("stored")!.GenerationExpression,
                table.FindColumn("computed")!.GenerationExpression,
                table.Constraints.Single().CheckExpression,
                database.Catalog.GetIndexes(table.ObjectId).Single().Predicate,
                database.Catalog.Views.Single().Definition,
                database.Catalog.Functions.Single(function => function.Name == "make_object").Body,
            ];
        }
    }

    [Theory(DisplayName = "Cohesion Test [Sql] - JSON constructor failures retain their diagnostic codes")]
    [InlineData("SELECT JSONB_BUILD_OBJECT('k')", "CS01006")]
    [InlineData("SELECT TO_JSONB('untyped')", "CS01006")]
    [InlineData("SELECT JSONB_AGG(NULL)", "CS01006")]
    [InlineData("SELECT JSON_OBJECT(NULL : 1)", "CS02097")]
    [InlineData("SELECT JSONB_BUILD_OBJECT(JSONB '1', 2)", "CS02097")]
    [InlineData("SELECT JSON_OBJECTAGG(k : v ABSENT ON NULL) FROM (VALUES (CAST(NULL AS TEXT), CAST(NULL AS INT))) t(k,v)", "CS02097")]
    [InlineData("SELECT JSON_OBJECT(1 : NULL, '1' : 3 ABSENT ON NULL WITH UNIQUE KEYS)", "CS02098")]
    [InlineData("SELECT JSON_OBJECTAGG(k : v ABSENT ON NULL WITH UNIQUE RETURNING JSONB) FROM (VALUES ('a',1),('a',NULL)) t(k,v)", "CS02098")]
    [InlineData("SELECT JSON_ARRAY(1 RETURNING INTEGER)", "CS01069")]
    [InlineData("SELECT JSON_ARRAY(1 RETURNING BYTEA(2))", "CS01069")]
    [InlineData("SELECT JSON_ARRAY('[]' FORMAT JSON)", "CS01096")]
    [InlineData("SELECT JSON_ARRAY(SELECT 1, 2)", "CS05013")]
    [InlineData("SELECT JSONB_AGG(DISTINCT CAST('1' AS JSON))", "CS05032")]
    [InlineData("SELECT JSONB_AGG(DISTINCT v ORDER BY w) FROM (VALUES (1,2)) t(v,w)", "CS05032")]
    [InlineData("SELECT JSON_ARRAYAGG(v ORDER BY v) OVER () FROM (VALUES (1)) t(v)", "CS05032")]
    [InlineData("SELECT JSONB_AGG(DISTINCT v) OVER () FROM (VALUES (1)) t(v)", "CS05032")]
    [InlineData("SELECT JSONB_BUILD_ARRAY(CAST('1e131072' AS JSON))", "CS02084")]
    public async Task ExecuteAsync_InvalidJsonConstructor_ShouldReportCode(string sql, string code)
    {
        await using var engine = SqlDatabaseEngine.Create("json-diagnostics", new());
        var database = await engine.CreateDatabaseAsync("db");
        await using var session = await database.CreateSessionAsync();

        var failure = await Should.ThrowAsync<DatabaseException>(() => SqlPredicateExecutionTests.RowsAsync(session, sql));

        failure.Diagnostics[0].Code.ShouldBe(code);
    }

    [Theory(DisplayName = "Cohesion Test [Sql] - JSON aggregation charges the statement at its grant boundary")]
    [InlineData("JSON_ARRAYAGG(RPAD(CAST(id AS TEXT), 256, 'x') ORDER BY id DESC RETURNING JSONB)")]
    [InlineData("JSON_ARRAYAGG(ARRAY[RPAD(CAST(id AS TEXT), 256, 'x'), NULL] ORDER BY id DESC RETURNING JSONB)")]
    [InlineData("JSON_OBJECTAGG(RPAD(CAST(id AS TEXT), 256, 'x') : id WITH UNIQUE KEYS)")]
    [InlineData("JSON_OBJECTAGG(RPAD(CAST(id AS TEXT), 256, 'x') : id WITH UNIQUE KEYS) OVER ()")]
    public async Task ExecuteAsync_JsonAggregateMemory_ShouldRefuseAndReleaseAtBoundary(string aggregate)
    {
        string sql = $"SELECT {aggregate} FROM (VALUES (1),(2),(3),(4),(5),(6),(7),(8)) t(id)";
        long peak = await Execute(2_000_000, false);

        peak.ShouldBeGreaterThan(2_000);
        await Execute(peak, false);
        await Execute(peak - 1, true);

        async Task<long> Execute(long budget, bool refuse)
        {
            await using var engine = SqlDatabaseEngine.Create("json-memory", new() { StatementMemoryBudget = budget });
            var database = await engine.CreateDatabaseAsync("db");
            await using var session = await database.CreateSessionAsync();
            if (refuse)
            {
                var failure = await Should.ThrowAsync<DatabaseException>(() => SqlPredicateExecutionTests.RowsAsync(session, sql));
                failure.Diagnostics[0].Code.ShouldBe("CS05067");
            }
            else { (await SqlPredicateExecutionTests.RowsAsync(session, sql)).ShouldNotBeEmpty(); }
            var metrics = session.LastStatementMetrics.ShouldNotBeNull();
            metrics.HashMemoryBytes.ShouldBe(0);
            return metrics.PeakHashMemoryBytes;
        }
    }

    [Fact(DisplayName = "Cohesion Test [Sql] - JSON conversion charges visits for SQL array elements")]
    public void Evaluate_JsonArrayConversion_ShouldStopAtStatementVisitCap()
    {
        using var work = new SqlJsonPathExecution();
        work.Enter();
        work.Visit(SqlStatementMetrics.StatementWorkVisitLimit - 2);

        var failure = Should.Throw<DatabaseException>(() => SqlJsonPathMethodsTests.Evaluate("JSON_ARRAY(ARRAY[1,NULL,2])"));

        failure.Diagnostics[0].Code.ShouldBe("CS05094");
        work.Visits.ShouldBe(SqlStatementMetrics.StatementWorkVisitLimit);
        work.Retained.ShouldBe(0);
    }

    [Fact(DisplayName = "Cohesion Test [Sql] - Cancellation during a JSON transition releases its accumulated state")]
    public async Task ExecuteAsync_JsonAggregateCancellation_ShouldReleaseStatementGrant()
    {
        const string sql = """
            SELECT JSON_OBJECTAGG(RPAD(CAST(id AS TEXT), 4096, 'x') : id WITH UNIQUE KEYS)
            FROM (VALUES (1),(2)) t(id)
            """;
        await using var engine = SqlDatabaseEngine.Create("json-cancellation", new());
        var database = await engine.CreateDatabaseAsync("db");
        await using var session = await database.CreateSessionAsync();
        using var cancellation = new CancellationTokenSource();
        int cancellations = 0;
        SqlStatementMetrics.AfterMemoryReservation = (_, bytes) =>
        {
            if (bytes >= 8192 && !cancellation.IsCancellationRequested) { cancellations++; cancellation.Cancel(); }
        };
        try
        {
            await Should.ThrowAsync<OperationCanceledException>(async () => await session.ExecuteAsync(sql, cancellationToken: cancellation.Token));
        }
        finally { SqlStatementMetrics.AfterMemoryReservation = null; }

        cancellations.ShouldBe(1);
        session.LastStatementMetrics.ShouldNotBeNull().HashMemoryBytes.ShouldBe(0);
        (await SqlPredicateExecutionTests.RowsAsync(session, "SELECT JSON_ARRAYAGG(1)")).ShouldHaveSingleItem()[0].ShouldBe("[1]");
    }

    [Fact(DisplayName = "Cohesion Test [Sql] - JSON aggregate options distinguish otherwise identical aggregate calls")]
    public async Task ExecuteAsync_DifferentJsonAggregateClauses_ShouldKeepSeparateResults()
    {
        await using var engine = SqlDatabaseEngine.Create("json-sharing", new());
        var database = await engine.CreateDatabaseAsync("db");
        await using var session = await database.CreateSessionAsync();

        var row = (await SqlPredicateExecutionTests.RowsAsync(session, """
            SELECT JSON_ARRAYAGG(v ORDER BY id), JSON_ARRAYAGG(v ORDER BY id NULL ON NULL),
                   JSON_ARRAYAGG(v ORDER BY id RETURNING JSONB), JSONB_AGG(v ORDER BY id DESC)
            FROM (VALUES (1, 2), (2, NULL), (3, 3)) t(id,v)
            """)).ShouldHaveSingleItem();

        row[0].ShouldBe("[2, 3]");
        row[1].ShouldBe("[2, null, 3]");
        Encoding.UTF8.GetString(row[2].ShouldBeOfType<byte[]>()).ShouldBe("[2, 3]");
        Encoding.UTF8.GetString(row[3].ShouldBeOfType<byte[]>()).ShouldBe("[3, null, 2]");
    }
}

using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;

using Shouldly;
using Xunit;

using Assimalign.Cohesion.Database.Client;
using Assimalign.Cohesion.Database.Execution;
using Assimalign.Cohesion.Database.Sql.Client;
using Assimalign.Cohesion.Database.Sql.Language;
using Assimalign.Cohesion.Database.Types;

namespace Assimalign.Cohesion.Database.Sql.Tests;

/// <summary>The execution-diagnostic corpus exercises both SQL execution boundaries (#1653).</summary>
public sealed class SqlExecutionDiagnosticConformanceTests
{
    [Theory(DisplayName = "Cohesion Test [Sql] - CREATE INDEX refuses a chunk exceeding its statement grant and retains the table (#1808)")]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ExecuteAsync_IndexBuildExceedsGrant_ShouldRefuseWithoutPublication(bool unique)
    {
        // Arrange: IX-S1 deliberately adds CS05067 at G=4,096 B, no temp quota.
        // Commit 1eefed274 completed this build without charging its workspace (#1808).
        using var guard = new CancellationTokenSource(TimeSpan.FromSeconds(60));
        await using var engine = SqlDatabaseEngine.Create("index-budget", new() { StatementMemoryBudget = 4096 });
        var database = await engine.CreateDatabaseAsync("app", guard.Token);
        await using var session = await database.CreateSessionAsync(guard.Token);
        await session.ExecuteAsync("CREATE TABLE items(v INT)", cancellationToken: guard.Token);
        await session.ExecuteAsync("INSERT INTO items VALUES(1),(2)", cancellationToken: guard.Token);

        // Act.
        var failure = await Should.ThrowAsync<DatabaseException>(async () => await session.ExecuteAsync(
            unique ? "CREATE UNIQUE INDEX ix ON items(v)" : "CREATE INDEX ix ON items(v)", cancellationToken: guard.Token));

        // Assert.
        failure.Diagnostics.ShouldContain(item => item.Code == "CS05067");
        database.Catalog.GetIndexRegistrations().ShouldBeEmpty();
        session.LastStatementMetrics!.HashMemoryBytes.ShouldBe(0);
        (await session.ExecuteAsync("SELECT COUNT(*) FROM items", cancellationToken: guard.Token)).Status.ShouldBe(DatabaseResultStatus.Success);
        database.IsOffline.ShouldBeFalse();
    }

    [Theory(DisplayName = "Cohesion Test [Sql] - IX-S1 pins its deliberate chunk-workspace refusal boundaries (#1808)")]
    [InlineData(1, 0, 4096L, false)]
    [InlineData(1, 0, 6927L, false)]
    [InlineData(1, 0, 6928L, true)]
    [InlineData(64, 4000, 262144L, false)]
    [InlineData(64, 4000, 555408L, true)]
    public async Task ExecuteAsync_IndexChunkBoundary_ShouldEnforceBuildBudget(int count, int width, long grant, bool completes)
    {
        // Arrange: no temp space/quota. Commit 1eefed274 completed every build here.
        await using var engine = SqlDatabaseEngine.Create("index-chunk-boundary", new() { StatementMemoryBudget = grant });
        TestObjects.SqlExecutionBudget.UseDefaultParseLimit(engine);
        var database = await engine.CreateDatabaseAsync("db");
        await using var session = await database.CreateSessionAsync();
        await session.ExecuteAsync("CREATE TABLE items(v INT" + (width == 0 ? ")" : ",note TEXT)"));
        await session.ExecuteAsync("INSERT INTO items VALUES" + string.Join(',', Enumerable.Range(0, count).Select(i => width == 0 ? $"({i})" : $"({i},'{new string('x', width)}')")));

        // Act / Assert
        if (completes)
        {
            (await session.ExecuteAsync("CREATE INDEX ix ON items(v)")).Status.ShouldBe(DatabaseResultStatus.Success);
            session.LastStatementMetrics!.PeakHashMemoryBytes.ShouldBe(grant);
            database.Catalog.GetIndexRegistrations().ShouldHaveSingleItem();
        }
        else
        {
            var failure = await Should.ThrowAsync<DatabaseException>(async () => await session.ExecuteAsync("CREATE INDEX ix ON items(v)"));
            failure.Diagnostics.ShouldHaveSingleItem().Code.ShouldBe("CS05067");
            database.Catalog.GetIndexRegistrations().ShouldBeEmpty();
        }
        session.LastStatementMetrics!.HashMemoryBytes.ShouldBe(0);
        database.IsOffline.ShouldBeFalse();
    }

    public static IEnumerable<object[]> Cases()
    {
        foreach (string expression in new[] { "CAST('abc' AS INT)", "ABS(-9223372036854775808)" })
        {
            string code = expression.StartsWith("CAST", StringComparison.Ordinal) ? "CS02022" : "CS02002";
            const string setup = "CREATE TABLE target(id INT GENERATED ALWAYS AS IDENTITY,k INT)";
            yield return [setup, "INSERT INTO target OVERRIDING USER VALUE VALUES(" + expression + ",1)", code];
            yield return [setup, "MERGE INTO target USING (SELECT 1 AS k) s ON target.k=s.k WHEN NOT MATCHED THEN INSERT(id,k) OVERRIDING USER VALUE VALUES(" + expression + ",1)", code];
        }
        yield return ["", "SELECT (SELECT id FROM t)", "CS02046"];
        yield return ["", "SELECT COALESCE(1,TRUE)", "CS02080"];
        yield return ["", "INSERT INTO t VALUES (3, 'bad')", "CS02022"];
        yield return ["CREATE TABLE target (v DATE)", "INSERT INTO target VALUES ('bad')", "CS02047"];
        yield return ["CREATE TABLE target (v TIME)", "INSERT INTO target VALUES ('bad')", "CS02047"];
        yield return ["CREATE TABLE target (v TIMESTAMP)", "INSERT INTO target VALUES ('bad')", "CS02047"];
        yield return ["CREATE TABLE target (v TIMESTAMPTZ)", "INSERT INTO target VALUES ('bad')", "CS02047"];
        yield return ["CREATE TABLE target (v INTERVAL)", "INSERT INTO target VALUES ('99999999999999999999999999999 days')", "CS02062"];
        yield return ["CREATE TABLE bad (v INT CHECK(1 / v > 0))", "INSERT INTO bad VALUES (0)", "CS02001"];
        foreach (var (type, value) in new[] { ("DATE", "2026-02-30"), ("TIME", "25:00:00"), ("TIMESTAMP", "2026-02-30 12:00:00") })
        {
            yield return [$"CREATE TABLE target (v {type})", $"INSERT INTO target VALUES ('{value}')", "CS02048"];
            yield return ["", $"SELECT CAST('{value}' AS {type})", "CS02048"];
            yield return ["", $"CREATE TABLE target (v {type} DEFAULT '{value}')", "CS02048"];
        }
        yield return ["", "CREATE TABLE huge (v TEXT DEFAULT '" + new string('a', 8200) + "')", "CS05042"];
        yield return ["", "CREATE FUNCTION huge_fn() RETURNS TEXT RETURN '" + new string('a', 8200) + "'", "CS05042"];
        yield return ["CREATE TABLE p (v TEXT COLLATE binary UNIQUE); CREATE TABLE c (v TEXT COLLATE case_insensitive)",
            "ALTER TABLE c ADD CONSTRAINT fk FOREIGN KEY(v) REFERENCES p(v)", "CS02063"];
        yield return ["", "CREATE TABLE target (v TEXT DEFAULT 'a' COLLATE \"nope\")", "CS01052"];
        yield return ["", "CREATE TABLE target (v TEXT DEFAULT ('a' COLLATE \"nope\"))", "CS01052"];
        yield return ["CREATE FUNCTION fail(p INT) RETURNS INT RETURN 1 / p", "SELECT fail(0)", "CS02001"];
        yield return ["", "DROP SCHEMA missing", "CS01028"];
        yield return ["CREATE SCHEMA occupied; CREATE TABLE occupied.x (id INT)", "DROP SCHEMA occupied", "CS03030"];
        yield return ["CREATE VIEW dependent AS SELECT id FROM t", "DROP TABLE t", "CS03302"];
        yield return ["CREATE FUNCTION f(p INT) RETURNS INT RETURN p", "CREATE FUNCTION f(p INT) RETURNS INT RETURN p", "CS03065"];
        yield return ["", "DROP FUNCTION missing(INT)", "CS01009"];
        yield return ["CREATE TABLE target (v UUID)", "INSERT INTO target VALUES ('bad')", "CS02022"];
        yield return ["CREATE TABLE target (v BYTEA)", "INSERT INTO target VALUES ('bad')", "CS02055"];
        yield return ["", "SELECT id FROM t ORDER BY CASE WHEN id = 1 THEN 'a' ELSE id END", "CS02022"];
        yield return ["", "CREATE TABLE t (id INT)", "CS03049"];
        yield return ["", "CREATE INDEX uq_t ON t(v)", "CS03049"];
        yield return ["", "ALTER TABLE t ADD CONSTRAINT uq_t CHECK(id > 0)", "CS03050"];
        yield return ["ALTER TABLE t ADD CONSTRAINT ck_t CHECK(id > 0)", "CREATE INDEX ck_t ON t(v)", "CS03050"];
        yield return ["", "ALTER TABLE t ADD CONSTRAINT fk FOREIGN KEY(v) REFERENCES absent(id)", "CS01051"];
        yield return ["", "ALTER TABLE t DROP CONSTRAINT absent", "CS01052"];
        yield return ["", "ALTER TABLE parent DROP COLUMN id", "CS03056"];
        yield return ["CREATE TABLE target (v INT)", "ALTER TABLE target DROP COLUMN v", "CS03053"];
        yield return ["", "ALTER TABLE t ADD CONSTRAINT fk FOREIGN KEY(v) REFERENCES parent(v)", "CS03054"];
        yield return ["CREATE TABLE target (v TEXT)", "ALTER TABLE target ADD CONSTRAINT fk FOREIGN KEY(v) REFERENCES parent(id)", "CS02055"];
        yield return ["CREATE TABLE target (v CHAR(4)); INSERT INTO target VALUES ('x')", "ALTER TABLE target ALTER COLUMN v CHAR(2)", "CS05057"];
        yield return ["", "ALTER TABLE t ADD CONSTRAINT ck CHECK(CURRENT_TIMESTAMP IS NOT NULL)", "CS03059"];
        yield return ["", "ALTER TABLE t ADD COLUMN id INT", "CS03061"];
        yield return ["CREATE DOMAIN d AS INT; CREATE TABLE target (v d)", "DROP DOMAIN d", "CS03302"];
    }

    [Theory(DisplayName = "Cohesion Test [Sql] - Conformance: execution and DDL failures carry codes and statement spans (#1653)")]
    [MemberData(nameof(Cases))]
    public async Task ExecuteAsync_ExecutionFailure_ShouldRetainDiagnosticAndTransaction(string extra, string sql, string code)
    {
        // Arrange
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        await using var engine = SqlDatabaseEngine.Create("execution-diagnostics", new());
        var database = await engine.CreateDatabaseAsync("app", timeout.Token);
        await using var session = await database.CreateSessionAsync(timeout.Token);
        foreach (string setup in Setup(extra)) { await session.ExecuteAsync(setup, cancellationToken: timeout.Token); }
        // DDL is self-committing and is refused inside an explicit transaction. DML and SELECT
        // additionally prove that earlier work survives the rejected statement.
        bool dml = sql.StartsWith("INSERT", StringComparison.Ordinal) || sql.StartsWith("SELECT", StringComparison.Ordinal);
        if (dml)
        {
            await session.ExecuteAsync("BEGIN", cancellationToken: timeout.Token);
            await session.ExecuteAsync("INSERT INTO marker VALUES (9)", cancellationToken: timeout.Token);
        }
        var request = SqlQueryRequest.FromSql("\n  " + sql);

        // Act
        var failure = await Should.ThrowAsync<DatabaseException>(async () =>
            await session.ExecuteAsync(request, timeout.Token));

        // Assert
        CheckDiagnostic(failure.Diagnostics, failure.Message, sql, code);
        if (dml) { await session.ExecuteAsync("COMMIT", cancellationToken: timeout.Token); }
        await using var rows = (DatabaseResultSet)await session.ExecuteAsync("SELECT id FROM t ORDER BY id", cancellationToken: timeout.Token);
        (await SqlT1ScalarTests.ReadAsync(rows)).Count.ShouldBe(2);
        await using var markers = (DatabaseResultSet)await session.ExecuteAsync("SELECT id FROM marker", cancellationToken: timeout.Token);
        (await SqlT1ScalarTests.ReadAsync(markers)).Count.ShouldBe(dml ? 1 : 0);
    }

    [Theory(DisplayName = "Cohesion Test [Sql] - Conformance: execution diagnostics cross the wire and preserve the connection (#1653)")]
    [MemberData(nameof(Cases))]
    public async Task ExecuteAsync_ExecutionFailureOverWire_ShouldRetainDiagnosticAndConnection(string extra, string sql, string code)
    {
        // Arrange
        await using var harness = await ServerTestHarness.StartAsync();
        await using var client = SqlClient.Create(new SqlClientOptions
        {
            Settings = new DatabaseConnectionSettings { Database = ServerTestHarness.DatabaseName, Principal = "diagnostics", EndPoint = harness.Listener.EndPoint },
            ConnectionFactory = harness.Listener.CreateFactory(),
        });
        await using var connection = await client.ConnectAsync(TestTimeout.Token());
        foreach (string setup in Setup(extra)) { await connection.ExecuteAsync(setup, cancellationToken: TestTimeout.Token()); }

        // Act
        var failure = await Should.ThrowAsync<SqlClientException>(async () =>
            await connection.QueryAsync("\n  " + sql, new Dictionary<string, object?> { ["p"] = 0 }, TestTimeout.Token()));

        // Assert
        failure.Kind.ShouldBe(SqlClientErrorKind.ExecutionFailure);
        failure.ConnectionUsable.ShouldBeTrue();
        var detail = failure.Diagnostics.ShouldHaveSingleItem().Message!;
        failure.Message.ShouldNotContain(code + ": ", Case.Sensitive);
        failure.Message.ShouldContain(detail, Case.Sensitive);
        CheckDiagnostic(failure.Diagnostics, detail, sql, code);
        (await connection.QueryAsync("SELECT id FROM t", cancellationToken: TestTimeout.Token())).Count.ShouldBe(2);
        harness.Server.Sessions.Count.ShouldBe(1);
    }

    private static IEnumerable<string> Setup(string extra)
    {
        yield return "CREATE TABLE t (id INT NOT NULL, v INT)";
        yield return "CREATE UNIQUE INDEX uq_t ON t(id)";
        yield return "INSERT INTO t VALUES (1,1),(2,2)";
        yield return "CREATE TABLE parent (id INT PRIMARY KEY, v INT)";
        yield return "CREATE TABLE marker (id INT)";
        foreach (string statement in extra.Split(';', StringSplitOptions.RemoveEmptyEntries)) { yield return statement; }
    }

    private static void CheckDiagnostic(IReadOnlyList<Diagnostic> diagnostics, string message, string sql, string code)
    {
        var span = SqlQueryRequest.FromSql("\n  " + sql).Statement.SqlExpression.Location!;
        var diagnostic = diagnostics.ShouldHaveSingleItem();
        diagnostic.Code.ShouldBe(code);
        message.ShouldContain(diagnostic.Message!, Case.Sensitive);
        diagnostic.Severity.ShouldBe(DiagnosticSeverity.Error);
        diagnostic.Location.ShouldBe(DiagnosticLocation.Absolute);
        diagnostic.Start.ShouldNotBeNull().ShouldBeGreaterThanOrEqualTo(3);
        diagnostic.End.ShouldNotBeNull().ShouldBeGreaterThanOrEqualTo(diagnostic.Start!.Value);
        diagnostic.End.Value.ShouldBeLessThanOrEqualTo(sql.Length + 3);
        diagnostic.Line.ShouldBeGreaterThanOrEqualTo(span.StartLine);
        message.ShouldNotContain(code + ":", Case.Sensitive);
    }
}

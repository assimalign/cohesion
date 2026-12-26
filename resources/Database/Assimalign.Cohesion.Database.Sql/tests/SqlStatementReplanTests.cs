using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Text;
using System.Threading;
using System.Threading.Tasks;

using Shouldly;
using Xunit;

using Assimalign.Cohesion.Database.Execution;
using Assimalign.Cohesion.Database.Sql.Client;
using Assimalign.Cohesion.Database.Sql.Client.Tests;
using Assimalign.Cohesion.Database.Sql.Internal;
using Assimalign.Cohesion.Database.Sql.Tests.TestObjects;
using Assimalign.Cohesion.Database.Storage.Tests.TestObjects;

using static Assimalign.Cohesion.Database.Sql.Tests.SqlPredicateExecutionTests;

namespace Assimalign.Cohesion.Database.Sql.Tests;

/// <summary>
/// A statement that meets a changed definition between its snapshot and its first lock does what
/// it would have done before or after the change.
/// </summary>
[Collection(SqlLockWaitCollection.Name)]
public sealed class SqlStatementReplanTests
{
    private const string insertTwo = "INSERT INTO t(id,code,v) VALUES(2,20,2) ";

    private static readonly string[] _setup =
    [
        "CREATE TABLE t(id INT PRIMARY KEY, code INT, v INT, spare INT DEFAULT 7, CONSTRAINT uq UNIQUE(code))",
        "CREATE UNIQUE INDEX part ON t(v) WHERE v > 0",
        "CREATE INDEX by_v ON t(v)",
        "CREATE TABLE s(id INT PRIMARY KEY, v INT)",
        "INSERT INTO t(id,code,v) VALUES(1,10,1),(2,20,2),(3,30,3)",
        "INSERT INTO s VALUES(2,40),(4,80)",
    ];

    public static TheoryData<string, string> Upserts()
    {
        var data = new TheoryData<string, string>();
        foreach (string change in new[] { "ALTER TABLE t ALTER spare TYPE BIGINT", "ALTER TABLE t ADD n INT GENERATED ALWAYS AS IDENTITY", "TRUNCATE t" })
        {
            data.Add(change, "ON CONFLICT DO NOTHING");
            data.Add(change, "ON CONFLICT(id) DO NOTHING");
            data.Add(change, "ON CONFLICT(id) DO UPDATE SET v=EXCLUDED.v+3");
            data.Add(change, "ON CONFLICT ON CONSTRAINT UQ DO UPDATE SET v=EXCLUDED.v+3");
            data.Add(change, "ON CONFLICT(v) WHERE v > 0 DO UPDATE SET spare=1");
        }
        return data;
    }

    [Theory(DisplayName = "Cohesion Test [Sql] - Replan: an upsert whose snapshot predates a replaced table writes to the replacement")]
    [MemberData(nameof(Upserts))]
    public async Task ExecuteAsync_ReplacedBeforeUpsertIsPlanned_ShouldWriteToReplacement(string change, string conflict)
    {
        // Arrange
        await using var engine = SqlDatabaseEngine.Create("replan-upsert", new());
        string sql = insertTwo + conflict;
        var expected = await PlayAsync(engine, sql, change, Moment.ChangeFirst, wire: null);

        // Act
        var actual = await PlayAsync(engine, sql, change, Moment.BeforePlan, wire: null);

        // Assert
        expected.Outcome.ShouldStartWith("n=");
        actual.ShouldBe(expected);
    }

    public static TheoryData<string, bool> Changes()
    {
        var data = new TheoryData<string, bool>();
        foreach (string change in new[]
        {
            "ALTER TABLE t ALTER spare TYPE BIGINT", "ALTER TABLE t ADD n INT", "ALTER TABLE t ADD n INT NOT NULL DEFAULT 4",
            "ALTER TABLE t DROP COLUMN spare", "ALTER TABLE t RENAME spare TO other", "ALTER TABLE s RENAME TO r", "TRUNCATE t",
            "CREATE INDEX by_spare ON t(spare)", "CREATE UNIQUE INDEX again ON t(id)", "DROP INDEX by_v ON t", "DROP INDEX part ON t",
        })
        {
            data.Add(change, false);
            data.Add(change, true);
        }
        return data;
    }

    [Theory(DisplayName = "Cohesion Test [Sql] - Replan: readers and writers beside a definition change act before it or after it")]
    [MemberData(nameof(Changes))]
    public async Task ExecuteAsync_ChangedAroundPlanning_ShouldActBeforeOrAfter(string change, bool wire)
    {
        // Arrange
        await using var harness = await SqlClientTestHarness.StartAsync();
        string[] statements =
        [
            "SELECT id, v FROM t WHERE v >= @a ORDER BY v",
            "SELECT t.id, s.v FROM t JOIN s ON s.id=t.id WHERE t.id >= @a ORDER BY t.id",
            "INSERT INTO t(id,code,v) VALUES(9, 90, @a + 90)",
            "INSERT INTO t(id,code,v) SELECT id + 10, v, v + @a FROM s",
            "INSERT INTO t(id,code,v) VALUES(2, 20, @a + 50) ON CONFLICT(id) DO UPDATE SET v=EXCLUDED.v+3",
            "UPDATE t SET v=v+100 WHERE v > @a",
            "UPDATE t SET v=s.v FROM s WHERE s.id=t.id AND s.v > @a",
            "DELETE FROM t WHERE v > @a",
            "MERGE INTO t USING s ON t.id=s.id WHEN MATCHED THEN UPDATE SET v=s.v+@a WHEN NOT MATCHED THEN INSERT(id,code,v) VALUES(s.id,s.v,s.v)",
        ];
        var failures = new List<string>();

        // Act
        foreach (string sql in statements)
        {
            var before = await PlayAsync(harness.Engine, sql, change, Moment.StatementFirst, wire: null);
            var after = await PlayAsync(harness.Engine, sql, change, Moment.ChangeFirst, wire: null);
            foreach (var moment in new[] { Moment.BeforePlan, Moment.AfterPlan })
            {
                var actual = await PlayAsync(harness.Engine, sql, change, moment, wire ? harness : null);
                if (actual != before && actual != after) { failures.Add($"{moment} {sql}\n is     {actual}\n before {before}\n after  {after}"); }
            }
        }

        // Assert
        failures.ShouldBeEmpty();
    }

    public static TheoryData<string> Replacements() => ["ALTER TABLE t ALTER spare TYPE BIGINT", "TRUNCATE t", "ALTER TABLE t ADD n INT", "DROP INDEX part ON t", "ALTER TABLE t RENAME spare TO other", "DROP TABLE t"];

    [Theory(DisplayName = "Cohesion Test [Sql] - Replan: a definition statement beside another one acts before it or after it")]
    [MemberData(nameof(Replacements))]
    public async Task ExecuteAsync_DefinitionChangedAroundPlanning_ShouldActBeforeOrAfter(string change)
    {
        // Arrange
        await using var engine = SqlDatabaseEngine.Create("replan-definition", new());
        string[] statements =
        [
            "DROP INDEX by_v ON t", "DROP INDEX IF EXISTS by_v ON t", "DROP INDEX IF EXISTS missing ON t", "DROP INDEX part ON t",
            "CREATE INDEX by_code ON t(code)", "CREATE INDEX IF NOT EXISTS by_v ON t(v)", "CREATE UNIQUE INDEX once ON t(v)",
            "ALTER TABLE t ADD m INT", "ALTER TABLE t ADD m INT NOT NULL DEFAULT 5", "ALTER TABLE t DROP COLUMN spare",
            "ALTER TABLE t ALTER spare TYPE BIGINT", "ALTER TABLE t ALTER v TYPE BIGINT", "ALTER TABLE t ALTER v SET DEFAULT 5",
            "ALTER TABLE t ALTER v SET NOT NULL", "ALTER TABLE t RENAME v TO amount", "ALTER TABLE t RENAME TO moved",
            "ALTER TABLE t ADD CONSTRAINT positive CHECK (v > 0)", "ALTER TABLE t ADD CONSTRAINT single UNIQUE (v)",
            "ALTER TABLE t DROP CONSTRAINT uq", "ALTER TABLE s ADD CONSTRAINT parent FOREIGN KEY (v) REFERENCES t(id)",
            "CREATE TABLE child(id INT PRIMARY KEY, parent INT, CONSTRAINT parent FOREIGN KEY (parent) REFERENCES t(id))",
            "CREATE TABLE copy AS SELECT id, v FROM t", "TRUNCATE t", "DROP TABLE t", "DROP TABLE IF EXISTS t",
        ];
        var failures = new List<string>();

        // Act
        foreach (string sql in statements)
        {
            var before = await PlayAsync(engine, sql, change, Moment.StatementFirst, wire: null);
            var after = await PlayAsync(engine, sql, change, Moment.ChangeFirst, wire: null);
            foreach (var moment in new[] { Moment.BeforePlan, Moment.AfterPlan })
            {
                var actual = await PlayAsync(engine, sql, change, moment, wire: null);
                if (actual != before && actual != after) { failures.Add($"{moment} {sql}\n is     {actual}\n before {before}\n after  {after}"); }
            }
        }

        // Assert
        failures.ShouldBeEmpty();
    }

    [Theory(DisplayName = "Cohesion Test [Sql] - Replan: an upsert under an old snapshot gets a code to retry on, and the next transaction succeeds")]
    [InlineData("TRUNCATE t", false)]
    [InlineData("TRUNCATE t", true)]
    [InlineData("ALTER TABLE t ALTER spare TYPE BIGINT", false)]
    [InlineData("ALTER TABLE t ALTER spare TYPE BIGINT", true)]
    public async Task ExecuteAsync_ReplacedAfterBegin_ShouldReportRetryableCode(string change, bool wire)
    {
        // Arrange
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        var token = timeout.Token;
        await using var harness = await SqlClientTestHarness.StartAsync();
        var database = await harness.Engine.OpenDatabaseAsync(SqlClientTestHarness.DatabaseName, token);
        await using var editor = await database.CreateSessionAsync(token);
        await using var local = await database.CreateSessionAsync(token);
        await using var connection = await harness.Client.ConnectAsync(cancellationToken: token);
        foreach (string statement in _setup) { await editor.ExecuteAsync(statement, cancellationToken: token); }
        const string sql = insertTwo + "ON CONFLICT(id) DO UPDATE SET v=EXCLUDED.v+3";
        async Task RunAsync(string text)
        {
            if (wire) { await connection.ExecuteAsync(text, cancellationToken: token); }
            else { await local.ExecuteAsync(text, cancellationToken: token); }
        }
        await RunAsync("BEGIN ISOLATION LEVEL REPEATABLE READ");
        await editor.ExecuteAsync(change, cancellationToken: token);

        // Act
        var error = await Should.ThrowAsync<Exception>(() => RunAsync(sql));
        await RunAsync("COMMIT");
        await RunAsync(sql);

        // Assert
        var diagnostics = wire ? error.ShouldBeOfType<SqlClientException>().Diagnostics
            : error.ShouldBeAssignableTo<DatabaseTransactionAbortedException>()!.Diagnostics;
        diagnostics.ShouldHaveSingleItem().Code.ShouldBe("CS04006");
        diagnostics[0].Message.ShouldContain("in a new transaction", Case.Sensitive);
        (await RowsAsync(editor, "SELECT v FROM t WHERE id=2")).ShouldHaveSingleItem()[0].ShouldBe(change[0] == 'T' ? 2 : 5);
    }

    [Theory(DisplayName = "Cohesion Test [Sql] - Replan: a statement planned again inside the next publication is planned once more")]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ExecuteAsync_ReplannedBeforePublicationEnds_ShouldPlanOnceMore(bool transaction)
    {
        // Arrange: the first plan predates one TRUNCATE and fails while a second one has published
        // and still holds its marker, so the second plan reads the table that was just replaced.
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        var token = timeout.Token;
        await using var engine = SqlDatabaseEngine.Create("replan-publication", new());
        var database = await engine.CreateDatabaseAsync("db", token);
        await using var actor = await database.CreateSessionAsync(token);
        await using var editor = await database.CreateSessionAsync(token);
        foreach (string statement in _setup) { await editor.ExecuteAsync(statement, cancellationToken: token); }
        if (transaction) { await actor.ExecuteAsync("BEGIN ISOLATION LEVEL READ COMMITTED", cancellationToken: token); }
        const string sql = "INSERT INTO t(id,code,v) VALUES(5,50,5)";
        var published = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        using var resume = new ManualResetEventSlim();
        using var listener = new LockWaitListener(database.Name);
        listener.Observed = item => { if (item.EventName == "LockWaitStart") { resume.Set(); } };
        int attempts = 0;
        Task? second = null;
        SqlQueryExecutor.AfterPlan = (request, _) =>
        {
            if (request.Statement.SqlExpression.Text != sql || ++attempts != 1) { return; }
            editor.ExecuteAsync("TRUNCATE t", cancellationToken: token).AsTask().GetAwaiter().GetResult();
            SqlPlanExecutor.TruncatePublished = () => { published.TrySetResult(); resume.Wait(token); };
            second = DedicatedTestTask.Run(() => editor.ExecuteAsync("TRUNCATE t", cancellationToken: token).AsTask(), token);
            published.Task.Wait(token);
        };

        // Act
        try
        {
            var result = await DedicatedTestTask.Run(() => actor.ExecuteAsync(sql, cancellationToken: token).AsTask(), token).WaitAsync(token);
            await second.ShouldNotBeNull().WaitAsync(token);
            if (transaction) { await actor.ExecuteAsync("COMMIT", cancellationToken: token); }

            // Assert
            result.AffectedCount.ShouldBe(1);
            attempts.ShouldBe(3);
        }
        finally
        {
            resume.Set();
            SqlQueryExecutor.AfterPlan = null;
            SqlPlanExecutor.TruncatePublished = null;
        }
        (await RowsAsync(editor, "SELECT id FROM t")).ShouldBe([[5]]);
    }

    [Fact(DisplayName = "Cohesion Test [Sql] - Replan: an old snapshot stops after three attempts when the first one met a publication")]
    public async Task ExecuteAsync_OldSnapshotFailsDuringPublication_ShouldStopAfterThreeAttempts()
    {
        // Arrange: t is replaced after BEGIN, and the first attempt fails while a TRUNCATE of s
        // has published and holds its marker.
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        var token = timeout.Token;
        await using var engine = SqlDatabaseEngine.Create("replan-old", new());
        var database = await engine.CreateDatabaseAsync("db", token);
        await using var actor = await database.CreateSessionAsync(token);
        await using var editor = await database.CreateSessionAsync(token);
        foreach (string statement in _setup) { await editor.ExecuteAsync(statement, cancellationToken: token); }
        await actor.ExecuteAsync("BEGIN ISOLATION LEVEL REPEATABLE READ", cancellationToken: token);
        await editor.ExecuteAsync("TRUNCATE t", cancellationToken: token);
        const string sql = "INSERT INTO t(id,code,v) VALUES(5,50,5)";
        var published = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        using var resume = new ManualResetEventSlim();
        int attempts = 0;
        Task? second = null;
        SqlQueryExecutor.AfterPlan = (request, _) =>
        {
            if (request.Statement.SqlExpression.Text != sql || ++attempts != 1) { return; }
            SqlPlanExecutor.TruncatePublished = () => { published.TrySetResult(); resume.Wait(token); };
            second = DedicatedTestTask.Run(() => editor.ExecuteAsync("TRUNCATE s", cancellationToken: token).AsTask(), token);
            published.Task.Wait(token);
        };

        // Act
        DatabaseTransactionAbortedException error;
        try
        {
            error = await Should.ThrowAsync<DatabaseTransactionAbortedException>(
                () => DedicatedTestTask.Run(() => actor.ExecuteAsync(sql, cancellationToken: token).AsTask(), token).WaitAsync(token));
        }
        finally
        {
            resume.Set();
            SqlQueryExecutor.AfterPlan = null;
            SqlPlanExecutor.TruncatePublished = null;
        }
        await second.ShouldNotBeNull().WaitAsync(token);

        // Assert
        error.Diagnostics.ShouldHaveSingleItem().Code.ShouldBe("CS04006");
        attempts.ShouldBe(3);
    }

    private enum Moment { StatementFirst, ChangeFirst, BeforePlan, AfterPlan }

    private static int _databases;

    // Runs the statement and the change on tables of their own and returns what the statement gave
    // and what the database holds. With a wire the statement has run three times before, as a
    // repeated statement does.
    private static async Task<(string Outcome, string State)> PlayAsync(SqlDatabaseEngine engine, string sql, string change, Moment moment, SqlClientTestHarness? wire)
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        var token = timeout.Token;
        string name = wire is null ? "replan" + Interlocked.Increment(ref _databases).ToString(CultureInfo.InvariantCulture) : SqlClientTestHarness.DatabaseName;
        var database = wire is null ? await engine.CreateDatabaseAsync(name, token) : await engine.OpenDatabaseAsync(name, token);
        await using var editor = await database.CreateSessionAsync(token);
        await using var local = await database.CreateSessionAsync(token);
        await using var connection = wire is null ? null : await wire.Client.ConnectAsync(cancellationToken: token);
        var parameters = sql.Contains("@a", StringComparison.Ordinal) ? new Dictionary<string, object?> { ["a"] = 1 } : null;
        async Task<string> RunAsync()
        {
            if (connection is null)
            {
                var result = await local.ExecuteAsync(sql, parameters, token);
                if (result is not DatabaseResultSet set) { return "n=" + result.AffectedCount.ToString(CultureInfo.InvariantCulture); }
                await using (set)
                {
                    var text = new StringBuilder();
                    await foreach (var row in set.GetRowsAsync(token)) { Append(text, Enumerable.Range(0, row.FieldCount).Select(row.GetValue)); }
                    return text.ToString();
                }
            }
            if (!sql.StartsWith("SELECT", StringComparison.Ordinal))
            { return "n=" + (await connection.ExecuteAsync(sql, parameters, token)).ToString(CultureInfo.InvariantCulture); }
            var rows = new StringBuilder();
            foreach (var row in await connection.QueryAsync(sql, parameters, token)) { Append(rows, Enumerable.Range(0, row.FieldCount).Select(index => row[index])); }
            return rows.ToString();
        }
        try
        {
            if (wire is not null)
            {
                foreach (string statement in _setup) { await editor.ExecuteAsync(statement, cancellationToken: token); }
                for (int i = 0; i < 3; i++)
                {
                    await connection!.ExecuteAsync("BEGIN");
                    await RunAsync();
                    await connection.ExecuteAsync("ROLLBACK");
                }
            }
            else { foreach (string statement in _setup) { await editor.ExecuteAsync(statement, cancellationToken: token); } }

            string outcome;
            if (moment == Moment.ChangeFirst) { await editor.ExecuteAsync(change, cancellationToken: token); }
            if (moment is Moment.BeforePlan or Moment.AfterPlan)
            {
                int changed = 0;
                void Change(SqlQueryRequest request)
                {
                    if (request.Statement.SqlExpression.Text == sql && Interlocked.Exchange(ref changed, 1) == 0)
                    { editor.ExecuteAsync(change, cancellationToken: token).AsTask().GetAwaiter().GetResult(); }
                }
                if (moment == Moment.BeforePlan) { SqlQueryExecutor.BeforePlan = Change; }
                else { SqlQueryExecutor.AfterPlan = (request, _) => Change(request); }
                try { outcome = await DedicatedTestTask.Run(() => OutcomeAsync(RunAsync), token); }
                finally { SqlQueryExecutor.BeforePlan = null; SqlQueryExecutor.AfterPlan = null; }
                changed.ShouldBe(1);
            }
            else { outcome = await OutcomeAsync(RunAsync); }
            if (moment == Moment.StatementFirst) { await OutcomeAsync(async () => (await editor.ExecuteAsync(change, cancellationToken: token)).ToString()!); }
            return (outcome, await DescribeAsync(database, editor));
        }
        finally
        {
            if (wire is null)
            {
                await local.DisposeAsync();
                await editor.DisposeAsync();
                await engine.DropDatabaseAsync(name);
            }
            else
            {
                await editor.ExecuteAsync("DROP TABLE t");
                await editor.ExecuteAsync(change.EndsWith(" TO r", StringComparison.Ordinal) ? "DROP TABLE r" : "DROP TABLE s");
            }
        }
    }

    // Every table of the test with its columns, constraints, indexes and rows. A second read of t
    // goes through an index.
    private static async Task<string> DescribeAsync(SqlDatabase database, SqlDatabaseSession session)
    {
        var state = new StringBuilder();
        foreach (var table in database.Catalog.CaptureSnapshot().Tables.Where(table => table.Name != "users").OrderBy(table => table.Name, StringComparer.Ordinal))
        {
            state.Append(' ').Append(table.Name);
            Append(state, table.Columns.Select(column => $"{column.Name} {column.Type.Type} {column.IsNullable} {column.DefaultLiteral}"));
            Append(state, table.Constraints.Select(constraint => constraint.Name));
            Append(state, database.Catalog.GetIndexes(table.ObjectId).Select(index => index.Name).Order(StringComparer.Ordinal));
            foreach (var row in await RowsAsync(session, $"SELECT * FROM {table.Name} ORDER BY id")) { Append(state, row); }
            if (table.Name == "t" && table.FindColumn("v") is not null)
            { foreach (var row in await RowsAsync(session, "SELECT id FROM t WHERE v > 0 ORDER BY v, id")) { Append(state, row); } }
        }
        return state.ToString();
    }

    private static async Task<string> OutcomeAsync(Func<Task<string>> run)
    {
        try { return await run(); }
        catch (DatabaseException error)
        {
            // The planner and the executor have a code each for a table that does not exist.
            string text = error.Diagnostics.Count == 0 ? error.Message : error.Diagnostics[0].Code;
            return text == "CS01051" ? "CS01014" : text;
        }
        catch (SqlClientException error) { return error.Diagnostics.Count == 0 ? error.Message : error.Diagnostics[0].Code; }
    }

    private static void Append(StringBuilder text, IEnumerable<object?> values)
        => text.Append('(').AppendJoin(',', values.Select(value => Convert.ToString(value, CultureInfo.InvariantCulture))).Append(')');
}

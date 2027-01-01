using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;

using Assimalign.Cohesion.Database.Execution;
using Assimalign.Cohesion.Database.Sql.Internal;
using Assimalign.Cohesion.Database.Sql.Tests.TestObjects;
using Assimalign.Cohesion.Database.Storage.Tests.TestObjects;

using Shouldly;
using Xunit;

using static Assimalign.Cohesion.Database.Sql.Tests.SqlPartialIndexTests;

namespace Assimalign.Cohesion.Database.Sql.Tests;

/// <summary>
/// A statement that already runs reads its table to the end when another session drops or replaces
/// that table, whichever way the table stores its rows.
/// </summary>
[Collection(SqlLockWaitCollection.Name)]
public sealed class SqlClusteredRetirementTests
{
    private const string all = "SELECT id, note FROM x.t";
    private const string exchange = "CREATE UNIQUE {other} INDEX main ON x.t(id) WITH (DROP_EXISTING = ON)";
    private const string restore = "CREATE UNIQUE {storage} INDEX main ON x.t(id) WITH (DROP_EXISTING = ON)";

    public static TheoryData<string, bool> Changes()
    {
        var data = new TheoryData<string, bool>();
        foreach (string change in new[]
        {
            "DROP TABLE x.t", "DROP SCHEMA x CASCADE", "TRUNCATE TABLE x.t",
            "ALTER TABLE x.t RENAME COLUMN note TO label;DROP TABLE x.t",
            "ALTER TABLE x.t RENAME COLUMN note TO label;TRUNCATE TABLE x.t",
            "TRUNCATE TABLE x.t;DROP TABLE x.t",
            exchange, exchange + ";DROP TABLE x.t", exchange + ";" + restore,
            "ALTER TABLE x.t DROP CONSTRAINT main",
            "ALTER TABLE x.t ALTER COLUMN code TYPE BIGINT",
        })
        {
            data.Add(change, false);
            data.Add(change, true);
        }
        return data;
    }

    [Theory(DisplayName = "Cohesion Test [Sql] - Retirement: a running statement reads a dropped or replaced table to its end in both storage forms")]
    [MemberData(nameof(Changes))]
    public async Task ExecuteAsync_TableRetiredBesideStatement_ShouldReadToItsEnd(string change, bool reading)
    {
        // Arrange
        await using var engine = SqlDatabaseEngine.Create("retirement", new());
        string[] statements =
        [
            all,
            all + " WHERE id BETWEEN 100 AND 299",
            all + " WHERE code = 3",
            "SELECT code FROM x.t WHERE code BETWEEN 2 AND 4",
            "SELECT o.id, (SELECT t.note FROM x.t WHERE t.id = o.id) FROM other o",
            "SELECT o.id FROM other o WHERE EXISTS (SELECT 1 FROM x.t WHERE t.code = o.id AND t.note LIKE '%5')",
            "SELECT o.id, t.note FROM other o JOIN x.t ON t.id = o.id",
            "INSERT INTO other SELECT id FROM x.t WHERE note LIKE '%5'",
            "CREATE TABLE copy AS " + all,
        ];
        var failures = new List<string>();

        // Act
        foreach (string sql in statements)
        {
            // The entries of by_code answer the read of code alone, so it decodes no row at which the change could come.
            if (reading && sql.StartsWith("SELECT code", StringComparison.Ordinal)) { continue; }
            // A join and a write hold the tables that they read, so the change would wait for the statement it runs in.
            if (reading && (sql.Contains(" JOIN ", StringComparison.Ordinal) || sql.StartsWith("INSERT", StringComparison.Ordinal))) { continue; }
            // A statement that creates a table keeps every schema until it ends.
            if (change.StartsWith("DROP SCHEMA", StringComparison.Ordinal) && sql.StartsWith("CREATE", StringComparison.Ordinal)) { continue; }
            string records = await PlayAsync(engine, sql, change, "NONCLUSTERED", reading);
            string leaves = await PlayAsync(engine, sql, change, "CLUSTERED", reading);
            if (leaves != records) { failures.Add($"{sql}\n records {records}\n leaves  {leaves}"); }
            // Nothing that happens after the first row is read may change the answer.
            if (reading)
            {
                string alone = await PlayAsync(engine, sql, "", "CLUSTERED", reading);
                if (leaves != alone) { failures.Add($"{sql}\n alone  {alone}\n leaves {leaves}"); }
            }
        }

        // Assert
        failures.ShouldBeEmpty();
    }

    private static int _databases;

    // Makes the change either after the statement is planned or when it decodes the first row of the table.
    private static async Task<string> PlayAsync(SqlDatabaseEngine engine, string sql, string change, string storage, bool reading)
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(60));
        var token = timeout.Token;
        string name = "retired" + Interlocked.Increment(ref _databases).ToString(CultureInfo.InvariantCulture);
        change = change.Replace("{storage}", storage, StringComparison.Ordinal)
            .Replace("{other}", storage == "CLUSTERED" ? "NONCLUSTERED" : "CLUSTERED", StringComparison.Ordinal);
        var db = await engine.CreateDatabaseAsync(name, token);
        string outcome;
        await using (var editor = await db.CreateSessionAsync(token))
        await using (var session = await db.CreateSessionAsync(token))
        {
            await Execute(editor, "CREATE SCHEMA x");
            await Execute(editor, $"CREATE TABLE x.t(id INT NOT NULL, code INT, note TEXT, CONSTRAINT main PRIMARY KEY {storage} (id))");
            await Execute(editor, "CREATE INDEX by_code ON x.t(code)");
            await Execute(editor, "INSERT INTO x.t SELECT n, n % 7, 'row ' || CAST(n AS VARCHAR(9)) FROM GENERATE_SERIES(1, 300) AS s(n)");
            await Execute(editor, "CREATE TABLE other(id INT)");
            await Execute(editor, "INSERT INTO other VALUES(1),(2),(300),(301)");
            ulong owner = db.Catalog.Tables.Single(table => table.Name == "t").ObjectId;
            int changed = 0;
            void Change()
            {
                if (Interlocked.Exchange(ref changed, 1) != 0) { return; }
                foreach (string part in change.Split(';', StringSplitOptions.RemoveEmptyEntries))
                { editor.ExecuteAsync(part, cancellationToken: token).AsTask().GetAwaiter().GetResult(); }
                db.Catalog.TryGetRetiredMainTree(owner, out _).ShouldBe(change.Length != 0 && storage == "CLUSTERED");
            }
            if (reading) { SqlPlanExecutor.RowDecoded = values => { if (values.Length == 3) { Change(); } }; }
            else { SqlQueryExecutor.AfterPlan = (request, _) => { if (request.Statement.SqlExpression.Text == sql) { Change(); } }; }
            try { outcome = await DedicatedTestTask.Run(() => RunAsync(session, sql, token), token); }
            finally { SqlPlanExecutor.RowDecoded = null; SqlQueryExecutor.AfterPlan = null; }
            changed.ShouldBe(1, sql);
            // Record pages stay when a constraint beside them goes, so their table is not retired.
            if (db.Catalog.Tables.All(table => table.ObjectId != owner))
            {
                // The tree goes with its last reader. The pages follow, and nothing else is lost.
                await ReclamationWait.WaitDoneAsync(db, [owner], token);
                db.Catalog.TryGetRetiredMainTree(owner, out _).ShouldBeFalse();
                SqlTableReclamationTests.AssertPageAccounting(db, owner);
            }
        }
        await engine.DropDatabaseAsync(name);
        return outcome;
    }

    private static async Task<string> RunAsync(SqlDatabaseSession session, string sql, CancellationToken token)
    {
        try
        {
            var result = await session.ExecuteAsync(sql, cancellationToken: token);
            if (result is not DatabaseResultSet set) { return "n=" + result.AffectedCount.ToString(CultureInfo.InvariantCulture); }
            var rows = new List<string>();
            await using (set)
            {
                await foreach (var row in set.GetRowsAsync(token))
                { rows.Add(string.Join('|', Enumerable.Range(0, row.FieldCount).Select(row.GetValue))); }
            }
            rows.Sort(StringComparer.Ordinal);
            return rows.Count.ToString(CultureInfo.InvariantCulture) + ": " + string.Join(' ', rows);
        }
        catch (DatabaseException error)
        {
            // The planner and the executor have a code each for a table that does not exist.
            string text = error.Diagnostics.Count == 0 ? error.Message : error.Diagnostics[0].Code;
            return text == "CS01051" ? "CS01014" : text;
        }
    }
}

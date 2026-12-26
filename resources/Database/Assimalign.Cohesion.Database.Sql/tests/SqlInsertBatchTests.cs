using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;

using Shouldly;
using Xunit;
using Xunit.Abstractions;

using Assimalign.Cohesion.Database.Execution;
using Assimalign.Cohesion.Database.Sql.Client;
using Assimalign.Cohesion.Database.Sql.Client.Tests;
using Assimalign.Cohesion.Database.Sql.Internal;
using Assimalign.Cohesion.Database.Sql.Tests.TestObjects;

namespace Assimalign.Cohesion.Database.Sql.Tests;

[Collection(nameof(SqlDatabaseEventSourceCollection))]
public sealed partial class SqlInsertBatchTests
{
    private readonly ITestOutputHelper _output;

    public SqlInsertBatchTests(ITestOutputHelper output) { _output = output; }

    [Fact(DisplayName = "Cohesion Test [Sql] - INSERT SELECT keeps one batch above the transaction's own memory")]
    public async Task ExecuteAsync_GrowingSource_ShouldBoundHeapAndGrant()
    {
        if (!HeapProcess.IsChild)
        {
            await HeapProcess.RunAsync(_output, ExecuteAsync_GrowingSource_ShouldBoundHeapAndGrant);
            return;
        }

        // Arrange
        await using var engine = SqlDatabaseEngine.Create("heap", new());
        var database = await engine.CreateDatabaseAsync("db");
        await using var session = await database.CreateSessionAsync();
        await SetupAsync(session, "CREATE TABLE src(i INT)", "CREATE TABLE dst(i INT)");
        await MeasureAsync(2048);

        // Act
        var small = await MeasureAsync(5000);
        var large = await MeasureAsync(50000);
        var first = await MeasureAsync(10000);
        var second = await MeasureAsync(100000);

        // Assert
        large.Heap.ShouldBeLessThan(small.Heap + 512 * 1024);
        first.Peak.ShouldBe(1024 * 192L);
        second.Peak.ShouldBe(first.Peak);

        async Task<(long Heap, long Peak)> MeasureAsync(int count)
        {
            await SetupAsync(session, "TRUNCATE TABLE src",
                $"INSERT INTO src SELECT i FROM generate_series(1,{count}) s(i)", "BEGIN");
            long last = 0;
            SqlPlanExecutor.AfterInsertApplied = () =>
            {
                if (count is 5000 or 50000) { last = GC.GetTotalMemory(true); }
            };
            try { (await session.ExecuteAsync("INSERT INTO dst SELECT i FROM src")).AffectedCount.ShouldBe(count); }
            finally { SqlPlanExecutor.AfterInsertApplied = null; }
            long excess = last == 0 ? 0 : last - GC.GetTotalMemory(true);
            if (count is 5000 or 50000) { last.ShouldBeGreaterThan(0); }
            var metrics = session.LastStatementMetrics.ShouldNotBeNull();
            metrics.HashMemoryBytes.ShouldBe(0);
            _output.WriteLine($"Rows {count}, heap delta {excess}, charged peak {metrics.PeakHashMemoryBytes}");
            await session.ExecuteAsync("ROLLBACK");
            return (excess, metrics.PeakHashMemoryBytes);
        }
    }

    [Theory(DisplayName = "Cohesion Test [Sql] - INSERT SELECT fills a bracket by count, grant share or one oversized row")]
    [InlineData(67108864, 2049, "i,i", 3, 278528)]
    [InlineData(65536, 7, "i,i+1", 3, 816)]
    [InlineData(65536, 3, "i,RPAD('a',1024,'x')", 3, 2344)]
    [InlineData(4096, 2, "i,RPAD('b',4096,'y')", 2, 4096)]
    public async Task ExecuteAsync_BatchBound_ShouldLimitEachBracket(int budget, int count, string columns, int brackets, long peak)
    {
        // Arrange
        await using var engine = SqlDatabaseEngine.Create("size", new() { StatementMemoryBudget = budget });
        var database = await engine.CreateDatabaseAsync("db");
        await using var session = await database.CreateSessionAsync();
        await SetupAsync(session, "CREATE TABLE src(i INT)", $"INSERT INTO src SELECT i FROM generate_series(1,{count}) s(i)",
            $"CREATE TABLE dst(i INT,j {(columns.StartsWith("i,i", StringComparison.Ordinal) ? "INT" : "TEXT")})");
        int applied = 0;
        SqlPlanExecutor.AfterInsertApplied = () => applied++;

        // Act
        DatabaseResult result;
        try { result = await session.ExecuteAsync("INSERT INTO dst SELECT " + columns + " FROM src"); }
        finally { SqlPlanExecutor.AfterInsertApplied = null; }

        // Assert
        result.AffectedCount.ShouldBe(count);
        applied.ShouldBe(brackets);
        session.LastStatementMetrics!.PeakHashMemoryBytes.ShouldBe(peak);
        session.LastStatementMetrics.HashMemoryBytes.ShouldBe(0);
    }

    [Theory(DisplayName = "Cohesion Test [Sql] - Whole INSERT batches admit two INTs at 272 bytes and reject one more row")]
    [InlineData("ON CONFLICT (i) DO UPDATE SET i=EXCLUDED.i", "")]
    [InlineData("ON CONFLICT (i) DO UPDATE SET j=EXCLUDED.j RETURNING nextval('s')", "")]
    [InlineData("RETURNING nextval('s')", ",k BIGINT DEFAULT nextval('s')")]
    public async Task ExecuteAsync_WholeBatch_ShouldChargeInputBeforeApply(string suffix, string column)
    {
        // Arrange
        const int count = 16;
        const int budget = count * 272;
        await using var engine = SqlDatabaseEngine.Create("whole", new() { StatementMemoryBudget = budget });
        var database = await engine.CreateDatabaseAsync("db");
        await using var session = await database.CreateSessionAsync();
        await SetupAsync(session, "CREATE SEQUENCE s", "CREATE TABLE src(i INT,j INT)",
            $"CREATE TABLE dst(i INT PRIMARY KEY,j INT{column})",
            "INSERT INTO src SELECT i,i FROM generate_series(1,17) s(i)");
        int applied = 0;
        SqlPlanExecutor.AfterInsertApplied = () => applied++;

        // Act
        try
        {
            var failure = await Should.ThrowAsync<DatabaseException>(async () =>
                await session.ExecuteAsync($"INSERT INTO dst(i,j) SELECT i,j FROM src {suffix}"));

            // Assert
            failure.Diagnostics.ShouldHaveSingleItem().Code.ShouldBe("CS05067");
            applied.ShouldBe(0);
            session.LastStatementMetrics!.PeakHashMemoryBytes.ShouldBeInRange(budget - 136L, (long)budget);
            session.LastStatementMetrics.HashMemoryBytes.ShouldBe(0);
            // A sequence projection retains 96 more bytes per returned BIGINT.
            int fit = suffix.Contains("RETURNING", StringComparison.Ordinal) ? budget / (272 + 96) : count;
            var result = await session.ExecuteAsync($"INSERT INTO dst(i,j) SELECT i,j FROM src WHERE i<={fit} {suffix}");
            if (result is DatabaseResultSet rows) { await rows.DisposeAsync(); }
            result.AffectedCount.ShouldBe(fit);
            applied.ShouldBe(1);
            session.LastStatementMetrics!.PeakHashMemoryBytes.ShouldBe(fit == count ? budget : fit * 368L);
        }
        finally { SqlPlanExecutor.AfterInsertApplied = null; }
    }

    [Theory(DisplayName = "Cohesion Test [Sql] - A self reference can name a row of a later bracket")]
    [InlineData("")]
    [InlineData(" DEFERRABLE INITIALLY DEFERRED")]
    public async Task ExecuteAsync_LaterParent_ShouldFindIt(string timing)
    {
        // Arrange
        await using var engine = SqlDatabaseEngine.Create("self", new() { StatementMemoryBudget = 4096 });
        await using var session = await (await engine.CreateDatabaseAsync("db")).CreateSessionAsync();
        await SetupAsync(session, $"CREATE TABLE dst(i INT PRIMARY KEY,j INT REFERENCES dst(i){timing})",
            "CREATE TABLE src(i INT,j INT)", "INSERT INTO src VALUES(1,2),(2,3),(3,NULL)");
        int applied = 0;
        SqlPlanExecutor.AfterInsertApplied = () => applied++;

        // Act
        DatabaseResult result;
        try { result = await session.ExecuteAsync("INSERT INTO dst SELECT i,j FROM src"); }
        finally { SqlPlanExecutor.AfterInsertApplied = null; }

        // Assert
        result.AffectedCount.ShouldBe(3);
        applied.ShouldBe(3);
        (await ReadAsync(session, "SELECT i FROM dst ORDER BY i")).ShouldBe(new int[][] { [1], [2], [3] });
    }

    [Theory(DisplayName = "Cohesion Test [Sql] - Conflict results share the INSERT grant even with a cascading update")]
    [InlineData("DO NOTHING")]
    [InlineData("DO UPDATE SET v=EXCLUDED.v")]
    public async Task ExecuteAsync_ConflictReturning_ShouldRefuseExcessRows(string action)
    {
        // Arrange
        await using var engine = SqlDatabaseEngine.Create("conflict", new() { StatementMemoryBudget = 32768 });
        await using var session = await (await engine.CreateDatabaseAsync("db")).CreateSessionAsync();
        await SetupAsync(session, "CREATE TABLE src(i INT)", "INSERT INTO src VALUES(1),(2),(3),(4),(5)",
            "CREATE TABLE dst(i INT PRIMARY KEY,v INT UNIQUE)", "INSERT INTO dst VALUES(1,0)",
            "CREATE TABLE child(v INT REFERENCES dst(v) ON UPDATE CASCADE)", "INSERT INTO child VALUES(0)");
        // The cascade and a narrow result fit on their own.
        string insert = $"INSERT INTO dst SELECT i,i FROM src WHERE i>0 ON CONFLICT(i) {action}";

        // Act
        var refusal = await Should.ThrowAsync<DatabaseException>(() =>
            session.ExecuteAsync(insert + " RETURNING RPAD(CAST(i AS TEXT),8192,'x')").AsTask());

        // Assert
        refusal.Diagnostics.ShouldHaveSingleItem().Code.ShouldBe("CS05067");
        session.LastStatementMetrics!.HashMemoryBytes.ShouldBe(0);
        (await ReadAsync(session, "SELECT i,v FROM dst")).ShouldBe(new int[][] { [1, 0] });
        (await ReadAsync(session, "SELECT v FROM child")).ShouldBe(new int[][] { [0] });
        (await ReadAsync(session, insert + " RETURNING i")).Length.ShouldBe(action == "DO NOTHING" ? 4 : 5);
        (await ReadAsync(session, "SELECT v FROM child"))[0][0].ShouldBe(action == "DO NOTHING" ? 0 : 1);
    }

    private const string returning = "INSERT INTO dst SELECT i FROM src ORDER BY i DESC RETURNING i";
    private const string overflow = "INSERT INTO dst SELECT i+10 FROM src RETURNING RPAD(CAST(i AS TEXT),512,'x')";
    private static readonly string[] _returningSetup =
        ["CREATE TABLE src(i INT)", "CREATE TABLE dst(i INT)", "INSERT INTO src VALUES(3),(1),(5),(2),(4)"];

    [Fact(DisplayName = "Cohesion Test [Sql] - One RETURNING result covers every batch and refuses excess retained rows")]
    public async Task ExecuteAsync_Returning_ShouldCombineRowsAndUndoOverflow()
    {
        // Arrange
        await using var engine = SqlDatabaseEngine.Create("returning", new() { StatementMemoryBudget = 4096 });
        await using var session = await (await engine.CreateDatabaseAsync("db")).CreateSessionAsync();
        await SetupAsync(session, _returningSetup);

        // Act
        await using var result = (DatabaseResultSet)await session.ExecuteAsync(returning);
        var rows = new List<int>();
        await foreach (var row in result.GetRowsAsync(CancellationToken.None)) { rows.Add((int)row.GetValue(0)!); }
        var failure = await Should.ThrowAsync<DatabaseException>(async () => await session.ExecuteAsync(overflow));

        // Assert
        result.AffectedCount.ShouldBe(5);
        rows.ShouldBe([5, 4, 3, 2, 1]);
        failure.Diagnostics.ShouldHaveSingleItem().Code.ShouldBe("CS05067");
        session.LastStatementMetrics!.HashMemoryBytes.ShouldBe(0);
        (await ReadAsync(session, "SELECT i FROM dst ORDER BY i DESC")).Select(row => row[0]).ShouldBe(rows);
    }

    [Fact(DisplayName = "Cohesion Test [Sql] - Wire RETURNING sends one result and keeps the session after a late budget refusal")]
    public async Task QueryAsync_Returning_ShouldPrepareOnlyTheLastBracket()
    {
        // Arrange
        await using var harness = await SqlClientTestHarness.StartAsync(configureEngine: o => o.StatementMemoryBudget = 4096);
        var token = SqlClientTestHarness.Timeout(30);
        await using var connection = await harness.Client.ConnectAsync(token);
        foreach (string sql in _returningSetup) { await connection.ExecuteAsync(sql, cancellationToken: token); }

        // Act
        var result = await connection.QueryAsync(returning, cancellationToken: token);
        var failure = await Should.ThrowAsync<SqlClientException>(async () =>
            await connection.QueryAsync(overflow, cancellationToken: token));

        // Assert
        result.AffectedCount.ShouldBe(5);
        result.Select(row => (int)row[0]!).ShouldBe([5, 4, 3, 2, 1]);
        failure.Diagnostics.ShouldHaveSingleItem().Code.ShouldBe("CS05067");
        failure.ConnectionUsable.ShouldBeTrue();
        var stored = await connection.QueryAsync("SELECT i FROM dst ORDER BY i DESC", cancellationToken: token);
        stored.Select(row => (int)row[0]!).ShouldBe([5, 4, 3, 2, 1]);
    }

    private static async Task SetupAsync(SqlDatabaseSession session, params string[] statements)
    {
        foreach (string sql in statements)
        {
            var result = await session.ExecuteAsync(sql, cancellationToken: CancellationToken.None);
            result.Status.ShouldBe(DatabaseResultStatus.Success, sql);
        }
    }

    private static Task<int[][]> ReadAsync(SqlDatabaseSession session, string sql)
        => SqlDmlSourceMemoryFixture.ReadAsync(session, sql);
}

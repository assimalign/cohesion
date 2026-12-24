using System;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;

using Shouldly;
using Xunit;

using Assimalign.Cohesion.Database.Execution;
using Assimalign.Cohesion.Database.Sql.Internal;
using Assimalign.Cohesion.Database.Transactions;

namespace Assimalign.Cohesion.Database.Sql.Tests;

public sealed partial class SqlInsertBatchTests
{
    [Theory(DisplayName = "Cohesion Test [Sql] - An open INSERT scan keeps its snapshot across a committed source change")]
    [InlineData("INSERT INTO src VALUES(8,80)")]
    [InlineData("ALTER TABLE src ADD extra INT DEFAULT 7")]
    [InlineData("ALTER TABLE src DROP COLUMN extra")]
    [InlineData("TRUNCATE TABLE src")]
    [InlineData("ALTER TABLE src RENAME TO renamed")]
    [InlineData("DROP TABLE src")]
    public async Task ExecuteAsync_ConcurrentSourceChange_ShouldKeepSnapshot(string change)
    {
        foreach (var level in new[] { IsolationLevel.ReadCommitted, IsolationLevel.Snapshot, IsolationLevel.Serializable })
        {
            // Arrange
            using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(30));
            var token = deadline.Token;
            await using var engine = SqlDatabaseEngine.Create("snapshot", new() { StatementMemoryBudget = 4096 });
            var database = await engine.CreateDatabaseAsync("db", token);
            await using var reader = await database.CreateSessionAsync(token);
            await using var writer = await database.CreateSessionAsync(token);
            await SetupAsync(reader, "CREATE TABLE src(i INT,k INT)", "INSERT INTO src VALUES(1,10),(2,20),(3,30),(4,40)",
                "CREATE TABLE dst(i INT,k INT)");
            if (change.Contains("DROP COLUMN", StringComparison.Ordinal))
            { await SetupAsync(writer, "ALTER TABLE src ADD extra INT DEFAULT 7"); }

            const string insert = "INSERT INTO dst SELECT i,k FROM src";
            int gaps = 0;
            SqlPlanExecutor.BetweenInsertBatches = async () =>
            {
                if (++gaps == 1)
                {
                    var result = await writer.ExecuteAsync(change, cancellationToken: token);
                    result.Status.ShouldBe(DatabaseResultStatus.Success);
                }
            };

            // Act
            DatabaseResult copied;
            try
            {
                if (level == IsolationLevel.Serializable)
                {
                    // Serializable is a coordinator option. The SQL session refuses that BEGIN.
                    var transaction = await database.Coordinator.BeginAsync(level, token);
                    var executor = new SqlQueryExecutor(database.DataStorage, database.Catalog, database.IndexManager, database.Definitions);
                    copied = await executor.ExecuteAsync(SqlQueryRequest.FromSql(insert),
                        new SqlStatementContext(transaction, database.Coordinator), token);
                    await database.Coordinator.CommitAsync(transaction, token);
                }
                else
                {
                    await using var transaction = await reader.BeginTransactionAsync(level, token);
                    copied = await reader.ExecuteAsync(insert, cancellationToken: token);
                    await transaction.CommitAsync(token);
                }
            }
            finally { SqlPlanExecutor.BetweenInsertBatches = null; }

            // Assert
            gaps.ShouldBe(3);
            copied.AffectedCount.ShouldBe(4);
            (await ReadAsync(writer, "SELECT i,k FROM dst ORDER BY i"))
                .ShouldBe(new int[][] { [1, 10], [2, 20], [3, 30], [4, 40] });
        }
    }

    [Theory(DisplayName = "Cohesion Test [Sql] - INSERT and SELECT report the same temp refusal and succeed with space")]
    [InlineData("SELECT a.i FROM src a JOIN src b ON a.i=b.i")]
    [InlineData("SELECT i FROM src ORDER BY i DESC")]
    [InlineData("SELECT i FROM src GROUP BY i")]
    [InlineData("SELECT DISTINCT i FROM src")]
    [InlineData("SELECT i FROM dst")]
    public async Task ExecuteAsync_SpilledSource_ShouldShareSelectRefusal(string select)
    {
        foreach (long quota in new[] { 0L, 67108864L })
        {
            // Arrange
            var folder = Directory.CreateTempSubdirectory("insert-spill-");
            try
            {
                await using var engine = SqlDatabaseEngine.Create("spill", new()
                {
                    TempDirectory = folder.FullName,
                    StatementTempSpaceQuota = quota,
                    StatementMemoryBudget = 262144,
                });
                var database = await engine.CreateDatabaseAsync("db");
                await using var session = await database.CreateSessionAsync();
                await SetupAsync(session, "CREATE TABLE src(i INT)", "CREATE TABLE dst(i INT)");
                bool self = select == "SELECT i FROM dst";
                string table = self ? "dst" : "src";
                await SetupAsync(session, $"INSERT INTO {table} SELECT i FROM generate_series(1,4000) s(i)");

                // Act
                string read = await ExecuteAsync(select);
                string write = await ExecuteAsync("INSERT INTO dst " + select);

                // Assert
                write.ShouldBe(read);
                if (quota == 0) { read.ShouldBe("CK05002"); }
                else { read.ShouldBe("4000"); }
                session.LastStatementMetrics!.HashMemoryBytes.ShouldBe(0);
                (await ReadAsync(session, "SELECT COUNT(*) FROM dst"))[0][0]
                    .ShouldBe((self ? 4000 : 0) + (quota == 0 ? 0 : 4000));

                async Task<string> ExecuteAsync(string sql)
                {
                    try
                    {
                        var result = await session.ExecuteAsync(sql);
                        if (result is not DatabaseResultSet rows) { return result.AffectedCount.ToString(); }
                        await using var reader = rows;
                        int count = 0;
                        await foreach (var _ in reader.GetRowsAsync(CancellationToken.None)) { count++; }
                        return count.ToString();
                    }
                    catch (DatabaseException error) { return error.Diagnostics.ShouldHaveSingleItem().Code!; }
                }
            }
            finally { folder.Delete(recursive: true); }
        }
    }

    [Theory(DisplayName = "Cohesion Test [Sql] - WITH and JSON_VALUE sources exceed a result grant without retaining every row")]
    [InlineData("WITH x AS (SELECT i FROM src) INSERT INTO dst SELECT i FROM x")]
    [InlineData("INSERT INTO dst SELECT JSON_VALUE('[7]', '$[0]' RETURNING INT) FROM src")]
    public async Task ExecuteAsync_WideSource_ShouldBoundRetention(string insert)
    {
        // Arrange
        var folder = Directory.CreateTempSubdirectory("insert-source-");
        try
        {
            await using var engine = SqlDatabaseEngine.Create("source", new()
            { TempDirectory = folder.FullName, StatementMemoryBudget = 262144 });
            await using var session = await (await engine.CreateDatabaseAsync("db")).CreateSessionAsync();
            await SetupAsync(session, "CREATE TABLE src(i INT)", "CREATE TABLE dst(i INT)",
                "INSERT INTO src SELECT i FROM generate_series(1,4000) s(i)");

            // Act
            var result = await session.ExecuteAsync(insert);

            // Assert
            result.AffectedCount.ShouldBe(4000);
            session.LastStatementMetrics!.PeakHashMemoryBytes.ShouldBeInRange(1L, 262144L);
            if (insert.StartsWith("WITH", StringComparison.Ordinal))
            {
                var plan = await SqlPredicateExecutionTests.RowsAsync(session, "EXPLAIN " + insert);
                plan.Take(2).Select(row => row[2]).ShouldBe(["InsertSelect", "With"]);
            }
            else { (await ReadAsync(session, "SELECT COUNT(*) FROM dst WHERE i=7"))[0][0].ShouldBe(4000); }
        }
        finally { folder.Delete(recursive: true); }
    }

    [Fact(DisplayName = "Cohesion Test [Sql] - The SELECT sort initializes an INSERT limit once")]
    public async Task ExecuteAsync_SortedLimit_ShouldDrawOnce()
    {
        // Arrange
        await using var engine = SqlDatabaseEngine.Create("sort", new());
        await using var session = await (await engine.CreateDatabaseAsync("db")).CreateSessionAsync();
        await SetupAsync(session, "CREATE TABLE src(i INT)", "INSERT INTO src VALUES(2),(1)",
            "CREATE TABLE dst(i INT)", "CREATE SEQUENCE s START 1");

        // Act
        var result = await session.ExecuteAsync("INSERT INTO dst SELECT i FROM src ORDER BY i LIMIT nextval('s')");

        // Assert
        result.AffectedCount.ShouldBe(1);
        (await ReadAsync(session, "SELECT i FROM dst")).ShouldBe(new int[][] { [1] });
        (await ReadAsync(session, "SELECT nextval('s')")).ShouldBe(new int[][] { [2] });
    }

    [Fact(DisplayName = "Cohesion Test [Sql] - Checkpoints bound the journal during a large INSERT SELECT")]
    public async Task ExecuteAsync_JournalLimit_ShouldAllowCheckpointsBetweenBrackets()
    {
        // Arrange
        const long limit = 2 * 1024 * 1024;
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(60));
        await using var engine = SqlDatabaseEngine.Create("journal", new()
        {
            CheckpointJournalSize = limit / 4,
            JournalSizeLimit = limit,
            StatementMemoryBudget = 8 * 1024 * 1024,
        });
        var database = await engine.CreateDatabaseAsync("db");
        await using var session = await database.CreateSessionAsync();
        await SetupAsync(session, "CREATE TABLE src(i INT)", "CREATE TABLE dst(v TEXT)",
            "INSERT INTO src SELECT i FROM generate_series(1,12000) s(i)");
        // The apply hook runs before the bracket appends its page images. Sample the
        // journal after each bracket and when it wakes the worker, before the checkpoint.
        var storage = database.DataStorage;
        var wake = storage.OnCheckpointNeeded;
        long peak = 0;
        int requests = 0;
        storage.OnCheckpointNeeded = () =>
        {
            peak = Math.Max(peak, storage.JournalLength);
            requests++;
            wake?.Invoke();
        };
        SqlPlanExecutor.BetweenInsertBatches = () =>
        {
            peak = Math.Max(peak, storage.JournalLength);
            return Task.CompletedTask;
        };

        // Act
        DatabaseResult result;
        try
        {
            result = await session.ExecuteAsync("INSERT INTO dst SELECT RPAD(CAST(i AS TEXT),1024,'x') FROM src",
                cancellationToken: deadline.Token);
        }
        finally
        {
            SqlPlanExecutor.BetweenInsertBatches = null;
            storage.OnCheckpointNeeded = wake;
        }

        // Assert
        result.AffectedCount.ShouldBe(12000);
        _output.WriteLine($"Peak journal length {peak} bytes over {requests} checkpoint requests");
        peak.ShouldBeInRange(limit / 4, limit + 256 * 1024);
        requests.ShouldBeGreaterThan(1);
    }
}

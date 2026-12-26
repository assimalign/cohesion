using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;

using Shouldly;
using Xunit;

using Assimalign.Cohesion.Database.Indexing;
using Assimalign.Cohesion.Database.Sql.Internal;
using Assimalign.Cohesion.Database.Sql.Tests.TestObjects;
using Assimalign.Cohesion.Database.Transactions;

namespace Assimalign.Cohesion.Database.Sql.Tests;

/// <summary>
/// Checks index builds that sort their entries in several runs.
/// </summary>
[Collection(SqlTimingCollection.Name)]
public sealed class SqlIndexBuildRunTests
{
    [Theory(DisplayName = "Cohesion Test [Sql] - CREATE INDEX: Should store the same entries for every snapshot as an index that writes kept")]
    [InlineData(1, "", "(a DESC NULLS LAST, b)")]
    [InlineData(2, "", "(b) INCLUDE (c, a)")]
    [InlineData(3, "", "(a) WHERE c > 40")]
    [InlineData(4, "", "(b, a DESC NULLS FIRST) INCLUDE (c) WHERE a IS NOT NULL")]
    [InlineData(5, "UNIQUE ", "(a, id)")]
    [InlineData(6, "", "(id)")]
    public async Task CreateIndex_RandomVersions_ShouldMatchIndexKeptByWrites(int seed, string unique, string definition)
    {
        // Arrange: a run holds about 200 entries under this budget.
        using var guard = new CancellationTokenSource(TimeSpan.FromMinutes(2));
        var random = new Random(seed);
        await using var engine = SqlDatabaseEngine.Create("index-runs", new()
        {
            StatementMemoryBudget = 16 * 1024,
            MaintenanceInterval = TimeSpan.FromHours(1),
        });
        SqlExecutionBudget.UseDefaultParseLimit(engine);
        var database = await engine.CreateDatabaseAsync("db", guard.Token);
        await using var writer = await database.CreateSessionAsync(guard.Token);
        await using var early = await database.CreateSessionAsync(guard.Token);
        await using var late = await database.CreateSessionAsync(guard.Token);
        await using var current = await database.CreateSessionAsync(guard.Token);
        await SqlPartialIndexTests.Execute(writer, "CREATE TABLE t(id INT, a INT, b VARCHAR(20), c INT)");
        await SqlPartialIndexTests.Execute(writer, $"CREATE {unique}INDEX kept ON t{definition}");
        for (int id = 0; id < 1_500; id += 10)
        {
            await SqlPartialIndexTests.Execute(writer, "INSERT INTO t VALUES " + string.Join(',', Enumerable.Range(id, 10).Select(Row)));
        }
        await using var before = await early.BeginTransactionAsync(IsolationLevel.Snapshot, guard.Token);
        await ChangeAsync(150);
        await using var between = await late.BeginTransactionAsync(IsolationLevel.Snapshot, guard.Token);
        await ChangeAsync(150);
        var brackets = new List<int>();
        SqlPlanExecutor.IndexBuildBoundary = (stage, count, _) => { if (stage == "chunk-committed") { brackets.Add(count); } };

        // Act
        try { await SqlPartialIndexTests.Execute(writer, $"CREATE {unique}INDEX built ON t{definition}"); }
        finally { SqlPlanExecutor.IndexBuildBoundary = null; }

        // Assert
        await using var after = await current.BeginTransactionAsync(IsolationLevel.Snapshot, guard.Token);
        foreach (var snapshot in new[] { before, between, after })
        {
            var expected = await ReadAsync("kept", snapshot.Context);
            expected.Count.ShouldBeGreaterThan(500);
            (await ReadAsync("built", snapshot.Context)).ShouldBe(expected);
        }
        brackets.ShouldAllBe(count => count <= 64);
        brackets.Count(count => count < 64).ShouldBeGreaterThan(2, "each run ends with a bracket that is not full");
        writer.LastStatementMetrics!.HashMemoryBytes.ShouldBe(0);
        // One run, and the array that it outgrew.
        writer.LastStatementMetrics.PeakHashMemoryBytes.ShouldBeLessThanOrEqualTo(8 * 1024 + 4_120);

        string Row(int id) => $"({id}, {Number(30)}, {(random.Next(6) == 0 ? "NULL" : $"'{new string((char)('a' + random.Next(26)), random.Next(1, 20))}'")}, {Number(100)})";
        string Number(int limit) => random.Next(6) == 0 ? "NULL" : random.Next(limit).ToString();
        async Task ChangeAsync(int count)
        {
            for (int i = 0; i < count; i++)
            {
                int id = random.Next(1_500);
                await SqlPartialIndexTests.Execute(writer, random.Next(3) switch
                {
                    0 => $"DELETE FROM t WHERE id = {id}",
                    1 => $"UPDATE t SET a = {Number(30)} WHERE id = {id}",
                    _ => $"UPDATE t SET c = {Number(100)}, b = 'z{random.Next(99)}' WHERE id = {id}",
                });
            }
        }
        async Task<List<(string Key, ulong Reference, string Payload)>> ReadAsync(string name, TransactionContext context)
        {
            database.Catalog.TryGetTable("dbo", "t", out var table).ShouldBeTrue();
            database.IndexManager.TryGetIndex(table.ObjectId, name, out var tree).ShouldBeTrue();
            var entries = new List<(string Key, ulong Reference, string Payload)>();
            await using var cursor = tree.OpenCursor(context, IndexKeyRange.All);
            while (await cursor.MoveNextAsync(guard.Token))
            {
                entries.Add((cursor.CurrentKey.ToString(), cursor.CurrentEntryReference, Convert.ToHexString(cursor.CurrentPayload.Span)));
            }
            return entries;
        }
    }

    [Fact(DisplayName = "Cohesion Test [Sql] - CREATE INDEX: Should decode each row once and count rows while it reports progress")]
    public async Task CreateIndex_PartialIndexWithProgress_ShouldDecodeEachRowOnce()
    {
        // Arrange
        using var guard = new CancellationTokenSource(TimeSpan.FromMinutes(1));
        await using var engine = SqlDatabaseEngine.Create("index-progress", new() { StatementMemoryBudget = 16 * 1024 });
        SqlExecutionBudget.UseDefaultParseLimit(engine);
        var database = await engine.CreateDatabaseAsync("db", guard.Token);
        await using var session = await database.CreateSessionAsync(guard.Token);
        await SqlPartialIndexTests.Execute(session, "CREATE TABLE t(id INT, marker INT)");
        for (int id = 0; id < 2_000; id += 20)
        {
            await SqlPartialIndexTests.Execute(session, "INSERT INTO t VALUES " + string.Join(',', Enumerable.Range(id, 20).Select(i => $"({i}, 771177)")));
        }
        int decoded = 0;
        var progress = new List<(long Processed, long? Total)>();
        SqlPlanExecutor.RowDecoded = row => { if (row.Length == 2 && Equals(row[1], 771177)) { decoded++; } };
        session.ProvisioningProgress = (processed, total) => progress.Add((processed, total));

        // Act: every third row belongs to the index.
        try { await SqlPartialIndexTests.Execute(session, "CREATE INDEX ix ON t(id) WHERE id % 3 = 0"); }
        finally
        {
            SqlPlanExecutor.RowDecoded = null;
            session.ProvisioningProgress = null;
        }

        // Assert
        decoded.ShouldBe(2_000);
        progress[0].ShouldBe((0, 2_000));
        progress[^1].ShouldBe((2_000, 2_000));
        progress[^2].ShouldBe((2_000, 2_000), "The last chunk stands for all rows, not only for its entries.");
        progress.ShouldAllBe(report => report.Total == 2_000);
        progress.Select(report => report.Processed).ShouldBeInOrder();
        progress.Count.ShouldBeGreaterThan(10);
    }

    [Fact(DisplayName = "Cohesion Test [Sql] - CREATE INDEX: Should release a tree that already holds a run when the statement is canceled while it reads")]
    public async Task CreateIndex_CanceledBetweenRuns_ShouldReleaseTreeAndBuildAgain()
    {
        // Arrange
        using var guard = new CancellationTokenSource(TimeSpan.FromMinutes(1));
        using var build = CancellationTokenSource.CreateLinkedTokenSource(guard.Token);
        await using var engine = SqlDatabaseEngine.Create("index-cancel", new() { StatementMemoryBudget = 16 * 1024 });
        SqlExecutionBudget.UseDefaultParseLimit(engine);
        var database = await engine.CreateDatabaseAsync("db", guard.Token);
        await using var session = await database.CreateSessionAsync(guard.Token);
        await SqlPartialIndexTests.Execute(session, "CREATE TABLE t(id INT, marker INT)");
        for (int id = 0; id < 2_000; id += 20)
        {
            await SqlPartialIndexTests.Execute(session, "INSERT INTO t VALUES " + string.Join(',', Enumerable.Range(id, 20).Select(i => $"({i}, 771178)")));
        }
        ulong owner = 0;
        int committed = 0;
        int decodedAfterRun = 0;
        SqlPlanExecutor.IndexBuildBoundary = (stage, _, _) =>
        {
            if (stage == "owner-reserved") { owner = SqlTestCatalog.Open(database).GetPendingTableReclamations().ShouldHaveSingleItem(); }
            if (stage == "chunk-committed") { committed++; }
        };
        SqlPlanExecutor.RowDecoded = row =>
        {
            if (committed != 0 && Equals(row[1], 771178) && ++decodedAfterRun == 5) { build.Cancel(); }
        };

        // Act
        try
        {
            await Should.ThrowAsync<OperationCanceledException>(async () =>
                await session.ExecuteAsync("CREATE INDEX ix ON t(id)", cancellationToken: build.Token));
        }
        finally
        {
            SqlPlanExecutor.IndexBuildBoundary = null;
            SqlPlanExecutor.RowDecoded = null;
        }
        await ReclamationWait.DrainReclamationAsync(database, guard.Token);
        await ReclamationWait.WaitDoneAsync(database, [owner], guard.Token);

        // Assert
        decodedAfterRun.ShouldBe(5);
        session.LastStatementMetrics!.HashMemoryBytes.ShouldBe(0);
        database.IndexManager.ExportRegistrations().ShouldBeEmpty();
        await SqlPartialIndexTests.Execute(session, "CREATE INDEX ix ON t(id)");
        (await SqlPartialIndexTests.Rows(session, "SELECT marker FROM t WHERE id = 1234")).ShouldHaveSingleItem()[0].ShouldBe(771178);
        session.LastStatementMetrics!.AccessPath.ShouldBe("seek:ix");
    }
}

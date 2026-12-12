using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;

using Assimalign.Cohesion.Database.Indexing;
using Assimalign.Cohesion.Database.Sql.Internal;
using Assimalign.Cohesion.Database.Sql.Tests.TestObjects;
using Assimalign.Cohesion.Database.Transactions;
using Assimalign.Cohesion.Database.Types;

using Shouldly;
using Xunit;

namespace Assimalign.Cohesion.Database.Sql.Tests;

[Collection(SqlTimingCollection.Name)]
public sealed class SqlIndexIncludeRecoveryTests
{
    [Theory(DisplayName = "Cohesion Test [Database.Sql] - INCLUDE recovers an atomic index build or payload-only update at every storage write")]
    [InlineData(false)]
    [InlineData(true)]
    public async Task OpenDatabaseAsync_CrashDuringPublication_ShouldMatchVisibleRow(bool build)
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromMinutes(2));
        var token = timeout.Token;
        var storage = new CrashCaptureSqlStorageStrategy();
        const string ddl = "CREATE INDEX ix ON t(k) INCLUDE(v)";
        CrashCaptureSqlStorageStrategy.CrashPointRecorder cuts;
        await using (var engine = SqlDatabaseEngine.Create("include-crash", new() { StorageStrategy = storage }))
        {
            var database = await engine.CreateDatabaseAsync("db", token);
            await using var session = await database.CreateSessionAsync(token);
            await session.ExecuteAsync("CREATE TABLE t(k INT,v VARCHAR(20))", cancellationToken: token);
            await session.ExecuteAsync("INSERT INTO t VALUES(7,'old')", cancellationToken: token);
            if (!build) { await session.ExecuteAsync(ddl, cancellationToken: token); }
            database.CheckpointDataStorage(token);
            using (cuts = storage.RecordCrashPoints())
            {
                await session.ExecuteAsync(build ? ddl : "UPDATE t SET v='new'", cancellationToken: token);
                database.CheckpointDataStorage(token);
            }
        }

        var states = new HashSet<string>();
        for (int i = 0; i < cuts.Count; i++)
        {
            await using var engine = SqlDatabaseEngine.Create("include-reopen", new() { StorageStrategy = cuts.Open(i) });
            var database = await engine.OpenDatabaseAsync("db", token);
            await using var session = await database.CreateSessionAsync(token);
            var table = database.Catalog.Tables.Single();
            bool published = database.Catalog.TryGetIndex(table.ObjectId, "ix", out _);
            database.IndexManager.TryGetIndex(table.ObjectId, "ix", out var index).ShouldBe(published);
            await using var transaction = await session.BeginTransactionAsync(IsolationLevel.Snapshot, token);
            session.ForceHeapForCoveredReads = true;
            object? value;
            try { value = (await SqlPartialIndexTests.Rows(session, "SELECT v FROM t WHERE k=7")).ShouldHaveSingleItem()[0]; }
            finally { session.ForceHeapForCoveredReads = false; }
            if (build) { value.ShouldBe("old"); }
            else { published.ShouldBeTrue(); }

            if (published)
            {
                SqlIndexIncludePayloadTests.CheckPhysical(database, "ix", ["v"]).ShouldBeGreaterThan(0);
                (await SqlPartialIndexTests.Rows(session, "SELECT v FROM t WHERE k=7")).ShouldHaveSingleItem()[0].ShouldBe(value);
                session.LastStatementMetrics!.IndexEntriesRead.ShouldBe(1);
                session.LastStatementMetrics.BaseRowsFetched.ShouldBe(0);
                await using var cursor = index!.OpenCursor(transaction.Context, IndexKeyRange.All);
                (await cursor.MoveNextAsync(token)).ShouldBeTrue();
                var payload = new DatabaseKeyReader(cursor.CurrentPayload.Span);
                DatabaseValueCodec.Read(ref payload).ShouldBe(value);
                payload.IsAtEnd.ShouldBeTrue();
                (await cursor.MoveNextAsync(token)).ShouldBeFalse();
            }
            states.Add(published ? (string)value! : "absent");
        }
        states.SetEquals(build ? ["absent", "old"] : ["old", "new"]).ShouldBeTrue();
    }
}

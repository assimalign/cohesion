using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;

using Shouldly;
using Xunit;

using Assimalign.Cohesion.Database.Execution;
using Assimalign.Cohesion.Database.Sql.Internal;
using Assimalign.Cohesion.Database.Sql.Tests.TestObjects;
using Assimalign.Cohesion.Database.Storage.Tests.TestObjects;
using Assimalign.Cohesion.Database.Transactions;

namespace Assimalign.Cohesion.Database.Sql.Tests;

/// <summary>
/// Exercises SELECT locking against real SQL sessions. LockWaitStart establishes the
/// interleaving for blocking requests. Cancellation deadlines only guard against hangs.
/// </summary>
[Collection(SqlLockWaitCollection.Name)]
public sealed class SqlSelectLockConcurrencyTests
{
    [Theory(DisplayName = "Cohesion Test [Sql] - Row sources preserve the identities of exactly the returned rows")]
    [InlineData("UPDATE")]
    [InlineData("SHARE")]
    public async Task ExecuteAsync_JoinedRowSources_ShouldLockExactlyTheReturnedRows(string strength)
    {
        using var ceiling = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        var token = ceiling.Token;
        await using var engine = SqlDatabaseEngine.Create("select-row-sources", new());
        var database = await SeedAsync(engine, token);
        await using var session = await database.CreateSessionAsync(token);
        await session.ExecuteAsync("CREATE FUNCTION f() RETURNS TABLE (id INT) BEGIN ATOMIC SELECT id FROM t; END",
            cancellationToken: token);
        var keys = RowKeys(database);
        (string Sql, object?[][] Expected, bool Ordered)[] cases =
        [
            ("SELECT t.id, g FROM t, generate_series(1,2) AS g ORDER BY 1,2",
                [[1, 1], [1, 2], [2, 1], [2, 2], [3, 1], [3, 2]], true),
            ("SELECT t.id, g FROM t, generate_series(1,2) AS g",
                [[1, 1], [1, 2], [2, 1], [2, 2], [3, 1], [3, 2]], false),
            ("SELECT t.id FROM t, generate_series(1,2) AS g",
                [[1], [1], [2], [2], [3], [3]], false),
            ("SELECT t.id FROM t, LATERAL generate_series(1, t.id) AS g",
                [[1], [2], [2], [3], [3], [3]], false),
            ("SELECT t.id, x FROM t, (VALUES (1),(2)) AS v(x)",
                [[1, 1], [1, 2], [2, 1], [2, 2], [3, 1], [3, 2]], false),
            ("SELECT t.id FROM t JOIN f() AS q ON q.id = t.id",
                [[1], [2], [3]], false),
            ("SELECT t.id, g FROM generate_series(1,2) AS g CROSS JOIN t WHERE t.id=2 LIMIT 2",
                [[2, 1], [2, 2]], false),
            ("SELECT t.id, g.n, g.pos FROM t CROSS JOIN LATERAL generate_series(t.id,1,-1) WITH ORDINALITY AS g(n,pos) " +
                "ORDER BY 1 DESC,3 LIMIT 2", [[3, 3, 1L], [3, 2, 2L]], true),
            ("SELECT t.id, g, x FROM t CROSS JOIN (generate_series(1,2) AS g FULL JOIN (VALUES (2),(3)) AS v(x) ON g=x) " +
                "WHERE t.id=2 ORDER BY 2 NULLS LAST", [[2, 1, null], [2, 2, 2], [2, null, 3]], true),
        ];

        foreach (var (sql, expected, ordered) in cases)
        {
            await using var transaction = await session.BeginTransactionAsync(token);
            await using var result = (DatabaseResultSet)await session.ExecuteAsync($"{sql} FOR {strength} OF t", cancellationToken: token);
            result.Columns.Count.ShouldBe(expected[0].Length, sql);
            var actual = new List<object?[]>();
            await foreach (var row in result.GetRowsAsync(token))
            {
                actual.Add(Enumerable.Range(0, row.FieldCount).Select(row.GetValue).ToArray());
            }
            var rows = ordered ? actual : actual.OrderBy(row => (int)row[0]!)
                .ThenBy(row => row.Length > 1 ? (int?)row[1] : null).ToList();
            rows.ToArray().ShouldBe(expected, customMessage: sql);
            foreach (var (id, key) in keys)
            {
                bool locked = expected.Any(row => (int)row[0]! == id);
                Probe(database, key, LockMode.Exclusive).ShouldBe(!locked, sql);
                Probe(database, key, LockMode.Shared).ShouldBe(!locked || strength == "SHARE", sql);
            }
            await transaction.RollbackAsync(token);
            AssertReleased(database, keys);
        }
    }

    [Theory(DisplayName = "Cohesion Test [Sql] - Joined row sources preserve lock refusals, wait policies and the version recheck")]
    [InlineData("generate_series(1,3) AS s(id)", "generate_series(1,t.id) AS s(id)", null)]
    [InlineData("(VALUES (1),(2),(3)) AS s(id)", "LATERAL (VALUES (t.id)) AS s(id)", null)]
    [InlineData("ids(3) AS s", "LATERAL ids(t.id) AS s", "RETURNS TABLE (id INT)")]
    [InlineData("ids(3) AS s(id)", "LATERAL ids(t.id) AS s(id)", "RETURNS SETOF INT")]
    [InlineData("ids(3) AS s(id INT)", "LATERAL ids(t.id) AS s(id INT)", "RETURNS SETOF RECORD")]
    public async Task ExecuteAsync_JoinedRowSources_ShouldHonorWaitPoliciesAndRecheck(string source, string lateral, string? declaration)
    {
        using var ceiling = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        var token = ceiling.Token;
        await using var engine = SqlDatabaseEngine.Create("select-row-source-waits", new());
        var database = await SeedAsync(engine, token);
        await using var writer = await database.CreateSessionAsync(token);
        await using var reader = await database.CreateSessionAsync(token);
        if (declaration is not null)
        {
            await writer.ExecuteAsync($"CREATE FUNCTION ids(max_id INT) {declaration} " +
                "BEGIN ATOMIC SELECT id FROM t WHERE id<=max_id; END", cancellationToken: token);
        }
        var keys = RowKeys(database);

        await using (var checking = await reader.BeginTransactionAsync(IsolationLevel.ReadCommitted, token))
        {
            foreach (var (sql, code) in new[]
            {
                ($"SELECT DISTINCT t.id FROM t CROSS JOIN {source} FOR UPDATE OF t", "CS01082"),
                ($"SELECT t.id FROM {source} FULL JOIN t ON s.id=t.id FOR UPDATE OF t", "CS01091"),
            })
            {
                var refusal = await Should.ThrowAsync<DatabaseException>(() => ReadAsync(reader, sql, token));
                refusal.Diagnostics.ShouldContain(item => item.Code == code, sql);
            }
            foreach (string from in new[] { $"t LEFT JOIN {lateral}", $"{source} RIGHT JOIN t" })
            {
                (await ReadAsync(reader, $"SELECT t.id FROM {from} ON s.id=t.id AND s.id<3 " +
                    "WHERE s.id IS NULL ORDER BY 1 LIMIT 1 FOR SHARE OF t", token)).ShouldBe([3]);
            }
            Probe(database, keys[1], LockMode.Exclusive).ShouldBeTrue();
            Probe(database, keys[2], LockMode.Exclusive).ShouldBeTrue();
            Probe(database, keys[3], LockMode.Exclusive).ShouldBeFalse();
            Probe(database, keys[3], LockMode.Shared).ShouldBeTrue();
            await checking.RollbackAsync(token);
        }

        await using var holder = await writer.BeginTransactionAsync(IsolationLevel.ReadCommitted, token);
        (await ReadAsync(writer, "SELECT id FROM t WHERE id=2 FOR UPDATE", token)).ShouldBe([2]);
        string ordered = $"SELECT t.id FROM {source} JOIN t ON s.id=t.id ORDER BY 1";
        await using (var taking = await reader.BeginTransactionAsync(IsolationLevel.ReadCommitted, token))
        {
            var unavailable = await Should.ThrowAsync<DatabaseException>(() =>
                ReadAsync(reader, ordered + " FOR UPDATE OF t NOWAIT", token));
            unavailable.Diagnostics.ShouldHaveSingleItem().Code.ShouldBe("CS04077");
            Probe(database, keys[1], LockMode.Exclusive).ShouldBeTrue();
            Probe(database, keys[3], LockMode.Exclusive).ShouldBeTrue();

            (await ReadAsync(reader, ordered + " LIMIT 2 FOR UPDATE OF t SKIP LOCKED", token)).ShouldBe([1, 3]);
            Probe(database, keys[1], LockMode.Shared).ShouldBeFalse();
            Probe(database, keys[3], LockMode.Shared).ShouldBeFalse();
            await taking.RollbackAsync(token);
        }

        await using var waiter = await reader.BeginTransactionAsync(IsolationLevel.ReadCommitted, token);
        var changed = await BlockedAsync(database, reader, ordered + " FOR SHARE OF t", LockMode.Shared, async _ =>
        {
            Probe(database, keys[1], LockMode.Exclusive).ShouldBeFalse();
            (await writer.ExecuteAsync("UPDATE t SET v=20 WHERE id=2", cancellationToken: token)).AffectedCount.ShouldBe(1);
            await holder.CommitAsync(token);
        }, token);
        (await ReadIdsAsync((DatabaseResultSet)changed, token)).ShouldBe([1, 2, 3]);
        var updated = RowKeys(database, updated: true)[2];
        updated.ShouldNotBe(keys[2]);
        Probe(database, updated, LockMode.Exclusive).ShouldBeFalse();
        await waiter.RollbackAsync(token);
        AssertUncharged(reader);
        AssertReleased(database, keys);
    }

    [Theory(DisplayName = "Cohesion Test [Sql] - SELECT locks cover exactly the output rows through commit")]
    [InlineData(IsolationLevel.Snapshot)]
    [InlineData(IsolationLevel.ReadCommitted)]
    public async Task ExecuteAsync_FilteredPage_ShouldOnlyBlockConflictingRequestsUntilCommit(IsolationLevel isolation)
    {
        using var ceiling = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        var token = ceiling.Token;
        await using var engine = SqlDatabaseEngine.Create("select-contention", new());
        var database = await SeedAsync(engine, token);
        await using var reader = await database.CreateSessionAsync(token);
        await using var other = await database.CreateSessionAsync(token);
        var rows = RowKeys(database);
        var table = LockResource.Object(rows[1].ObjectId);

        foreach (var strength in new[] { "UPDATE", "SHARE" })
        {
            foreach (var sql in new[]
            {
                "UPDATE t SET v=0 WHERE id=3",
                "DELETE FROM t WHERE id=3",
                "SELECT id FROM t WHERE id=3 FOR UPDATE",
            })
            {
                // Row 1 fails WHERE and row 2 loses to row 3 after sorting.
                await using var owner = await reader.BeginTransactionAsync(isolation, token);
                (await ReadAsync(reader, $"SELECT id FROM t WHERE v>1 ORDER BY v DESC LIMIT 1 FOR {strength}", token))
                    .ShouldBe([3]);
                Probe(database, rows[1], LockMode.Exclusive).ShouldBeTrue();
                Probe(database, rows[2], LockMode.Exclusive).ShouldBeTrue();
                Probe(database, rows[3], LockMode.Exclusive).ShouldBeFalse();
                Probe(database, rows[3], LockMode.Update).ShouldBe(strength == "SHARE");
                Probe(database, rows[3], LockMode.IntentExclusive).ShouldBeFalse();
                Probe(database, table, LockMode.Exclusive).ShouldBeFalse();
                Probe(database, table, LockMode.IntentExclusive).ShouldBeTrue();
                Probe(database, table, LockMode.Shared).ShouldBe(strength == "SHARE");

                await using var waiter = await other.BeginTransactionAsync(isolation, token);
                (await ReadAsync(other, "SELECT id FROM t WHERE id=3", token)).ShouldBe([3]);
                if (strength == "SHARE")
                {
                    (await ReadAsync(other, "SELECT id FROM t WHERE id=3 FOR SHARE NOWAIT", token)).ShouldBe([3]);
                }

                var result = await BlockedAsync(database, other, sql, LockMode.Exclusive,
                    async _ => await owner.CommitAsync(token), token);
                if (result is DatabaseResultSet set)
                {
                    (await ReadIdsAsync(set, token)).ShouldBe([3]);
                }
                else { result.AffectedCount.ShouldBe(1); }
                await waiter.RollbackAsync(token);
                AssertReleased(database, rows);
            }
        }
    }

    [Theory(DisplayName = "Cohesion Test [Sql] - Shared readers can upgrade and a second competing upgrade loses the deadlock")]
    [InlineData(IsolationLevel.Snapshot)]
    [InlineData(IsolationLevel.ReadCommitted)]
    public async Task ExecuteAsync_SharedUpgrade_ShouldGrantWaitOrDetectCycle(IsolationLevel isolation)
    {
        using var ceiling = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        var token = ceiling.Token;
        await using var engine = SqlDatabaseEngine.Create("select-upgrades", new());
        var database = await SeedAsync(engine, token);
        await using var reader = await database.CreateSessionAsync(token);
        await using var peer = await database.CreateSessionAsync(token);
        var rows = RowKeys(database);
        const string share = "SELECT id FROM t WHERE id=1 FOR SHARE";
        const string update = "UPDATE t SET v=v+1 WHERE id=1";

        await using (var alone = await reader.BeginTransactionAsync(isolation, token))
        {
            (await ReadAsync(reader, share, token)).ShouldBe([1]);
            (await reader.ExecuteAsync(update, cancellationToken: token)).AffectedCount.ShouldBe(1);
            Probe(database, rows[1], LockMode.Shared).ShouldBeFalse();
            await alone.RollbackAsync(token);
        }

        foreach (bool cycle in new[] { false, true })
        {
            await using var first = await reader.BeginTransactionAsync(isolation, token);
            await using var second = await peer.BeginTransactionAsync(isolation, token);
            (await ReadAsync(reader, share, token)).ShouldBe([1]);
            (await ReadAsync(peer, share, token)).ShouldBe([1]);

            var result = await BlockedAsync(database, reader, update, LockMode.Exclusive, async _ =>
            {
                if (cycle)
                {
                    var victim = await Should.ThrowAsync<DatabaseTransactionDeadlockException>(async () =>
                        await peer.ExecuteAsync(update, cancellationToken: token));
                    victim.Diagnostics.ShouldHaveSingleItem().Code.ShouldBe("CS04065");
                    second.State.ShouldBe(TransactionState.Active);
                }
                await second.RollbackAsync(token);
            }, token);

            result.AffectedCount.ShouldBe(1);
            Probe(database, rows[1], LockMode.Shared).ShouldBeFalse();
            await first.RollbackAsync(token);
            AssertReleased(database, rows);
        }
    }

    [Theory(DisplayName = "Cohesion Test [Sql] - A deadlocked SELECT loses its new grants and retains the transaction's earlier locks")]
    [InlineData(IsolationLevel.Snapshot)]
    [InlineData(IsolationLevel.ReadCommitted)]
    public async Task ExecuteAsync_CycleBetweenLockingReads_ShouldChooseRequesterAndUndoStatement(IsolationLevel isolation)
    {
        using var ceiling = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        var token = ceiling.Token;
        await using var engine = SqlDatabaseEngine.Create("select-cycle", new());
        var database = await SeedAsync(engine, token);
        var rows = RowKeys(database);
        await using var reader = await database.CreateSessionAsync(token);
        await using var peer = await database.CreateSessionAsync(token);
        await using var first = await reader.BeginTransactionAsync(isolation, token);
        await using var second = await peer.BeginTransactionAsync(isolation, token);
        (await ReadAsync(reader, "SELECT id FROM t WHERE id=2 FOR UPDATE", token)).ShouldBe([2]);
        const string third = "SELECT id FROM t WHERE id=3 FOR UPDATE";
        (await ReadAsync(peer, third, token)).ShouldBe([3]);

        var result = await BlockedAsync(database, reader, third, LockMode.Exclusive, async _ =>
        {
            var failure = await Should.ThrowAsync<DatabaseTransactionDeadlockException>(async () =>
                await peer.ExecuteAsync("SELECT id FROM t WHERE id<=2 ORDER BY id FOR UPDATE", cancellationToken: token));
            failure.Diagnostics.ShouldHaveSingleItem().Code.ShouldBe("CS04065");
            AssertUncharged(peer);
            Probe(database, rows[1], LockMode.Exclusive).ShouldBeTrue();
            // The queued writer on row 3 cannot prove that the victim retained row 3.
            // A re-grant to the victim itself can pass that queue only while it still holds the row.
            (await ReadAsync(peer, third + " NOWAIT", token)).ShouldBe([3]);
            await second.RollbackAsync(token);
        }, token);

        (await ReadIdsAsync((DatabaseResultSet)result, token)).ShouldBe([3]);
        await first.RollbackAsync(token);
        AssertReleased(database, rows);
    }

    [Theory(DisplayName = "Cohesion Test [Sql] - A row that moved or went away during a seek or a late lock wait: SNAPSHOT refuses it, READ COMMITTED reads again")]
    [InlineData(IsolationLevel.Snapshot)]
    [InlineData(IsolationLevel.ReadCommitted)]
    public async Task ExecuteAsync_CommittedMoveOrDelete_ShouldFollowIsolation(IsolationLevel isolation)
    {
        using var ceiling = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        var token = ceiling.Token;
        await using var engine = SqlDatabaseEngine.Create("select-revalidate", new());
        var database = await SeedAsync(engine, token, count: 1000);
        await using var writer = await database.CreateSessionAsync(token);
        await using var reader = await database.CreateSessionAsync(token);
        var rows = RowKeys(database);

        foreach (bool seek in new[] { false, true })
        {
            int id = seek ? 1 : 500;
            await using var holder = await writer.BeginTransactionAsync(isolation, token);
            (await ReadAsync(writer, $"SELECT id FROM t WHERE id={id} FOR UPDATE", token)).ShouldBe([id]);
            await using var waiter = await reader.BeginTransactionAsync(isolation, token);
            string sql = seek ? "SELECT id FROM t WHERE id=1 FOR UPDATE" : "SELECT id FROM t ORDER BY id FOR SHARE";
            var mode = seek ? LockMode.Exclusive : LockMode.Shared;

            var reading = BlockedAsync(database, reader, sql, mode, async _ =>
                {
                    if (seek)
                    {
                        reader.LastStatementMetrics!.AccessPath.ShouldStartWith("seek:");
                        (await writer.ExecuteAsync("UPDATE t SET id=1001 WHERE id=1", cancellationToken: token))
                            .AffectedCount.ShouldBe(1);
                        var replacement = RowKeys(database)[1001];
                        replacement.ShouldNotBe(rows[1]);
                        rows.Add(1001, replacement);
                    }
                    else
                    {
                        Probe(database, rows[2], LockMode.Exclusive).ShouldBeFalse();
                        Probe(database, rows[501], LockMode.Exclusive).ShouldBeTrue();
                        (await writer.ExecuteAsync("DELETE FROM t WHERE id=500", cancellationToken: token))
                            .AffectedCount.ShouldBe(1);
                    }
                    await holder.CommitAsync(token);
                }, token);

            if (isolation == IsolationLevel.ReadCommitted)
            {
                var ids = await ReadIdsAsync((DatabaseResultSet)await reading, token);
                ids.Length.ShouldBe(seek ? 0 : 999);
                ids.ShouldNotContain(id);
                await waiter.RollbackAsync(token);
                AssertReleased(database, rows);
                continue;
            }
            var failure = await Should.ThrowAsync<DatabaseTransactionAbortedException>(async () => await reading);
            failure.Diagnostics.ShouldHaveSingleItem().Code.ShouldBe("CS04064");
            waiter.State.ShouldBe(TransactionState.Active);
            AssertUncharged(reader);
            AssertReleased(database, rows);
            await waiter.RollbackAsync(token);
        }
    }

    [Theory(DisplayName = "Cohesion Test [Sql] - NOWAIT, cancellation and lock expiration unwind the whole locking statement")]
    [InlineData(IsolationLevel.Snapshot)]
    [InlineData(IsolationLevel.ReadCommitted)]
    public async Task ExecuteAsync_SecondRowUnavailable_ShouldRestoreUncontendedPrefix(IsolationLevel isolation)
    {
        using var ceiling = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        var token = ceiling.Token;
        await using var engine = SqlDatabaseEngine.Create("select-cleanup", new());
        var database = await SeedAsync(engine, token);
        await using var owner = await database.CreateSessionAsync(token);
        await using var reader = await database.CreateSessionAsync(token);
        var rows = RowKeys(database);
        const string query = "SELECT id FROM t ORDER BY id FOR UPDATE";

        foreach (var policy in new[] { "NOWAIT", "Cancel", "Timeout" })
        {
            await using var holder = await owner.BeginTransactionAsync(isolation, token);
            (await ReadAsync(owner, "SELECT id FROM t WHERE id=2 FOR SHARE", token)).ShouldBe([2]);
            await using var waiter = await reader.BeginTransactionAsync(isolation, token);

            if (policy == "Cancel")
            {
                await Should.ThrowAsync<OperationCanceledException>(async () =>
                    await BlockedAsync(database, reader, query, LockMode.Exclusive, caller =>
                    {
                        Probe(database, rows[1], LockMode.Shared).ShouldBeFalse();
                        caller.Cancel();
                        return Task.CompletedTask;
                    }, token));
                token.IsCancellationRequested.ShouldBeFalse();
            }
            else
            {
                using var listener = new LockWaitListener(database.Name);
                using var caller = CancellationTokenSource.CreateLinkedTokenSource(token);
                string? outcome = null;
                listener.Observed = e =>
                {
                    if (e.EventName == "LockWaitStart" && policy == "NOWAIT") { caller.Cancel(); }
                    if (e.EventName == "LockWaitStop") { outcome = (string)e.Payload![2]!; }
                };
                if (policy == "NOWAIT")
                {
                    var failure = await Should.ThrowAsync<DatabaseException>(async () =>
                        await reader.ExecuteAsync(query + " NOWAIT", cancellationToken: caller.Token));
                    failure.Diagnostics.ShouldHaveSingleItem().Code.ShouldBe("CS04077");
                    caller.IsCancellationRequested.ShouldBeFalse();
                    outcome.ShouldBeNull();
                }
                else
                {
                    reader.LockTimeout = TimeSpan.FromMilliseconds(1);
                    var failure = await Should.ThrowAsync<SqlTimeoutException>(async () =>
                        await reader.ExecuteAsync(query, cancellationToken: caller.Token));
                    failure.Diagnostics.ShouldHaveSingleItem().Code.ShouldBe("CS04044");
                    outcome.ShouldBe("Timeout");
                }
            }

            AssertUncharged(reader);
            await holder.RollbackAsync(token);
            waiter.State.ShouldBe(TransactionState.Active);
            AssertReleased(database, rows);
            (await ReadAsync(reader, query + " NOWAIT", token)).ShouldBe([1, 2, 3]);
            await waiter.RollbackAsync(token);
            AssertReleased(database, rows);
        }
    }

    [Theory(DisplayName = "Cohesion Test [Sql] - Host rollback during locking reads cannot strand a late lock request")]
    [InlineData(IsolationLevel.Snapshot, false)]
    [InlineData(IsolationLevel.ReadCommitted, false)]
    [InlineData(IsolationLevel.Snapshot, true)]
    [InlineData(IsolationLevel.ReadCommitted, true)]
    public async Task ExecuteAsync_HostRollbackDuringFilter_ShouldRejectLateWait(IsolationLevel isolation, bool join)
    {
        using var ceiling = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        var token = ceiling.Token;
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        using var resume = new ManualResetEventSlim();
        var builder = SqlDatabaseEngine.CreateBuilder("select-host-end");
        builder.Functions.Add(SqlScalarFunction.Create("pause_row", (int id) =>
        {
            entered.TrySetResult();
            resume.Wait(token);
            return id;
        }, SqlFunctionVolatility.Volatile));
        await using var engine = await builder.BuildAsync(token);
        var database = await SeedAsync(engine, token);
        var rows = RowKeys(database);
        await using var owner = await database.CreateSessionAsync(token);
        await using var reader = await database.CreateSessionAsync(token);
        await using var holder = await owner.BeginTransactionAsync(isolation, token);
        (await ReadAsync(owner, "SELECT id FROM t WHERE id=2 FOR UPDATE", token)).ShouldBe([2]);
        await using var transaction = await reader.BeginTransactionAsync(isolation, token);

        // Pause after the initial intent but before the join's input intent or
        // the first row request. Keep the competing grant until the read fails.
        string sql = join
            ? "SELECT t.id FROM t JOIN (SELECT pause_row(2) AS id) d ON t.id=d.id FOR UPDATE OF t"
            : "SELECT id FROM t WHERE pause_row(id)=2 FOR UPDATE";
        var pending = DedicatedTestTask.Run(() => ReadAsync(reader, sql, token), token);
        try
        {
            await Task.WhenAny(entered.Task, pending).WaitAsync(token);
            entered.Task.IsCompletedSuccessfully.ShouldBeTrue();
            await transaction.RollbackAsync(token);
            if (join)
            {
                database.Coordinator.LockManager.TryAcquire(owner.CurrentTransaction!.Context.Sequence,
                    LockResource.Object(rows[1].ObjectId), LockMode.Exclusive).ShouldBeTrue();
            }
        }
        finally { resume.Set(); }

        await Should.ThrowAsync<DatabaseException>(async () => await pending.WaitAsync(token));
        token.IsCancellationRequested.ShouldBeFalse();
        AssertUncharged(reader);
        await holder.RollbackAsync(token);
        AssertReleased(database, rows);
    }

    [Theory(DisplayName = "Cohesion Test [Sql] - A failed upgrade and ROLLBACK TO both restore the earlier shared grant")]
    [InlineData(IsolationLevel.Snapshot)]
    [InlineData(IsolationLevel.ReadCommitted)]
    public async Task ExecuteAsync_SavepointAndFailedUpgrade_ShouldRestoreOriginalModes(IsolationLevel isolation)
    {
        using var ceiling = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        var token = ceiling.Token;
        await using var engine = SqlDatabaseEngine.Create("select-savepoint", new());
        var database = await SeedAsync(engine, token);
        await using var owner = await database.CreateSessionAsync(token);
        await using var peer = await database.CreateSessionAsync(token);
        var rows = RowKeys(database);
        const string upgrade = "SELECT id FROM t ORDER BY id FOR UPDATE NOWAIT";

        // Autocommit releases the locks even before the embedded caller consumes the result.
        await using (var set = (DatabaseResultSet)await owner.ExecuteAsync(upgrade, cancellationToken: token))
        {
            AssertReleased(database, rows);
        }

        await using var transaction = await owner.BeginTransactionAsync(isolation, token);
        (await ReadAsync(owner, "SELECT id FROM t WHERE id=1 FOR SHARE", token)).ShouldBe([1]);
        await owner.ExecuteAsync("SAVEPOINT keep", cancellationToken: token);
        await using var holder = await peer.BeginTransactionAsync(isolation, token);
        (await ReadAsync(peer, "SELECT id FROM t WHERE id=3 FOR UPDATE", token)).ShouldBe([3]);

        var failure = await Should.ThrowAsync<DatabaseException>(async () =>
            await owner.ExecuteAsync(upgrade, cancellationToken: token));
        failure.Diagnostics.ShouldHaveSingleItem().Code.ShouldBe("CS04077");
        await holder.RollbackAsync(token);
        AssertOriginalModes();

        (await ReadAsync(owner, upgrade, token)).ShouldBe([1, 2, 3]);
        Probe(database, rows[1], LockMode.Shared).ShouldBeFalse();
        Probe(database, rows[2], LockMode.Shared).ShouldBeFalse();
        await owner.ExecuteAsync("ROLLBACK TO keep", cancellationToken: token);
        AssertOriginalModes();
        (await ReadAsync(owner, upgrade, token)).ShouldBe([1, 2, 3]);
        await owner.ExecuteAsync("RELEASE keep", cancellationToken: token);
        Probe(database, rows[1], LockMode.Shared).ShouldBeFalse();
        Probe(database, rows[2], LockMode.Shared).ShouldBeFalse();
        await transaction.RollbackAsync(token);
        AssertReleased(database, rows);

        void AssertOriginalModes()
        {
            Probe(database, LockResource.Object(rows[1].ObjectId), LockMode.Shared).ShouldBeTrue();
            Probe(database, rows[1], LockMode.Exclusive).ShouldBeFalse();
            Probe(database, rows[1], LockMode.Shared).ShouldBeTrue();
            Probe(database, rows[2], LockMode.Exclusive).ShouldBeTrue();
            Probe(database, rows[3], LockMode.Exclusive).ShouldBeTrue();
        }
    }

    [Theory(DisplayName = "Cohesion Test [Sql] - SKIP LOCKED drops a whole joined row and restores earlier grants")]
    [InlineData(IsolationLevel.Snapshot)]
    [InlineData(IsolationLevel.ReadCommitted)]
    public async Task ExecuteAsync_JoinedSkip_ShouldLockOnlyTheFirstAvailablePair(IsolationLevel isolation)
    {
        using var ceiling = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        var token = ceiling.Token;
        await using var engine = SqlDatabaseEngine.Create("select-skip-pair", new());
        var database = await SeedAsync(engine, token);
        await using var owner = await database.CreateSessionAsync(token);
        await using var worker = await database.CreateSessionAsync(token);
        await owner.ExecuteAsync("CREATE TABLE u (id INT PRIMARY KEY)", cancellationToken: token);
        await owner.ExecuteAsync("INSERT INTO u VALUES (1),(2),(3)", cancellationToken: token);
        var left = RowKeys(database);
        var right = RowKeys(database, "u");

        await using var held = await owner.BeginTransactionAsync(isolation, token);
        (await ReadAsync(owner, "SELECT id FROM u WHERE id<=2 ORDER BY id FOR UPDATE", token)).ShouldBe([1, 2]);
        await using var taking = await worker.BeginTransactionAsync(isolation, token);
        (await ReadAsync(worker, "SELECT id FROM t WHERE id=1 FOR SHARE", token)).ShouldBe([1]);

        var result = await ReadAsync(worker,
            "SELECT t.id FROM t JOIN u ON t.id=u.id ORDER BY t.id LIMIT 1 FOR UPDATE SKIP LOCKED", token);

        result.ShouldBe([3]);
        Probe(database, left[1], LockMode.Shared).ShouldBeTrue();
        Probe(database, left[1], LockMode.Exclusive).ShouldBeFalse();
        Probe(database, left[2], LockMode.Exclusive).ShouldBeTrue();
        Probe(database, left[3], LockMode.Shared).ShouldBeFalse();
        Probe(database, right[3], LockMode.Shared).ShouldBeFalse();
        await taking.CommitAsync(token);
        await held.RollbackAsync(token);
        AssertReleased(database, left);
        AssertReleased(database, right);
    }

    [Theory(DisplayName = "Cohesion Test [Sql] - Concurrent SKIP LOCKED workers claim the queue in order exactly once")]
    [InlineData(IsolationLevel.Snapshot, "id")]
    [InlineData(IsolationLevel.ReadCommitted, "id")]
    [InlineData(IsolationLevel.Snapshot, "v")]
    [InlineData(IsolationLevel.ReadCommitted, "v")]
    public async Task ExecuteAsync_Queue_ShouldClaimEachRowOnceWithoutWaiting(IsolationLevel isolation, string order)
    {
        const int count = 37;
        const int workers = 6;
        string claim = $"SELECT id FROM t ORDER BY {order} LIMIT 1 FOR UPDATE SKIP LOCKED";
        using var ceiling = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        var token = ceiling.Token;
        await using var engine = SqlDatabaseEngine.Create("select-queue", new());
        var database = await SeedAsync(engine, token, count);
        var rows = RowKeys(database);
        var sessions = new List<SqlDatabaseSession>();
        var taken = new List<int>();
        try
        {
            for (int i = 0; i < workers; i++) { sessions.Add(await database.CreateSessionAsync(token)); }
            for (int next = 1; next <= count; next += workers)
            {
                // All workers claim against the same committed queue. No one deletes or
                // releases a grant until all six responses are in, including the empty ones.
                foreach (var session in sessions) { await session.BeginTransactionAsync(isolation, token); }
                var start = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
                int[][] claims;
                using (var listener = new LockWaitListener(database.Name))
                {
                    listener.Observed = e => { if (e.EventName == "LockWaitStart") { ceiling.Cancel(); } };
                    var requests = sessions.Select(async session =>
                    {
                        await start.Task.WaitAsync(token);
                        return await ReadAsync(session, claim, token);
                    }).ToArray();
                    start.SetResult();
                    claims = await Task.WhenAll(requests);
                }
                foreach (var session in sessions)
                {
                    // An ordered cursor can pass at most the other five grants. Sorting
                    // by v needs every remaining row before the first lock attempt.
                    long reads = session.LastStatementMetrics!.RecordsExamined;
                    if (order == "id") { reads.ShouldBeInRange(1, Math.Min(workers, count - next + 1)); }
                    else { reads.ShouldBe(count); } // A heap scan also visits the deleted slots.
                }
                claims.ShouldAllBe(ids => ids.Length <= 1);
                var page = claims.SelectMany(ids => ids).Order().ToArray();
                page.ShouldBe(Enumerable.Range(next, Math.Min(workers, count - next + 1)).ToArray());
                taken.AddRange(page);
                for (int i = 0; i < workers; i++)
                {
                    if (claims[i] is [int id])
                    {
                        (await sessions[i].ExecuteAsync($"DELETE FROM t WHERE id={id}", cancellationToken: token))
                            .AffectedCount.ShouldBe(1);
                    }
                    await sessions[i].CurrentTransaction!.CommitAsync(token);
                }
            }

            taken.ShouldBe(Enumerable.Range(1, count).ToList());
            (await ReadAsync(sessions[0], "SELECT id FROM t", token)).ShouldBeEmpty();
            AssertReleased(database, rows);
        }
        finally
        {
            foreach (var session in sessions) { await session.DisposeAsync(); }
        }
    }

    private static async Task<SqlDatabase> SeedAsync(SqlDatabaseEngine engine, CancellationToken token, int count = 3)
    {
        var database = await engine.CreateDatabaseAsync("db", token);
        await using var session = await database.CreateSessionAsync(token);
        await session.ExecuteAsync("CREATE TABLE t (id INT PRIMARY KEY, v INT)", cancellationToken: token);
        var values = string.Join(",", Enumerable.Range(1, count).Select(id => $"({id},{id})"));
        (await session.ExecuteAsync("INSERT INTO t VALUES " + values, cancellationToken: token)).AffectedCount.ShouldBe(count);
        return database;
    }

    private static async Task<int[]> ReadAsync(SqlDatabaseSession session, string sql, CancellationToken token)
        => await ReadIdsAsync((DatabaseResultSet)await session.ExecuteAsync(sql, cancellationToken: token), token);

    private static async Task<int[]> ReadIdsAsync(DatabaseResultSet set, CancellationToken token)
    {
        await using (set)
        {
            var ids = new List<int>();
            await foreach (var row in set.GetRowsAsync(token)) { ids.Add((int)row.GetValue(0)!); }
            return ids.ToArray();
        }
    }

    private static async Task<DatabaseResult> BlockedAsync(SqlDatabase database, SqlDatabaseSession session,
        string sql, LockMode expected, Func<CancellationTokenSource, Task> whileQueued, CancellationToken token)
    {
        using var caller = CancellationTokenSource.CreateLinkedTokenSource(token);
        using var listener = new LockWaitListener(database.Name);
        long sequence = (long)session.CurrentTransaction!.Context.Sequence.Value;
        var queued = new TaskCompletionSource<(string Resource, string Mode)>(TaskCreationOptions.RunContinuationsAsynchronously);
        listener.Observed = e =>
        {
            if (e.EventName == "LockWaitStart" && e.Payload is { Count: 4 } payload && Equals(sequence, payload[1]))
            {
                queued.TrySetResult(((string)payload[2]!, (string)payload[3]!));
            }
        };
        var statement = session.ExecuteAsync(sql, cancellationToken: caller.Token).AsTask();
        bool observed = false;
        try
        {
            await Task.WhenAny(queued.Task, statement).WaitAsync(token);
            queued.Task.IsCompletedSuccessfully.ShouldBeTrue(sql);
            var request = await queued.Task;
            request.Resource.ShouldStartWith("Entry:");
            request.Mode.ShouldBe(expected.ToString());
            statement.IsCompleted.ShouldBeFalse(sql);
            await whileQueued(caller);
            observed = true;
        }
        finally
        {
            // If a gate assertion fails, drain the pending operation before session disposal.
            if (!observed)
            {
                caller.Cancel();
                try
                {
                    if (await statement is DatabaseResultSet rows) { await rows.DisposeAsync(); }
                }
                catch (OperationCanceledException) { }
                catch (DatabaseException) { }
            }
        }
        return await statement.WaitAsync(token);
    }

    private static Dictionary<int, LockResource> RowKeys(SqlDatabase database, string name = "t", bool updated = false)
    {
        database.Catalog.TryGetTable("dbo", name, out var table).ShouldBeTrue();
        var rows = new Dictionary<int, LockResource>();
        using var units = database.DataStorage.GetUnitIterator(table.ObjectId);
        while (units.MoveNext())
        {
            var unit = units.Current;
            var id = (int)SqlRowCodec.Decode(unit.Data.Span, table, out _, out _, out _)[0]!;
            var key = LockResource.Entry(table.ObjectId, SqlRecordLocation.Pack(unit.PageId, unit.SlotIndex));
            // An update writes the new version behind the old one.
            if (updated) { rows[id] = key; } else { rows.Add(id, key); }
        }
        return rows;
    }

    private static bool Probe(SqlDatabase database, LockResource resource, LockMode mode)
    {
        var probe = new TransactionSequence(ulong.MaxValue - 1);
        var locks = database.Coordinator.LockManager;
        try { return locks.TryAcquire(probe, resource, mode); }
        finally { locks.ReleaseAll(probe); }
    }

    private static void AssertUncharged(SqlDatabaseSession session)
    {
        var metrics = session.LastStatementMetrics.ShouldNotBeNull();
        metrics.HashMemoryBytes.ShouldBe(0);
        metrics.PlainSelectMemoryBytes.ShouldBe(0);
    }

    private static void AssertReleased(SqlDatabase database, Dictionary<int, LockResource> rows)
    {
        Probe(database, LockResource.Database(), LockMode.Exclusive).ShouldBeTrue();
        Probe(database, LockResource.Object(rows[1].ObjectId), LockMode.Exclusive).ShouldBeTrue();
        foreach (var (id, resource) in rows)
        {
            Probe(database, resource, LockMode.Exclusive).ShouldBeTrue($"row {id}");
        }
    }
}

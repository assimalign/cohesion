using System;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;

using Shouldly;
using Xunit;

using Assimalign.Cohesion.Database.Sql.Internal;
using Assimalign.Cohesion.Database.Sql.Tests.TestObjects;
using Assimalign.Cohesion.Database.Transactions;
using Assimalign.Cohesion.Database.Types;

namespace Assimalign.Cohesion.Database.Sql.Tests;

public sealed partial class SqlTableRewriteTests
{
    [Theory(DisplayName = "Cohesion Test [Sql] - Rewrite: preparation waits for the definition lease before it locks the table (#1265)")]
    [InlineData(false)]
    [InlineData(true)]
    public async Task RewriteTableAsync_DefinitionLeaseHeld_ShouldWaitBeforeSourceLock(bool cancel)
    {
        // Arrange: the lease comes before source-table X, so the wait holds no table lock.
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        using var caller = CancellationTokenSource.CreateLinkedTokenSource(timeout.Token);
        await using var engine = SqlDatabaseEngine.Create("rewrite-metadata-admission", new());
        var database = await engine.CreateDatabaseAsync("db", timeout.Token);
        await using var session = await database.CreateSessionAsync(timeout.Token);
        await PrepareAsync(session, timeout.Token);
        ulong source = Table(database).ObjectId;
        var holder = await database.Coordinator.BeginAsync(IsolationLevel.ReadCommitted, timeout.Token);
        await database.Coordinator.LockManager.AcquireAsync(holder.Sequence, SqlDdlInterlock.DefinitionResource, LockMode.Exclusive);
        var queued = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        SqlDdlInterlock.DefinitionLeaseQueued = (locks, _) =>
        {
            if (ReferenceEquals(locks, database.Coordinator.LockManager)) { queued.TrySetResult(); }
        };
        try
        {
            // Act
            var rewrite = database.RewriteTableAsync(Table(database), caller.Token).AsTask();
            await queued.Task.WaitAsync(timeout.Token);

            // Assert: the source table is free while the rewrite waits for the lease.
            var probe = await database.Coordinator.BeginAsync(IsolationLevel.ReadCommitted, timeout.Token);
            try
            {
                database.Coordinator.LockManager.TryAcquire(probe.Sequence,
                    LockResource.Object(source), LockMode.Exclusive).ShouldBeTrue();
            }
            finally { await database.Coordinator.RollbackAsync(probe, CancellationToken.None); }
            rewrite.IsCompleted.ShouldBeFalse();
            if (cancel)
            {
                caller.Cancel();
                await Should.ThrowAsync<OperationCanceledException>(() => rewrite.WaitAsync(timeout.Token));
                database.TableReclamation.CaptureOpenContextsForTesting().ShouldHaveSingleItem().ShouldBeSameAs(holder);
                await database.Coordinator.RollbackAsync(holder, CancellationToken.None);
                database.TableReclamation.CaptureOpenContextsForTesting().ShouldBeEmpty();
                database.Catalog.GetPendingTableReclamations().ShouldBeEmpty();
            }
            else
            {
                await database.Coordinator.RollbackAsync(holder, CancellationToken.None);
                await rewrite.WaitAsync(timeout.Token);
            }
        }
        finally
        {
            SqlDdlInterlock.DefinitionLeaseQueued = null;
            if (holder.State == TransactionState.Active) { await database.Coordinator.RollbackAsync(holder, CancellationToken.None); }
        }
        await database.RewriteTableAsync(Table(database), timeout.Token);
    }

    [Fact(DisplayName = "Cohesion Test [Sql] - Rewrite: a wait behind a staged function replacement leaves the provisioning pump free")]
    public async Task RewriteTableAsync_StagedReplacementOpen_ShouldNotHoldProvisioningOfAnotherDatabase()
    {
        // Arrange: a transaction holds the exclusive lease through its staged replacement.
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        await using var engine = SqlDatabaseEngine.Create("rewrite-staged-replacement", new());
        var first = await engine.CreateDatabaseAsync("first", timeout.Token);
        var second = await engine.CreateDatabaseAsync("second", timeout.Token);
        await using var replacer = await first.CreateSessionAsync(timeout.Token);
        await using var other = await second.CreateSessionAsync(timeout.Token);
        await PrepareAsync(replacer, timeout.Token);
        await PrepareAsync(other, timeout.Token);
        await ExecAsync(replacer, "CREATE FUNCTION inc(x INT) RETURNS INT RETURN x + 1", timeout.Token);
        await using var transaction = await replacer.BeginTransactionAsync(timeout.Token);
        await ExecAsync(replacer, "CREATE OR REPLACE FUNCTION inc(x INT) RETURNS INT RETURN x + 2", timeout.Token);
        var queued = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        SqlDdlInterlock.DefinitionLeaseQueued = (locks, _) =>
        {
            if (ReferenceEquals(locks, first.Coordinator.LockManager)) { queued.TrySetResult(); }
        };
        try
        {
            // Act
            var waiting = first.RewriteTableAsync(Table(first), timeout.Token).AsTask();
            await queued.Task.WaitAsync(timeout.Token);
            SqlDdlInterlock.DefinitionLeaseQueued = null;
            await second.RewriteTableAsync(Table(second), timeout.Token);

            // Assert
            waiting.IsCompleted.ShouldBeFalse();
            await transaction.RollbackAsync(timeout.Token);
            await waiting.WaitAsync(timeout.Token);
        }
        finally { SqlDdlInterlock.DefinitionLeaseQueued = null; }
    }

    [Fact(DisplayName = "Cohesion Test [Sql] - Rewrite: a caller holding the conflicting transaction receives the configured coded lock timeout")]
    public async Task RewriteTableAsync_CallerOwnsConflictingTransaction_ShouldFailCodedAndReleaseAdmission()
    {
        // Arrange
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(120));
        await using var engine = SqlDatabaseEngine.Create("rewrite-lock-timeout", new() { LockTimeout = TimeSpan.FromMilliseconds(20) });
        var database = await engine.CreateDatabaseAsync("db", timeout.Token);
        await using var session = await database.CreateSessionAsync(timeout.Token);
        await PrepareAsync(session, timeout.Token);
        await using var transaction = await session.BeginTransactionAsync(timeout.Token);
        await ExecAsync(session, "INSERT INTO t VALUES (2)", timeout.Token);

        // Act
        var failure = await Should.ThrowAsync<SqlTimeoutException>(() => database.RewriteTableAsync(Table(database), timeout.Token).AsTask());

        // Assert: no elapsed-time assertion; the timeout's structured identity decides it.
        failure.Diagnostics.ShouldHaveSingleItem().Code.ShouldBe("CS04044");
        failure.InnerException.ShouldBeOfType<TransactionLockTimeoutException>();
        database.TableReclamation.CaptureOpenContextsForTesting().ShouldHaveSingleItem();
        await transaction.RollbackAsync(timeout.Token);
        await ExecAsync(session, "ALTER TABLE t ADD n INT", timeout.Token);
        var previous = Table(database);
        await database.RewriteTableAsync(previous, timeout.Token);
        // The successful retry retires an owner. Its reclamation fence is an open
        // snapshot context too; finish that work before checking transaction cleanup.
        await ReclamationWait.WaitDoneAsync(database, [previous.ObjectId], timeout.Token);
        database.TableReclamation.CaptureOpenContextsForTesting().ShouldBeEmpty();
    }
}

using System;
using System.Threading;
using System.Threading.Tasks;

using Shouldly;
using Xunit;

using Assimalign.Cohesion.Database.Sql.Tests.TestObjects;
using Assimalign.Cohesion.Database.Transactions;

namespace Assimalign.Cohesion.Database.Sql.Tests;

[Collection(SqlLockWaitCollection.Name)]
public sealed class SqlDeferredForeignKeyPublicationTests
{
    [Theory(DisplayName = "Cohesion Test [Sql] - A validated parent stays locked through publication of its child")]
    [InlineData(IsolationLevel.ReadCommitted, false)]
    [InlineData(IsolationLevel.ReadCommitted, true)]
    [InlineData(IsolationLevel.Snapshot, false)]
    [InlineData(IsolationLevel.Snapshot, true)]
    public async Task CommitAsync_DeleteAfterDeferredValidation_ShouldWaitForChildPublication(IsolationLevel isolation, bool setImmediate)
    {
        // Arrange
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        var token = timeout.Token;
        await using var engine = SqlDatabaseEngine.Create("fk-publication", new());
        var database = await engine.CreateDatabaseAsync("fk_publication", token);
        await using var child = await database.CreateSessionAsync(token);
        await using var parent = await database.CreateSessionAsync(token);
        await child.ExecuteAsync("CREATE TABLE p(id INT PRIMARY KEY)", cancellationToken: token);
        await child.ExecuteAsync("CREATE TABLE c(k INT CONSTRAINT fk_parent REFERENCES p(id) DEFERRABLE INITIALLY DEFERRED)",
            cancellationToken: token);
        await child.ExecuteAsync("INSERT INTO p VALUES(7)", cancellationToken: token);
        await using var childTransaction = await child.BeginTransactionAsync(isolation, token);
        await using var parentTransaction = await parent.BeginTransactionAsync(isolation, token);
        await child.ExecuteAsync("INSERT INTO c VALUES(7)", cancellationToken: token);
        if (setImmediate)
        {
            await child.ExecuteAsync("SET CONSTRAINTS fk_parent IMMEDIATE", cancellationToken: token);
            childTransaction.PendingForeignKeyCount.ShouldBe(0);
        }

        var validate = childTransaction.Context.BeforeCommit;
        if (setImmediate) { validate.ShouldBeNull(); }
        else { validate.ShouldNotBeNull(); }
        var validated = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var publish = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        childTransaction.Context.BeforeCommit = async cancellationToken =>
        {
            if (validate is not null) { await validate(cancellationToken); }
            validated.SetResult();
            await publish.Task.WaitAsync(cancellationToken);
        };
        var waitingForEntry = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        using var waits = new LockWaitListener(database.Name);
        waits.Observed = written =>
        {
            if (written.EventName == "LockWaitStart" && written.Payload is { Count: 4 } payload &&
                Equals(payload[1], (long)parentTransaction.Context.Sequence.Value) &&
                payload[2] is string resource && resource.StartsWith("Entry:", StringComparison.Ordinal) &&
                Equals(payload[3], "Exclusive"))
            {
                waitingForEntry.TrySetResult();
            }
        };

        // Act. Start the delete only after validation succeeds, while kernel commit is still gated.
        var commit = childTransaction.CommitAsync(token).AsTask();
        await validated.Task.WaitAsync(token);
        var delete = parent.ExecuteAsync("DELETE FROM p WHERE id=7", cancellationToken: token).AsTask();
        try
        {
            (await Task.WhenAny(waitingForEntry.Task, delete).WaitAsync(token)).ShouldBeSameAs(waitingForEntry.Task);
            delete.IsCompleted.ShouldBeFalse();
        }
        finally
        {
            publish.TrySetResult();
        }

        // Assert. Once the child commits, the deleter sees it and cannot publish the orphan.
        await commit.WaitAsync(token);
        (await delete.WaitAsync(token)).AffectedCount.ShouldBe(1);
        var violation = await SqlConstraintAssertions.ThrowAsync(async () => await parentTransaction.CommitAsync(token));
        violation.ConstraintName.ShouldBe("fk_parent");
        childTransaction.State.ShouldBe(TransactionState.Committed);
        parentTransaction.State.ShouldBe(TransactionState.RolledBack);
    }

    [Fact(DisplayName = "Cohesion Test [Sql] - A purge during a deferred row wait preserves the visible parent version")]
    public async Task CommitAsync_OlderParentWriterReplacesRowDuringPurge_ShouldFindItsCommittedReplacement()
    {
        // Arrange. The writer predates the child, so the child's own sequence cannot protect the tombstone.
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        var token = timeout.Token;
        await using var engine = SqlDatabaseEngine.Create("fk-purge", new());
        var database = await engine.CreateDatabaseAsync("fk_purge", token);
        await using var parent = await database.CreateSessionAsync(token);
        await using var child = await database.CreateSessionAsync(token);
        await parent.ExecuteAsync("CREATE TABLE p(id INT PRIMARY KEY, v INT)", cancellationToken: token);
        await parent.ExecuteAsync("CREATE TABLE c(k INT REFERENCES p(id) DEFERRABLE INITIALLY DEFERRED)", cancellationToken: token);
        await parent.ExecuteAsync("INSERT INTO p VALUES(7,1)", cancellationToken: token);
        await using var writer = await parent.BeginTransactionAsync(IsolationLevel.ReadCommitted, token);
        await parent.ExecuteAsync("UPDATE p SET v=2 WHERE id=7", cancellationToken: token);
        await using var transaction = await child.BeginTransactionAsync(IsolationLevel.ReadCommitted, token);
        await child.ExecuteAsync("INSERT INTO c VALUES(7)", cancellationToken: token);
        using var waits = new LockWaitListener(database.Name);
        var granted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        using var resume = new ManualResetEventSlim();
        waits.Observed = written =>
        {
            if (written.EventName == "LockWaitStop" && written.Payload is { Count: 4 } payload &&
                Equals(payload[1], (long)transaction.Context.Sequence.Value) && Equals(payload[2], "Granted"))
            {
                granted.TrySetResult();
                resume.Wait(token);
            }
        };

        // Act. Run the purge after the writer commits, before validation can inspect the granted row.
        var commit = transaction.CommitAsync(token).AsTask();
        try
        {
            await waits.WaitForWaitAsync(transaction.Context.Sequence, token);
            await writer.CommitAsync(token);
            await granted.Task.WaitAsync(token);
            database.Coordinator.RunVersionPurgePass(token);
        }
        finally
        {
            resume.Set();
        }

        // Assert
        await commit.WaitAsync(token);
        transaction.State.ShouldBe(TransactionState.Committed);
        database.Coordinator.PruneBound.ShouldBeGreaterThan(transaction.Context.Sequence);
    }
}

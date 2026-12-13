using System;
using System.Threading;
using System.Threading.Tasks;

using Shouldly;
using Xunit;

using Assimalign.Cohesion.Database.Sql.Tests.TestObjects;
using Assimalign.Cohesion.Database.Transactions;

namespace Assimalign.Cohesion.Database.Sql.Tests;

[Collection(SqlLockWaitCollection.Name)]
public sealed class SqlDeferredForeignKeyRowRaceTests
{
    private const string deleteParent = "DELETE FROM p WHERE id=10";
    private const string rekeyParent = "UPDATE p SET id=20 WHERE id=10";
    private const string setImmediate = "SET CONSTRAINTS fk_target IMMEDIATE";
    private const string commit = "COMMIT";

    [Theory(DisplayName = "Cohesion Test [Sql] - Deferred validation waits on the parent row and honors the writer's outcome")]
    [InlineData(IsolationLevel.ReadCommitted, deleteParent, false, commit)]
    [InlineData(IsolationLevel.ReadCommitted, deleteParent, true, commit)]
    [InlineData(IsolationLevel.ReadCommitted, rekeyParent, false, commit)]
    [InlineData(IsolationLevel.ReadCommitted, rekeyParent, true, commit)]
    [InlineData(IsolationLevel.Snapshot, deleteParent, false, commit)]
    [InlineData(IsolationLevel.Snapshot, deleteParent, true, commit)]
    [InlineData(IsolationLevel.Snapshot, rekeyParent, false, commit)]
    [InlineData(IsolationLevel.Snapshot, rekeyParent, true, commit)]
    [InlineData(IsolationLevel.ReadCommitted, deleteParent, false, setImmediate)]
    [InlineData(IsolationLevel.ReadCommitted, deleteParent, true, setImmediate)]
    [InlineData(IsolationLevel.ReadCommitted, rekeyParent, false, setImmediate)]
    [InlineData(IsolationLevel.ReadCommitted, rekeyParent, true, setImmediate)]
    [InlineData(IsolationLevel.Snapshot, deleteParent, false, setImmediate)]
    [InlineData(IsolationLevel.Snapshot, deleteParent, true, setImmediate)]
    [InlineData(IsolationLevel.Snapshot, rekeyParent, false, setImmediate)]
    [InlineData(IsolationLevel.Snapshot, rekeyParent, true, setImmediate)]
    public async Task ExecuteAsync_ParentRemovalInProgress_ShouldWaitForItsOutcome(
        IsolationLevel isolation, string removal, bool commitWriter, string validate)
    {
        // Arrange
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        var token = timeout.Token;
        await using var engine = SqlDatabaseEngine.Create("deferred-parent-removal", new());
        var database = await engine.CreateDatabaseAsync("db", token);
        await using var child = await database.CreateSessionAsync(token);
        await using var parent = await database.CreateSessionAsync(token);
        await CreateTablesAsync(parent, token);
        await parent.ExecuteAsync("INSERT INTO p VALUES(10)", cancellationToken: token);
        await using var childTransaction = await child.BeginTransactionAsync(isolation, token);
        await using var writer = await parent.BeginTransactionAsync(isolation, token);
        await child.ExecuteAsync("INSERT INTO c VALUES(1,10)", cancellationToken: token);
        (await parent.ExecuteAsync(removal, cancellationToken: token)).AffectedCount.ShouldBe(1);
        using var listener = new LockWaitListener(database.Name);
        var waiting = ObserveWait(listener, childTransaction);

        // Act
        var pending = child.ExecuteAsync(validate, cancellationToken: token).AsTask();
        database.Catalog.TryGetTable("dbo", "p", out var table).ShouldBeTrue();
        (await waiting.WaitAsync(token)).ShouldBe(($"Entry:{table.ObjectId}", "Shared"));
        pending.IsCompleted.ShouldBeFalse();
        if (commitWriter) { await writer.CommitAsync(token); }
        else { await writer.RollbackAsync(token); }

        // Assert
        if (commitWriter)
        {
            var failure = await SqlConstraintAssertions.ThrowAsync(() => pending);
            failure.ConstraintName.ShouldBe("fk_target");
            if (validate == setImmediate)
            {
                childTransaction.PendingForeignKeyCount.ShouldBe(1);
                await childTransaction.RollbackAsync(token);
            }
            childTransaction.State.ShouldBe(TransactionState.RolledBack);
        }
        else
        {
            await pending;
            if (validate == setImmediate) { await childTransaction.CommitAsync(token); }
            childTransaction.State.ShouldBe(TransactionState.Committed);
        }
        (await child.ExecuteAsync("DELETE FROM c", cancellationToken: token)).AffectedCount.ShouldBe(commitWriter ? 0 : 1);
    }

    [Theory(DisplayName = "Cohesion Test [Sql] - An undecided insert cannot satisfy a deferred reference")]
    [InlineData(IsolationLevel.ReadCommitted, commit)]
    [InlineData(IsolationLevel.Snapshot, commit)]
    [InlineData(IsolationLevel.ReadCommitted, setImmediate)]
    [InlineData(IsolationLevel.Snapshot, setImmediate)]
    public async Task ExecuteAsync_ParentInsertInProgress_ShouldRejectReferenceWhileWriterIsOpen(
        IsolationLevel isolation, string validate)
    {
        // Arrange
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        var token = timeout.Token;
        await using var engine = SqlDatabaseEngine.Create("deferred-parent-insert", new());
        var database = await engine.CreateDatabaseAsync("db", token);
        await using var child = await database.CreateSessionAsync(token);
        await using var parent = await database.CreateSessionAsync(token);
        await CreateTablesAsync(parent, token);
        await using var childTransaction = await child.BeginTransactionAsync(isolation, token);
        await using var writer = await parent.BeginTransactionAsync(isolation, token);
        await child.ExecuteAsync("INSERT INTO c VALUES(1,10)", cancellationToken: token);
        await parent.ExecuteAsync("INSERT INTO p VALUES(10)", cancellationToken: token);

        // Act
        var failure = await SqlConstraintAssertions.ThrowAsync(async () =>
            await child.ExecuteAsync(validate, cancellationToken: token));

        // Assert
        failure.ConstraintName.ShouldBe("fk_target");
        writer.State.ShouldBe(TransactionState.Active);
        if (validate == setImmediate)
        {
            childTransaction.PendingForeignKeyCount.ShouldBe(1);
            await childTransaction.RollbackAsync(token);
        }
        childTransaction.State.ShouldBe(TransactionState.RolledBack);
        await writer.CommitAsync(token);
    }

    [Theory(DisplayName = "Cohesion Test [Sql] - Validation waiting on an old parent version applies isolation and locks its replacement")]
    [InlineData(IsolationLevel.ReadCommitted)]
    [InlineData(IsolationLevel.Snapshot)]
    public async Task ExecuteAsync_ParentReplacedDuringValidation_ShouldCheckAndProtectTheVisibleVersion(IsolationLevel isolation)
    {
        // Arrange
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        var token = timeout.Token;
        await using var engine = SqlDatabaseEngine.Create("deferred-parent-replacement", new());
        var database = await engine.CreateDatabaseAsync("db", token);
        await using var child = await database.CreateSessionAsync(token);
        await using var parent = await database.CreateSessionAsync(token);
        await CreateTablesAsync(parent, token);
        await parent.ExecuteAsync("INSERT INTO p VALUES(10)", cancellationToken: token);
        await using var childTransaction = await child.BeginTransactionAsync(isolation, token);
        await using var writer = await parent.BeginTransactionAsync(isolation, token);
        await child.ExecuteAsync("INSERT INTO c VALUES(1,10)", cancellationToken: token);
        await parent.ExecuteAsync(deleteParent, cancellationToken: token);
        await parent.ExecuteAsync("INSERT INTO p VALUES(10)", cancellationToken: token);
        using var listener = new LockWaitListener(database.Name);
        var waiting = ObserveWait(listener, childTransaction);

        // Act
        var pending = child.ExecuteAsync(setImmediate, cancellationToken: token).AsTask();
        database.Catalog.TryGetTable("dbo", "p", out var table).ShouldBeTrue();
        (await waiting.WaitAsync(token)).ShouldBe(($"Entry:{table.ObjectId}", "Shared"));
        pending.IsCompleted.ShouldBeFalse();
        await writer.CommitAsync(token);

        // Assert
        if (isolation == IsolationLevel.Snapshot)
        {
            var failure = await SqlConstraintAssertions.ThrowAsync(() => pending);
            failure.ConstraintName.ShouldBe("fk_target");
            childTransaction.PendingForeignKeyCount.ShouldBe(1);
            await childTransaction.RollbackAsync(token);
            return;
        }

        await pending;
        childTransaction.PendingForeignKeyCount.ShouldBe(0);
        await using var deleter = await parent.BeginTransactionAsync(isolation, token);
        waiting = ObserveWait(listener, deleter);
        var deletion = parent.ExecuteAsync(deleteParent, cancellationToken: token).AsTask();
        (await Task.WhenAny(waiting, deletion).WaitAsync(token)).ShouldBeSameAs(waiting);
        (await waiting).ShouldBe(($"Entry:{table.ObjectId}", "Exclusive"));
        await childTransaction.CommitAsync(token);
        (await deletion).AffectedCount.ShouldBe(1);
        var violation = await SqlConstraintAssertions.ThrowAsync(async () => await deleter.CommitAsync(token));
        violation.ConstraintName.ShouldBe("fk_target");
    }

    private static async Task CreateTablesAsync(SqlDatabaseSession session, CancellationToken token)
    {
        await session.ExecuteAsync("CREATE TABLE p(id INT PRIMARY KEY)", cancellationToken: token);
        await session.ExecuteAsync("CREATE TABLE c(id INT PRIMARY KEY, k INT CONSTRAINT fk_target " +
            "REFERENCES p(id) DEFERRABLE INITIALLY DEFERRED)", cancellationToken: token);
    }

    private static Task<(string Resource, string Mode)> ObserveWait(LockWaitListener listener, SqlDatabaseTransaction transaction)
    {
        var waiting = new TaskCompletionSource<(string, string)>(TaskCreationOptions.RunContinuationsAsynchronously);
        long sequence = (long)transaction.Context.Sequence.Value;
        listener.Observed = written =>
        {
            if (written.EventName == "LockWaitStart" && written.Payload is { Count: 4 } payload && Equals(payload[1], sequence))
            {
                waiting.TrySetResult(((string)payload[2]!, (string)payload[3]!));
            }
        };
        return waiting.Task;
    }
}

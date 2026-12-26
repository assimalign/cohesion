using System;
using System.Threading;
using System.Threading.Tasks;

using Shouldly;
using Xunit;

using Assimalign.Cohesion.Database.Sql.Tests.TestObjects;
using Assimalign.Cohesion.Database.Transactions;

namespace Assimalign.Cohesion.Database.Sql.Tests;

[Collection(SqlLockWaitCollection.Name)]
public sealed class SqlDeferredForeignKeyCancellationTests
{
    [Fact(DisplayName = "Cohesion Test [Sql] - Commit validation is armed by the first deferred check, and a savepoint rollback takes the check back")]
    public async Task CommitAsync_RollbackOfTheOnlyCheck_ShouldKeepTiming()
    {
        // Arrange
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        var token = timeout.Token;
        await using var engine = SqlDatabaseEngine.Create("fk-registration", new());
        var database = await engine.CreateDatabaseAsync("db", token);
        await using var session = await database.CreateSessionAsync(token);
        await session.ExecuteAsync("CREATE TABLE p(id INT PRIMARY KEY)", cancellationToken: token);
        await session.ExecuteAsync("CREATE TABLE c(id INT REFERENCES p(id) DEFERRABLE)", cancellationToken: token);
        await using var transaction = await session.BeginTransactionAsync(token);
        await session.ExecuteAsync("SET CONSTRAINTS ALL DEFERRED", cancellationToken: token);
        transaction.Context.BeforeCommit.ShouldBeNull();
        await session.ExecuteAsync("SET TRANSACTION ISOLATION LEVEL READ COMMITTED", cancellationToken: token);
        await session.ExecuteAsync("SAVEPOINT marker", cancellationToken: token);

        // Act
        await session.ExecuteAsync("INSERT INTO c VALUES(9)", cancellationToken: token);
        transaction.Context.BeforeCommit.ShouldNotBeNull();
        await session.ExecuteAsync("ROLLBACK TO marker", cancellationToken: token);

        // Assert
        transaction.PendingForeignKeyCount.ShouldBe(0);
        await session.ExecuteAsync("INSERT INTO c VALUES(8)", cancellationToken: token);
        await session.ExecuteAsync("INSERT INTO p VALUES(8)", cancellationToken: token);
        transaction.PendingForeignKeyCount.ShouldBe(1);
        await session.ExecuteAsync("SET CONSTRAINTS ALL IMMEDIATE", cancellationToken: token);
        transaction.PendingForeignKeyCount.ShouldBe(0);
        await transaction.CommitAsync(token);
        transaction.State.ShouldBe(TransactionState.Committed);
    }

    [Theory(DisplayName = "Cohesion Test [Sql] - Canceling a waiting deferred COMMIT rolls back and releases the session")]
    [InlineData(false)]
    [InlineData(true)]
    public async Task CommitAsync_CanceledDuringParentValidation_ShouldRollBackAndReleaseSession(bool text)
    {
        // Arrange
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        using var cancel = CancellationTokenSource.CreateLinkedTokenSource(timeout.Token);
        await using var engine = SqlDatabaseEngine.Create("fk-cancel", new());
        var database = await engine.CreateDatabaseAsync("db", timeout.Token);
        await using var child = await database.CreateSessionAsync(timeout.Token);
        await using var parent = await database.CreateSessionAsync(timeout.Token);
        await child.ExecuteAsync("CREATE TABLE p(id INT PRIMARY KEY, v INT)", cancellationToken: timeout.Token);
        await child.ExecuteAsync("CREATE TABLE c(id INT PRIMARY KEY REFERENCES p(id) DEFERRABLE INITIALLY DEFERRED)",
            cancellationToken: timeout.Token);
        await child.ExecuteAsync("INSERT INTO p VALUES(1,0)", cancellationToken: timeout.Token);
        await using var transaction = await child.BeginTransactionAsync(timeout.Token);
        await child.ExecuteAsync("INSERT INTO c VALUES(1)", cancellationToken: timeout.Token);
        await using var writer = await parent.BeginTransactionAsync(timeout.Token);
        await parent.ExecuteAsync("UPDATE p SET v=1 WHERE id=1", cancellationToken: timeout.Token);
        using var waits = new LockWaitListener(database.Name);

        // Act
        Task commit = text ? child.ExecuteAsync("COMMIT", cancellationToken: cancel.Token).AsTask()
            : ((DatabaseTransaction)transaction).CommitAsync(cancel.Token).AsTask();
        await waits.WaitForWaitAsync(transaction.Context.Sequence, timeout.Token);
        cancel.Cancel();
        await Should.ThrowAsync<OperationCanceledException>(async () => await commit.WaitAsync(timeout.Token));

        // Assert
        transaction.State.ShouldBe(TransactionState.RolledBack);
        child.CurrentTransaction.ShouldBeNull();
        await writer.CommitAsync(timeout.Token);
        (await child.ExecuteAsync("INSERT INTO c VALUES(1)", cancellationToken: timeout.Token)).AffectedCount.ShouldBe(1);
    }
}

using System;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;

using Shouldly;
using Xunit;

using Assimalign.Cohesion.Database.Execution;
using Assimalign.Cohesion.Database.Sql.Tests.TestObjects;
using Assimalign.Cohesion.Database.Transactions;

namespace Assimalign.Cohesion.Database.Sql.Tests;

[Collection(SqlLockWaitCollection.Name)]
public sealed class SqlDeferredForeignKeyConcurrencyTests
{
    [Theory(DisplayName = "Cohesion Test [Sql] - Deferred validation completes while a transaction holds an unrelated parent write")]
    [InlineData(IsolationLevel.ReadCommitted, false, false)]
    [InlineData(IsolationLevel.ReadCommitted, false, true)]
    [InlineData(IsolationLevel.ReadCommitted, true, false)]
    [InlineData(IsolationLevel.ReadCommitted, true, true)]
    [InlineData(IsolationLevel.Snapshot, false, false)]
    [InlineData(IsolationLevel.Snapshot, false, true)]
    [InlineData(IsolationLevel.Snapshot, true, false)]
    [InlineData(IsolationLevel.Snapshot, true, true)]
    public async Task ValidateAsync_DisjointParentWrites_ShouldCompleteWhileOtherWriterIsOpen(
        IsolationLevel isolation, bool setImmediate, bool secondHasChild)
    {
        // Arrange
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        var token = timeout.Token;
        await using var engine = SqlDatabaseEngine.Create("deferred-disjoint", new());
        var database = await engine.CreateDatabaseAsync("db", token);
        await using var first = await database.CreateSessionAsync(token);
        await using var second = await database.CreateSessionAsync(token);
        await CreateTablesAsync(first, token);
        await using var firstTransaction = await first.BeginTransactionAsync(isolation, token);
        await first.ExecuteAsync("INSERT INTO c VALUES(1,10)", cancellationToken: token);
        await first.ExecuteAsync("INSERT INTO p VALUES(10)", cancellationToken: token);
        await using var secondTransaction = await second.BeginTransactionAsync(isolation, token);
        if (secondHasChild)
        {
            await second.ExecuteAsync("INSERT INTO c VALUES(2,20)", cancellationToken: token);
        }
        await second.ExecuteAsync("INSERT INTO p VALUES(20)", cancellationToken: token);
        using var waits = new LockWaitListener(database.Name);
        int validationWaits = 0;
        waits.Observed = e =>
        {
            if (e.EventName == "LockWaitStart" && e.Payload![1] is long sequence &&
                (sequence == (long)firstTransaction.Context.Sequence.Value || sequence == (long)secondTransaction.Context.Sequence.Value))
            {
                Interlocked.Increment(ref validationWaits);
            }
        };

        // Act. Neither writer releases its locks until both parent inserts have finished.
        if (setImmediate)
        {
            await first.ExecuteAsync("SET CONSTRAINTS fk_c IMMEDIATE", cancellationToken: token);
            await second.ExecuteAsync("SET CONSTRAINTS fk_c IMMEDIATE", cancellationToken: token);
        }
        await firstTransaction.CommitAsync(token);
        secondTransaction.State.ShouldBe(TransactionState.Active);
        await secondTransaction.CommitAsync(token);

        // Assert
        validationWaits.ShouldBe(0);
        (await CountAsync(first, "SELECT COUNT(*) FROM p", token)).ShouldBe(2);
        (await CountAsync(first, "SELECT COUNT(*) FROM c JOIN p ON c.k=p.id", token)).ShouldBe(secondHasChild ? 2 : 1);
    }

    [Theory(DisplayName = "Cohesion Test [Sql] - A deferred COMMIT that closes a parent row lock cycle rolls back and releases its session")]
    [InlineData(IsolationLevel.ReadCommitted)]
    [InlineData(IsolationLevel.Snapshot)]
    public async Task CommitAsync_ValidatorsNeedEachOthersDeletedParent_ShouldReportRowDeadlockAndReleaseSession(IsolationLevel isolation)
    {
        // Arrange
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        var token = timeout.Token;
        await using var engine = SqlDatabaseEngine.Create("deferred-row-cycle", new());
        var database = await engine.CreateDatabaseAsync("db", token);
        await using var first = await database.CreateSessionAsync(token);
        await using var second = await database.CreateSessionAsync(token);
        await CreateTablesAsync(first, token);
        await first.ExecuteAsync("INSERT INTO p VALUES(1),(2)", cancellationToken: token);
        await using var firstTransaction = await first.BeginTransactionAsync(isolation, token);
        await using var secondTransaction = await second.BeginTransactionAsync(isolation, token);
        await first.ExecuteAsync("DELETE FROM p WHERE id=1", cancellationToken: token);
        await second.ExecuteAsync("DELETE FROM p WHERE id=2", cancellationToken: token);
        await first.ExecuteAsync("INSERT INTO c VALUES(10,2)", cancellationToken: token);
        await second.ExecuteAsync("INSERT INTO c VALUES(20,1)", cancellationToken: token);
        using var waits = new LockWaitListener(database.Name);

        // Act. First holds parent 1 and queues for parent 2. Second's request for parent 1 closes the cycle.
        var survivor = firstTransaction.CommitAsync(token).AsTask();
        await waits.WaitForWaitAsync(firstTransaction.Context.Sequence, token);
        var error = await Should.ThrowAsync<DatabaseTransactionDeadlockException>(async () => await secondTransaction.CommitAsync(token));
        await survivor.WaitAsync(token);

        // Assert
        error.Diagnostics.ShouldHaveSingleItem().Code.ShouldBe("CS04065");
        error.InnerException.ShouldBeOfType<TransactionDeadlockException>();
        error.Message.ShouldContain("Kind = Entry", Case.Sensitive);
        firstTransaction.State.ShouldBe(TransactionState.Committed);
        secondTransaction.State.ShouldBe(TransactionState.RolledBack);
        second.CurrentTransaction.ShouldBeNull();
        (await second.ExecuteAsync("INSERT INTO c VALUES(20,2)", cancellationToken: token)).AffectedCount.ShouldBe(1);
        (await CountAsync(second, "SELECT COUNT(*) FROM c JOIN p ON c.k=p.id", token)).ShouldBe(2);
    }

    [Fact(DisplayName = "Cohesion Test [Sql] - Eight concurrent sessions commit fifty child-before-parent transactions each")]
    public async Task CommitAsync_EightSessionsWithDisjointDeferredKeys_ShouldCommitAllFourHundredTransactions()
    {
        // Arrange
        const int workers = 8;
        const int transactions = 50;
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(90));
        var token = timeout.Token;
        await using var engine = SqlDatabaseEngine.Create("deferred-disjoint-stress", new());
        var database = await engine.CreateDatabaseAsync("db", token);
        await using var observer = await database.CreateSessionAsync(token);
        await CreateTablesAsync(observer, token);
        var ready = new int[transactions];
        var gates = Enumerable.Range(0, transactions)
            .Select(_ => new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously)).ToArray();

        // Act
        await Task.WhenAll(Enumerable.Range(0, workers).Select(worker => Task.Run(() => WriteAsync(worker), token)));

        // Assert
        (await CountAsync(observer, "SELECT COUNT(*) FROM p", token)).ShouldBe(workers * transactions);
        (await CountAsync(observer, "SELECT COUNT(*) FROM c JOIN p ON c.k=p.id", token)).ShouldBe(workers * transactions);

        async Task WriteAsync(int worker)
        {
            await using var session = await database.CreateSessionAsync(token);
            var isolation = worker % 2 == 0 ? IsolationLevel.ReadCommitted : IsolationLevel.Snapshot;
            for (int round = 0; round < transactions; round++)
            {
                int key = worker * transactions + round;
                await using var transaction = await session.BeginTransactionAsync(isolation, token);
                await session.ExecuteAsync($"INSERT INTO c VALUES({key},{key})", cancellationToken: token);
                await session.ExecuteAsync($"INSERT INTO p VALUES({key})", cancellationToken: token);

                // All eight transactions hold parent writes before the first commit of each round.
                if (Interlocked.Increment(ref ready[round]) == workers) { gates[round].SetResult(); }
                await gates[round].Task.WaitAsync(token);
                await transaction.CommitAsync(token);
            }
        }
    }

    private static async Task CreateTablesAsync(SqlDatabaseSession session, CancellationToken token)
    {
        await session.ExecuteAsync("CREATE TABLE p(id INT PRIMARY KEY)", cancellationToken: token);
        await session.ExecuteAsync("CREATE TABLE c(id INT PRIMARY KEY, k INT, CONSTRAINT fk_c " +
            "FOREIGN KEY(k) REFERENCES p(id) DEFERRABLE INITIALLY DEFERRED)", cancellationToken: token);
    }

    private static async Task<long> CountAsync(SqlDatabaseSession session, string sql, CancellationToken token)
    {
        await using var result = (await session.ExecuteAsync(sql, cancellationToken: token)).ShouldBeAssignableTo<DatabaseResultSet>();
        await foreach (var row in result.GetRowsAsync(token)) { return Convert.ToInt64(row.GetValue(0)); }
        throw new InvalidOperationException("COUNT returned no row.");
    }
}

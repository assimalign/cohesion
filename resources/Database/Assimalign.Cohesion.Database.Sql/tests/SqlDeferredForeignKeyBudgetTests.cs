using System;
using System.Threading;
using System.Threading.Tasks;

using Shouldly;
using Xunit;

namespace Assimalign.Cohesion.Database.Sql.Tests;

public sealed class SqlDeferredForeignKeyBudgetTests
{
    [Theory(DisplayName = "Cohesion Test [Sql] - Deferred-check memory is bounded across statements and released on rollback to the marker")]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ExecuteAsync_ManySmallDeferredWrites_ShouldEnforceTransactionBudget(bool skipCharge)
    {
        // Arrange
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        var token = timeout.Token;
        await using var engine = SqlDatabaseEngine.Create("fk-queue-budget", new() { StatementMemoryBudget = 32_768 });
        var database = await engine.CreateDatabaseAsync("db", token);
        await using var session = await database.CreateSessionAsync(token);
        await session.ExecuteAsync("CREATE TABLE p(k INT PRIMARY KEY)", cancellationToken: token);
        await session.ExecuteAsync("CREATE TABLE c(k INT, CONSTRAINT fk_child FOREIGN KEY(k) REFERENCES p(k) DEFERRABLE INITIALLY DEFERRED)", cancellationToken: token);
        await using var transaction = await session.BeginTransactionAsync(token);
        await session.ExecuteAsync("SAVEPOINT before_keys", cancellationToken: token);
        var queue = transaction.GetDeferredForeignKeys();
        queue.SkipChargeForTest = skipCharge;

        // Act
        int admitted = 0;
        string? refusal = null;
        try
        {
            while (admitted < 256)
            {
                await session.ExecuteAsync($"INSERT INTO c VALUES({admitted})", cancellationToken: token);
                admitted++;
            }
        }
        catch (DatabaseException failure)
        {
            refusal = failure.Diagnostics.ShouldHaveSingleItem().Code;
        }
        finally { queue.SkipChargeForTest = false; }

        // Assert
        admitted.ShouldBeGreaterThan(0);
        transaction.PendingForeignKeyCount.ShouldBe(admitted);
        void AssertBudget() => refusal.ShouldBe("CS05098");
        if (skipCharge) { Should.Throw<ShouldAssertException>(AssertBudget); }
        else { AssertBudget(); }
        await session.ExecuteAsync("ROLLBACK TO before_keys", cancellationToken: token);
        transaction.PendingForeignKeyCount.ShouldBe(0);
        await session.ExecuteAsync("INSERT INTO c VALUES(1)", cancellationToken: token);
        await session.ExecuteAsync("INSERT INTO p VALUES(1)", cancellationToken: token);
        await transaction.CommitAsync(token);
    }
}

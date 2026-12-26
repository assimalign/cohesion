using System;
using System.Threading;
using System.Threading.Tasks;

using Shouldly;
using Xunit;

namespace Assimalign.Cohesion.Database.Sql.Tests;

public sealed class SqlDeferredForeignKeyBudgetTests
{
    [Theory(DisplayName = "Cohesion Test [Sql] - The history of SET CONSTRAINTS has a memory limit and is given back by a rollback to the savepoint")]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ExecuteAsync_ManyModeChanges_ShouldEnforceTheBudget(bool skipCharge)
    {
        // Arrange
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        var token = timeout.Token;
        await using var engine = SqlDatabaseEngine.Create("fk-mode-budget", new() { StatementMemoryBudget = 32_768 });
        var database = await engine.CreateDatabaseAsync("db", token);
        await using var session = await database.CreateSessionAsync(token);
        await session.ExecuteAsync("CREATE TABLE p(k INT PRIMARY KEY)", cancellationToken: token);
        await session.ExecuteAsync("CREATE TABLE c(k INT, CONSTRAINT fk_child FOREIGN KEY(k) REFERENCES p(k) DEFERRABLE INITIALLY DEFERRED)", cancellationToken: token);
        await using var transaction = await session.BeginTransactionAsync(token);
        await session.ExecuteAsync("SAVEPOINT before_modes", cancellationToken: token);
        var checks = transaction.GetDeferredForeignKeys();
        checks.SkipChargeForTest = skipCharge;

        // Act
        int admitted = 0;
        string? refusal = null;
        try
        {
            while (admitted < 256)
            {
                await session.ExecuteAsync(admitted % 2 == 0 ? "SET CONSTRAINTS ALL IMMEDIATE" : "SET CONSTRAINTS ALL DEFERRED", cancellationToken: token);
                admitted++;
            }
        }
        catch (DatabaseException failure)
        {
            refusal = failure.Diagnostics.ShouldHaveSingleItem().Code;
        }
        finally { checks.SkipChargeForTest = false; }

        // Assert
        admitted.ShouldBeGreaterThan(0);
        void AssertBudget() => refusal.ShouldBe("CS05098");
        if (skipCharge) { Should.Throw<ShouldAssertException>(AssertBudget); }
        else { AssertBudget(); }
        await session.ExecuteAsync("ROLLBACK TO before_modes", cancellationToken: token);
        await session.ExecuteAsync("SET CONSTRAINTS ALL IMMEDIATE", cancellationToken: token);
        await session.ExecuteAsync("SET CONSTRAINTS ALL DEFERRED", cancellationToken: token);
        await session.ExecuteAsync("INSERT INTO c VALUES(1)", cancellationToken: token);
        await session.ExecuteAsync("INSERT INTO p VALUES(1)", cancellationToken: token);
        await transaction.CommitAsync(token);
    }

    [Fact(DisplayName = "Cohesion Test [Sql] - Deferred checks do not count against the memory of a statement")]
    public async Task ExecuteAsync_ManyDeferredWrites_ShouldBeAdmitted()
    {
        // Arrange
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        var token = timeout.Token;
        await using var engine = SqlDatabaseEngine.Create("fk-check-memory", new() { StatementMemoryBudget = 32_768 });
        var database = await engine.CreateDatabaseAsync("db", token);
        await using var session = await database.CreateSessionAsync(token);
        await session.ExecuteAsync("CREATE TABLE p(k INT PRIMARY KEY)", cancellationToken: token);
        await session.ExecuteAsync("CREATE TABLE c(k INT, CONSTRAINT fk_child FOREIGN KEY(k) REFERENCES p(k) DEFERRABLE INITIALLY DEFERRED)", cancellationToken: token);
        await using var transaction = await session.BeginTransactionAsync(token);

        // Act
        for (int batch = 0; batch < 20; batch++)
        {
            await session.ExecuteAsync($"INSERT INTO c SELECT g FROM generate_series({batch * 100 + 1},{batch * 100 + 100}) g", cancellationToken: token);
        }

        // Assert
        transaction.PendingForeignKeyCount.ShouldBe(2_000);
        for (int batch = 0; batch < 20; batch++)
        {
            await session.ExecuteAsync($"INSERT INTO p SELECT g FROM generate_series({batch * 100 + 1},{batch * 100 + 100}) g", cancellationToken: token);
        }
        await transaction.CommitAsync(token);
    }
}

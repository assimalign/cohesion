using System;
using System.Threading;
using System.Threading.Tasks;

using Shouldly;
using Xunit;

using Assimalign.Cohesion.Database.Sql.Tests.TestObjects;
using Assimalign.Cohesion.Database.Transactions;

namespace Assimalign.Cohesion.Database.Sql.Tests;

[Collection(SqlLockWaitCollection.Name)]
public sealed class SqlRowWriteConflictTests
{
    // The direct target is replaced while an action statement waits for it. A restarted
    // update must use the new increment, and its child must follow the resulting key.
    [Theory(DisplayName = "Cohesion Test [Sql] - Referential actions wait for the parent and honor the snapshot")]
    [InlineData("UPDATE p SET k = k + n", "CS04064", 1)]
    [InlineData("UPDATE p SET k = k + n FROM s WHERE s.id = p.id", "CS04064", 1)]
    [InlineData("DELETE FROM p", "CS04005", 1)]
    [InlineData("DELETE FROM p USING s WHERE s.id = p.id", "CS04005", 1)]
    [InlineData("INSERT INTO p VALUES (1, 1, 1) ON CONFLICT (id) DO UPDATE SET k = p.k + p.n", "CS04005", 0)]
    [InlineData("MERGE INTO p USING s ON s.id = p.id WHEN MATCHED THEN UPDATE SET k = p.k + p.n", "CS04064", 0)]
    public async Task ExecuteAsync_ReplacedParentWithActions_ShouldUseCurrentRowOrRefuse(string sql, string code, int repeats)
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        var token = timeout.Token;
        foreach (var isolation in new[] { IsolationLevel.Snapshot, IsolationLevel.ReadCommitted })
        {
            // Arrange
            await using var engine = SqlDatabaseEngine.Create("parent-write", new());
            var database = await engine.CreateDatabaseAsync("db", token);
            await using var writer = await database.CreateSessionAsync(token);
            await using var other = await database.CreateSessionAsync(token);
            await writer.ExecuteAsync("CREATE TABLE p(id INT PRIMARY KEY, k INT UNIQUE, n INT)", cancellationToken: token);
            await writer.ExecuteAsync("CREATE TABLE c(k INT REFERENCES p(k) ON UPDATE CASCADE ON DELETE CASCADE)", cancellationToken: token);
            await writer.ExecuteAsync("CREATE TABLE s(id INT)", cancellationToken: token);
            await writer.ExecuteAsync("INSERT INTO p VALUES (1, 1, 1)", cancellationToken: token);
            await writer.ExecuteAsync("INSERT INTO c VALUES (1)", cancellationToken: token);
            await writer.ExecuteAsync("INSERT INTO s VALUES (1)", cancellationToken: token);
            await using var holder = await writer.BeginTransactionAsync(token);
            await writer.ExecuteAsync("UPDATE p SET n = 5", cancellationToken: token);
            await using var contender = await other.BeginTransactionAsync(isolation, token);
            using var waits = new LockWaitListener(database.Name);

            // Act
            var pending = other.ExecuteAsync(sql, cancellationToken: token).AsTask();
            await waits.WaitForWaitAsync(contender.Context.Sequence, token);
            await holder.CommitAsync(token);

            // Assert
            if (isolation == IsolationLevel.Snapshot)
            {
                var failure = await Should.ThrowAsync<DatabaseException>(async () => await pending);
                failure.Diagnostics.ShouldHaveSingleItem().Code.ShouldBe(code);
                await contender.RollbackAsync(token);
            }
            else
            {
                (await pending).AffectedCount.ShouldBe(1);
                other.LastRepeats.ShouldBe(repeats);
                await contender.CommitAsync(token);
            }
            object?[][] expected = isolation == IsolationLevel.Snapshot ? [[1]]
                : sql.StartsWith("DELETE", StringComparison.Ordinal) ? [] : [[6]];
            (await SqlOnUpdateClosureTests.Rows(writer, "SELECT k FROM p")).ShouldBe(expected);
            (await SqlOnUpdateClosureTests.Rows(writer, "SELECT k FROM c")).ShouldBe(expected);
        }
    }
}

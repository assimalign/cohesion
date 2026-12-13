using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;

using Shouldly;
using Xunit;

namespace Assimalign.Cohesion.Database.Sql.Tests;

public sealed class SqlDeferredForeignKeyMatrixTests
{
    public static IEnumerable<object[]> Writes()
    {
        foreach (var path in DeferredForeignKeyWriteCase.Paths)
        {
            foreach (bool parent in new[] { false, true })
            {
                yield return [path, parent, "NOT DEFERRABLE", "statement"];
                yield return [path, parent, "DEFERRABLE INITIALLY IMMEDIATE", "statement"];
                yield return [path, parent, "DEFERRABLE INITIALLY DEFERRED", "commit"];
                yield return [path, parent, "DEFERRABLE INITIALLY DEFERRED", "repair"];
                if (new DeferredForeignKeyWriteCase(path, parent).IntroducesViolation)
                {
                    yield return [path, parent, "DEFERRABLE INITIALLY DEFERRED", "mutant"];
                }
            }
        }
    }

    [Theory(DisplayName = "Cohesion Test [Sql] - Foreign-key timing follows every direct and cascaded write")]
    [MemberData(nameof(Writes))]
    public async Task ExecuteAsync_WritePathAndConstraintMode_ShouldEnforceFinalReference(
        string path, bool parent, string timing, string outcome)
    {
        // Arrange
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        var token = timeout.Token;
        var write = new DeferredForeignKeyWriteCase(path, parent);
        await using var engine = SqlDatabaseEngine.Create("fk-write-matrix", new());
        var database = await engine.CreateDatabaseAsync("db", token);
        await using var session = await database.CreateSessionAsync(token);
        await write.CreateAsync(session, " " + timing, token);
        await using var transaction = await session.BeginTransactionAsync(token);
        string sql = write.Mutation();

        // Act and assert at statement end in both immediate modes.
        if (outcome == "statement")
        {
            if (write.IntroducesViolation)
            {
                var error = await SqlConstraintAssertions.ThrowAsync(async () => await session.ExecuteAsync(sql, cancellationToken: token));
                error.ConstraintName.ShouldBe("fk_target");
            }
            else
            {
                await session.ExecuteAsync(sql, cancellationToken: token);
            }
            transaction.PendingForeignKeyCount.ShouldBe(0);
            await transaction.CommitAsync(token);
            return;
        }

        // Inserting a parent, deleting or nulling a child, and DO NOTHING cannot create an orphan.
        // An unrelated pending key must survive those paths and still be repairable.
        if (!write.IntroducesViolation)
        {
            await session.ExecuteAsync("INSERT INTO c VALUES (99,8)", cancellationToken: token);
        }

        if (outcome == "mutant")
        {
            // Disable recording only for the single statement under test. The very same
            // statement-end assertion must now fail, before any commit of the broken state.
            var queue = transaction.GetDeferredForeignKeys();
            queue.SkipRecordingForTest = true;
            try
            {
                await session.ExecuteAsync(sql, cancellationToken: token);
                Should.Throw<ShouldAssertException>(() => AssertQueued(transaction));
            }
            finally { queue.SkipRecordingForTest = false; }
            await transaction.RollbackAsync(token);
            return;
        }

        await session.ExecuteAsync(sql, cancellationToken: token);
        AssertQueued(transaction);
        if (outcome == "repair")
        {
            await session.ExecuteAsync(write.Repair(), cancellationToken: token);
            await transaction.CommitAsync(token);
        }
        else
        {
            var error = await SqlConstraintAssertions.ThrowAsync(async () => await transaction.CommitAsync(token));
            error.ConstraintName.ShouldBe("fk_target");
            session.CurrentTransaction.ShouldBeNull();
        }
    }

    private static void AssertQueued(SqlDatabaseTransaction transaction)
        => transaction.PendingForeignKeyCount.ShouldBeGreaterThan(0);
}

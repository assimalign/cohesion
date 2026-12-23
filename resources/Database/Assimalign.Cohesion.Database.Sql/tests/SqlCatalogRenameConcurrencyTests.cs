using System;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;

using Shouldly;
using Xunit;

using Assimalign.Cohesion.Database.Sql.Internal;
using Assimalign.Cohesion.Database.Sql.Tests.TestObjects;
using Assimalign.Cohesion.Database.Storage;
using Assimalign.Cohesion.Database.Storage.Tests.TestObjects;

namespace Assimalign.Cohesion.Database.Sql.Tests;

/// <summary>
/// Exercises generation changes between binding virtual-column dependents and publishing a rename.
/// </summary>
[Collection(SqlLockWaitCollection.Name)]
public sealed class SqlCatalogRenameConcurrencyTests
{
    /// <summary>
    /// A rename queued behind another publication must preserve both edits in every dependent body.
    /// </summary>
    /// <param name="shared">Whether the first writer renames the other table in both bodies.</param>
    /// <returns>The asynchronous test.</returns>
    [Theory(DisplayName = "Cohesion Test [Database.Sql] - A waiting rename rebinds its view and function after another publication")]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ExecuteAsync_VirtualRenameDuringConfirmation_ShouldRebindDependentsAsync(bool shared)
    {
        // Arrange
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        var token = timeout.Token;
        await using var engine = SqlDatabaseEngine.Create("rename", new()
        {
            StorageStrategy = new FaultInjectingJournalSqlStorageStrategy(durable: true),
            Durability = StorageCommitDurability.Grouped
        });
        var database = await engine.CreateDatabaseAsync("db", token);
        await using var first = await database.CreateSessionAsync(token);
        await using var second = await database.CreateSessionAsync(token);
        await ExecuteAsync(first, "CREATE TABLE west(id INT, g INT GENERATED ALWAYS AS (id + 1) VIRTUAL)");
        await ExecuteAsync(first, "CREATE TABLE east(id INT, g INT GENERATED ALWAYS AS (id + 2) VIRTUAL)");
        await ExecuteAsync(first, "INSERT INTO west(id) VALUES (1)");
        await ExecuteAsync(first, "INSERT INTO east(id) VALUES (1)");
        const string query = "SELECT w.g + e.g AS total FROM west w JOIN east e ON w.id = e.id";
        await ExecuteAsync(first, "CREATE VIEW both_values AS " + query);
        await ExecuteAsync(first, "CREATE FUNCTION lookup_sum(p INT) RETURNS INT STABLE RETURN (" + query + " WHERE w.id = p)");
        ulong generation = database.Catalog.DdlGeneration;
        var storage = SqlTestCatalog.Storage(database);
        var pending = storage.OnCommitPending;
        using var confirming = new ManualResetEventSlim();
        using var release = new ManualResetEventSlim();
        using var refresh = new ManualResetEventSlim();
        var started = new TaskCompletionSource<Thread>(TaskCreationOptions.RunContinuationsAsynchronously);
        var leading = new AsyncLocal<bool>();
        storage.OnCommitPending = () =>
        {
            if (leading.Value)
            {
                confirming.Set();
                release.Wait(token);
            }
            storage.FlushPendingCommits();
        };
        // The first RENAME cannot refresh the shared function cache on behalf of the second.
        SqlPlanExecutor.AfterSelfCommit = () => { if (leading.Value) { refresh.Wait(token); } };
        var publishing = DedicatedTestTask.Run(async () =>
        {
            leading.Value = true;
            await ExecuteAsync(first, shared ? "ALTER TABLE west RENAME TO sunset" : "CREATE SEQUENCE unrelated");
        }, token);
        try
        {
            // Act
            confirming.Wait(token);
            var renaming = DedicatedTestTask.Run(() =>
            {
                started.SetResult(Thread.CurrentThread);
                return ExecuteAsync(second, "ALTER TABLE east RENAME TO sunrise");
            }, token);
            var thread = await started.Task.WaitAsync(token);
            // The targets have independent grants. The catalog writer is held until confirmation.
            SpinWait.SpinUntil(() => (thread.ThreadState & ThreadState.WaitSleepJoin) != 0 || renaming.IsCompleted || token.IsCancellationRequested);
            token.ThrowIfCancellationRequested();
            renaming.IsCompleted.ShouldBeFalse();
            release.Set();
            await renaming.WaitAsync(token);
        }
        finally
        {
            release.Set();
            refresh.Set();
            try { await publishing.WaitAsync(token); }
            finally { SqlPlanExecutor.AfterSelfCommit = null; storage.OnCommitPending = pending; }
        }

        // Assert
        first.LastStatementMetrics!.SelfCommits.ShouldBe(1);
        second.LastStatementMetrics!.SelfCommits.ShouldBe(1);
        database.Catalog.DdlGeneration.ShouldBe(generation + 2);
        foreach (string body in new[] { database.Catalog.Views.Single().Definition, database.Catalog.Functions.Single().Body })
        {
            body.ShouldContain(shared ? "sunset" : "west");
            body.ShouldContain("sunrise");
        }
        await JournalAdmissionPauseTests.ReadRowsAsync(second, "SELECT total - 4 FROM both_values", 1, token);
        await JournalAdmissionPauseTests.ReadRowsAsync(second, "SELECT lookup_sum(1) - 4", 1, token);

        async Task ExecuteAsync(SqlDatabaseSession session, string sql)
            => (await session.ExecuteAsync(sql, cancellationToken: token)).Diagnostics.ShouldBeEmpty();
    }
}

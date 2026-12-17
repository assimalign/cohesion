using System;
using System.Collections.Generic;
using System.Diagnostics.Tracing;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;

using Shouldly;
using Xunit;

using Assimalign.Cohesion.Database.Documents.Internal;
using Assimalign.Cohesion.Database.Transactions;

namespace Assimalign.Cohesion.Database.Documents.Tests;

[Collection(nameof(DocumentDatabaseEventSourceCollection))]
public sealed class DocumentMergeAtomicityTests
{
    [Fact(DisplayName = "Cohesion Test [Documents] - MERGE: a secondary-index write failure rolls back an earlier insert and its transaction")]
    public async Task ExecuteAsync_SecondIndexedWriteFails_ShouldRestoreEarlierWrites()
    {
        // Arrange
        await using var engine = DocumentDatabaseEngine.Create("merge-index-failure", new());
        var database = await engine.CreateDatabaseAsync("test", CancellationToken.None);
        await using var session = await database.CreateSessionAsync(CancellationToken.None);
        var items = await session.CreateCollectionAsync("items", CancellationToken.None);
        var original = await items.PutAsync(session, "a", "{\"n\":1}"u8.ToArray(), cancellationToken: CancellationToken.None);
        await session.ExecuteAsync("CREATE INDEX ix ON items (n)", cancellationToken: CancellationToken.None);
        await using var transaction = await session.BeginTransactionAsync(CancellationToken.None);
        await items.PutAsync(session, "prior", "{\"n\":4}"u8.ToArray(), cancellationToken: CancellationToken.None);
        int writes = 0;
        database.ObserveMergePhase = phase => { if (phase == DocumentMergePhase.Apply) { writes++; } };

        // Act: the first INSERT completes before the UPDATE's oversized index key fails inside the write path.
        await Should.ThrowAsync<DatabaseException>(async () => await session.ExecuteAsync(
            "MERGE INTO items t USING ['x','a'] AS s ON KEY s WHEN MATCHED THEN UPDATE SET t.n = $large WHEN NOT MATCHED THEN INSERT {n:2}",
            new Dictionary<string, object?> { ["large"] = new string('v', 2000) }, CancellationToken.None));

        // Assert
        writes.ShouldBe(2);
        transaction.State.ShouldBe(TransactionState.Faulted);
        await transaction.RollbackAsync(CancellationToken.None);
        (await items.GetAsync(session, "x", CancellationToken.None)).ShouldBeNull();
        (await items.GetAsync(session, "prior", CancellationToken.None)).ShouldBeNull();
        (await items.GetAsync(session, "a", CancellationToken.None)).ShouldNotBeNull().Version.ShouldBe(original.Version);
        (await DocumentSubqueryTests.RowsAsync(session, "SELECT META().id FROM items WHERE n >= 1")).ShouldHaveSingleItem().GetString(0).ShouldBe("a");
    }

    [Theory(DisplayName = "Cohesion Test [Documents] - MERGE: cancellation and failure at each phase restore content, versions and indexes")]
    [InlineData("Source", false)]
    [InlineData("Lookup", false)]
    [InlineData("Decision", false)]
    [InlineData("BeforeApply", false)]
    [InlineData("Apply", false)]
    [InlineData("Returning", false)]
    [InlineData("Source", true)]
    [InlineData("Lookup", true)]
    [InlineData("Decision", true)]
    [InlineData("BeforeApply", true)]
    [InlineData("Apply", true)]
    [InlineData("Returning", true)]
    public async Task ExecuteAsync_PhaseFailure_ShouldRestoreStatementAndPriorTransactionWork(string phaseName, bool cancel)
    {
        // Arrange
        DocumentMergePhase phase = Enum.Parse<DocumentMergePhase>(phaseName);
        await using var engine = DocumentDatabaseEngine.Create("merge-atomic", new());
        var database = await engine.CreateDatabaseAsync("test", CancellationToken.None);
        await using var session = await database.CreateSessionAsync(CancellationToken.None);
        var items = await session.CreateCollectionAsync("items", CancellationToken.None);
        var original = await items.PutAsync(session, "a", "{\"n\":1}"u8.ToArray(), cancellationToken: CancellationToken.None);
        await session.ExecuteAsync("CREATE INDEX ix ON items (n)", cancellationToken: CancellationToken.None);
        const string query = "MERGE INTO items t USING ['x','a','y'] AS s ON KEY s WHEN MATCHED THEN UPDATE SET t.n = 2 " +
            "WHEN NOT MATCHED THEN INSERT {n:3} RETURNING META().id AS id, n";
        foreach (bool explicitTransaction in new[] { false, true })
        {
            using var cancellation = new CancellationTokenSource();
            await using var transaction = explicitTransaction ? await session.BeginTransactionAsync(CancellationToken.None) : null;
            if (explicitTransaction) { await items.PutAsync(session, "prior", "{\"n\":4}"u8.ToArray(), cancellationToken: CancellationToken.None); }
            int visits = 0;
            int failAt = phase == DocumentMergePhase.Apply ? 2 : 1;
            var injected = DatabaseException.CreateEngineFailure("CD05001", "Injected MERGE phase failure.");
            database.ObserveMergePhase = current =>
            {
                if (current == phase && ++visits == failAt)
                {
                    if (cancel) { cancellation.Cancel(); }
                    else { throw injected; }
                }
            };

            // Act
            try
            {
                if (cancel)
                {
                    await Should.ThrowAsync<OperationCanceledException>(async () => await session.ExecuteAsync(query, cancellationToken: cancellation.Token));
                }
                else
                {
                    var failure = await Should.ThrowAsync<DatabaseException>(async () => await session.ExecuteAsync(query, cancellationToken: cancellation.Token));
                    failure.ShouldBeSameAs(injected);
                }
            }
            finally { database.ObserveMergePhase = null; }

            // Assert
            visits.ShouldBe(failAt);
            if (transaction is not null)
            {
                transaction.State.ShouldBe(TransactionState.Faulted);
                var fault = await Should.ThrowAsync<DatabaseException>(async () => await session.ExecuteAsync("SELECT * FROM items", cancellationToken: CancellationToken.None));
                fault.Diagnostics.ShouldHaveSingleItem().Code.ShouldBe("CD04101");
                await transaction.RollbackAsync(CancellationToken.None);
            }
            (await items.GetAsync(session, "a", CancellationToken.None)).ShouldNotBeNull().Version.ShouldBe(original.Version);
            (await DocumentSubqueryTests.RowsAsync(session, "SELECT META().id, n FROM items")).ShouldHaveSingleItem().GetValue(1).ShouldBe(1m);
            (await DocumentSubqueryTests.RowsAsync(session, "SELECT META().id FROM items WHERE n >= 2")).ShouldBeEmpty();
            (await DocumentSubqueryTests.RowsAsync(session, "SELECT META().id FROM items WHERE n = 1")).ShouldHaveSingleItem().GetString(0).ShouldBe("a");
        }
    }

    [Theory(DisplayName = "Cohesion Test [Documents] - MERGE: a commit after staging gives the same conflict as the corresponding plain mutation")]
    [InlineData("INSERT", "INSERT", IsolationLevel.Snapshot)]
    [InlineData("INSERT", "INSERT", IsolationLevel.ReadCommitted)]
    [InlineData("INSERT", "INSERT", null)]
    [InlineData("UPDATE", "UPDATE", IsolationLevel.Snapshot)]
    [InlineData("UPDATE", "UPDATE", IsolationLevel.ReadCommitted)]
    [InlineData("UPDATE", "UPDATE", null)]
    [InlineData("DELETE", "UPDATE", IsolationLevel.Snapshot)]
    [InlineData("DELETE", "UPDATE", IsolationLevel.ReadCommitted)]
    [InlineData("DELETE", "UPDATE", null)]
    [InlineData("UPDATE", "DELETE", IsolationLevel.Snapshot)]
    [InlineData("UPDATE", "DELETE", IsolationLevel.ReadCommitted)]
    [InlineData("UPDATE", "DELETE", null)]
    public async Task ExecuteAsync_WriterAfterDecisions_ShouldAbortThenReadFreshSnapshot(
        string stagedAction, string committedAction, IsolationLevel? isolation)
    {
        // Arrange: run each command against its own copy of the same pre-commit state.
        string matched = stagedAction == "DELETE" ? "DELETE" : "UPDATE SET t.n = t.n + 1";
        string merge = "MERGE INTO items t USING ['x','a'] AS s ON KEY s WHEN MATCHED THEN " + matched +
            " WHEN NOT MATCHED THEN INSERT {n:3}";
        string plain = stagedAction switch
        {
            "INSERT" => "INSERT INTO items (KEY, VALUE) VALUES ('x', {n:3}), ('a', {n:3})",
            "UPDATE" => "UPDATE items SET n = n + 1 WHERE META().id = 'a'",
            "DELETE" => "DELETE FROM items WHERE META().id = 'a'",
            _ => throw new ArgumentOutOfRangeException(nameof(stagedAction))
        };
        string competingCommand = committedAction switch
        {
            "INSERT" => "INSERT INTO items (KEY, VALUE) VALUES ('a', {n:10})",
            "UPDATE" => "UPDATE items SET n = 10 WHERE META().id = 'a'",
            "DELETE" => "DELETE FROM items WHERE META().id = 'a'",
            _ => throw new ArgumentOutOfRangeException(nameof(committedAction))
        };

        // Act
        var plainFailure = await RunConflictAsync(plain, isMerge: false);
        var mergeFailure = await RunConflictAsync(merge, isMerge: true);

        // Assert: a post-snapshot INSERT has the same exact conflict type and code as UPDATE and DELETE.
        plainFailure.ShouldBeOfType<DatabaseTransactionAbortedException>();
        mergeFailure.ShouldBeOfType<DatabaseTransactionAbortedException>();
        var plainCode = plainFailure.Diagnostics.ShouldHaveSingleItem().Code;
        plainCode.ShouldBe("CD04102");
        mergeFailure.Diagnostics.ShouldHaveSingleItem().Code.ShouldBe(plainCode);

        async Task<DatabaseException> RunConflictAsync(string command, bool isMerge)
        {
            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(30));
            var token = timeout.Token;
            await using var engine = DocumentDatabaseEngine.Create("merge-conflict", new());
            const string databaseName = "conflict";
            var database = await engine.CreateDatabaseAsync(databaseName, token);
            await using var reader = await database.CreateSessionAsync(token);
            await using var writer = await database.CreateSessionAsync(token);
            var items = await writer.CreateCollectionAsync("items", token);
            if (stagedAction != "INSERT") { await items.PutAsync(writer, "a", "{\"n\":1}"u8.ToArray(), cancellationToken: token); }

            // Hold the writer lock with an uncommitted change. Both readers still see the original image.
            await using var competing = await writer.BeginTransactionAsync(token);
            (await writer.ExecuteAsync(competingCommand, cancellationToken: token)).AffectedCount.ShouldBe(1);
            await using var first = isolation is { } level ? await reader.BeginTransactionAsync(level, token) : null;
            using var resume = new ManualResetEventSlim();
            var staged = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            int gates = 0;
            if (isMerge)
            {
                database.ObserveMergePhase = phase =>
                {
                    if (phase != DocumentMergePhase.BeforeApply) { return; }
                    Interlocked.Increment(ref gates);
                    staged.TrySetResult();
                    resume.Wait(token);
                };
            }
            using var waits = isMerge ? null : new EventSourceRecorder(
                EventSource.GetSources().Single(source => source.Name == "Assimalign.Cohesion.Database.Transactions"), EventLevel.Verbose);
            var attempt = Task.Run(async () => await reader.ExecuteAsync(command, cancellationToken: token));
            try
            {
                if (isMerge) { await staged.Task.WaitAsync(token); }
                else
                {
                    // Plain DML requests the database writer lock only after it has staged its candidates or values.
                    var wait = await waits!.WaitForAsync(e => e.EventName == "LockWaitStart" && Equals(e.Payload?[0], databaseName), token);
                    wait.Payload![3].ShouldBe("Exclusive");
                }
                await competing.CommitAsync(token);
            }
            finally
            {
                resume.Set();
                database.ObserveMergePhase = null;
            }
            var failure = await Should.ThrowAsync<DatabaseException>(async () => await attempt.WaitAsync(token));
            if (isMerge) { gates.ShouldBe(1); }
            if (first is not null)
            {
                first.State.ShouldBe(TransactionState.Faulted);
                await first.RollbackAsync(token);
            }

            (await items.GetAsync(writer, "x", token)).ShouldBeNull();
            var surviving = await DocumentSubqueryTests.RowsAsync(writer, "SELECT n FROM items");
            if (committedAction == "DELETE") { surviving.ShouldBeEmpty(); }
            else { surviving.ShouldHaveSingleItem().GetValue(0).ShouldBe(10m); }

            if (isMerge)
            {
                // Retry in the same mode: both lookups run again, including the absent key whose insert rolled back.
                await using var retry = isolation is { } retryLevel ? await reader.BeginTransactionAsync(retryLevel, token) : null;
                (await reader.ExecuteAsync(merge, cancellationToken: token)).AffectedCount.ShouldBe(2);
                reader.LastQueryKeyLookups.ShouldBe(2);
                if (retry is not null) { await retry.CommitAsync(token); }
                var rows = await DocumentSubqueryTests.RowsAsync(writer, "SELECT META().id, n FROM items ORDER BY META().id");
                string[] expectedKeys = stagedAction == "DELETE" ? ["x"] : ["a", "x"];
                rows.Select(row => row.GetString(0)).ShouldBe(expectedKeys);
                object?[] expected = stagedAction == "DELETE" ? [3m] : committedAction == "DELETE" ? [3m, 3m] : [11m, 3m];
                rows.Select(row => row.GetValue(1)).ShouldBe(expected);
            }
            return failure;
        }
    }

    [Theory(DisplayName = "Cohesion Test [Documents] - MERGE: the next statement reuses the Snapshot horizon or repins ReadCommitted")]
    [InlineData(IsolationLevel.Snapshot, 0)]
    [InlineData(IsolationLevel.ReadCommitted, 1)]
    public async Task ExecuteAsync_ConcurrentInsertBetweenStatements_ShouldFollowTransactionIsolation(IsolationLevel isolation, long expected)
    {
        // Arrange: the reader first records a miss while another session still owns an absent key.
        await using var engine = DocumentDatabaseEngine.Create("merge-repin", new());
        var database = await engine.CreateDatabaseAsync("test", CancellationToken.None);
        await using var reader = await database.CreateSessionAsync(CancellationToken.None);
        await using var writer = await database.CreateSessionAsync(CancellationToken.None);
        var items = await writer.CreateCollectionAsync("items", CancellationToken.None);
        await using var transaction = await reader.BeginTransactionAsync(isolation, CancellationToken.None);
        const string query = "MERGE INTO items t USING ['new'] AS s ON KEY s WHEN MATCHED THEN DELETE";
        (await reader.ExecuteAsync(query, cancellationToken: CancellationToken.None)).AffectedCount.ShouldBe(0);
        reader.LastQueryKeyLookups.ShouldBe(1);
        await items.PutAsync(writer, "new", "{}"u8.ToArray(), cancellationToken: CancellationToken.None);

        // Act
        var result = await reader.ExecuteAsync(query, cancellationToken: CancellationToken.None);

        // Assert
        result.AffectedCount.ShouldBe(expected);
        reader.LastQueryKeyLookups.ShouldBe(1);
        await transaction.CommitAsync(CancellationToken.None);
        ((await items.GetAsync(writer, "new", CancellationToken.None)) is null).ShouldBe(expected == 1);
    }
}

using System;
using System.Collections.Generic;
using System.Text;
using System.Threading;
using System.Threading.Tasks;

using Shouldly;
using Xunit;

using Assimalign.Cohesion.Database.Documents.Internal;
using Assimalign.Cohesion.Database.Execution;

namespace Assimalign.Cohesion.Database.Documents.Tests;

public sealed class DocumentMergeBudgetTests
{
    [Theory(DisplayName = "Cohesion Test [Documents] - MERGE: removing a pending reservation admits an otherwise refused statement")]
    [InlineData("PendingKey")]
    [InlineData("PendingContent")]
    [InlineData("ActiveRow")]
    [InlineData("PatchValues")]
    public async Task ExecuteAsync_StagingReservation_ShouldBoundPeakAndRejectOneByteLess(string chargeName)
    {
        // Arrange: a NULL INSERT lookup has no cache footprint. The UPDATE retains both UTF-16 values until patching.
        var charge = Enum.Parse<DocumentMergeCharge>(chargeName);
        bool update = charge == DocumentMergeCharge.PatchValues;
        var parameters = new Dictionary<string, object?> { ["key"] = new string('k', 320), ["payload"] = new string('v', 4096) };
        var request = DocumentQueryRequest.FromOql(update
            ? "MERGE INTO items t USING ['a'] AS s ON KEY s WHEN MATCHED THEN UPDATE SET t.v = $payload, t.w = $payload"
            : "MERGE INTO items t USING [1] AS s ON META(t).id = NULL WHEN NOT MATCHED THEN INSERT (KEY $key, VALUE $payload)");
        long full = await RunAsync(1_000_000, false, false);

        // The target that the MERGE looked up makes room before the statement is refused.
        if (update) { full = await RunAsync(full - 1, false, false); }

        // Act / Assert: the production charge binds exactly; skipping only that charge must break the refusal.
        (await RunAsync(full, false, false)).ShouldBe(full);
        (await RunAsync(full - 1, false, true)).ShouldBeLessThan(full);
        (await RunAsync(full - 1, true, false)).ShouldBeLessThan(full);

        async Task<long> RunAsync(long grant, bool skip, bool refuse)
        {
            await using var engine = DocumentDatabaseEngine.Create("merge-memory", new() { StatementMemoryBudget = grant });
            var database = await engine.CreateDatabaseAsync("test", CancellationToken.None);
            await using var session = await database.CreateSessionAsync(CancellationToken.None);
            var items = await session.CreateCollectionAsync("items", CancellationToken.None);
            if (update) { await items.PutAsync(session, "a", "{}"u8.ToArray(), cancellationToken: CancellationToken.None); }
            int visits = 0;
            database.SkipMergeCharge = current =>
            {
                if (current != charge) { return false; }
                visits++;
                return skip;
            };
            var peak = await database.RunAsync(session, async operation =>
            {
                var memory = operation.GetStatementMemory(CancellationToken.None);
                if (refuse)
                {
                    var error = await Should.ThrowAsync<DatabaseException>(async () => await DocumentPlanExecutor.ExecuteAsync(
                        database, operation, request.Statement, parameters, CancellationToken.None));
                    error.Diagnostics.ShouldHaveSingleItem().Code.ShouldBe("CD05018");
                }
                else
                {
                    (await DocumentPlanExecutor.ExecuteAsync(database, operation, request.Statement, parameters, CancellationToken.None)).AffectedCount.ShouldBe(1);
                }
                memory.Bytes.ShouldBe(0L);
                return memory.PeakBytes;
            }, CancellationToken.None);
            visits.ShouldBeGreaterThan(0);
            peak.ShouldBeLessThanOrEqualTo(grant);
            if (update)
            {
                var image = (await items.GetAsync(session, "a", CancellationToken.None)).ShouldNotBeNull();
                (image.Content.Length == 2).ShouldBe(refuse);
            }
            else { ((await items.GetAsync(session, (string)parameters["key"]!, CancellationToken.None)) is null).ShouldBe(refuse); }
            return peak;
        }
    }

    [Theory(DisplayName = "Cohesion Test [Documents] - MERGE: both owners charge the raw lookup image when it cannot enter the cache")]
    [InlineData("LookupContent")]
    [InlineData("ActiveLookupContent")]
    public async Task ExecuteAsync_RawLookupImage_ShouldRejectWithOneByteMissing(string chargeName)
    {
        // Arrange: outside whitespace belongs to the original document and extends its lifetime beyond the parsed JSON.
        var charge = Enum.Parse<DocumentMergeCharge>(chargeName);
        byte[] content = Encoding.UTF8.GetBytes(new string(' ', 32_768) + "{}");
        var request = DocumentQueryRequest.FromOql("MERGE INTO items t USING ['a'] AS s ON KEY s WHEN MATCHED THEN DELETE RETURNING *");
        long required = await RunAsync(256 * 1024, false, false);

        // Act / Assert: an oversized lookup bypasses the cache at both grants.
        (await RunAsync(required, false, false)).ShouldBe(required);
        (await RunAsync(required - 1, false, true)).ShouldBeLessThan(required);
        (await RunAsync(required - 1, true, false)).ShouldBeLessThan(required);

        async Task<long> RunAsync(long grant, bool skip, bool refuse)
        {
            await using var engine = DocumentDatabaseEngine.Create("merge-lookup-memory", new() { StatementMemoryBudget = grant });
            var database = await engine.CreateDatabaseAsync("test", CancellationToken.None);
            await using var session = await database.CreateSessionAsync(CancellationToken.None);
            var items = await session.CreateCollectionAsync("items", CancellationToken.None);
            var original = await items.PutAsync(session, "a", content, cancellationToken: CancellationToken.None);
            int hooks = 0;
            database.SkipMergeCharge = current =>
            {
                if (current != charge) { return false; }
                hooks++;
                return skip;
            };
            var peak = await database.RunAsync(session, async operation =>
            {
                var memory = operation.GetStatementMemory(CancellationToken.None);
                if (refuse)
                {
                    var error = await Should.ThrowAsync<DatabaseException>(async () => await DocumentPlanExecutor.ExecuteAsync(
                        database, operation, request.Statement, null, CancellationToken.None));
                    error.Diagnostics.ShouldHaveSingleItem().Code.ShouldBe("CD05018");
                }
                else
                {
                    await using var result = (DatabaseResultSet)await DocumentPlanExecutor.ExecuteAsync(database, operation, request.Statement, null, CancellationToken.None);
                    result.AffectedCount.ShouldBe(1);
                    await foreach (var row in result.GetRowsAsync(CancellationToken.None)) { row.GetBytes(0).ToArray().ShouldBe(content); }
                }
                return memory.PeakBytes;
            }, CancellationToken.None);
            hooks.ShouldBe(1);
            peak.ShouldBeLessThanOrEqualTo(grant);
            var remaining = await items.GetAsync(session, "a", CancellationToken.None);
            if (refuse) { remaining.ShouldNotBeNull().Version.ShouldBe(original.Version); }
            else { remaining.ShouldBeNull(); }
            return peak;
        }
    }

    [Fact(DisplayName = "Cohesion Test [Documents] - MERGE: miss and cache-hit lookup work share one statement grant")]
    public async Task ExecuteAsync_CachedLookupWork_ShouldRejectUntilAllLookupsFit()
    {
        // Arrange: no target matches and all three requests share the same statement-local miss.
        var request = DocumentQueryRequest.FromOql("MERGE INTO items t USING ['z','z','z'] AS s ON KEY s WHEN MATCHED THEN DELETE");
        const int maximum = 128;
        int low = 1, high = maximum;
        while (low < high)
        {
            int middle = (low + high) / 2;
            var (succeeded, _, _) = await RunAsync(middle, false);
            if (succeeded) { high = middle; }
            else { low = middle + 1; }
        }

        // Act
        var exact = await RunAsync(high, false);
        var refused = await RunAsync(high - 1, false);
        var missedCharge = await RunAsync(high - 1, true);

        // Assert: at the same grant removing lookup work makes a cache hit free and changes the outcome.
        high.ShouldBeGreaterThan(1);
        exact.ShouldBe((true, 3, 1L));
        refused.Succeeded.ShouldBeFalse();
        refused.Hooks.ShouldBeGreaterThan(0);
        missedCharge.ShouldBe(exact);

        async Task<(bool Succeeded, int Hooks, long StorageReads)> RunAsync(long grant, bool skip)
        {
            await using var engine = DocumentDatabaseEngine.Create("merge-work", new() { StatementWorkBudget = grant });
            var database = await engine.CreateDatabaseAsync("test", CancellationToken.None);
            await using var session = await database.CreateSessionAsync(CancellationToken.None);
            await session.CreateCollectionAsync("items", CancellationToken.None);
            int hooks = 0;
            database.SkipMergeCharge = current =>
            {
                if (current != DocumentMergeCharge.LookupWork) { return false; }
                hooks++;
                return skip;
            };
            bool succeeded = await database.RunAsync(session, async operation =>
            {
                var memory = operation.GetStatementMemory(CancellationToken.None);
                try
                {
                    (await DocumentPlanExecutor.ExecuteAsync(database, operation, request.Statement, null, CancellationToken.None)).AffectedCount.ShouldBe(0);
                    return true;
                }
                catch (DatabaseException failure)
                {
                    failure.Diagnostics.ShouldHaveSingleItem().Code.ShouldBe("CD05020");
                    return false;
                }
                finally { memory.Bytes.ShouldBe(0L); }
            }, CancellationToken.None);
            return (succeeded, hooks, session.LastQueryKeyLookups);
        }
    }
}

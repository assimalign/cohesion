#if !DEBUG
using System;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;

using Shouldly;
using Xunit;

using Assimalign.Cohesion.Database.Sql.Tests.TestObjects;

namespace Assimalign.Cohesion.Database.Sql.Tests;

public sealed partial class SqlTruncatePublicationTests
{
    [Theory(DisplayName = "Cohesion Test [Sql] - TRUNCATE: join retirement checks allocate no additional memory (#1716)")]
    [InlineData(false)]
    [InlineData(true)]
    public async Task IsTruncatedTable_JoinBindings_ShouldAllocateNothing(bool truncate)
    {
        // Arrange: use the same two owner descriptions that the joined snapshot binds.
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        await using var engine = SqlDatabaseEngine.Create("truncate-join-allocation", new());
        var database = await engine.CreateDatabaseAsync("db", timeout.Token);
        await using var writer = await database.CreateSessionAsync(timeout.Token);
        await using var reader = await database.CreateSessionAsync(timeout.Token);
        await ExecAsync(writer, "CREATE TABLE p (id INT PRIMARY KEY)", timeout.Token);
        await ExecAsync(writer, "CREATE TABLE c (id INT PRIMARY KEY, pid INT REFERENCES p(id))", timeout.Token);
        await ExecAsync(writer, "INSERT INTO p VALUES (1)", timeout.Token);
        await ExecAsync(writer, "INSERT INTO c VALUES (2,1)", timeout.Token);
        await using var pin = await reader.BeginTransactionAsync(timeout.Token);
        var tables = database.Catalog.Tables.ToArray();
        if (truncate) { await ExecAsync(writer, "TRUNCATE p CASCADE", timeout.Token); }
        (await RowsAsync(reader, "SELECT c.id, p.id FROM c JOIN p ON c.pid=p.id", timeout.Token))
            .ShouldHaveSingleItem().ShouldBe(new object?[] { 2, 1 });
        for (int i = 0; i < 100; i++) { foreach (var table in tables) { database.Catalog.IsTruncatedTable(table).ShouldBe(truncate); } }

        // Act: isolate the extra per-binding check from the join's existing buffers and locks.
        // Keep the minimum of three equal rounds, as the other allocation probes do: the first
        // contended entry of _sync (the background reclamation lane takes it too)
        // inflates the lock once and charges that allocation to this thread. A per-call
        // allocation shows in every round (2,000 calls a round), never in only one.
        long allocated = long.MaxValue;
        for (int round = 0; round < 3; round++)
        {
            long before = GC.GetAllocatedBytesForCurrentThread();
            for (int i = 0; i < 1000; i++) { foreach (var table in tables) { _ = database.Catalog.IsTruncatedTable(table); } }
            allocated = Math.Min(allocated, GC.GetAllocatedBytesForCurrentThread() - before);
        }
        _output.WriteLine($"retired={truncate}; join retirement check bytes/1000={allocated}");

        // Assert
        allocated.ShouldBe(0);
    }

    [Fact(DisplayName = "Cohesion Test [Sql] - TRUNCATE: ordered retirement maintenance keeps one array per append and removal (#1716)")]
    public async Task CompleteTableReclamationAsync_ManyRetirements_ShouldKeepLinearAllocationBudget()
    {
        // Arrange: pin all owners so the background worker cannot remove them during measurement.
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(90));
        await using var engine = SqlDatabaseEngine.Create("truncate-ordered-allocation", new());
        var database = await engine.CreateDatabaseAsync("db", timeout.Token);
        // The shared catalog page includes the pending intents. Spill its undo
        // image to the journal so the number of encoded bytes on that page
        // cannot mask an allocation in the ordered retirement array.
        var storage = SqlTestCatalog.Storage(database);
        SqlStorageMemoryProbe.SetPreImageBudget(storage, 1);
        await using var writer = await database.CreateSessionAsync(timeout.Token);
        await using var reader = await database.CreateSessionAsync(timeout.Token);
        await ExecAsync(writer, "CREATE TABLE t (id INT)", timeout.Token);
        await using var pin = await reader.BeginTransactionAsync(timeout.Token);
        for (int i = 0; i < 101; i++) { await ExecAsync(writer, "TRUNCATE t", timeout.Token); }
        // Warm removal as well as append: storage deletion rents process-shared scratch
        // buffers. Each round starts with 100 owners; append reaches 101 before
        // removal returns the pending owner count to 100.
        var warmOwners = database.Catalog.GetPendingTableReclamations().ToArray();
        await database.Catalog.CompleteTableReclamationAsync(warmOwners[50], timeout.Token);
        var owners = database.Catalog.GetPendingTableReclamations().ToArray();
        owners.Length.ShouldBe(100);

        // Act: completion is catalog-only here; no reader accesses the test-retired owners afterwards.
        long spills = SqlStorageMemoryProbe.SpilledPreImages(storage);
        long append = long.MaxValue, remove = long.MaxValue;
        // As in the other allocation probes, use the minimum of repeated equal-size
        // rounds: a shared ArrayPool scratch-buffer miss belongs to storage warmup,
        // not the retirement-array algorithm guarded by these unchanged caps.
        for (int round = 0; round < 3; round++)
        {
            owners = database.Catalog.GetPendingTableReclamations().ToArray();
            owners.Length.ShouldBe(100);
            append = Math.Min(append, Measure(() =>
            {
                var pending = ExecAsync(writer, "TRUNCATE t", timeout.Token);
                if (!pending.IsCompletedSuccessfully) { throw new InvalidOperationException("The measured publication did not complete synchronously."); }
                pending.GetAwaiter().GetResult();
            }));
            var intent = database.Catalog.CaptureTableReclamations().Single(item => item.ObjectId == owners[50]).Intent;
            remove = Math.Min(remove, Measure(() =>
            {
                var pending = database.Catalog.CompleteTableReclamationAsync(owners[50], intent, timeout.Token);
                if (!pending.IsCompletedSuccessfully) { throw new InvalidOperationException("The measured completion did not complete synchronously."); }
                pending.GetAwaiter().GetResult();
            }));
        }
        _output.WriteLine($"100 retirements: append={append}; middle removal={remove}");

        // Assert
        SqlStorageMemoryProbe.SpilledPreImages(storage).ShouldBeGreaterThan(spills);
        // These caps admit the copied owner array without sort keys/permutations/buffers.
        append.ShouldBeLessThanOrEqualTo(32_000L);
        remove.ShouldBeLessThanOrEqualTo(4_000L);
        database.Catalog.GetPendingTableReclamations().Count.ShouldBe(100);

        static long Measure(Action action)
        {
            long before = GC.GetAllocatedBytesForCurrentThread();
            action();
            return GC.GetAllocatedBytesForCurrentThread() - before;
        }
    }
}
#endif

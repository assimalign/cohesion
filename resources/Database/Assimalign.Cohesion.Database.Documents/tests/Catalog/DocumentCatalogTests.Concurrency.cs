using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;

using Shouldly;
using Xunit;

using Assimalign.Cohesion.Database.Documents.Internal;
using Assimalign.Cohesion.Database.Documents.Tests.TestObjects;
using Assimalign.Cohesion.Database.Storage.Tests.TestObjects;
using Assimalign.Cohesion.Database.Transactions;

namespace Assimalign.Cohesion.Database.Documents.Catalog.Tests;

public sealed partial class DocumentCatalogTests
{
    [Fact(DisplayName = "Cohesion Test [Database.Documents.Catalog] - Concurrent overwrites, rollback, snapshots and purge all make progress (#1281)")]
    public async Task FindDocument_ConcurrentOverwriteRollbackAndPurge_ShouldPreserveSnapshotsAndProgress()
    {
        // Arrange: the containing collection disables test parallelization.
        await using var fixture = await Fixture.Create();
        var coordinator = fixture.Coordinator;
        var catalog = fixture.Catalog;
        var parent = fixture.Collection.Id;
        await fixture.Write("item", "{}");
        var pinned = await coordinator.BeginAsync(IsolationLevel.Snapshot);
        var expected = catalog.FindDocument(parent, "item", pinned.Snapshot);
        using var stop = new CancellationTokenSource(TimeSpan.FromMinutes(3));
        int writes = 0;
        int reads = 0;
        int rollbacks = 0;
        int passes = 0;
        long purged = 0;
        int releasedWrites = 0;
        int releasedReads = 0;
        int releasedPasses = 0;

        async Task Run(Func<Task> iteration)
        {
            try
            {
                while (!stop.IsCancellationRequested)
                {
                    await iteration();
                    await Task.Yield();
                }
            }
            catch (OperationCanceledException) when (stop.IsCancellationRequested) { }
        }

        var writerTask = DedicatedTestTask.Run(() => Run(async () =>
        {
            var writer = await coordinator.BeginAsync(IsolationLevel.Snapshot, stop.Token);
            try
            {
                await fixture.WriteIn(writer, "item", "{}");
                if (Volatile.Read(ref writes) % 4 == 0)
                {
                    await coordinator.RollbackAsync(writer);
                    Interlocked.Increment(ref rollbacks);
                }
                else { await coordinator.CommitAsync(writer); }
                Interlocked.Increment(ref writes);
            }
            finally
            {
                if (writer.State == TransactionState.Active) { await coordinator.RollbackAsync(writer); }
            }
        }), CancellationToken.None);
        var readerTask = DedicatedTestTask.Run(() => Run(async () =>
        {
            var reader = await coordinator.BeginAsync(IsolationLevel.Snapshot, stop.Token);
            try
            {
                catalog.FindDocument(parent, "item", reader.Snapshot).ShouldNotBeNull();
                catalog.GetDocuments(parent, null, reader.Snapshot).ShouldHaveSingleItem();
                Interlocked.Increment(ref reads);
            }
            finally { await coordinator.RollbackAsync(reader); }
        }), CancellationToken.None);
        var purgeTask = DedicatedTestTask.Run(() => Run(() =>
        {
            Interlocked.Add(ref purged, coordinator.RunVersionPurgePass(stop.Token));
            Interlocked.Increment(ref passes);
            return Task.CompletedTask;
        }), CancellationToken.None);
        var all = Task.WhenAll(writerTask, readerTask, purgeTask);

        // Act: retain an old snapshot first, then release it while the same tasks keep racing.
        try
        {
            while ((Volatile.Read(ref writes) < 64
                || Volatile.Read(ref reads) < 64 || Volatile.Read(ref passes) < 4)
                && !all.IsCompleted && !stop.IsCancellationRequested)
            {
                catalog.FindDocument(parent, "item", pinned.Snapshot).ShouldBe(expected);
                await Task.Delay(5, CancellationToken.None);
            }
            catalog.FindDocument(parent, "item", pinned.Snapshot).ShouldBe(expected);
            await coordinator.RollbackAsync(pinned);
            releasedWrites = Volatile.Read(ref writes);
            releasedReads = Volatile.Read(ref reads);
            releasedPasses = Volatile.Read(ref passes);
            while ((Volatile.Read(ref writes) - releasedWrites < 64 || Volatile.Read(ref reads) - releasedReads < 64
                || Volatile.Read(ref passes) - releasedPasses < 4 || Interlocked.Read(ref purged) == 0)
                && !all.IsCompleted && !stop.IsCancellationRequested)
            {
                await Task.Delay(5, CancellationToken.None);
            }
        }
        finally
        {
            stop.Cancel();
            await all;
            if (pinned.State == TransactionState.Active) { await coordinator.RollbackAsync(pinned); }
        }

        // Assert: counters prove overwrite, rollback, read and physical reclamation overlapped.
        writes.ShouldBeGreaterThanOrEqualTo(64);
        reads.ShouldBeGreaterThanOrEqualTo(64);
        rollbacks.ShouldBeGreaterThan(0);
        passes.ShouldBeGreaterThanOrEqualTo(4);
        purged.ShouldBeGreaterThan(0);
        (writes - releasedWrites).ShouldBeGreaterThanOrEqualTo(64);
        (reads - releasedReads).ShouldBeGreaterThanOrEqualTo(64);
        (passes - releasedPasses).ShouldBeGreaterThanOrEqualTo(4);
        coordinator.RunVersionPurgePass(default);
        catalog.CachedVersions.Count().ShouldBe(2);
        var fresh = await coordinator.BeginAsync(IsolationLevel.Snapshot);
        catalog.FindDocument(parent, "item", fresh.Snapshot).ShouldNotBeNull();
        await coordinator.RollbackAsync(fresh);
    }

    [Fact(DisplayName = "Cohesion Test [Database.Documents.Catalog] - A listing between two documents keeps no other reader or writer waiting (#1529)")]
    public async Task EnumerateDocuments_HeldBetweenTwoDocuments_ShouldLetOthersGoOn()
    {
        // Arrange
        await using var fixture = await Fixture.Create();
        var catalog = fixture.Catalog;
        var parent = fixture.Collection.Id;
        await fixture.Write("a", "{}");
        await fixture.Write("b", "{}");
        var reader = await fixture.Coordinator.BeginAsync(IsolationLevel.Snapshot);
        var expected = catalog.GetDocuments(parent, null, reader.Snapshot);
        using var listing = catalog.EnumerateDocuments(parent, reader.Snapshot).GetEnumerator();
        listing.MoveNext().ShouldBeTrue();
        var listed = new List<DocumentCatalogEntry> { listing.Current.Entry };

        // Act: the others run on a thread of their own, because a lock never stops the thread that holds it.
        var others = await DedicatedTestTask.Run(async () =>
        {
            await fixture.Write("a", "{}");
            await fixture.Write("c", "{}");
            var deleting = await fixture.Coordinator.BeginAsync(IsolationLevel.Snapshot);
            await catalog.DeleteDocumentAsync(parent, "b", deleting);
            await fixture.Coordinator.CommitAsync(deleting);
            fixture.Coordinator.RunVersionPurgePass(default);
            catalog.FindDocument(parent, "a", Latest())!.Value.Version.ShouldBe(2UL);
            return catalog.GetDocuments(parent, null, Latest());
        }).WaitAsync(TimeSpan.FromSeconds(30));
        while (listing.MoveNext()) { listed.Add(listing.Current.Entry); }

        // Assert
        others.Select(document => (document.Id, document.Version)).ShouldBe([("a", 2UL), ("c", 1UL)]);
        listed.ShouldBe(expected);
        await fixture.Coordinator.RollbackAsync(reader);
    }
}

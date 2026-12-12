using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;

using Shouldly;
using Xunit;

using Assimalign.Cohesion.Database.Indexing.Internal;
using Assimalign.Cohesion.Database.Indexing.Tests.TestObjects;
using Assimalign.Cohesion.Database.Storage.Tests.TestObjects;

namespace Assimalign.Cohesion.Database.Indexing.Tests;

public sealed class PostingBulkBuildCrashTests
{
    private const int Documents = 91;
    private const ulong CatalogOwner = 2;
    private static readonly IndexKey _intent = PostingTerm.EncodeKey("abandon");
    private static readonly IndexKey _published = PostingTerm.EncodeKey("published");
    private static readonly IndexKey _term = PostingTerm.EncodeKey("common");

    [Fact(DisplayName = "Cohesion Test [Database.Indexing] - BulkBuild: recovery at each batch boundary, inside each bracket and during publication")]
    public async Task BulkBuild_CrashDuringBuildOrPublication_ShouldReclaimOrReadEntireIndex()
    {
        // Arrange
        // The dry run reopens the durable image at every checkpoint, on either side
        // of catalog publication, and records a write inside each build bracket.
        var cuts = await ExerciseAsync(crashAt: 0, cancel: false);

        // Act
        foreach (int cut in cuts)
        {
            await ExerciseAsync(cut, cancel: false);
        }

        // Assert
        cuts.Count.ShouldBeGreaterThan(3);
    }

    [Fact(DisplayName = "Cohesion Test [Database.Indexing] - BulkBuild: cancellation between checkpoints retains the durable abandonment intent")]
    public async Task BulkBuild_CancelledAfterPostingBatch_ShouldReclaimOwner()
    {
        // Act
        var cuts = await ExerciseAsync(crashAt: 0, cancel: true);

        // Assert
        cuts.Count.ShouldBeGreaterThan(1); // Cancellation follows the first posting batch.
    }

    private static async Task<List<int>> ExerciseAsync(int crashAt, bool cancel)
    {
        // Arrange
        var cuts = new List<int>();
        var point = new CrashPoint { DurableSectors = 1 };
        var data = new CrashSimulationStream(writeThrough: true, point, "data");
        var journal = new CrashSimulationStream(writeThrough: false, point, "journal") { DurableFlushesOnly = true };
        var harness = new IndexTestHarness(data, journal);

        // The catalog row reserves the posting owner before its root exists. Only
        // the final catalog transaction replaces it with a readable registration.
        var setup = await harness.BeginAsync();
        var catalog = await harness.IndexManager.CreateIndexAsync(setup, CatalogOwner, new IndexDefinition("catalog"));
        await catalog.InsertVersionAsync(harness.GetStorageTransaction(setup), _intent, PostingTestModel.Owner, default, default);
        await harness.CommitAsync(setup);
        var catalogRegistration = harness.IndexManager.ExportRegistrations();
        var (_, index) = await PostingTestModel.CreateAsync(harness);
        harness.Storage.Checkpoint();
        int baseWrites = point.Writes;
        if (crashAt > 0) { point.CrashAtWrite = baseWrites + crashAt; }

        // Act
        try
        {
            using var cancellation = new CancellationTokenSource();
            using var build = index.BulkBuild(PostingTestModel.View(10), Markers(), Postings(), cancellation.Token).GetEnumerator();
            int consumed = 0;
            while (true)
            {
                int before = point.Writes;
                bool more = build.MoveNext();
                // Include the final MoveNext, whose own bracket installs the dictionary.
                point.Writes.ShouldBeGreaterThan(before);
                cuts.Add(before - baseWrites + (point.Writes - before + 1) / 2);
                if (!more) { break; }
                build.Current.ShouldBeInRange(1, 64);
                consumed += build.Current;
                index.GetCounters(_term).ShouldBe(default(PostingCounters));
                harness.Storage.Checkpoint();
                if (crashAt == 0) { await RecoverAsync(published: false); }
                if (cancel && consumed > Documents)
                {
                    cancellation.Cancel();
                    Should.Throw<OperationCanceledException>(() => build.MoveNext());
                    await RecoverAsync(published: false);
                    return cuts;
                }
            }
            consumed.ShouldBe(2 * Documents);
            cancel.ShouldBeFalse();
            if (crashAt == 0) { await RecoverAsync(published: false); }
            harness.Storage.Checkpoint();
            using var publish = harness.Storage.BeginTransaction();
            await catalog.EraseAsync(publish, _intent, PostingTestModel.Owner, default);
            await catalog.InsertVersionAsync(publish, _published, (ulong)index.Registration.RootPageId, default, default);

            // Force a steal of the dirty catalog leaf while publication is uncommitted.
            // Repeat with power lost during that data write, after one durable sector.
            int first = point.Writes;
            harness.Storage.PageManager.FlushAll();
            int dataWrite = point.Log.Skip(first).ToList().FindIndex(entry => entry.StartsWith("data Write ", StringComparison.Ordinal));
            dataWrite.ShouldBeGreaterThanOrEqualTo(0);
            cuts.Add(first + dataWrite + 1 - baseWrites);
            if (crashAt == 0) { await RecoverAsync(published: false); }
            publish.Commit();
            await RecoverAsync(published: true);
        }
        catch (Exception) when (point.HasCrashed)
        {
            await RecoverAsync(published: false);
        }
        finally
        {
            try { await harness.DisposeAsync(); }
            catch (Exception) when (point.HasCrashed) { }
        }
        // Assert
        point.HasCrashed.ShouldBe(crashAt > 0);
        return cuts;

        async Task RecoverAsync(bool published)
        {
            // Catalog bootstrap is the only registration supplied from outside the
            // crash image. The durable catalog row determines the posting owner/root.
            await using var recovered = IndexTestHarness.Reopen(data.CaptureDurable(), journal.CaptureDurable(), catalogRegistration);
            recovered.IndexManager.TryGetIndex(CatalogOwner, "catalog", out var reopenedCatalog).ShouldBeTrue();
            var reader = PostingTestModel.View(20);
            await using var receipt = reopenedCatalog.OpenCursor(reader, IndexKeyRange.All);
            (await receipt.MoveNextAsync()).ShouldBeTrue();
            var key = receipt.CurrentKey;
            ulong value = receipt.CurrentEntryReference;
            (await receipt.MoveNextAsync()).ShouldBeFalse();
            if (key.Equals(_intent))
            {
                published.ShouldBeFalse();
                value.ShouldBe(PostingTestModel.Owner);
                var manager = PostingIndexManager.Create(recovered.IndexManager);
                manager.TryGetIndex(value, PostingTestModel.Name, out _).ShouldBeFalse();
                recovered.Storage.GetOwnerIndexPageCount(value).ShouldBeGreaterThan(0);
                while (recovered.Storage.GetOwnerIndexPageCount(value) > 0)
                {
                    IndexRetirement.TryFreePages(recovered.Storage, value, 2, CancellationToken.None, out int freed).ShouldBeTrue();
                    freed.ShouldBeInRange(1, 2);
                }
                recovered.Storage.GetIndexOwners(0).Select(owner => owner.OwnerId).ShouldBe([CatalogOwner]);
                return;
            }
            key.ShouldBe(_published);
            published.ShouldBeTrue();
            var reopened = PostingTestModel.Attach(recovered, [new(PostingTestModel.Owner, PostingTestModel.Name, (long)value)]);
            reopened.GetCounters(_term).ShouldBe(new PostingCounters(Documents, Documents, Documents * (Documents + 1) / 2));
            await using var cursor = reopened.OpenCursor(reader, _term);
            for (int id = 0; id < Documents; id++)
            {
                (await cursor.MoveNextAsync()).ShouldBeTrue();
                cursor.CurrentEntryReference.ShouldBe((ulong)id);
                cursor.CurrentPayload.ToArray().ShouldBe(Payload(id));
                reopened.GetDocumentLength(reader, (ulong)id).ShouldBe(id + 1);
            }
            (await cursor.MoveNextAsync()).ShouldBeFalse();
        }
    }

    private static IEnumerable<(ulong, int)> Markers()
        => Enumerable.Range(0, Documents).Select(id => ((ulong)id, id + 1));

    private static IEnumerable<(IndexKey, ulong, ReadOnlyMemory<byte>)> Postings()
    {
        for (int id = 0; id < Documents; id++) { yield return (_term, (ulong)id, Payload(id)); }
    }

    private static byte[] Payload(int id)
    {
        var bytes = new byte[PostingIndex.MaxPayloadLength];
        Array.Fill(bytes, (byte)(id + 1));
        return bytes;
    }
}

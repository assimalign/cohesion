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
using Assimalign.Cohesion.Database.Transactions;

namespace Assimalign.Cohesion.Database.Indexing.Tests;

public sealed class BTreeBulkBuildCrashTests
{
    private const int entryCount = 60;
    private const ulong owner = 5;

    [Theory(DisplayName = "Cohesion Test [Database.Indexing] - Sorted build: a power loss at any write leaves an empty or a complete tree")]
    [InlineData(0, false)]
    [InlineData(1, false)]
    [InlineData(1, true)]
    [InlineData(16, true)]
    public async Task Recovery_CrashAtAnyWrite_ShouldReadEmptyOrCompleteTree(int sectors, bool flushBatches)
    {
        // Arrange: seven entries fill a leaf, so the tree has three levels and several batches of two leaves.
        var dry = new CrashPoint();
        var (_, _, _, installed, start) = await RunAsync(dry, 0, flushBatches);
        installed.ShouldBeTrue();
        int writes = dry.Writes - start;
        writes.ShouldBeGreaterThan(flushBatches ? 20 : 3);
        var outcomes = new HashSet<bool>();

        for (int write = 1; write <= writes; write++)
        {
            // Act
            var point = new CrashPoint { DurableSectors = sectors };
            var (data, journal, registrations, acknowledged, _) = await RunAsync(point, write, flushBatches);

            // Assert
            point.HasCrashed.ShouldBeTrue($"write {write}");
            bool complete = await VerifyAsync(data, journal, registrations, $"write {write}");
            if (acknowledged) { complete.ShouldBeTrue($"write {write} came after a waiting commit"); }
            outcomes.Add(complete);
        }
        outcomes.ShouldContain(false);
    }

    private static async Task<(byte[] Data, byte[] Journal, IReadOnlyList<BTreeIndexRegistration> Registrations, bool Installed, int Start)> RunAsync(
        CrashPoint point, int crashAt, bool flushBatches)
    {
        var data = new CrashSimulationStream(writeThrough: true, point, "data");
        var journal = new CrashSimulationStream(writeThrough: false, point, "journal");
        var harness = new IndexTestHarness(data, journal);
        var setup = await harness.BeginAsync();
        var index = await harness.IndexManager.CreateIndexAsync(setup, owner, new IndexDefinition("sorted"));
        await harness.CommitAsync(setup);
        var registrations = harness.IndexManager.ExportRegistrations();
        harness.Storage.Checkpoint();
        int start = point.Writes;
        if (crashAt > 0) { point.CrashAtWrite = start + crashAt; }
        bool installed = false;
        try
        {
            foreach (int _ in index.BulkBuild(Entries(), 2, 16 * 1024 * 1024, CancellationToken.None))
            {
                if (!flushBatches) { continue; }
                harness.Storage.PageManager.FlushAll();
                harness.Storage.Checkpoint();
            }
            // The commit that makes an index visible waits for the disk and covers the build.
            using (var publish = harness.Storage.BeginTransaction())
            {
                await index.InsertVersionAsync(publish, Key(entryCount), entryCount, new(2), default);
                publish.Commit();
            }
            installed = true;
            harness.Storage.PageManager.FlushAll();
            harness.Storage.Checkpoint();
        }
        catch (Exception) when (point.HasCrashed)
        {
        }
        try { await harness.DisposeAsync(); }
        catch (Exception) when (point.HasCrashed)
        {
        }
        return (data.CaptureDurable(), journal.CaptureDurable(), registrations, installed, start);
    }

    private static async Task<bool> VerifyAsync(byte[] data, byte[] journal, IReadOnlyList<BTreeIndexRegistration> registrations, string message)
    {
        await using var recovered = IndexTestHarness.Reopen(data, journal, registrations);
        recovered.IndexManager.TryGetIndex(owner, "sorted", out var index).ShouldBeTrue();
        var references = new List<ulong>();
        await using (var cursor = index.OpenCursor(PostingTestModel.View(), IndexKeyRange.All))
        {
            while (await cursor.MoveNextAsync()) { references.Add(cursor.CurrentEntryReference); }
        }
        var shape = BTreeShape.Read(recovered.Storage, index.RootPageId);
        if (references.Count == 0)
        {
            shape.PageCount.ShouldBe(1, message);
            while (recovered.Storage.GetOwnerIndexPageCount(owner) > 0)
            {
                IndexRetirement.TryFreePages(recovered.Storage, owner, 2, CancellationToken.None, out int freed).ShouldBeTrue();
                freed.ShouldBeInRange(1, 2);
            }
            return false;
        }

        shape.Height.ShouldBe(3, message);
        shape.PageCount.ShouldBe(recovered.Storage.GetOwnerIndexPageCount(owner), message);
        bool published = references.Count == entryCount + 1;
        references.ShouldBe(Enumerable.Range(0, published ? entryCount + 1 : entryCount).Select(value => (ulong)value), message);
        return true;
    }

    private static IEnumerable<(IndexKey Key, ulong EntryReference, BTreeEntryVersion Version)> Entries()
        => Enumerable.Range(0, entryCount).Select(value => (Key(value), (ulong)value, new BTreeEntryVersion(new(2), 0)));

    // The number at the end makes a separator as long as the key.
    private static IndexKey Key(int value)
    {
        var bytes = new byte[1_000];
        bytes[^1] = (byte)value;
        return new IndexKey(bytes);
    }
}

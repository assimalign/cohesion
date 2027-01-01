using System;
using System.Threading.Tasks;

using Shouldly;
using Xunit;

using Assimalign.Cohesion.Database.Indexing.Tests.TestObjects;
using Assimalign.Cohesion.Database.Storage.Tests.TestObjects;

namespace Assimalign.Cohesion.Database.Indexing.Tests;

public sealed class BTreeChangeSetCrashTests
{
    [Theory(DisplayName = "Cohesion Test [Database.Indexing] - Cut every write of a splitting set")]
    [InlineData(0)]
    [InlineData(1)]
    [InlineData(16)]
    public async Task ApplyAsync_PowerLossAtEveryWrite_ShouldRecoverOriginalRoot(int sectors)
    {
        // Two entries fill a leaf. Seven separators fill a branch. Adding 16 entries
        // splits both levels and moves the fixed root's original contents twice.
        byte[] key = new byte[BTreeIndex.MaxKeyLength];
        byte[] payload = new byte[BTreeIndex.MaxPayloadLength(key.Length)];
        var changes = new BTreeChangeSet();
        changes.AddDelete(key, 0);
        for (byte i = 17; i >= 2; i--)
        {
            key[^1] = i;
            payload[^1] = i;
            changes.AddInsert(key, i, i, payload);
        }
        int writes = await CutAsync(0);
        writes.ShouldBeGreaterThan(10);
        for (int cut = 1; cut <= writes; cut++) { await CutAsync(cut); }

        async Task<int> CutAsync(int cut)
        {
            var point = new CrashPoint { DurableSectors = sectors };
            var data = new CrashSimulationStream(true, point, "data");
            var journal = new CrashSimulationStream(false, point, "journal");
            var harness = new IndexTestHarness(data, journal);
            var setup = await harness.BeginAsync();
            var tree = await harness.IndexManager.CreateIndexAsync(setup, 1, new("split"));
            for (byte i = 0; i < 2; i++)
            {
                key[^1] = i;
                payload[^1] = i;
                await tree.InsertAsync(setup, new(key), i, i, payload);
            }
            await harness.CommitAsync(setup);
            harness.Storage.Checkpoint();
            var registrations = harness.IndexManager.ExportRegistrations();
            var before = BTreeEntries.Read(harness, tree);
            int start = point.Writes;
            if (cut > 0) { point.CrashAtWrite = start + cut; }

            try
            {
                var writer = await harness.BeginAsync();
                await tree.ApplyAsync(writer, changes, 0, int.MaxValue);
                var shape = BTreePruneQueueTests.Shape(harness, tree);
                shape.Height.ShouldBe(3);
                shape.LeafCounts.Count.ShouldBe(9);
                BTreeEntries.Read(harness, tree).Count.ShouldBe(18);
                // Steal every changed page while the commit record is still absent.
                harness.Storage.PageManager.FlushAll();
                harness.Storage.Journal.FlushDurable();
                await harness.CommitAsync(writer);
            }
            catch (Exception) when (point.HasCrashed) { }

            int count = point.Writes - start;
            try { await harness.DisposeAsync(); }
            catch (Exception) when (point.HasCrashed) { }
            if (cut == 0) { return count; }
            point.HasCrashed.ShouldBeTrue($"cut {cut}");
            await using var recovered = IndexTestHarness.Reopen(data.CaptureDurable(),
                journal.CaptureDurable(), registrations);
            recovered.IndexManager.TryGetIndex(1, "split", out var reopened).ShouldBeTrue();
            reopened.RootPageId.ShouldBe(tree.RootPageId);
            BTreePruneQueueTests.Shape(recovered, reopened).LeafCounts.ShouldBe([2]);
            BTreeEntries.Read(recovered, reopened).ShouldBe(before);
            await using var scan = reopened.OpenVersionCursor(IndexKeyRange.All);
            for (uint i = 0; i < 2; i++)
            {
                (await scan.MoveNextAsync()).ShouldBeTrue();
                scan.CurrentVersion.ShouldBe(new BTreeEntryVersion(setup.Sequence, i));
            }
            (await scan.MoveNextAsync()).ShouldBeFalse();
            return count;
        }
    }
}

using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading.Tasks;

using Shouldly;
using Xunit;
using Xunit.Abstractions;

using Assimalign.Cohesion.Database.Indexing.Internal;
using Assimalign.Cohesion.Database.Indexing.Tests.TestObjects;
using Assimalign.Cohesion.Database.Storage;
using Assimalign.Cohesion.Database.Storage.Tests.TestObjects;
using Assimalign.Cohesion.Database.Transactions;
using Assimalign.Cohesion.Database.Types;

namespace Assimalign.Cohesion.Database.Indexing.Tests;

public sealed class HnswRecoveryTests
{
    private readonly ITestOutputHelper _output;

    public HnswRecoveryTests(ITestOutputHelper output) { _output = output; }

    [Theory(DisplayName = "Cohesion Test [Database.Indexing] - HNSW: each torn write recovers a complete reachable graph matching the rebuilt visible set")]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Open_TornMutationAtEveryWrite_ShouldMatchRebuiltCommittedGraph(bool delete)
    {
        // A wide tuple stores its navigation in the packed neighbor pages. Promote the
        // new head so the physical transaction also changes reverse links and metadata.
        ulong promoted = Enumerable.Range(3, 1024).Select(i => (ulong)i).First(i => HnswGraph.AssignLevel(i, 16) > 0);
        ulong[] prior = delete ? [0, 1, 2, promoted] : [0, 1, 2];
        ulong[] changed = delete ? [0, 1, 2] : [0, 1, 2, promoted];
        var query = Wide(1);
        var oldAnswers = await RebuildAsync(prior);
        var newAnswers = await RebuildAsync(changed);
        int writeCount = await CrashAndCheckAsync(0);
        writeCount.ShouldBeGreaterThan(0);
        for (int cut = 1; cut <= writeCount; cut++) { await CrashAndCheckAsync(cut); }
        _output.WriteLine($"{(delete ? "delete" : "insert")} recovered {writeCount} images with one durable torn sector.");

        async Task<(ulong EntryReference, double Distance)[]> RebuildAsync(ulong[] references)
        {
            await using var rebuilt = new IndexTestHarness();
            var (_, index) = await HnswTestModel.CreateAsync(rebuilt, 2000);
            using var bracket = rebuilt.Storage.BeginTransaction();
            foreach (ulong reference in references) { await index.InsertAsync(bracket, PostingTestModel.View(10), reference, Wide(reference)); }
            bracket.Commit();
            return index.Search(PostingTestModel.View(), query, 10).ToArray();
        }

        async Task<int> CrashAndCheckAsync(int cut)
        {
            var point = new CrashPoint { DurableSectors = 1 };
            var data = new CrashSimulationStream(true, point, "data");
            var journal = new CrashSimulationStream(false, point, "journal");
            var original = new IndexTestHarness(data, journal);
            var (manager, graph) = await HnswTestModel.CreateAsync(original, 2000);
            var registrations = manager.ExportRegistrations();
            using (var seed = original.Storage.BeginTransaction())
            {
                foreach (ulong reference in prior) { await graph.InsertAsync(seed, PostingTestModel.View(10), reference, Wide(reference)); }
                seed.Commit();
            }
            original.Storage.Checkpoint();
            // A small buffer pool steals dirty pages while individual links are being installed.
            original.Storage.BufferPoolCapacity = 4;
            int start = point.Writes;
            long sequence = 0;
            bool commitReturned = false;
            bool flushedOrdinal = false;
            int linkBoundaries = 0;
            if (delete)
            {
                graph.Pages.AfterDeleteOrdinalWriteForTest = page =>
                {
                    original.Storage.PageManager.FlushPage(page);
                    flushedOrdinal = true;
                };
            }
            else
            {
                graph.Pages.AfterLinkStepForTest = () =>
                {
                    original.Storage.PageManager.FlushAll();
                    linkBoundaries++;
                };
            }
            if (cut != 0) { point.CrashAtWrite = start + cut; }
            try
            {
                using var bracket = original.Storage.BeginTransaction();
                sequence = bracket.Sequence;
                int beforeMutation = point.Writes;
                if (delete) { await graph.DeleteAsync(bracket, PostingTestModel.View(20), promoted); }
                else { await graph.InsertAsync(bracket, PostingTestModel.View(20), promoted, Wide(promoted)); }
                if (cut == 0)
                {
                    (point.Writes - beforeMutation).ShouldBeGreaterThan(0);
                    if (delete) { flushedOrdinal.ShouldBeTrue(); }
                    else { linkBoundaries.ShouldBeGreaterThanOrEqualTo(4); }
                }
                original.Storage.PageManager.FlushAll();
                // The side-page callback writes the ordinal before DeleteAsync touches the
                // element stamp. Flush the second page before commit and cut at each write.
                if (cut == 0 && delete)
                {
                    point.Log.Skip(beforeMutation).Count(line => line.StartsWith("data Write ", StringComparison.Ordinal))
                        .ShouldBeGreaterThanOrEqualTo(2);
                }
                original.Storage.Journal.FlushDurable();
                bracket.Commit();
                commitReturned = true;
                original.Storage.PageManager.FlushAll();
                original.Storage.Checkpoint();
            }
            catch (Exception) when (point.HasCrashed) { }
            int writes = point.Writes - start;
            byte[] dataImage = data.CaptureDurable();
            byte[] journalImage = journal.CaptureDurable();
            try { await original.DisposeAsync(); }
            catch (Exception) when (point.HasCrashed) { }
            point.HasCrashed.ShouldBe(cut != 0);
            using var log = StorageJournal.Create(new MemoryStream(journalImage));
            bool committed = commitReturned || log.ReadAll().Any(record =>
                record.Type == JournalRecordType.CommitTransaction && record.TransactionSequence == sequence);
            await using var reopened = IndexTestHarness.Reopen(dataImage, journalImage, []);
            var recovered = HnswIndexManager.Create(reopened.IndexManager, registrations);
            recovered.TryGetIndex(HnswTestModel.Owner, HnswTestModel.Name, out var index).ShouldBeTrue();
            HnswTestModel.Walk(index).ShouldBe(committed && !delete ? changed : prior);
            index.Search(PostingTestModel.View(), query, 10).ToArray().ShouldBe(committed ? newAnswers : oldAnswers);
            return writes;
        }
    }

    [Fact(DisplayName = "Cohesion Test [Database.Indexing] - HNSW: open-time writer purge restores a delete and discards the aborted replacements")]
    public async Task PurgeWritersAsync_IncompleteLogicalUpdate_ShouldRestorePriorVersionAndPermitReuse()
    {
        var data = new CrashSimulationStream(true);
        var journal = new CrashSimulationStream();
        await using var harness = new IndexTestHarness(data, journal);
        var (manager, index) = await HnswTestModel.CreateAsync(harness);
        var zero = HnswTestModel.Point(0);
        using (var seed = harness.Storage.BeginTransaction())
        {
            await index.InsertAsync(seed, PostingTestModel.View(10), 1, zero);
            seed.Commit();
        }
        using (var update = harness.Storage.BeginTransaction())
        {
            var abort = PostingTestModel.View(20);
            await index.DeleteAsync(update, abort, 1);
            await index.InsertAsync(update, abort, 1, HnswTestModel.Point(6));
            await index.DeleteAsync(update, abort, 1);
            await index.InsertAsync(update, abort, 1, HnswTestModel.Point(4));
            await index.InsertAsync(update, abort, 2, HnswTestModel.Point(2));
            update.Commit();
        }
        await using var recovered = IndexTestHarness.Reopen(data.CaptureDurable(), journal.CaptureDurable(), []);
        var directory = HnswIndexManager.Create(recovered.IndexManager, manager.ExportRegistrations());
        directory.TryGetIndex(HnswTestModel.Owner, HnswTestModel.Name, out var graph).ShouldBeTrue();
        var aborted = new HashSet<TransactionSequence> { new(20) };
        using (var repair = recovered.Storage.BeginTransaction())
        {
            (await recovered.IndexManager.PurgeWritersAsync(repair, aborted)).ShouldBeGreaterThan(0);
            (await recovered.IndexManager.PurgeWritersAsync(repair, aborted)).ShouldBe(0);
            repair.Commit();
        }
        graph.Search(PostingTestModel.View(), zero, 10).ToArray().ShouldBe(new[] { (1UL, 0d) });
        (await recovered.IndexManager.PruneAsync(new(21))).ShouldBe(3);
        HnswTestModel.Walk(graph).ShouldBe(new ulong[] { 1 });
        using var replacement = recovered.Storage.BeginTransaction();
        await graph.InsertAsync(replacement, PostingTestModel.View(30), 2, zero);
        replacement.Commit();
        graph.Search(PostingTestModel.View(), zero, 10).ToArray().ShouldBe(new[] { (1UL, 0d), (2UL, 0d) });
    }

    private static DatabaseVector Wide(ulong value)
    {
        var coordinates = new float[2000];
        coordinates[0] = value;
        return DatabaseVector.Create(coordinates);
    }
}

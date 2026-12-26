using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;

using Shouldly;
using Xunit;

using Assimalign.Cohesion.Database.Indexing.Tests.TestObjects;
using Assimalign.Cohesion.Database.Storage.Tests.TestObjects;
using Assimalign.Cohesion.Database.Transactions;

namespace Assimalign.Cohesion.Database.Indexing.Tests;

[Collection(TimingCollection.Name)]
public sealed class PostingDifferentialTests
{
    [Theory(DisplayName = "Cohesion Test [Database.Indexing] - Posting: every snapshot, payload and physical count agrees with the seeded version model")]
    [InlineData(1626)]
    [InlineData(1809)]
    public async Task OpenCursor_SeededInsertsDeletesAbortsAndReopens_ShouldMatchCommitSetOracle(int seed)
    {
        // Arrange: a hot term spans pages, a rare term has one short inline posting.
        const int terms = 9;
        const int cycles = 64;
        var random = new Random(seed);
        var data = new CrashSimulationStream(true);
        var journal = new CrashSimulationStream();
        await using var harness = new IndexTestHarness(data, journal);
        var (manager, index) = await PostingTestModel.CreateAsync(harness);
        var oracle = new PostingOracle();
        using (var initial = harness.Storage.BeginTransaction())
        {
            for (ulong reference = 0; reference < 120; reference++)
            {
                var doc = Document(reference, 2, random, terms);
                await index.InsertAsync(initial, PostingTestModel.View(2), reference, doc.Length, doc.Terms);
                oracle.Versions.Add(doc);
            }
            initial.Commit();
        }
        oracle.Committed.Add(2);
        var registrations = manager.ExportRegistrations();
        PostingOracle.View pinned = oracle.Capture(0, 10);
        ulong horizon = 10;
        var outcomes = new HashSet<int>();

        // Act / Assert: the writer and two generations of observers compare complete cursors
        // before and after each bracket resolves. Epochs keep an older snapshot over several commits.
        for (int step = 0; step < cycles; step++)
        {
            ulong writer = 10UL + (ulong)step;
            var before = oracle.Capture(0, writer);
            var own = oracle.Capture(writer, writer + 1, writer);
            var other = oracle.Capture(0, writer + 1, writer);
            var previous = oracle.Versions.ToArray();
            ulong reference = (ulong)random.Next(155);
            int live = oracle.Versions.FindIndex(doc => doc.Reference == reference && doc.Deleter == 0);
            bool replace = random.Next(3) != 0;
            int outcome = step < 4 ? step : random.Next(4);
            outcomes.Add(outcome);
            using var bracket = harness.Storage.BeginTransaction();
            var undo = new List<PostingUndo>();
            if (live >= 0)
            {
                var old = oracle.Versions[live];
                undo.Add(await index.DeleteAsync(bracket, own.Snapshot, reference, old.Terms));
                oracle.Versions[live] = old with { Deleter = writer };
            }
            if (live < 0 || replace)
            {
                var next = Document(reference, writer, random, terms);
                undo.Add(await index.InsertAsync(bracket, own.Snapshot, reference, next.Length, next.Terms));
                oracle.Versions.Add(next);
            }

            await oracle.CheckAsync(index, own, terms);
            await oracle.CheckAsync(index, other, terms);
            await oracle.CheckAsync(index, pinned, terms);

            if (outcome == 0)
            {
                bracket.Rollback();
            }
            else
            {
                bracket.Commit();
                if (outcome == 1)
                {
                    using var repair = harness.Storage.BeginTransaction();
                    for (int i = undo.Count - 1; i >= 0; i--) { await index.UndoAsync(repair, undo[i]); }
                    repair.Commit();
                }
            }
            if (outcome <= 1)
            {
                oracle.Versions.Clear();
                oracle.Versions.AddRange(previous);
            }
            else { oracle.Committed.Add(writer); }

            var after = oracle.Capture(0, writer + 1);
            await oracle.CheckAsync(index, before, terms);
            await oracle.CheckAsync(index, other, terms);
            await oracle.CheckAsync(index, pinned, terms);
            await oracle.CheckAsync(index, after, terms);

            if (step % 8 == 7) { pinned = after; horizon = writer + 1; }
            if (step % 4 == 3)
            {
                // This corpus occupies fewer than 64 leaf pages; drive the pass to completion
                // even if a structure charges an additional grant for its document versions.
                for (int pass = 0; pass < 4; pass++) { await harness.IndexManager.PruneAsync(new(horizon)); }
                oracle.Versions.RemoveAll(doc => doc.Deleter != 0 && doc.Deleter < horizon);
                await oracle.CheckAsync(index, pinned, terms);
                await oracle.CheckAsync(index, after, terms);
            }
            if (step % 8 == 7)
            {
                // A prune does not wait for the disk, so a crash could take its last commits back.
                harness.Storage.Log.EnsureDurable(harness.Storage.Log.LastLsn);
                await using var reopened = IndexTestHarness.Reopen(data.CaptureDurable(), journal.CaptureDurable(), []);
                await oracle.CheckAsync(PostingTestModel.Attach(reopened, registrations), after, terms);
            }
        }
        outcomes.Count.ShouldBe(4);
    }

    [Fact(DisplayName = "Cohesion Test [Database.Indexing] - Posting: a shared reference spanning many leaves supplies one payload to each snapshot")]
    public async Task OpenCursor_ReusedReferenceAcrossLeaves_ShouldEmitOnlyTheSnapshotVersion()
    {
        // Arrange: wider payloads split the reference's version run. Both neighboring
        // references share their term, so lower bound and continuation both matter.
        await using var harness = new IndexTestHarness();
        var (_, index) = await PostingTestModel.CreateAsync(harness);
        const ulong reference = 19;
        var term = PostingTestModel.Term(1, new byte[520]);
        using (var seed = harness.Storage.BeginTransaction())
        {
            var original = PostingTestModel.View(1);
            await index.InsertAsync(seed, original, 18, 1, [term]);
            await index.InsertAsync(seed, original, 20, 1, [term]);
            seed.Commit();
        }
        for (int revision = 0; revision < 64; revision++)
        {
            using var version = harness.Storage.BeginTransaction();
            var writer = PostingTestModel.View((ulong)revision + 2);
            if (revision != 0) { await index.DeleteAsync(version, writer, reference, [term]); }
            var data = new byte[520];
            data[0] = (byte)revision;
            await index.InsertAsync(version, writer, reference, revision, [new PostingTerm(term.Term, data)]);
            version.Commit();
        }

        // Act / Assert
        for (int revision = 0; revision < 64; revision++)
        {
            var snapshot = PostingTestModel.View(0, (ulong)revision + 3);
            await using var cursor = index.OpenCursor(snapshot, term.Term, reference);
            (await cursor.MoveNextAsync()).ShouldBeTrue();
            cursor.CurrentEntryReference.ShouldBe(reference);
            cursor.CurrentPayload.Span[0].ShouldBe((byte)revision);
            (await cursor.MoveNextAsync()).ShouldBeTrue();
            cursor.CurrentEntryReference.ShouldBe(20UL);
            (await cursor.MoveNextAsync()).ShouldBeFalse();
            index.GetDocumentLength(snapshot, reference).ShouldBe(revision);
        }
        index.GetCounters(term.Term).PostingCount.ShouldBe(66);
    }

    [Fact(DisplayName = "Cohesion Test [Database.Indexing] - Posting: cursor batches resume by reference while the same term splits and its transient versions disappear")]
    public async Task MoveNextAsync_MutationsBetweenBatches_ShouldKeepThePinnedOrderedSet()
    {
        await using var harness = new IndexTestHarness();
        var (_, index) = await PostingTestModel.CreateAsync(harness);
        var term = PostingTestModel.Term(0, new byte[140]);
        var original = PostingTestModel.View(10);
        using (var seed = harness.Storage.BeginTransaction())
        {
            for (ulong i = 0; i < 200; i++) { await index.InsertAsync(seed, original, i * 2, 4, [term]); }
            seed.Commit();
        }

        var reader = PostingTestModel.View(0, 11);
        await using var cursor = index.OpenCursor(reader, term.Term);
        for (ulong i = 0; i < 200; i++)
        {
            (await cursor.MoveNextAsync()).ShouldBeTrue();
            cursor.CurrentEntryReference.ShouldBe(i * 2);
            if (i == 1 || i == 51)
            {
                var writer = PostingTestModel.View(i + 20);
                using var growth = harness.Storage.BeginTransaction();
                for (ulong j = 0; j < 200; j++)
                {
                    await index.InsertAsync(growth, writer, j * 2 + 1, 7, [term]);
                }
                if (i == 1) { growth.Rollback(); }
                else { growth.Commit(); }
            }
            if (i == 101)
            {
                using var scrub = harness.Storage.BeginTransaction();
                var aborted = new HashSet<TransactionSequence> { new(71) };
                await harness.IndexManager.PurgeWritersAsync(scrub, aborted);
                scrub.Commit();
            }
        }
        (await cursor.MoveNextAsync()).ShouldBeFalse();
    }

    private static PostingOracle.Version Document(ulong reference, ulong writer, Random random, int terms)
    {
        var entries = new List<PostingTerm>();
        for (int term = 0; term < terms; term++)
        {
            bool include = term == 0 || (term == terms - 1 ? reference == 0 : random.Next(1 << term) == 0);
            if (!include) { continue; }
            byte[] payload = new byte[term == 0 ? random.Next(150, 230) : random.Next(1, 12)];
            random.NextBytes(payload);
            entries.Add(PostingTestModel.Term(term, payload));
        }
        return new PostingOracle.Version(reference, random.Next(6, 1500), entries.ToArray(), writer, 0);
    }
}

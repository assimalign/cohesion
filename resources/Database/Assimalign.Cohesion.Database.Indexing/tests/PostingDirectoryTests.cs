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
public sealed class PostingDirectoryTests
{
    [Fact(DisplayName = "Cohesion Test [Database.Indexing] - Posting: live B-tree and posting owners exclude one another before allocation")]
    public async Task CreateIndexAsync_OwnerAlreadyAllocatedToAnotherKind_ShouldRefuseWithoutAllocating()
    {
        await using var harness = new IndexTestHarness();
        var (postings, _) = await PostingTestModel.CreateAsync(harness);
        const ulong treeOwner = 123;
        var seed = await harness.BeginAsync();
        await harness.IndexManager.CreateIndexAsync(seed, treeOwner, new IndexDefinition("by_id"));
        await harness.CommitAsync(seed);
        int postingPages = harness.Storage.GetOwnerIndexPageCount(PostingTestModel.Owner);
        int treePages = harness.Storage.GetOwnerIndexPageCount(treeOwner);
        long pages = harness.Storage.PageManager.PageCount;

        var writer = await harness.BeginAsync();
        await Should.ThrowAsync<IndexException>(async () => await harness.IndexManager.CreateIndexAsync(
            writer, PostingTestModel.Owner, new IndexDefinition("different_tree_name")));
        await Should.ThrowAsync<IndexException>(async () => await postings.CreateIndexAsync(writer, treeOwner, "different_posting_name"));

        harness.Storage.GetOwnerIndexPageCount(PostingTestModel.Owner).ShouldBe(postingPages);
        harness.Storage.GetOwnerIndexPageCount(treeOwner).ShouldBe(treePages);
        harness.Storage.PageManager.PageCount.ShouldBe(pages);
        postings.ExportRegistrations().Count.ShouldBe(1);
        harness.IndexManager.ExportRegistrations().Count.ShouldBe(1);
        await harness.RollbackAsync(writer);
    }

    [Fact(DisplayName = "Cohesion Test [Database.Indexing] - Posting: a later unsupported version refuses the entire attachment before any adapter joins")]
    public async Task Create_UnsupportedSecondRegistration_ShouldRefuseBeforeAttachingFirst()
    {
        // Arrange
        await using var harness = new IndexTestHarness();
        var (manager, _) = await PostingTestModel.CreateAsync(harness);
        var second = await harness.BeginAsync();
        await manager.CreateIndexAsync(second, 78, "bad_format");
        await harness.CommitAsync(second);
        var registrations = manager.ExportRegistrations().OrderBy(r => r.OwnerId).ToArray();
        using (var corrupt = harness.Storage.BeginTransaction())
        {
            using (var handle = harness.Storage.OpenPageForWrite(corrupt, registrations[1].RootPageId))
            {
                handle.Page.AsBodySpan()[4] = 3;
                handle.MarkDirty();
            }
            corrupt.Commit();
        }
        var shared = BTreeIndexManager.Create(new BTreeIndexManagerOptions
        {
            Storage = harness.Storage,
            TransactionSource = harness.GetStorageTransaction,
            LockManager = harness.LockManager,
        });
        long log = harness.Storage.Journal.Length;

        // Act
        var failure = Should.Throw<IndexFormatException>(() => PostingIndexManager.Create(shared, registrations));

        // Assert: the second attempt can attach the first registration to the same directory.
        failure.FoundVersion.ShouldBe(3);
        failure.SupportedVersion.ShouldBe(2);
        harness.Storage.Journal.Length.ShouldBe(log);
        var retry = PostingIndexManager.Create(shared, [registrations[0]]);
        retry.TryGetIndex(PostingTestModel.Owner, PostingTestModel.Name, out _).ShouldBeTrue();
    }

    [Fact(DisplayName = "Cohesion Test [Database.Indexing] - Posting: open-time purge restores aborted tombstones, removes aborted writers and repairs physical counts")]
    public async Task PurgeWritersAsync_ReopenedAbortedDocumentVersions_ShouldRestoreAllCounts()
    {
        // Arrange: committed statement brackets leave an incomplete logical transaction.
        var data = new CrashSimulationStream(true);
        var journal = new CrashSimulationStream();
        await using var harness = new IndexTestHarness(data, journal);
        var (manager, index) = await PostingTestModel.CreateAsync(harness);
        var a = PostingTestModel.Term(1, [3, 5]);
        var b = PostingTestModel.Term(2);
        using (var seed = harness.Storage.BeginTransaction())
        {
            await index.InsertAsync(seed, PostingTestModel.View(10), 1, 15, [a, b]);
            seed.Commit();
        }
        using (var statement = harness.Storage.BeginTransaction())
        {
            var aborted = PostingTestModel.View(20);
            await index.DeleteAsync(statement, aborted, 1, [a, b]);
            await index.InsertAsync(statement, aborted, 2, 9, [a]);
            statement.Commit();
        }
        await using var reopened = IndexTestHarness.Reopen(data.CaptureDurable(), journal.CaptureDurable(), []);
        var recovered = PostingTestModel.Attach(reopened, manager.ExportRegistrations());

        // Act
        using (var repair = reopened.Storage.BeginTransaction())
        {
            var aborted = new HashSet<TransactionSequence> { new(20) };
            (await reopened.IndexManager.PurgeWritersAsync(repair, aborted)).ShouldBeGreaterThan(0);
            (await reopened.IndexManager.PurgeWritersAsync(repair, aborted)).ShouldBe(0);
            repair.Commit();
        }

        // Assert
        var snapshot = PostingTestModel.View();
        foreach (var term in new[] { a, b })
        {
            (await PostingTestModel.ReferencesAsync(recovered, snapshot, term.Term)).ShouldBe(new ulong[] { 1 });
            var counters = recovered.GetCounters(term.Term);
            counters.PostingCount.ShouldBe(1);
            counters.EntryCount.ShouldBe(1);
            counters.TotalDocumentLength.ShouldBe(15);
        }
        recovered.GetDocumentLength(snapshot, 2).ShouldBeNull();
        // Once the remaining committed writer is frozen, repeated clean maintenance
        // should neither begin a physical bracket nor append an empty commit marker.
        await reopened.IndexManager.PruneAsync(new(21));
        long afterFreeze = reopened.Storage.Journal.Length;
        (await reopened.IndexManager.PruneAsync(new(21))).ShouldBe(0L);
        reopened.Storage.Journal.Length.ShouldBe(afterFreeze);
    }

    [Fact(DisplayName = "Cohesion Test [Database.Indexing] - Posting: the directory resumes a long prune and frees the retired owner only after its cursor pin ends")]
    public async Task PruneAsync_OverGrantThenRetired_ShouldResumeAndReclaimEveryOwnedPage()
    {
        // Arrange: at most fifteen 520-byte payloads fit one 8-KiB posting leaf.
        const int count = 1200;
        const int retained = 1100;
        await using var harness = new IndexTestHarness();
        var (manager, index) = await PostingTestModel.CreateAsync(harness);
        var key = PostingTestModel.Term(2, new byte[520]);
        var keep = PostingTestModel.Term(4, new byte[520]);
        using (var build = harness.Storage.BeginTransaction())
        {
            var snapshot = PostingTestModel.View(10);
            for (ulong i = 1; i <= count; i++) { await index.InsertAsync(build, snapshot, i, 8, [key]); }
            for (ulong i = 1; i <= retained; i++) { await index.InsertAsync(build, snapshot, 2000 + i, 5, [keep]); }
            build.Commit();
        }
        using (var tombstones = harness.Storage.BeginTransaction())
        {
            var snapshot = PostingTestModel.View(20);
            for (ulong i = 1; i <= count; i++) { await index.DeleteAsync(tombstones, snapshot, i, [key]); }
            tombstones.Commit();
        }

        // Act
        await harness.IndexManager.PruneAsync(new(20));
        index.GetCounters(key.Term).PostingCount.ShouldBe(count);
        await harness.IndexManager.PruneAsync(new(21));
        index.GetCounters(key.Term).PostingCount.ShouldBeGreaterThan(0);
        for (int pass = 0; pass < 16; pass++) { await harness.IndexManager.PruneAsync(new(21)); }
        index.GetCounters(key.Term).PostingCount.ShouldBe(0);
        index.GetCounters(keep.Term).EntryCount.ShouldBe(retained);
        long beforeCleanPass = harness.Storage.Journal.Length;
        (await harness.IndexManager.PruneAsync(new(21))).ShouldBe(0L);
        harness.Storage.Journal.Length.ShouldBe(beforeCleanPass);
        var reader = await harness.Manager.BeginAsync();
        // The logical test manager did not issue the synthetic writers' stamps. Use their
        // snapshot to read; the model's separate reader pin protects physical reclamation.
        await using var cursor = index.OpenCursor(PostingTestModel.View(), keep.Term);
        (await cursor.MoveNextAsync()).ShouldBeTrue();
        cursor.CurrentEntryReference.ShouldBe(2001UL);
        var drop = await harness.BeginAsync();
        await manager.DropIndexAsync(drop, PostingTestModel.Owner, PostingTestModel.Name);
        await harness.CommitAsync(drop);
        manager.TryGetIndex(PostingTestModel.Owner, PostingTestModel.Name, out _).ShouldBeFalse();
        manager.ExportRegistrations().ShouldBeEmpty();

        // Assert
        for (ulong i = 2; i <= retained; i++)
        {
            (await cursor.MoveNextAsync()).ShouldBeTrue();
            cursor.CurrentEntryReference.ShouldBe(2000 + i);
        }
        (await cursor.MoveNextAsync()).ShouldBeFalse();
        await cursor.DisposeAsync();
        await harness.Manager.CommitAsync(reader);
        int owned = harness.Storage.GetOwnerIndexPageCount(PostingTestModel.Owner);
        owned.ShouldBeGreaterThan(64);
        int freed = 0;
        while (harness.Storage.GetOwnerIndexPageCount(PostingTestModel.Owner) > 0)
        {
            using var batch = harness.Storage.BeginTransaction();
            int removed = harness.Storage.FreeOwnerPages(batch, PostingTestModel.Owner, 64);
            removed.ShouldBeInRange(1, 64);
            freed += removed;
            batch.Commit();
        }
        freed.ShouldBe(owned);
        harness.Storage.GetIndexOwners(0).ShouldBeEmpty();
    }
}

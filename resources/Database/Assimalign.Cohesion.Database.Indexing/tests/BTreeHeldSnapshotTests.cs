using System;
using System.Collections.Generic;
using System.Threading.Tasks;

using Assimalign.Cohesion.Database.Indexing.Tests.TestObjects;
using Assimalign.Cohesion.Database.Transactions;

using Shouldly;
using Xunit;

namespace Assimalign.Cohesion.Database.Indexing.Tests;

/// <summary>
/// A unique insert by a transaction that goes on reading through a fixed snapshot. The key can be free while that snapshot
/// still shows an entry of it.
/// </summary>
public sealed class BTreeHeldSnapshotTests
{
    private static readonly IndexKey _key = IndexKey.FromInt64(7);

    [Theory(DisplayName = "Cohesion Test [Database.Indexing] - Held snapshot: an entry that another transaction deleted after it should refuse the key and name the deleter")]
    [InlineData(1, 1, 9_000)]
    [InlineData(2_000, 1, 9_000)]
    [InlineData(2_000, 9_000, 1)]
    public async Task InsertAsync_SnapshotShowsADeletedEntry_ShouldRefuseAsync(int versions, ulong shown, ulong inserted)
    {
        // Arrange: many dead versions of the key fill several leaves between the entry that the snapshot shows and the new one.
        await using var harness = new IndexTestHarness();
        var index = await CreateAsync(harness);
        await RunAsync(harness, writer => index.InsertAsync(writer, _key, shown));
        var transaction = await harness.BeginAsync();
        var deleter = await RunAsync(harness, async writer => { await index.DeleteAsync(writer, _key, shown); });
        for (int version = 2; version <= versions; version++)
        {
            ulong reference = (ulong)version;
            await RunAsync(harness, writer => index.InsertAsync(writer, _key, reference));
            await RunAsync(harness, async writer => { await index.DeleteAsync(writer, _key, reference); });
        }

        // Act
        var refused = await Should.ThrowAsync<IndexUniqueViolationException>(async () =>
            await index.InsertAsync(transaction, _key, inserted, default, transaction.Snapshot));
        await index.InsertAsync(transaction, _key, inserted, default, heldSnapshot: null);

        // Assert
        refused.Deleter.ShouldBe(deleter);
        refused.IndexName.ShouldBe("unique");
        refused.Key.ShouldBe(_key);
        refused.Message.ShouldContain(deleter.ToString()!);
        refused.Message.ShouldContain("Retry the transaction");
        ((await index.FindLiveEntryAsync(transaction, _key))?.EntryReference).ShouldBe(inserted);
        await harness.CommitAsync(transaction);
    }

    [Fact(DisplayName = "Cohesion Test [Database.Indexing] - Held snapshot: a key with a live entry should stay a plain violation")]
    public async Task InsertAsync_KeyTakenAgain_ShouldNameNoDeleterAsync()
    {
        // Arrange: the entry of the snapshot stands before the live one.
        await using var harness = new IndexTestHarness();
        var index = await CreateAsync(harness);
        await RunAsync(harness, writer => index.InsertAsync(writer, _key, 1));
        var transaction = await harness.BeginAsync();
        await RunAsync(harness, async writer => { await index.DeleteAsync(writer, _key, 1); });
        await RunAsync(harness, writer => index.InsertAsync(writer, _key, 2));

        // Act
        var refused = await Should.ThrowAsync<IndexUniqueViolationException>(async () =>
            await index.InsertAsync(transaction, _key, 3, default, transaction.Snapshot));

        // Assert
        refused.Deleter.ShouldBe(TransactionSequence.None);
        await harness.RollbackAsync(transaction);
    }

    [Fact(DisplayName = "Cohesion Test [Database.Indexing] - Held snapshot: entries that it does not show should not refuse the key")]
    public async Task InsertAsync_SnapshotShowsNoEntry_ShouldInsertAsync()
    {
        // Arrange: one version ended before the snapshot, one began and ended after it, and the transaction deletes the third.
        await using var harness = new IndexTestHarness();
        var index = await CreateAsync(harness);
        var own = IndexKey.FromInt64(8);
        await RunAsync(harness, writer => index.InsertAsync(writer, own, 10));
        await RunAsync(harness, writer => index.InsertAsync(writer, _key, 1));
        await RunAsync(harness, async writer => { await index.DeleteAsync(writer, _key, 1); });
        var transaction = await harness.BeginAsync();
        await RunAsync(harness, writer => index.InsertAsync(writer, _key, 2));
        await RunAsync(harness, async writer => { await index.DeleteAsync(writer, _key, 2); });

        // Act
        await index.InsertAsync(transaction, _key, 3, default, transaction.Snapshot);
        await index.DeleteAsync(transaction, own, 10);
        await index.InsertAsync(transaction, own, 11, default, transaction.Snapshot);
        await harness.CommitAsync(transaction);

        // Assert
        var reader = await harness.BeginAsync();
        await using var cursor = index.OpenCursor(reader, IndexKeyRange.All);
        var seen = new List<ulong>();
        while (await cursor.MoveNextAsync()) { seen.Add(cursor.CurrentEntryReference); }
        seen.ShouldBe([3UL, 11UL]);
        await harness.RollbackAsync(reader);
    }

    private static async Task<BTreeIndex> CreateAsync(IndexTestHarness harness)
    {
        var setup = await harness.BeginAsync();
        var index = await harness.IndexManager.CreateIndexAsync(setup, 1, new IndexDefinition("unique", IsUnique: true));
        await harness.CommitAsync(setup);
        return index;
    }

    private static async Task<TransactionSequence> RunAsync(IndexTestHarness harness, Func<TransactionContext, ValueTask> change)
    {
        var writer = await harness.BeginAsync();
        await change(writer);
        await harness.CommitAsync(writer);
        return writer.Sequence;
    }
}

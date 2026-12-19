using System;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;

using Shouldly;
using Xunit;

using Assimalign.Cohesion.Database.Indexing.Tests.TestObjects;
using Assimalign.Cohesion.Database.Transactions;

namespace Assimalign.Cohesion.Database.Indexing.Tests;

public sealed class PackedReceiptTests
{
    [Fact(DisplayName = "Cohesion Test [Database.Indexing] - Vector receipt preserves full-width identity and deletion ordinal")]
    public async Task Decode_HnswDeletion_ShouldRestoreAllFields()
    {
        // Arrange
        await using var harness = new IndexTestHarness();
        var (_, index) = await HnswTestModel.CreateAsync(harness);
        var receipt = new HnswUndo(index, 123, 456, false, 0x0123456789ABCDEF, 0xFEDCBA9876543210UL);

        // Act
        var encoded = receipt.Encode();
        var restored = HnswUndo.Decode(index, encoded, receipt.Reference, receipt.Sequence, receipt.Inserted);

        // Assert
        encoded.Length.ShouldBe(16);
        restored.Latch.ShouldBeSameAs(receipt.Latch);
        restored.Reference.ShouldBe(receipt.Reference);
        restored.Sequence.ShouldBe(receipt.Sequence);
        restored.Inserted.ShouldBeFalse();
        restored.Element.ShouldBe(receipt.Element);
        restored.DeleteOrdinal.ShouldBe(receipt.DeleteOrdinal);
    }

    [Fact(DisplayName = "Cohesion Test [Database.Indexing] - A wide posting receipt restores every term, document length and counter")]
    public async Task RollbackToSavepointAsync_MultiChunkReceipt_ShouldRestoreAllTerms()
    {
        // Arrange
        using var storage = new UndoIndexTestStorage();
        await using var coordinator = new TransactionCoordinator(storage, storage.Log, storage.Records);
        var directory = BTreeIndexManager.Create(new BTreeIndexManagerOptions
        {
            Storage = storage,
            TransactionSource = context => coordinator.TryGetStorageTransaction(context, out var bracket)
                ? bracket : throw new InvalidOperationException(),
            LockManager = coordinator.LockManager,
        });
        var manager = PostingIndexManager.Create(directory);
        var terms = Enumerable.Range(1, 1024).Select(i => PostingTestModel.Term(i, [1])).ToArray();
        var seed = await coordinator.BeginAsync(IsolationLevel.Snapshot, CancellationToken.None);
        var index = await coordinator.ApplyStatementAsync<PostingIndex>(seed, async _ =>
        {
            var created = await manager.CreateIndexAsync(seed, 147, "wide");
            (await created.InsertAsync(seed, 8, 1024, terms)).Record(coordinator.VersionStore);
            return created;
        });
        await coordinator.CommitAsync(seed, CancellationToken.None);
        var writer = await coordinator.BeginAsync(IsolationLevel.Snapshot, CancellationToken.None);
        var marker = await coordinator.CreateSavepointAsync(writer, CancellationToken.None);

        // Act
        await coordinator.ApplyStatementAsync<int>(writer, async _ =>
        {
            (await index.DeleteAsync(writer, 8, terms)).Record(coordinator.VersionStore);
            (await index.InsertAsync(writer, 9, 2048, terms)).Record(coordinator.VersionStore);
            return 0;
        });
        coordinator.VersionStore.TrackedVersionCount.ShouldBe(2);
        await coordinator.RollbackToSavepointAsync(writer, marker, CancellationToken.None);

        // Assert
        index.GetDocumentLength(writer.Snapshot, 8).ShouldBe(1024);
        index.GetCounters(terms[0].Term).TotalDocumentLength.ShouldBe(1024L);
        foreach (var term in terms)
        {
            (await PostingTestModel.ReferencesAsync(index, writer.Snapshot, term.Term)).ShouldBe(new ulong[] { 8 });
        }
        await coordinator.CommitAsync(writer, CancellationToken.None);
    }
}

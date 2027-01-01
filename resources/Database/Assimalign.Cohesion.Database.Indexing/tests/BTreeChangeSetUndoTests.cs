using System;
using System.Threading.Tasks;

using Shouldly;
using Xunit;

using Assimalign.Cohesion.Database.Indexing.Tests.TestObjects;
using Assimalign.Cohesion.Database.Transactions;

namespace Assimalign.Cohesion.Database.Indexing.Tests;

public sealed class BTreeChangeSetUndoTests
{
    [Fact(DisplayName = "Cohesion Test [Database.Indexing] - Undo a partially applied set")]
    public async Task ApplyAsync_FailedSecondRange_ShouldPreserveTheFirstStatement()
    {
        // Arrange
        using var storage = new UndoIndexTestStorage();
        await using var coordinator = new TransactionCoordinator(
            storage, storage.Log, storage.Records);
        var indexes = BTreeIndexManager.Create(new BTreeIndexManagerOptions
        {
            Storage = storage,
            TransactionSource = context =>
                coordinator.TryGetStorageTransaction(context, out var bracket)
                    ? bracket : throw new InvalidOperationException(),
            LockManager = coordinator.LockManager,
            PruneBound = () => coordinator.PruneBound
        });
        var setup = await coordinator.BeginAsync(IsolationLevel.Snapshot);
        var tree = await coordinator.ApplyStatementAsync<BTreeIndex>(setup,
            _ => indexes.CreateIndexAsync(setup, 1, new("rows", IsUnique: true)));
        await coordinator.CommitAsync(setup);

        var writer = await coordinator.BeginAsync(IsolationLevel.Snapshot);
        var binding = BTreeEntryUndo.Create(tree);
        var ledger = coordinator.VersionStore;
        var original = new BTreeEntryVersion(writer.Sequence, 1);
        var replacement = new BTreeEntryVersion(writer.Sequence, 2);
        var first = IndexKey.FromInt64(1);
        var second = IndexKey.FromInt64(2);
        var occupied = IndexKey.FromInt64(3);
        (IndexKey Key, ulong Reference)[] rows = [(first, 11), (second, 22), (occupied, 33)];
        foreach (var (key, reference) in rows)
        {
            await coordinator.LockManager.AcquireAsync(writer.Sequence,
                LockResource.Entry(77, reference), LockMode.Exclusive);
            await coordinator.LockManager.AcquireAsync(writer.Sequence,
                LockResource.Entry(1, key.Hash()), LockMode.Exclusive);
        }
        await coordinator.ApplyStatementAsync<int>(writer, async _ =>
        {
            foreach (var (key, reference) in rows)
            {
                await tree.InsertAsync(writer, key, reference, original.Step, key.Encoded);
                binding.RecordCreated(ledger, key, reference, original);
            }
            return 0;
        });

        // The first range replaces row 11. The second moves row 22 onto row 33's key.
        var marker = await coordinator.CreateSavepointAsync(writer);
        var changes = new BTreeChangeSet();
        int move = changes.AddInsert(occupied.Encoded.Span, 22, replacement.Step, [4]);
        changes.AddDelete(second.Encoded.Span, 22);
        int replace = changes.AddInsert(first.Encoded.Span, 11, replacement.Step, [5]);
        changes.AddDelete(first.Encoded.Span, 11);

        // Act
        int next = await ApplyRangeAsync(0);
        next.ShouldBe(2);
        var failure = await Should.ThrowAsync<IndexUniqueViolationException>(
            async () => await ApplyRangeAsync(next));
        failure.Key.ShouldBe(occupied);

        // The failed bracket has rolled back physically. The first still needs logical undo.
        tree.TryReadLive(first.Encoded.Span, 11, out var updated).ShouldBeTrue();
        updated.Version.ShouldBe(replacement);
        tree.TryReadLive(second.Encoded.Span, 22, out var restored).ShouldBeTrue();
        restored.Version.ShouldBe(original);
        await coordinator.RollbackToSavepointAsync(writer, marker);
        await coordinator.CommitAsync(writer);

        // Assert every physical version, including any stray tombstone or replacement.
        await using var cursor = tree.OpenVersionCursor(IndexKeyRange.All);
        foreach (var (key, reference) in rows)
        {
            (await cursor.MoveNextAsync()).ShouldBeTrue();
            cursor.CurrentKey.ShouldBe(key);
            cursor.CurrentEntryReference.ShouldBe(reference);
            cursor.CurrentVersion.ShouldBe(original);
            cursor.CurrentDeleter.ShouldBe(TransactionSequence.None);
            cursor.CurrentPayload.Span.SequenceEqual(key.Encoded.Span).ShouldBeTrue();
        }
        (await cursor.MoveNextAsync()).ShouldBeFalse();

        ValueTask<int> ApplyRangeAsync(int start)
            => coordinator.ApplyStatementAsync<int>(writer, async _ =>
            {
                int end = await tree.ApplyAsync(writer, changes, start, 2, writer.Snapshot);
                for (int place = start; place < end; place++)
                {
                    int number = changes.NumberAt(place);
                    if (changes.GetDeletedVersion(number) is { } version)
                    {
                        binding.RecordDeleted(ledger, changes.GetKey(number),
                            changes.GetEntryReference(number), version, writer.Sequence);
                    }
                }
                for (int place = start; place < end; place++)
                {
                    int number = changes.NumberAt(place);
                    if (number == move || number == replace)
                    {
                        binding.RecordCreated(ledger, changes.GetKey(number),
                            changes.GetEntryReference(number), replacement);
                    }
                }
                return end;
            });
    }
}

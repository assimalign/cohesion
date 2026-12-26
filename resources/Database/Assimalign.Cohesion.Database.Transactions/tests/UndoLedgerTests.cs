using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;

using Shouldly;
using Xunit;

using Assimalign.Cohesion.Database.Storage;
using Assimalign.Cohesion.Database.Transactions.Internal;
using Assimalign.Cohesion.Database.Transactions.Tests.TestObjects;

namespace Assimalign.Cohesion.Database.Transactions.Tests;

[Collection("Undo substrate")]
public sealed class UndoLedgerTests
{
    [Theory(DisplayName = "Cohesion Test [Database.Transactions] - Ledger charges follow statement, savepoint and writer lifetimes")]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ApplyStatementAsync_DiscardedSuffix_ShouldReturnOnlyDiscardedRentals(bool commit)
    {
        // Arrange
        using var storage = new UndoTestStorage();
        await using var coordinator = new TransactionCoordinator(storage, storage.Log, storage.Records);
        var pool = new CountingPool();
        var store = coordinator.VersionStore;
        store.LedgerBudget.Pool = pool;
        var writer = await coordinator.BeginAsync(IsolationLevel.Snapshot, CancellationToken.None);
        var sequence = writer.Sequence;
        var index = new Probe();
        var large = new byte[UndoLedger.ChunkSize * 2];
        await coordinator.ApplyStatementAsync(writer, _ =>
        {
            store.RecordIndexEntryCreated(sequence, index, new byte[] { 1 }, 11);
            return true;
        }, CancellationToken.None);
        store.LedgerBytes(sequence).ShouldBe((long)CountingPool.Capacity);
        var point = await coordinator.CreateSavepointAsync(writer, CancellationToken.None);

        // Act
        await coordinator.ApplyStatementAsync(writer, _ =>
        {
            store.RecordIndexEntryCreated(sequence, index, large, 12);
            return true;
        }, CancellationToken.None);
        coordinator.ApplyMemoryChange(writer, index, () => true, CancellationToken.None);
        long held = store.LedgerBytes(sequence);
        held.ShouldBe(3L * CountingPool.Capacity + UndoLedger.SideCharge);
        await Should.ThrowAsync<OperationCanceledException>(async () =>
            await coordinator.ApplyStatementAsync<bool>(writer, _ =>
            {
                store.RecordIndexEntryTombstoned(sequence, index, large, 13);
                store.RecordIndexEntryCreated(sequence, new Probe(), default, 0);
                store.LedgerBytes(sequence).ShouldBe(held + 2L * CountingPool.Capacity + UndoLedger.SideCharge);
                return ValueTask.FromException<bool>(new OperationCanceledException());
            }, durable: false, cancellationToken: CancellationToken.None));

        // Assert
        store.LedgerBytes(sequence).ShouldBe(held);
        pool.Live.ShouldBe(3);
        await coordinator.RollbackToSavepointAsync(writer, point, CancellationToken.None);
        store.LedgerBytes(sequence).ShouldBe((long)CountingPool.Capacity);
        pool.Live.ShouldBe(1);
        index.Erased.ShouldBe(new ulong[] { 12 });
        index.Restored.ShouldBe(2);
        if (commit) { await coordinator.CommitAsync(writer, CancellationToken.None); }
        else { await coordinator.RollbackAsync(writer, CancellationToken.None); }
        store.LedgerBytes(sequence).ShouldBe(0L);
        pool.Live.ShouldBe(0);
        pool.Returned.ShouldBe(5);
    }

    [Theory(DisplayName = "Cohesion Test [Database.Transactions] - A configured undo limit must be positive")]
    [InlineData(0)]
    [InlineData(-1)]
    public void Construct_NonPositiveUndoLimit_ShouldRefuse(int limit)
    {
        // Arrange
        using var storage = new UndoTestStorage();

        // Act
        var error = Should.Throw<ArgumentOutOfRangeException>(() => new TransactionCoordinator(
            storage, storage.Log, storage.Records, null, undoLedgerLimit: limit));

        // Assert
        error.ParamName.ShouldBe("undoLedgerLimit");
    }

    [Fact(DisplayName = "Cohesion Test [Database.Transactions] - Combined ledger limit refuses rows, keys and memory independently per writer")]
    public async Task Record_LimitReached_ShouldRejectBeforePublication()
    {
        // Arrange
        using var storage = new UndoTestStorage();
        await using var coordinator = new TransactionCoordinator(storage, storage.Log, storage.Records,
            null, undoLedgerLimit: UndoLedger.ChunkSize);
        var store = coordinator.VersionStore;
        var first = await coordinator.BeginAsync(IsolationLevel.Snapshot, CancellationToken.None);
        var second = await coordinator.BeginAsync(IsolationLevel.Snapshot, CancellationToken.None);
        var index = new Probe();
        await coordinator.ApplyStatementAsync(first, _ =>
        {
            store.RecordIndexEntryCreated(first.Sequence, index, new byte[UndoLedger.ChunkSize - 18], 42);
            return true;
        }, CancellationToken.None);

        // Act
        bool changed = false;
        Should.Throw<TransactionUndoLimitException>(() =>
            coordinator.ApplyMemoryChange(first, index, () => changed = true, CancellationToken.None));
        Should.Throw<TransactionUndoLimitException>(() => store.RecordCreated(first.Sequence, (PageId)1, 2));
        Should.Throw<TransactionUndoLimitException>(() => store.RecordTombstoned(first.Sequence, (PageId)1, 2));
        Should.Throw<TransactionUndoLimitException>(() =>
            store.RecordIndexEntryTombstoned(first.Sequence, index, new byte[] { 1 }, 42));
        store.RecordCreated(second.Sequence, (PageId)1, 3);

        // Assert
        changed.ShouldBeFalse();
        store.TrackedVersionCount.ShouldBe(2);
        store.LedgerBytes(first.Sequence).ShouldBe((long)UndoLedger.ChunkSize);
        store.LedgerBytes(second.Sequence).ShouldBe((long)UndoLedger.ChunkSize);
        await coordinator.CommitAsync(first, CancellationToken.None);
        await coordinator.CommitAsync(second, CancellationToken.None);
    }

    [Fact(DisplayName = "Cohesion Test [Database.Transactions] - Packed headers and owned keys span chunks and resolve equal adapters")]
    public void Append_CrossChunkFields_ShouldRoundTripInBothDirections()
    {
        // Arrange
        using var ledger = new UndoLedger(new UndoLedgerBudget());
        var adapter = new Probe(1);
        const ulong reference = 0x8877665544332211UL;
        var source = Enumerable.Range(0, 2 * UndoLedger.ChunkSize).Select(i => (byte)i).ToArray();
        var expected = source.ToArray();
        ledger.Append(new(UndoLedger.Kind.IndexEntryCreated, reference, adapter, new byte[UndoLedger.ChunkSize - 20]));
        var boundary = ledger.End;

        // Act
        ledger.Append(new(UndoLedger.Kind.IndexEntryTombstoned, reference, new Probe(1), source));
        Array.Clear(source);
        var row = ledger.End;
        ledger.Append(new(UndoLedger.Kind.Tombstoned, reference));
        ledger.Append(new(UndoLedger.Kind.Created, reference + 1));

        // Assert
        ledger.AdapterCount.ShouldBe(1);
        ledger.Next(0).ShouldBe(boundary.Position);
        ledger.Previous(row).ShouldBe(boundary);
        var entry = ledger.Read(boundary.Position);
        entry.Kind.ShouldBe(UndoLedger.Kind.IndexEntryTombstoned);
        entry.Index.ShouldBeSameAs(adapter);
        entry.Location.ShouldBe(reference);
        entry.Key.ToArray().ShouldBe(expected);
        ledger.Read(row.Position).ShouldBe(new UndoLedger.Entry(UndoLedger.Kind.Tombstoned, reference));
        ledger.Read(ledger.Previous(ledger.End).Position).ShouldBe(new UndoLedger.Entry(UndoLedger.Kind.Created, reference + 1));
        ledger.Truncate(default);
        ledger.AdapterCount.ShouldBe(0);
        ledger.Bytes.ShouldBe(0L);
    }

    /// <summary>
    /// Exercises forward and reverse traversal at every split of a row across chunks.
    /// </summary>
    [Fact(DisplayName = "Cohesion Test [Database.Transactions] - Ledger: 17-byte rows preserve full owners in both directions after truncation")]
    public void Append_OwnedRowsAcrossChunkBoundary_ShouldPreserveChargeAndReverseOffsets()
    {
        // Arrange
        for (int split = 0; split <= 17; split++)
        {
            using var ledger = new UndoLedger(new UndoLedgerBudget());
            var adapter = new Probe();
            var low = new UndoLedger.Entry(UndoLedger.Kind.Created, ulong.MaxValue, OwnerId: long.MaxValue);
            var high = new UndoLedger.Entry(UndoLedger.Kind.Tombstoned, 1UL << 63, OwnerId: ulong.MaxValue);
            ledger.Append(new(UndoLedger.Kind.IndexEntryCreated, 7, adapter, new byte[UndoLedger.ChunkSize - 18 - split]));
            var mark = ledger.End;
            long row = mark.Position;

            // Act
            ledger.Append(low);
            ledger.Append(high);
            ledger.Append(new(UndoLedger.Kind.Memory, 0, adapter));
            ledger.Truncate(mark);
            ledger.Append(high);
            ledger.Append(low);
            ledger.Append(new(UndoLedger.Kind.Memory, 0, adapter));

            // Assert
            row.ShouldBe(UndoLedger.ChunkSize - split);
            ledger.Next(0).ShouldBe(row);
            ledger.Next(row).ShouldBe(row + 17);
            ledger.Next(row + 17).ShouldBe(row + 34);
            ledger.Previous(ledger.End).ShouldBe(new UndoLedger.Mark(row + 34, 3));
            ledger.Previous(new(row + 34, 3)).ShouldBe(new UndoLedger.Mark(row + 17, 2));
            ledger.Previous(new(row + 17, 2)).ShouldBe(mark);
            ledger.Previous(mark).ShouldBe(default);
            ledger.Read(row).ShouldBe(high);
            ledger.Read(row + 17).ShouldBe(low);
            ledger.Read(row + 34).Index.ShouldBeSameAs(adapter);
        }
    }

    [Fact(DisplayName = "Cohesion Test [Database.Transactions] - Unique callbacks are charged and keys survive adapter table overflow")]
    public void Append_MixedAdapters_ShouldRetainOnlyLiveSideSlots()
    {
        // Arrange
        using var ledger = new UndoLedger(new UndoLedgerBudget());
        var first = new Probe(1000);
        ledger.Append(new(UndoLedger.Kind.IndexEntryCreated, 0, first));
        ledger.Append(new(UndoLedger.Kind.IndexEntryCreated, 0, new Probe()));
        ledger.Append(new(UndoLedger.Kind.IndexEntryCreated, 0, new Probe(1000)));
        ledger.Append(new(UndoLedger.Kind.IndexEntryCreated, 0, new Probe(1000)));
        var prefix = ledger.End;

        // Act
        var probes = Enumerable.Range(1, 256).Select(id => new Probe(id)).ToArray();
        foreach (var probe in probes)
        {
            ledger.Append(new(UndoLedger.Kind.IndexEntryCreated, 99, probe, new byte[] { 5 }));
        }

        // Assert
        ledger.AdapterCount.ShouldBe(255);
        ledger.SideCount.ShouldBe(4);
        var last = ledger.Read(ledger.Previous(ledger.End).Position);
        last.Index.ShouldBeSameAs(probes[^1]);
        last.Key.ToArray().ShouldBe(new byte[] { 5 });
        ledger.Truncate(prefix);
        ledger.AdapterCount.ShouldBe(1);
        ledger.SideCount.ShouldBe(2);
        ledger.Bytes.ShouldBe((long)UndoLedger.ChunkSize + 2 * UndoLedger.SideCharge);
    }

    [Fact(DisplayName = "Cohesion Test [Database.Transactions] - Restoring memory runs unique callbacks from the newest and each shared adapter once")]
    public void RestoreMemory_MixedAdapters_ShouldRunOnlyTheSuffix()
    {
        // Arrange
        using var ledger = new UndoLedger(new UndoLedgerBudget());
        var order = new List<string>();
        var before = new Probe(1, () => order.Add("before"));
        var both = new Probe(2, () => order.Add("both"));
        ledger.Append(new(UndoLedger.Kind.IndexEntryCreated, 1, before, new byte[] { 1 }));
        ledger.Append(new(UndoLedger.Kind.IndexEntryCreated, 2, both, new byte[] { 2 }));
        ledger.Append(new(UndoLedger.Kind.Memory, 0, new Probe(0, () => order.Add("kept"))));
        var mark = ledger.End;
        ledger.Append(new(UndoLedger.Kind.Memory, 0, new Probe(0, () => order.Add("first"))));
        ledger.Append(new(UndoLedger.Kind.IndexEntryTombstoned, 2, both, new byte[] { 2 }));
        ledger.Append(new(UndoLedger.Kind.IndexEntryCreated, 3, both, new byte[] { 3 }));
        ledger.Append(new(UndoLedger.Kind.IndexEntryCreated, 0, new Probe(0, () => order.Add("second"))));

        // Act
        ledger.RestoreMemory(mark, new TransactionSequence(1));
        ledger.Truncate(mark);
        ledger.RestoreMemory(mark, new TransactionSequence(1));

        // Assert
        order.ShouldBe(["second", "first", "both"]);
        ledger.End.ShouldBe(mark);
        ledger.SideCount.ShouldBe(1);
        ledger.FirstTombstone.ShouldBe(long.MaxValue);
        ledger.RestoreMemory(default, new TransactionSequence(1));
        order.ShouldBe(["second", "first", "both", "kept", "both", "before"]);
    }

    [Fact(DisplayName = "Cohesion Test [Database.Transactions] - A refusal during rental leaves no partial record or pending charge")]
    public void Append_OversizedRental_ShouldReturnEveryUnpublishedChunk()
    {
        // Arrange
        var pool = new CountingPool();
        using var ledger = new UndoLedger(new UndoLedgerBudget(total: 2 * UndoLedger.ChunkSize) { Pool = pool });

        // Act
        var failure = Should.Throw<TransactionUndoLimitException>(() => ledger.Append(new UndoLedger.Entry(
            UndoLedger.Kind.IndexEntryCreated, 1, new Probe(), new byte[UndoLedger.ChunkSize])));

        // Assert
        failure.Limit.ShouldBe(2L * UndoLedger.ChunkSize);
        failure.ChargedBytes.ShouldBe((long)CountingPool.Capacity);
        pool.Returned.ShouldBe(1);
        pool.Live.ShouldBe(0);
        ledger.Bytes.ShouldBe(0L);
        ledger.Position.ShouldBe(0);
        ledger.AdapterCount.ShouldBe(0);
        ledger.Append(new(UndoLedger.Kind.Created, 2));
        ledger.Count.ShouldBe(1);
        ledger.Bytes.ShouldBe((long)CountingPool.Capacity);
    }

    private sealed class Probe : RecordVersionIndex
    {
        private readonly int _id;
        private readonly Action? _restore;
        internal Probe(int id = 0, Action? restore = null) { _id = id; _restore = restore; }
        internal List<ulong> Erased { get; } = [];
        internal int Restored { get; private set; }
        public override bool Equals(object? obj) => ReferenceEquals(this, obj) || _id != 0 && obj is Probe other && _id == other._id;
        public override int GetHashCode() => _id;

        protected internal override void OnStatementRolledBackCore() { Restored++; _restore?.Invoke(); }

        protected override ValueTask EraseCoreAsync(StorageTransaction transaction, ReadOnlyMemory<byte> key,
            ulong entryReference, TransactionSequence writer, CancellationToken cancellationToken)
        {
            Erased.Add(entryReference);
            return default;
        }

        protected override ValueTask ClearDeleterCoreAsync(StorageTransaction transaction, ReadOnlyMemory<byte> key,
            ulong entryReference, TransactionSequence writer, CancellationToken cancellationToken) => default;
    }
}

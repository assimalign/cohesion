using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;

using Shouldly;
using Xunit;

using Assimalign.Cohesion.Database.Storage;
using Assimalign.Cohesion.Database.Transactions.Internal;
using Assimalign.Cohesion.Database.Transactions.Tests.TestObjects;

namespace Assimalign.Cohesion.Database.Transactions.Tests;

/// <summary>
/// A list that a model keeps in the undo ledger: entries of adapters of one type, read back in order.
/// </summary>
[Collection("Undo substrate")]
public sealed class UndoLedgerListTests : IDisposable
{
    private const int memoryLimit = 8 * UndoLedger.ChunkSize;
    private readonly string _directory = Path.Combine(Path.GetTempPath(), "cohesion-undo-" + Guid.NewGuid().ToString("N"));
    private readonly StorageTempSpace _space;

    public UndoLedgerListTests()
    {
        _space = StorageTempSpace.Create(_directory, null, () => 0);
    }

    public void Dispose()
    {
        _space.Dispose();
        if (Directory.Exists(_directory)) { Directory.Delete(_directory, recursive: true); }
    }

    [Theory(DisplayName = "Cohesion Test [Database.Transactions] - Undo list: entries of one adapter type come back in order, from memory and from files, after truncations")]
    [InlineData(1, 0)]
    [InlineData(2, 0)]
    [InlineData(3, 254)]
    [InlineData(4, 300)]
    public void ReadCreated_RandomWork_ShouldReturnTheEntriesOfTheType(int seed, int others)
    {
        // Arrange: the other adapters can fill the table. Then every entry keeps its adapter aside, which
        // costs memory that no file takes.
        bool full = others >= byte.MaxValue - 1;
        var random = new Random(seed);
        using var ledger = new UndoLedger(full ? new UndoLedgerBudget() : new UndoLedgerBudget(_space, memory: memoryLimit));
        var names = Enumerable.Range(0, 3).Select(_ => new Name()).ToArray();
        for (int i = 0; i < others; i++) { ledger.Append(new(UndoLedger.Kind.IndexEntryCreated, 1, new Other(), new byte[] { 1 })); }
        var other = new Other();
        var bottom = ledger.End;
        var expected = new List<(Name Index, ulong Location, long Position)>();
        var marks = new List<UndoLedger.Mark>();
        var buffer = new (Name Index, ulong Location, long Position)[7];
        int spilled = 0, empty = 0;

        for (int round = 0; round < 80; round++)
        {
            // Act
            for (int i = random.Next(200); i > 0; i--)
            {
                if (random.Next(20) == 0) { marks.Add(ledger.End); }
                var name = names[random.Next(names.Length)];
                ulong location = (ulong)random.NextInt64(1, long.MaxValue);
                switch (random.Next(5))
                {
                    case 0: expected.Add((name, location, ledger.Position)); ledger.Append(new(UndoLedger.Kind.IndexEntryCreated, location, name)); break;
                    case 1: ledger.Append(new(UndoLedger.Kind.IndexEntryTombstoned, location, name)); break;
                    case 2: ledger.Append(new(UndoLedger.Kind.Created, location, OwnerId: 7)); break;
                    case 3 when random.Next(10) == 0: ledger.Append(new(UndoLedger.Kind.Memory, 0, name)); break;
                    default: ledger.Append(new(UndoLedger.Kind.IndexEntryCreated, location, other, new byte[random.Next(3000)])); break;
                }
            }
            if (random.Next(3) != 0)
            {
                int index = random.Next(8) == 0 ? 0 : random.Next(marks.Count);
                var mark = index == 0 ? bottom : marks[index];
                ledger.Truncate(mark);
                expected.RemoveAll(entry => entry.Position >= mark.Position);
                marks.RemoveRange(index, marks.Count - index);
            }
            if (ledger.SpilledBytes != 0) { spilled++; }
            if (expected.Count == 0) { empty++; }

            // Assert
            Read(0).ShouldBe(expected);
            int from = random.Next(expected.Count + 1);
            Read(from == expected.Count ? ledger.Position : expected[from].Position).ShouldBe(expected.Skip(from));
        }
        if (!full) { spilled.ShouldBeGreaterThan(20); }
        empty.ShouldBeGreaterThan(0);

        List<(Name, ulong, long)> Read(long position)
        {
            var found = new List<(Name, ulong, long)>();
            while (position < ledger.Position) { found.AddRange(buffer[..ledger.ReadCreated(ref position, buffer.AsSpan())]); }
            position.ShouldBe(ledger.Position);
            return found;
        }
    }

    [Fact(DisplayName = "Cohesion Test [Database.Transactions] - List keys survive later reads, spill and a shared adapter table")]
    public void ReadCreated_EncodedKeys_ShouldRemainOwnedAcrossReads()
    {
        using var ledger = new UndoLedger(new UndoLedgerBudget(_space, memory: memoryLimit));
        var name = new Name();
        var entries = new (Name Index, ulong Location, long Position)[1];
        var keys = new ReadOnlyMemory<byte>[1];
        var retained = new List<ReadOnlyMemory<byte>>();
        for (int i = 0; i < 300; i++)
        {
            ledger.Append(new(UndoLedger.Kind.IndexEntryCreated, (ulong)i + 1, name,
                i % 3 == 0 ? default : Enumerable.Repeat((byte)i, 8057).ToArray()));
        }
        ledger.SpilledBytes.ShouldBeGreaterThan(0);
        long position = 0;
        while (position < ledger.Position)
        {
            ledger.ReadCreated(ref position, entries.AsSpan(), keys).ShouldBe(1);
            retained.Add(keys[0]);
        }
        retained.Count.ShouldBe(300);
        for (int i = 0; i < retained.Count; i++)
        {
            retained[i].Span.SequenceEqual(i % 3 == 0 ? [] : Enumerable.Repeat((byte)i, 8057).ToArray()).ShouldBeTrue();
        }
    }

    [Fact(DisplayName = "Cohesion Test [Database.Transactions] - Undo list: one read stops after a stretch without an entry, because a rollback waits for it")]
    public void ReadCreated_LongStretchOfOthers_ShouldStopAndContinue()
    {
        // Arrange
        using var ledger = new UndoLedger(new UndoLedgerBudget(_space, memory: memoryLimit));
        var name = new Name();
        var other = new Other();
        ledger.Append(new(UndoLedger.Kind.IndexEntryCreated, 1, name));
        while (ledger.Position < 9 * 1024 * 1024) { ledger.Append(new(UndoLedger.Kind.IndexEntryCreated, 7, other, new byte[8000])); }
        long last = ledger.Position;
        ledger.Append(new(UndoLedger.Kind.IndexEntryCreated, 2, name));
        ledger.Append(new(UndoLedger.Kind.IndexEntryCreated, 7, other, new byte[8000]));
        var buffer = new (Name Index, ulong Location, long Position)[7];
        var reads = new List<(int Count, ulong Location)>();
        long position = 0, longest = 0;

        // Act
        while (position < ledger.Position)
        {
            long from = position;
            int count = ledger.ReadCreated(ref position, buffer.AsSpan());
            reads.Add((count, count == 0 ? 0 : buffer[0].Location));
            if (position < ledger.Position) { longest = Math.Max(longest, position - from); }
        }

        // Assert
        reads.ShouldBe(new (int, ulong)[] { (1, 1), (0, 0), (1, 2) });
        buffer[0].Position.ShouldBe(last);
        longest.ShouldBeLessThan(5 * 1024 * 1024);
    }

    [Fact(DisplayName = "Cohesion Test [Database.Transactions] - Undo list: a rollback waits for a read of the transaction's own writes, and a later read is refused")]
    public async Task ReadOwnWrites_RollbackMeanwhile_ShouldKeepTheEntriesUntilTheReadReturns()
    {
        // Arrange
        using var storage = new UndoTestStorage();
        await using var coordinator = new TransactionCoordinator(storage, storage.Log, storage.Records, null, _space, undoMemoryLimit: memoryLimit);
        var writer = await coordinator.BeginAsync(IsolationLevel.Snapshot);
        var store = coordinator.VersionStore;
        await coordinator.ApplyStatementAsync(writer, _ => { store.RecordIndexEntryCreated(writer.Sequence, new Name(), default, 5); return 0; });
        var reading = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        using var release = new ManualResetEventSlim();

        // Act
        var read = Task.Run(() => coordinator.ReadOwnWrites(writer, () =>
        {
            reading.SetResult();
            release.Wait(TimeSpan.FromSeconds(30)).ShouldBeTrue();
            long position = 0;
            return store.ReadIndexEntriesCreated(writer.Sequence, ref position, new (Name Index, ulong EntryReference, long Position)[1]);
        }));
        await reading.Task.WaitAsync(TimeSpan.FromSeconds(30));
        var rollback = coordinator.RollbackAsync(writer).AsTask();
        bool endedDuringTheRead = await Task.WhenAny(rollback, Task.Delay(200)) == rollback;
        release.Set();

        // Assert
        (await read.WaitAsync(TimeSpan.FromSeconds(30))).ShouldBe(1);
        endedDuringTheRead.ShouldBeFalse();
        await rollback.WaitAsync(TimeSpan.FromSeconds(30));
        Should.Throw<TransactionAbortedException>(() => coordinator.ReadOwnWrites(writer, () => 0));
        store.GetLedgerPosition(writer.Sequence).ShouldBe(0);
    }

    [Fact(DisplayName = "Cohesion Test [Database.Transactions] - Undo list: a read of the transaction's own writes checks its arguments and gives the admission back when it fails")]
    public async Task ReadOwnWrites_RefusedOrFailed_ShouldLeaveTheTransactionOpen()
    {
        // Arrange
        using var storage = new UndoTestStorage();
        using var otherStorage = new UndoTestStorage();
        await using var coordinator = new TransactionCoordinator(storage, storage.Log, storage.Records);
        await using var other = new TransactionCoordinator(otherStorage, otherStorage.Log, otherStorage.Records);
        var writer = await coordinator.BeginAsync(IsolationLevel.Snapshot);

        // Act and assert
        Should.Throw<ArgumentNullException>(() => coordinator.ReadOwnWrites(null!, () => 0));
        Should.Throw<ArgumentNullException>(() => coordinator.ReadOwnWrites<int>(writer, null!));
        Should.Throw<TransactionUndoException>(() => other.ReadOwnWrites(writer, () => 0)).Code.ShouldBe("CK04008");
        Should.Throw<OperationCanceledException>(() => coordinator.ReadOwnWrites(writer, () => 0, new CancellationToken(canceled: true)));
        Should.Throw<InvalidOperationException>(() => coordinator.ReadOwnWrites<int>(writer, () => throw new InvalidOperationException()));
        coordinator.ReadOwnWrites(writer, () => 3).ShouldBe(3);
        await coordinator.RollbackAsync(writer).AsTask().WaitAsync(TimeSpan.FromSeconds(30));
        writer.State.ShouldBe(TransactionState.RolledBack);
    }

    [Fact(DisplayName = "Cohesion Test [Database.Transactions] - Undo list: a failed statement and a savepoint rollback take their entries off, and the end takes all")]
    public async Task ReadIndexEntriesCreated_StatementsAndSavepoints_ShouldFollowTheTransaction()
    {
        // Arrange
        using var storage = new UndoTestStorage();
        await using var coordinator = new TransactionCoordinator(storage, storage.Log, storage.Records, null, _space, undoMemoryLimit: memoryLimit);
        var name = new Name();
        var writer = await coordinator.BeginAsync(IsolationLevel.Snapshot);
        var store = coordinator.VersionStore;

        // Act and assert
        store.GetLedgerPosition(writer.Sequence).ShouldBe(0);
        Read(0).ShouldBeEmpty();
        await AddAsync(1, 2);
        long second = store.GetLedgerPosition(writer.Sequence);
        var point = await coordinator.CreateSavepointAsync(writer);
        await AddAsync(3);
        await Should.ThrowAsync<InvalidOperationException>(async () => await AddAsync(4, 0));
        Read(0).ShouldBe(new ulong[] { 1, 2, 3 });
        Read(second).ShouldBe(new ulong[] { 3 });
        await coordinator.RollbackToSavepointAsync(writer, point);
        store.GetLedgerPosition(writer.Sequence).ShouldBe(second);
        await AddAsync(5);
        Read(0).ShouldBe(new ulong[] { 1, 2, 5 });
        Should.Throw<ArgumentOutOfRangeException>(() => Read(-1));
        await coordinator.RollbackAsync(writer);
        Read(0).ShouldBeEmpty();
        store.GetLedgerPosition(writer.Sequence).ShouldBe(0);

        async Task AddAsync(params ulong[] locations) => await coordinator.ApplyStatementAsync(writer, _ =>
        {
            foreach (ulong location in locations)
            {
                if (location == 0) { throw new InvalidOperationException(); }
                store.RecordIndexEntryCreated(writer.Sequence, name, new byte[] { (byte)location }, location);
            }
            return 0;
        });

        List<ulong> Read(long position)
        {
            var found = new List<ulong>();
            var buffer = new (Name Index, ulong Location, long Position)[2];
            store.ReadIndexEntriesCreated(writer.Sequence, ref position, buffer.AsSpan()[..0]).ShouldBe(0);
            while (position < store.GetLedgerPosition(writer.Sequence))
            {
                var keys = new ReadOnlyMemory<byte>[buffer.Length];
                int count = store.ReadIndexEntriesCreated(writer.Sequence, ref position, buffer.AsSpan(), keys);
                for (int i = 0; i < count; i++)
                {
                    keys[i].ToArray().ShouldBe(new byte[] { (byte)buffer[i].Location });
                    found.Add(buffer[i].Location);
                }
            }
            return found;
        }
    }

    private abstract class Adapter : RecordVersionIndex
    {
        protected override ValueTask EraseCoreAsync(StorageTransaction transaction, ReadOnlyMemory<byte> key,
            ulong entryReference, TransactionSequence writer, CancellationToken cancellationToken) => default;
        protected override ValueTask ClearDeleterCoreAsync(StorageTransaction transaction, ReadOnlyMemory<byte> key,
            ulong entryReference, TransactionSequence writer, CancellationToken cancellationToken) => default;
    }

    private sealed class Name : Adapter;

    private sealed class Other : Adapter;
}

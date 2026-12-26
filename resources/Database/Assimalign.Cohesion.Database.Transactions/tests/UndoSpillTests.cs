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
/// The undo ledger past its memory limit: its oldest chunks are in temporary files, and every
/// operation has the effect it has in memory (#2167).
/// </summary>
[Collection("Undo substrate")]
public sealed class UndoSpillTests : IDisposable
{
    private const int memoryLimit = 8 * UndoLedger.ChunkSize;
    private const int spillSize = 4 * UndoLedger.ChunkSize;
    private readonly string _directory = Path.Combine(Path.GetTempPath(), "cohesion-undo-" + Guid.NewGuid().ToString("N"));
    private readonly StorageTempSpace _space;
    private long _floor;

    public UndoSpillTests()
    {
        _space = StorageTempSpace.Create(_directory, null, () => Volatile.Read(ref _floor));
    }

    public void Dispose()
    {
        _space.Dispose();
        if (Directory.Exists(_directory)) { Directory.Delete(_directory, recursive: true); }
    }

    [Theory(DisplayName = "Cohesion Test [Database.Transactions] - Undo spill: random appends, truncations and walks equal a ledger in memory")]
    [InlineData(1)]
    [InlineData(2)]
    [InlineData(3)]
    [InlineData(4)]
    public void Append_RandomWork_ShouldEqualResidentTwin(int seed)
    {
        // Arrange
        var random = new Random(seed);
        var pool = new CountingPool();
        using var ledger = new UndoLedger(new UndoLedgerBudget(_space, memory: memoryLimit) { Pool = pool });
        using var twin = new UndoLedger(new UndoLedgerBudget());
        var adapters = Enumerable.Range(0, 3).Select(_ => new Adapter()).ToArray();
        var marks = new List<UndoLedger.Mark>();
        int spilled = 0, truncatedIntoFile = 0, deleted = 0;

        for (int round = 0; round < 60; round++)
        {
            // Act: grow, note boundaries on both sides of the border, and cut back to one of them.
            for (int i = random.Next(400); i > 0; i--)
            {
                if (random.Next(20) == 0) { marks.Add(ledger.End); }
                var entry = Next();
                ledger.Append(entry);
                twin.Append(entry);
                ledger.Bytes.ShouldBeLessThanOrEqualTo(memoryLimit);
            }
            if (marks.Count != 0 && random.Next(3) != 0)
            {
                int index = random.Next(3) == 0 ? random.Next(Math.Min(4, marks.Count)) : marks.Count - 1 - random.Next(Math.Min(20, marks.Count));
                var mark = marks[index];
                marks.RemoveRange(index, marks.Count - index);
                long before = ledger.SpilledBytes;
                ledger.Truncate(mark);
                twin.Truncate(mark);
                if (ledger.SpilledBytes != 0 && ledger.Bytes == ledger.SideCount * (long)UndoLedger.SideCharge) { truncatedIntoFile++; }
                if (ledger.SpilledBytes < before) { deleted++; }
            }
            if (ledger.SpilledBytes != 0) { spilled++; }

            // Assert
            ledger.End.ShouldBe(twin.End);
            ledger.FirstTombstone.ShouldBe(twin.FirstTombstone);
            ledger.SideCount.ShouldBe(twin.SideCount);
            ledger.AdapterCount.ShouldBe(twin.AdapterCount);
            // Besides its chunks a ledger borrows the two buffers of its reads.
            int chunks = (int)((ledger.Bytes - ledger.SideCount * (long)UndoLedger.SideCharge) / CountingPool.Capacity);
            pool.Live.ShouldBeInRange(chunks, chunks + 2);
            for (var end = ledger.End; end.Position != 0;)
            {
                end = ledger.Previous(end);
                twin.Previous(new(twin.Next(end.Position), end.Count + 1)).ShouldBe(end);
                ShouldEqual(ledger.Read(end.Position), twin.Read(end.Position));
            }
            for (long start = 0; start < ledger.Position; start = ledger.Next(start))
            {
                ledger.Next(start).ShouldBe(twin.Next(start));
                ledger.KindAt(start).ShouldBe(twin.KindAt(start));
            }
        }
        spilled.ShouldBeGreaterThan(20);
        truncatedIntoFile.ShouldBeGreaterThan(0);
        deleted.ShouldBeGreaterThan(0);
        ledger.Dispose();
        pool.Live.ShouldBe(0);
        Files().ShouldBe(0);

        UndoLedger.Entry Next()
        {
            ulong location = (ulong)random.NextInt64(), owner = (ulong)random.NextInt64(long.MinValue, long.MaxValue);
            var key = new byte[random.Next(12) == 0 ? random.Next(3 * UndoLedger.ChunkSize) : random.Next(600)];
            random.NextBytes(key);
            return random.Next(12) switch
            {
                < 3 => new(UndoLedger.Kind.Created, location, OwnerId: owner),
                < 6 => new(UndoLedger.Kind.Tombstoned, location, OwnerId: owner),
                < 9 => new(UndoLedger.Kind.IndexEntryCreated, location, adapters[random.Next(3)], key),
                < 11 => new(UndoLedger.Kind.IndexEntryTombstoned, location, adapters[random.Next(3)], key),
                _ => new(UndoLedger.Kind.Memory, 0, new Adapter()),
            };
        }

        static void ShouldEqual(UndoLedger.Entry actual, UndoLedger.Entry expected)
        {
            (actual with { Key = default }).ShouldBe(expected with { Key = default });
            actual.Key.Span.SequenceEqual(expected.Key.Span).ShouldBeTrue();
        }
    }

    [Fact(DisplayName = "Cohesion Test [Database.Transactions] - Undo spill: the memory limit starts the first file and every file holds half of it")]
    public void Append_PastMemoryLimit_ShouldWriteHalfTheMemoryAtOnce()
    {
        // Arrange
        using var ledger = new UndoLedger(new UndoLedgerBudget(_space, memory: memoryLimit));

        // Act and assert: 17-byte rows fill the memory without a file or a directory.
        Fill(ledger, memoryLimit);
        ledger.SpilledBytes.ShouldBe(0L);
        Directory.Exists(_directory).ShouldBeFalse();

        for (int files = 1; files <= 5; files++)
        {
            Fill(ledger, memoryLimit + files * spillSize);
            Files().ShouldBe(files);
            ledger.Bytes.ShouldBe(memoryLimit);
            ledger.SpilledBytes.ShouldBeInRange(files * spillSize, files * spillSize * 12L / 10);
        }
        ledger.Truncate(new(spillSize + 17, (spillSize + 17) / 17));
        Files().ShouldBe(2);
        ledger.Bytes.ShouldBe(0L);
        ledger.Truncate(default);
        Files().ShouldBe(0);
        ledger.SpilledBytes.ShouldBe(0L);
    }

    [Fact(DisplayName = "Cohesion Test [Database.Transactions] - Undo spill: callbacks that fill the memory refuse before the files become small")]
    public void Append_SideObjectsFillMemory_ShouldRefuseWithoutTinyFiles()
    {
        // Arrange
        const int memory = 32 * UndoLedger.ChunkSize;
        using var ledger = new UndoLedger(new UndoLedgerBudget(_space, memory: memory));

        // Act: each callback object is resident, and its record is small.
        int count = 0;
        var failure = Should.Throw<TransactionUndoLimitException>(() =>
        {
            for (; ; count++) { ledger.Append(new(UndoLedger.Kind.Memory, 0, new Adapter())); }
        });

        // Assert
        count.ShouldBeGreaterThan(memory / UndoLedger.SideCharge * 8 / 10);
        failure.Limit.ShouldBe(memory);
        // One full chunk could leave the memory. A file holds at least an eighth of the limit.
        ledger.Position.ShouldBeGreaterThan(UndoLedger.ChunkSize);
        Files().ShouldBe(0);
        ledger.Count.ShouldBe(count);
    }

    [Theory(DisplayName = "Cohesion Test [Database.Transactions] - Undo spill: a transaction past the memory limit ends as one in memory does and leaves no file")]
    [InlineData(true)]
    [InlineData(false)]
    public async Task ApplyStatementAsync_ManyTimesTheMemory_ShouldCommitOrRollBackExactly(bool commit)
    {
        // Arrange
        using var storage = new UndoTestStorage();
        await using var coordinator = Create(storage);
        var seeded = await coordinator.BeginAsync(IsolationLevel.Snapshot);
        var kept = new List<ulong>();
        for (int i = 0; i < 20; i++) { kept.Add(await InsertAsync(coordinator, storage, seeded, 1)); }
        await coordinator.CommitAsync(seeded);
        var writer = await coordinator.BeginAsync(IsolationLevel.Snapshot);

        // Act: several times the memory, with deletes in the first file and at the end.
        for (int i = 0; i < 10; i++) { await TombstoneAsync(coordinator, storage, writer, kept[i]); }
        await FillAsync(coordinator, storage, writer, 5 * memoryLimit);
        for (int i = 10; i < 20; i++) { await TombstoneAsync(coordinator, storage, writer, kept[i]); }
        Files().ShouldBeGreaterThan(5);
        long tracked = coordinator.VersionStore.TrackedVersionCount;
        if (commit) { await coordinator.CommitAsync(writer); }
        else { await coordinator.RollbackAsync(writer); }

        // Assert
        Files().ShouldBe(0);
        coordinator.VersionStore.TrackedVersionCount.ShouldBe(commit ? 20 : 0);
        coordinator.RunVersionPurgePass(CancellationToken.None);
        Values(storage).ShouldBe(Enumerable.Repeat(commit ? (byte)9 : (byte)1, commit ? (int)tracked - 20 : 20));
    }

    [Theory(DisplayName = "Cohesion Test [Database.Transactions] - Undo spill: savepoints on both sides of the border restore exactly")]
    [InlineData(11)]
    [InlineData(12)]
    [InlineData(13)]
    public async Task RollbackToSavepointAsync_RandomSavepoints_ShouldEqualTwinThatNeverRanTheWork(int seed)
    {
        // Arrange
        using var storage = new UndoTestStorage();
        await using var coordinator = Create(storage);
        var random = new Random(seed);
        var seeded = await coordinator.BeginAsync(IsolationLevel.Snapshot);
        var live = new List<ulong>();
        for (int i = 0; i < 300; i++) { live.Add(await InsertAsync(coordinator, storage, seeded, (byte)random.Next(200))); }
        await coordinator.CommitAsync(seeded);
        var writer = await coordinator.BeginAsync(IsolationLevel.Snapshot);
        var points = new List<(TransactionSavepoint Point, byte[] Values, ulong[] Live, long Position)>();
        int inFile = 0, inMemory = 0;

        // Act
        for (int step = 0; step < 1500; step++)
        {
            int choice = random.Next(100);
            if (choice < 4)
            {
                points.Add((await coordinator.CreateSavepointAsync(writer), Undeleted(storage), [.. live], coordinator.VersionStore.SpilledLedgerBytes(writer.Sequence)));
            }
            else if (choice < 6 && points.Count != 0)
            {
                int index = Math.Max(0, points.Count - 1 - random.Next(3));
                var target = points[index];
                if (coordinator.VersionStore.SpilledLedgerBytes(writer.Sequence) > target.Position) { inFile++; }
                else { inMemory++; }
                await coordinator.RollbackToSavepointAsync(writer, target.Point);
                points.RemoveRange(index + 1, points.Count - index - 1);
                live = [.. target.Live];

                // Assert
                Undeleted(storage).ShouldBe(target.Values);
            }
            else if (choice < 35 && live.Count != 0)
            {
                int index = random.Next(live.Count);
                await TombstoneAsync(coordinator, storage, writer, live[index]);
                live.RemoveAt(index);
            }
            else { live.Add(await InsertAsync(coordinator, storage, writer, (byte)random.Next(200), new byte[random.Next(3000)])); }
        }
        inFile.ShouldBeGreaterThan(3);
        inMemory.ShouldBeGreaterThan(3);
        byte[] expected = Undeleted(storage);
        await coordinator.CommitAsync(writer);
        coordinator.RunVersionPurgePass(CancellationToken.None);
        Values(storage).ShouldBe(expected);
        Files().ShouldBe(0);
    }

    [Theory(DisplayName = "Cohesion Test [Database.Transactions] - Undo spill: a refused write fails one statement and leaves the transaction usable")]
    [InlineData(true)]
    [InlineData(false)]
    public async Task ApplyStatementAsync_WriteRefused_ShouldRollBackTheStatementAlone(bool fault)
    {
        // Arrange
        using var storage = new UndoTestStorage();
        await using var coordinator = Create(storage);
        var writer = await coordinator.BeginAsync(IsolationLevel.Snapshot);
        ulong first = await InsertAsync(coordinator, storage, writer, 1);
        await FillAsync(coordinator, storage, writer, memoryLimit - UndoLedger.ChunkSize);
        byte[] before = Values(storage);
        long bytes = coordinator.VersionStore.LedgerBytes(writer.Sequence), count = coordinator.VersionStore.TrackedVersionCount;

        // Act: the second chunk of the file fails, or the free-space floor refuses the first.
        int writes = 0;
        if (fault) { coordinator.VersionStore.LedgerBudget.BeforeSpillWrite = () => { if (++writes == 2) { throw Failure(); } }; }
        else { Volatile.Write(ref _floor, long.MaxValue); }
        var failure = await Should.ThrowAsync<TransactionUndoLimitException>(async () => await FillAsync(coordinator, storage, writer, memoryLimit, oneStatement: true));

        // Assert
        var cause = failure.Data[nameof(StorageTempException)].ShouldBeOfType<StorageTempException>();
        failure.Message.ShouldContain(cause.Message);
        failure.ChargedBytes.ShouldBeGreaterThanOrEqualTo(bytes);
        Files().ShouldBe(0);
        writer.State.ShouldBe(TransactionState.Active);
        Values(storage).ShouldBe(before);
        coordinator.VersionStore.LedgerBytes(writer.Sequence).ShouldBe(bytes);
        coordinator.VersionStore.TrackedVersionCount.ShouldBe((int)count);

        coordinator.VersionStore.LedgerBudget.BeforeSpillWrite = null;
        Volatile.Write(ref _floor, 0);
        await FillAsync(coordinator, storage, writer, 2 * memoryLimit, oneStatement: true);
        await TombstoneAsync(coordinator, storage, writer, first);
        Files().ShouldBeGreaterThan(0);
        await coordinator.RollbackAsync(writer);
        Values(storage).ShouldBeEmpty();
        Files().ShouldBe(0);
    }

    [Fact(DisplayName = "Cohesion Test [Database.Transactions] - Undo spill: a failed read of the shared chunk fails one statement and leaves the transaction usable")]
    public async Task ApplyStatementAsync_TailReadFails_ShouldRollBackTheStatementAlone()
    {
        // Arrange: a statement fails after its start moved to a file, so the next record continues a spilled chunk.
        using var storage = new UndoTestStorage();
        await using var coordinator = Create(storage);
        var writer = await coordinator.BeginAsync(IsolationLevel.Snapshot);
        await FillAsync(coordinator, storage, writer, UndoLedger.ChunkSize + 5000);
        var point = await coordinator.CreateSavepointAsync(writer);
        byte[] before = Values(storage);
        await Should.ThrowAsync<InvalidOperationException>(async () =>
            await FillAsync(coordinator, storage, writer, 2 * memoryLimit, oneStatement: true, fail: true));
        Values(storage).ShouldBe(before);
        coordinator.VersionStore.LedgerBytes(writer.Sequence).ShouldBe(0L);
        coordinator.VersionStore.SpilledLedgerBytes(writer.Sequence).ShouldBeGreaterThan(0L);

        // Act
        coordinator.VersionStore.LedgerBudget.BeforeSpillRead = () => throw Failure();
        var failure = await Should.ThrowAsync<TransactionUndoLimitException>(async () => await InsertAsync(coordinator, storage, writer, 5));

        // Assert
        failure.Data[nameof(StorageTempException)].ShouldBeOfType<StorageTempException>();
        Values(storage).ShouldBe(before);
        writer.PartialUndoPending.ShouldBeFalse();
        coordinator.VersionStore.LedgerBudget.BeforeSpillRead = null;
        await InsertAsync(coordinator, storage, writer, 5);
        coordinator.VersionStore.LedgerBytes(writer.Sequence).ShouldBe((long)UndoLedger.ChunkSize);
        await coordinator.RollbackToSavepointAsync(writer, point);
        Values(storage).ShouldBe(before);
        await coordinator.CommitAsync(writer);
        Values(storage).ShouldBe(before);
    }

    [Theory(DisplayName = "Cohesion Test [Database.Transactions] - Undo spill: the before-images in the files restore model memory after a failed statement and a savepoint rollback")]
    [InlineData(null)]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ApplyStatementAsync_BeforeImagesInFiles_ShouldRestoreModelMemory(bool? abortAfterFailedRead)
    {
        // Arrange: each change of a cell records the value it replaces, newest last.
        using var storage = new UndoTestStorage();
        await using var coordinator = Create(storage);
        var random = new Random(21);
        var cells = new Cells(40);
        var writer = await coordinator.BeginAsync(IsolationLevel.Snapshot);
        var point = await coordinator.CreateSavepointAsync(writer);
        await ChangeAsync(3 * memoryLimit);
        byte[] before = [.. cells.Values];
        long spilled = coordinator.VersionStore.SpilledLedgerBytes(writer.Sequence);

        // Act: a statement of several times the memory fails, with or without a failed read of its files.
        int reads = 0;
        if (abortAfterFailedRead is not null)
        { coordinator.VersionStore.LedgerBudget.BeforeSpillRead = () => { if (++reads == 5) { throw Failure(); } }; }
        (await Record.ExceptionAsync(() => ChangeAsync(4 * memoryLimit, fail: true))).ShouldNotBeNull();

        // Assert
        writer.PartialUndoPending.ShouldBe(abortAfterFailedRead is not null);
        if (abortAfterFailedRead is null)
        {
            cells.Values.ShouldBe(before);
            coordinator.VersionStore.SpilledLedgerBytes(writer.Sequence).ShouldBeInRange(spilled, spilled + memoryLimit * 5L / 4);
            await ChangeAsync(memoryLimit);
        }
        else { (await Should.ThrowAsync<TransactionUndoException>(() => ChangeAsync(1000))).Code.ShouldBe("CK04009"); }
        if (abortAfterFailedRead == true) { await coordinator.RollbackAsync(writer); }
        else
        {
            await coordinator.RollbackToSavepointAsync(writer, point);
            writer.PartialUndoPending.ShouldBeFalse();
            await coordinator.CommitAsync(writer);
        }
        cells.Values.ShouldAllBe(value => value == 0);
        Files().ShouldBe(0);

        async Task ChangeAsync(int bytes, bool fail = false) => await coordinator.ApplyStatementAsync(writer, _ =>
        {
            for (int left = bytes; left > 0; left -= 1000)
            {
                int cell = random.Next(cells.Values.Length);
                var key = new byte[1000];
                key[0] = cells.Values[cell];
                coordinator.VersionStore.RecordIndexEntryCreated(writer.Sequence, cells, key, (ulong)cell);
                cells.Values[cell] = (byte)random.Next(1, 256);
            }
            return fail ? throw new InvalidOperationException() : 0;
        });
    }

    [Fact(DisplayName = "Cohesion Test [Database.Transactions] - Undo spill: an adapter that finds the adapter table full restores its before-images too")]
    public void RestoreMemory_AdapterBeyondTheTable_ShouldRestoreItsEntries()
    {
        // Arrange
        using var ledger = new UndoLedger(new UndoLedgerBudget());
        for (int i = 0; i < 255; i++) { ledger.Append(new(UndoLedger.Kind.IndexEntryCreated, 1, new Adapter(), new byte[] { 1 })); }
        var mark = ledger.End;
        var cells = new Cells(2);
        foreach (byte value in new byte[] { 7, 8, 9 })
        {
            ledger.Append(new(UndoLedger.Kind.IndexEntryCreated, 1, cells, new[] { cells.Values[1] }));
            cells.Values[1] = value;
        }

        // Act
        ledger.RestoreMemory(mark, new TransactionSequence(1));

        // Assert
        ledger.SideCount.ShouldBe(3);
        cells.Values.ShouldBe(new byte[] { 0, 0 });
    }

    [Fact(DisplayName = "Cohesion Test [Database.Transactions] - Undo spill: a failed read defers a rollback and the retry finishes it")]
    public async Task RollbackAsync_ReadFails_ShouldKeepTheWriterUntilTheRetry()
    {
        // Arrange
        using var storage = new UndoTestStorage();
        await using var coordinator = Create(storage);
        var seeded = await coordinator.BeginAsync(IsolationLevel.Snapshot);
        ulong old = await InsertAsync(coordinator, storage, seeded, 1);
        await coordinator.CommitAsync(seeded);
        var writer = await coordinator.BeginAsync(IsolationLevel.Snapshot);
        await TombstoneAsync(coordinator, storage, writer, old);
        await FillAsync(coordinator, storage, writer, 3 * memoryLimit);

        // Act: the undo reaches the files after some brackets committed, and fails in each of two attempts.
        int reads = 0;
        coordinator.VersionStore.LedgerBudget.BeforeSpillRead = () => { if (++reads % 3 == 0) { throw Failure(); } };
        await coordinator.RollbackAsync(writer);
        coordinator.Manager.IsUndoDeferred(writer.Sequence.Value).ShouldBeTrue();
        await Record.ExceptionAsync(() => coordinator.Manager.RetryDeferredUndoAsync(CancellationToken.None).AsTask());

        // Assert: nobody sees the writer's work or loses the old row while the undo waits.
        coordinator.Manager.IsUndoDeferred(writer.Sequence.Value).ShouldBeTrue();
        var reader = await coordinator.BeginAsync(IsolationLevel.Snapshot);
        (await coordinator.VersionStore.GetVisibleVersionAsync(0, old, reader.Snapshot)).HasValue.ShouldBeTrue();
        Files().ShouldBeGreaterThan(0);

        coordinator.VersionStore.LedgerBudget.BeforeSpillRead = null;
        await coordinator.Manager.RetryDeferredUndoAsync(CancellationToken.None);
        coordinator.Manager.IsUndoDeferred(writer.Sequence.Value).ShouldBeFalse();
        Values(storage).ShouldBe([1]);
        RecordVersionStamp.ReadStamps(storage.Read(old).Span).Deleter.ShouldBe(TransactionSequence.None);
        Files().ShouldBe(0);
        await coordinator.CommitAsync(reader);
    }

    [Theory(DisplayName = "Cohesion Test [Database.Transactions] - Undo spill: a failed read keeps a savepoint rollback pending until a retry or a whole rollback")]
    [InlineData(false)]
    [InlineData(true)]
    public async Task RollbackToSavepointAsync_ReadFails_ShouldStayPending(bool abort)
    {
        // Arrange
        using var storage = new UndoTestStorage();
        await using var coordinator = Create(storage);
        var writer = await coordinator.BeginAsync(IsolationLevel.Snapshot);
        await InsertAsync(coordinator, storage, writer, 1);
        var point = await coordinator.CreateSavepointAsync(writer);
        await FillAsync(coordinator, storage, writer, 3 * memoryLimit);

        // Act
        int reads = 0;
        coordinator.VersionStore.LedgerBudget.BeforeSpillRead = () => { if (++reads == 5) { throw Failure(); } };
        await Should.ThrowAsync<StorageTempException>(async () => await coordinator.RollbackToSavepointAsync(writer, point));

        // Assert
        writer.PartialUndoPending.ShouldBeTrue();
        (await Should.ThrowAsync<TransactionUndoException>(async () => await coordinator.CommitAsync(writer))).Code.ShouldBe("CK04009");
        (await Should.ThrowAsync<TransactionUndoException>(async () => await InsertAsync(coordinator, storage, writer, 2))).Code.ShouldBe("CK04009");
        if (abort) { await coordinator.RollbackAsync(writer); }
        else
        {
            await coordinator.RollbackToSavepointAsync(writer, point);
            writer.PartialUndoPending.ShouldBeFalse();
            await coordinator.CommitAsync(writer);
        }
        Values(storage).ShouldBe(abort ? [] : [1]);
        Files().ShouldBe(0);
    }

    [Theory(DisplayName = "Cohesion Test [Database.Transactions] - Undo spill: a read that fails or meets a closed engine after the commit keeps the commit, and the next open reclaims the versions")]
    [InlineData(false)]
    [InlineData(true)]
    public async Task CommitAsync_ReadFails_ShouldStayCommittedAndReclaimAtTheNextOpen(bool closed)
    {
        // Arrange
        using var storage = new UndoTestStorage();
        await using var coordinator = Create(storage);
        var seeded = await coordinator.BeginAsync(IsolationLevel.Snapshot);
        var old = new List<ulong>();
        for (int i = 0; i < 200; i++) { old.Add(await InsertAsync(coordinator, storage, seeded, 1)); }
        await coordinator.CommitAsync(seeded);
        var writer = await coordinator.BeginAsync(IsolationLevel.Snapshot);
        for (int i = 0; i < 100; i++) { await TombstoneAsync(coordinator, storage, writer, old[i]); }
        await FillAsync(coordinator, storage, writer, 2 * memoryLimit);
        for (int i = 100; i < 200; i++) { await TombstoneAsync(coordinator, storage, writer, old[i]); }
        int created = coordinator.VersionStore.TrackedVersionCount - 200;

        // Act: the first chunk with tombstones is read, the next one fails. Tombstones are kept 64 at a time.
        int reads = 0;
        coordinator.VersionStore.LedgerBudget.BeforeSpillRead = () =>
        {
            if (++reads != 2) { return; }
            if (!closed) { throw Failure(); }
            _space.Dispose();
        };
        await coordinator.CommitAsync(writer);

        // Assert
        writer.State.ShouldBe(TransactionState.Committed);
        coordinator.VersionStore.TrackedVersionCount.ShouldBe(64);
        Files().ShouldBe(0);
        coordinator.RunVersionPurgePass(CancellationToken.None);
        Values(storage).Count(value => value == 1).ShouldBe(200 - 64);
        storage.FlushDurable();
        using var reopened = new UndoTestStorage(image: storage.Capture());
        await using var recovered = new TransactionCoordinator(reopened, reopened.Log, reopened.Records);
        recovered.AnalyzeAndScrub();
        recovered.CompleteRecovery();
        recovered.RunVersionPurgePass(CancellationToken.None);
        Values(reopened).ShouldBe(Enumerable.Repeat((byte)9, created));
    }

    [Fact(DisplayName = "Cohesion Test [Database.Transactions] - Undo spill: undo to a savepoint keeps every deletion from before it")]
    public async Task RollbackToSavepointAsync_RepeatedTombstonesInFiles_ShouldPreserveEarlierDeletions()
    {
        // Arrange: the same versions are deleted again after the savepoint, all of them in files.
        using var storage = new UndoTestStorage();
        await using var coordinator = Create(storage);
        var writer = await coordinator.BeginAsync(IsolationLevel.Snapshot);
        var index = new UndoTestStorage.Index(storage);
        var rows = new List<ulong>();
        for (int i = 0; i < 100; i++) { rows.Add(await InsertAsync(coordinator, storage, writer, 1)); }
        for (int i = 0; i < 50; i++) { await TombstoneAsync(coordinator, storage, writer, rows[i], i % 2 == 0 ? index : null); }
        await FillAsync(coordinator, storage, writer, 2 * memoryLimit);
        var point = await coordinator.CreateSavepointAsync(writer);
        for (int i = 0; i < 100; i++) { await TombstoneAsync(coordinator, storage, writer, rows[i], i % 2 == 0 ? index : null); }
        await FillAsync(coordinator, storage, writer, 4 * memoryLimit);

        // Act
        await coordinator.RollbackToSavepointAsync(writer, point);

        // Assert
        for (int i = 0; i < 100; i++)
        {
            RecordVersionStamp.ReadStamps(storage.Read(rows[i]).Span).Deleter.ShouldBe(i < 50 ? writer.Sequence : TransactionSequence.None);
        }
        await coordinator.RollbackAsync(writer);
        Values(storage).ShouldBeEmpty();
    }

    [Fact(DisplayName = "Cohesion Test [Database.Transactions] - Undo spill: closing the coordinator with an open transaction deletes its files")]
    public async Task DisposeAsync_OpenTransaction_ShouldDeleteFiles()
    {
        // Arrange
        using var storage = new UndoTestStorage();
        var coordinator = Create(storage);
        var writer = await coordinator.BeginAsync(IsolationLevel.Snapshot);
        await FillAsync(coordinator, storage, writer, 3 * memoryLimit);
        Files().ShouldBeGreaterThan(0);

        // Act
        await coordinator.DisposeAsync();

        // Assert
        Files().ShouldBe(0);
    }

    [Fact(DisplayName = "Cohesion Test [Database.Transactions] - Undo spill: the total limit counts the bytes in the files")]
    public async Task ApplyStatementAsync_TotalLimit_ShouldRefuseWithFilesPresent()
    {
        // Arrange
        using var storage = new UndoTestStorage();
        await using var coordinator = new TransactionCoordinator(storage, storage.Log, storage.Records, null, _space, 3L * memoryLimit, memoryLimit);
        var writer = await coordinator.BeginAsync(IsolationLevel.Snapshot);

        // Act
        var failure = await Should.ThrowAsync<TransactionUndoLimitException>(async () => await FillAsync(coordinator, storage, writer, 4 * memoryLimit));

        // Assert
        failure.InnerException.ShouldBeNull();
        failure.Limit.ShouldBe(3L * memoryLimit);
        failure.ChargedBytes.ShouldBeInRange(3L * memoryLimit - 2 * UndoLedger.ChunkSize, 3L * memoryLimit);
        Files().ShouldBeGreaterThan(2);
        await coordinator.CommitAsync(writer);
        Files().ShouldBe(0);
    }

    [Theory(DisplayName = "Cohesion Test [Database.Transactions] - Undo spill: without a temporary space the limit follows the memory and stays between 64 MiB and 10 GiB")]
    [InlineData(null)]
    [InlineData(1000L)]
    public void Budget_NoSpace_ShouldKeepTheWholeLedgerInMemory(long? total)
    {
        // Arrange
        long expected = total ?? Math.Clamp(GC.GetGCMemoryInfo().TotalAvailableMemoryBytes / 4, 64L * 1024 * 1024, 10L * 1024 * 1024 * 1024);

        // Act
        var budget = new UndoLedgerBudget(null, total, memory: 5);

        // Assert
        budget.Total.ShouldBe(expected);
        budget.Memory.ShouldBe(expected);
        new UndoLedgerBudget(_space).Memory.ShouldBe(64L * 1024 * 1024);
        new UndoLedgerBudget(_space).Total.ShouldBe(long.MaxValue);
    }

    private int Files() => Directory.Exists(_directory) ? Directory.GetFiles(_directory, "*.ctmp").Length : 0;

    private TransactionCoordinator Create(UndoTestStorage storage)
        => new(storage, storage.Log, storage.Records, null, _space, undoMemoryLimit: memoryLimit);

    private static void Fill(UndoLedger ledger, long size)
    {
        while (ledger.Position + 17 <= size) { ledger.Append(new(UndoLedger.Kind.Created, 1)); }
    }

    // A coded failure as a temporary file reports it.
    private static StorageTempException Failure()
    {
        string path = Path.Combine(Path.GetTempPath(), "cohesion-undo-" + Guid.NewGuid().ToString("N"));
        try
        {
            using var space = StorageTempSpace.Create(path, 0, () => 0);
            using var statement = space.CreateStatement(0);
            return Should.Throw<StorageTempException>(() => statement.CreateRun().Append(new byte[10000]));
        }
        finally { if (Directory.Exists(path)) { Directory.Delete(path, recursive: true); } }
    }

    // Rows with index entries until the undo has grown by a number of bytes.
    private static async Task FillAsync(TransactionCoordinator coordinator, UndoTestStorage storage, TransactionContext writer,
        int bytes, bool oneStatement = false, bool fail = false)
    {
        var index = new UndoTestStorage.Index(storage);
        var key = new byte[1000];
        int count = bytes / (key.Length + 18);
        for (int i = 0; i < count; i += oneStatement ? count : 1)
        {
            await coordinator.ApplyStatementAsync(writer, bracket =>
            {
                for (int j = 0; j < (oneStatement ? count : 1); j++)
                {
                    var location = storage.Insert(bracket, Stamped(writer.Sequence, 9));
                    coordinator.VersionStore.RecordIndexEntryCreated(writer.Sequence, index, key, UndoTestStorage.Pack(location.PageId, location.SlotIndex));
                }
                return fail ? throw new InvalidOperationException() : 0;
            });
        }
    }

    private static ValueTask<ulong> InsertAsync(TransactionCoordinator coordinator, UndoTestStorage storage, TransactionContext writer,
        byte value, byte[]? key = null)
        => coordinator.ApplyStatementAsync(writer, bracket =>
        {
            var location = storage.Insert(bracket, Stamped(writer.Sequence, value));
            ulong packed = UndoTestStorage.Pack(location.PageId, location.SlotIndex);
            if (key is null) { coordinator.VersionStore.RecordCreated(writer.Sequence, location.PageId, location.SlotIndex); }
            else { coordinator.VersionStore.RecordIndexEntryCreated(writer.Sequence, new UndoTestStorage.Index(storage), key, packed); }
            return packed;
        });

    private static async Task TombstoneAsync(TransactionCoordinator coordinator, UndoTestStorage storage, TransactionContext writer,
        ulong location, UndoTestStorage.Index? index = null)
        => await coordinator.ApplyStatementAsync(writer, bracket =>
        {
            storage.Update(bracket, location, RecordVersionStamp.WithDeleter(storage.Read(location).Span, writer.Sequence));
            var (page, slot) = UndoTestStorage.Unpack(location);
            if (index is null) { coordinator.VersionStore.RecordTombstoned(writer.Sequence, page, slot); }
            else { coordinator.VersionStore.RecordIndexEntryTombstoned(writer.Sequence, index, new byte[] { 1 }, location); }
            return 0;
        });

    private static byte[] Stamped(TransactionSequence writer, byte value)
    {
        var record = new byte[RecordVersionStamp.HeaderSize + 20];
        RecordVersionStamp.WriteWriter(record, writer);
        record[RecordVersionStamp.HeaderSize] = value;
        return record;
    }

    private static byte[] Values(UndoTestStorage storage) => Values(storage, _ => true);
    private static byte[] Undeleted(UndoTestStorage storage) => Values(storage, record => RecordVersionStamp.ReadStamps(record.Span).Deleter == TransactionSequence.None);
    private static byte[] Values(UndoTestStorage storage, Func<ReadOnlyMemory<byte>, bool> filter)
    {
        var values = new List<byte>();
        using var iterator = storage.GetUnitIterator();
        while (iterator.MoveNext())
        {
            if (filter(iterator.Current.Data)) { values.Add(iterator.Current.Data.Span[RecordVersionStamp.HeaderSize]); }
        }
        return values.Order().ToArray();
    }

    private sealed class Adapter : RecordVersionIndex
    {
        protected override ValueTask EraseCoreAsync(StorageTransaction transaction, ReadOnlyMemory<byte> key,
            ulong entryReference, TransactionSequence writer, CancellationToken cancellationToken) => default;
        protected override ValueTask ClearDeleterCoreAsync(StorageTransaction transaction, ReadOnlyMemory<byte> key,
            ulong entryReference, TransactionSequence writer, CancellationToken cancellationToken) => default;
    }

    // Memory of a model whose effects carry the value they replaced.
    private sealed class Cells : RecordVersionIndex
    {
        internal Cells(int count) : base(restoresEntries: true)
        {
            Values = new byte[count];
        }

        internal byte[] Values { get; }

        protected override void OnEntryRolledBackCore(ReadOnlyMemory<byte> key, ulong entryReference, TransactionSequence writer)
            => Values[entryReference] = key.Span[0];
        protected override ValueTask EraseCoreAsync(StorageTransaction transaction, ReadOnlyMemory<byte> key,
            ulong entryReference, TransactionSequence writer, CancellationToken cancellationToken)
        {
            Values[entryReference] = key.Span[0];
            return default;
        }
        protected override ValueTask ClearDeleterCoreAsync(StorageTransaction transaction, ReadOnlyMemory<byte> key,
            ulong entryReference, TransactionSequence writer, CancellationToken cancellationToken) => default;
    }
}

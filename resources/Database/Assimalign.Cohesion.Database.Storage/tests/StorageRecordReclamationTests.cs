using System;
using System.Buffers.Binary;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Text;
using System.Threading;
using System.Threading.Tasks;

using Shouldly;
using Xunit;

using Assimalign.Cohesion.Database.Storage.Tests.TestObjects;
using Assimalign.Cohesion.Database.Storage.Units;

namespace Assimalign.Cohesion.Database.Storage.Tests;

/// <summary>
/// <see cref="Storage.TryReadRecord(PageId, int, ulong, out ReadOnlyMemory{byte})"/> (#1342): a
/// location whose record was reclaimed beneath the reference (a deleted or reverted slot, a freed
/// page, a page reallocated to another owner or as an index node) reads as <c>false</c>, and a page
/// that cannot be read (a failed checksum, a malformed slot, a short read) throws instead of reading
/// as reclaimed.
/// </summary>
[Collection(StorageRaceCollection.Name)]
public sealed class StorageRecordReclamationTests
{
    private const ulong ownerValue = 7;
    private const ulong otherOwner = 9;

    /// <summary>The shortest time a race runs.</summary>
    private static readonly TimeSpan _raceMinimum = TimeSpan.FromSeconds(2);

    /// <summary>The longest a race waits past its minimum for the work it needs.</summary>
    private static readonly TimeSpan _raceCeiling = TimeSpan.FromSeconds(60);

    /// <summary>
    /// Checks the cached writer path and a forced eviction before undo registration.
    /// </summary>
    [Fact(DisplayName = "Cohesion Test [Storage] - GetPageOwner: a resident read allocates nothing and a reloaded page retains its owner")]
    public void GetPageOwner_WrittenPage_ShouldAvoidAllocationsAndSurviveEviction()
    {
        // Arrange
        using var storage = TornStorage.Create();
        using var bracket = storage.BeginTransaction();
        var row = storage.Insert(bracket, ulong.MaxValue, [42]);
        var manager = storage.PageManager;
        manager.GetPageOwner(row.PageId).ShouldBe(ulong.MaxValue);

        // Act
        long start = GC.GetAllocatedBytesForCurrentThread();
        ulong owner = manager.GetPageOwner(row.PageId);
        long allocated = GC.GetAllocatedBytesForCurrentThread() - start;
        storage.BufferPool.Evict(row.PageId, storage.Data);
        ulong reloaded = manager.GetPageOwner(row.PageId);

        // Assert
        allocated.ShouldBe(0);
        owner.ShouldBe(ulong.MaxValue);
        reloaded.ShouldBe(owner);
        using (var page = manager.GetPage(row.PageId)) { page.PinCount.ShouldBe(1); }
        Should.Throw<StorageIOException>(() => manager.GetPageOwner((PageId)0L));
        bracket.Commit();
    }

    [Fact(DisplayName = "Cohesion Test [Storage] - GetPageOwner: an id past the file cannot add a buffer frame")]
    public void GetPageOwner_PastEnd_ShouldLeavePoolUnchanged()
    {
        // Arrange
        using var storage = TornStorage.Create();
        var beyond = (PageId)storage.PageManager.PageCount;
        int count = storage.BufferPool.Count;

        // Act
        var failure = Record.Exception(() => storage.PageManager.GetPageOwner(beyond));

        // Assert
        failure.ShouldBeOfType<StorageIOException>();
        storage.BufferPool.Count.ShouldBe(count);
    }

    [Theory(DisplayName = "Cohesion Test [Storage] - GetPageOwner: a reclaimed page releases its pin on refusal before and after commit")]
    [InlineData(false)]
    [InlineData(true)]
    public void GetPageOwner_ReclaimedPage_ShouldRefuseAndReleasePin(bool committed)
    {
        // Arrange
        using var storage = TornStorage.Create();
        using var bracket = storage.BeginTransaction();
        var row = storage.Insert(bracket, ownerValue, [42]);
        storage.Delete(bracket, row.PageId, row.SlotIndex);
        if (committed) { bracket.Commit(); }
        storage.FreeSpaceMap.IsAllocated(row.PageId).ShouldBe(!committed);
        int count = storage.BufferPool.Count;

        // Act
        var failure = Record.Exception(() => storage.PageManager.GetPageOwner(row.PageId));

        // Assert
        failure.ShouldBeOfType<StorageIOException>();
        storage.BufferPool.Evict(row.PageId, storage.Data);
        storage.BufferPool.Count.ShouldBe(count - 1);
        Should.Throw<StorageIOException>(() => storage.PageManager.GetPageOwner(row.PageId));
        // Before commit the page is still allocated and reloads as Reclaimed.
        // Once free it must stay out of the pool.
        storage.BufferPool.Count.ShouldBe(committed ? count - 1 : count);
        if (!committed) { bracket.Commit(); }
    }

    [Fact(DisplayName = "Cohesion Test [Storage] - GetPageOwner: an index page has no record owner on a cached read or a reload")]
    public void GetPageOwner_IndexPage_ShouldRefuseResidentAndReloadedPage()
    {
        // Arrange
        using var storage = TornStorage.Create();
        using var bracket = storage.BeginTransaction();
        PageId id;
        using (var node = storage.AllocatePageForWrite(bracket, PageType.Index, ownerValue)) { id = node.Id; }
        bracket.Commit();

        // Act
        var resident = Record.Exception(() => storage.PageManager.GetPageOwner(id));
        storage.BufferPool.Evict(id, storage.Data);
        var reloaded = Record.Exception(() => storage.PageManager.GetPageOwner(id));

        // Assert
        resident.ShouldBeOfType<StorageIOException>();
        reloaded.ShouldBeOfType<StorageIOException>();
        storage.BufferPool.Evict(id, storage.Data);
    }

    [Theory(DisplayName = "Cohesion Test [Storage] - GetPageOwner: a page outside the stream address range fails the argument check")]
    [InlineData(-1L)]
    [InlineData(long.MaxValue / Page.Size)]
    public void GetPageOwner_UnaddressablePage_ShouldRejectArgument(long number)
    {
        // Arrange
        using var storage = TornStorage.Create();

        // Act
        var failure = Should.Throw<ArgumentOutOfRangeException>(() => storage.PageManager.GetPageOwner((PageId)number));

        // Assert
        failure.ParamName.ShouldBe("pageId");
    }

    [Fact(DisplayName = "Cohesion Test [Storage] - Reclaimed records: a live record reads back through both overloads")]
    public void TryReadRecord_LiveRecord_ShouldReturnACopy()
    {
        // Arrange
        using var storage = RecordStorage.Create(new CrashSimulationStream(), new CrashSimulationStream());
        var location = Insert(storage, ownerValue, "alpha");

        // Act
        bool owned = storage.TryReadRecord(location.PageId, location.SlotIndex, ownerValue, out var ownedRecord);
        bool any = storage.TryReadRecord(location.PageId, location.SlotIndex, out var anyRecord);

        // Assert
        owned.ShouldBeTrue();
        Text(ownedRecord).ShouldBe("alpha");
        any.ShouldBeTrue();
        Text(anyRecord).ShouldBe("alpha");
    }

    [Fact(DisplayName = "Cohesion Test [Storage] - Reclaimed records: a deleted slot reads as reclaimed and leaves its neighbours readable")]
    public void TryReadRecord_DeletedSlot_ShouldReturnFalse()
    {
        // Arrange: two records on one page, then the first one deleted.
        using var storage = RecordStorage.Create(new CrashSimulationStream(), new CrashSimulationStream());
        var deleted = Insert(storage, ownerValue, "alpha");
        var kept = Insert(storage, ownerValue, "beta");
        kept.PageId.ShouldBe(deleted.PageId);
        Delete(storage, deleted);

        // Act
        bool deletedRead = storage.TryReadRecord(deleted.PageId, deleted.SlotIndex, ownerValue, out var deletedRecord);
        bool keptRead = storage.TryReadRecord(kept.PageId, kept.SlotIndex, ownerValue, out var keptRecord);

        // Assert
        deletedRead.ShouldBeFalse();
        deletedRecord.IsEmpty.ShouldBeTrue();
        keptRead.ShouldBeTrue();
        Text(keptRecord).ShouldBe("beta");
    }

    [Fact(DisplayName = "Cohesion Test [Storage] - Reclaimed records: a slot a bracket rollback reverted out of existence reads as reclaimed")]
    public void TryReadRecord_SlotRevertedByRollback_ShouldReturnFalse()
    {
        // Arrange: the page stays allocated; only the second slot is reverted.
        using var storage = RecordStorage.Create(new CrashSimulationStream(), new CrashSimulationStream());
        var committed = Insert(storage, ownerValue, "alpha");
        (PageId PageId, int SlotIndex) reverted;
        using (var bracket = storage.BeginTransaction())
        {
            reverted = storage.Insert(bracket, ownerValue, Bytes("beta"));
            bracket.Rollback();
        }

        // Act
        bool read = storage.TryReadRecord(reverted.PageId, reverted.SlotIndex, ownerValue, out _);

        // Assert
        reverted.PageId.ShouldBe(committed.PageId);
        storage.FreeSpaceMap.IsAllocated(reverted.PageId).ShouldBeTrue();
        read.ShouldBeFalse();
    }

    [Fact(DisplayName = "Cohesion Test [Storage] - Reclaimed records: a page freed with its last record reads as reclaimed")]
    public void TryReadRecord_FreedPage_ShouldReturnFalse()
    {
        // Arrange
        using var storage = RecordStorage.Create(new CrashSimulationStream(), new CrashSimulationStream());
        var location = Insert(storage, ownerValue, "alpha");
        Delete(storage, location);
        storage.FreeSpaceMap.IsAllocated(location.PageId).ShouldBeFalse();

        // Act
        bool owned = storage.TryReadRecord(location.PageId, location.SlotIndex, ownerValue, out _);
        bool any = storage.TryReadRecord(location.PageId, location.SlotIndex, out _);

        // Assert
        owned.ShouldBeFalse();
        any.ShouldBeFalse();
    }

    [Fact(DisplayName = "Cohesion Test [Storage] - Reclaimed records: a page reallocated to another owner reads as reclaimed for the former owner")]
    public void TryReadRecord_PageReusedByAnotherOwner_ShouldReturnFalseForTheFormerOwner()
    {
        // Arrange: the freed page is the next one the allocator hands out.
        using var storage = RecordStorage.Create(new CrashSimulationStream(), new CrashSimulationStream());
        var former = Insert(storage, ownerValue, "alpha");
        Delete(storage, former);
        var reused = Insert(storage, otherOwner, "gamma");
        reused.ShouldBe(former);

        // Act
        bool formerOwner = storage.TryReadRecord(former.PageId, former.SlotIndex, ownerValue, out _);
        bool newOwner = storage.TryReadRecord(former.PageId, former.SlotIndex, otherOwner, out var newRecord);
        bool anyOwner = storage.TryReadRecord(former.PageId, former.SlotIndex, out var anyRecord);

        // Assert: only the owner overload can tell; the ownerless one leaves it to the stamps.
        formerOwner.ShouldBeFalse();
        newOwner.ShouldBeTrue();
        Text(newRecord).ShouldBe("gamma");
        anyOwner.ShouldBeTrue();
        Text(anyRecord).ShouldBe("gamma");
    }

    [Fact(DisplayName = "Cohesion Test [Storage] - Reclaimed records: a page reallocated as an index node reads as reclaimed, not as corruption")]
    public unsafe void TryReadRecord_PageReusedAsIndexNode_ShouldReturnFalse()
    {
        // Arrange: the freed data page comes back as a page whose header, read as a slotted
        // page, records more slots than a page can hold.
        using var storage = RecordStorage.Create(new CrashSimulationStream(), new CrashSimulationStream());
        var location = Insert(storage, ownerValue, "alpha");
        Delete(storage, location);
        using (var bracket = storage.BeginTransaction())
        {
            using (var node = storage.AllocatePageForWrite(bracket, PageType.Index))
            {
                node.Id.ShouldBe(location.PageId);
                ((Page.Header*)node.Page.Pointer)->SlotCount = ushort.MaxValue;
            }

            bracket.Commit();
        }

        // Act
        bool owned = storage.TryReadRecord(location.PageId, location.SlotIndex, ownerValue, out _);
        bool any = storage.TryReadRecord(location.PageId, location.SlotIndex, out _);

        // Assert
        owned.ShouldBeFalse();
        any.ShouldBeFalse();
    }

    [Fact(DisplayName = "Cohesion Test [Storage] - Reclaimed records: a page that fails its checksum throws instead of reading as reclaimed")]
    public void TryReadRecord_PageFailsChecksum_ShouldThrowStorageCorruptionException()
    {
        // Arrange: a clean shutdown, then one byte of the record flipped on disk.
        var data = new CrashSimulationStream(writeThrough: true);
        var journal = new CrashSimulationStream();
        var storage = RecordStorage.Create(data, journal);
        var location = Insert(storage, ownerValue, "alpha-record");
        storage.Dispose();
        byte[] image = data.CaptureDurable();
        FlipRecordByte(image, location.PageId, "alpha-record");
        using var reopened = RecordStorage.Open(new CrashSimulationStream(image, writeThrough: true), new CrashSimulationStream(journal.CaptureDurable()));

        // Act
        var owned = Should.Throw<StorageCorruptionException>(() => reopened.TryReadRecord(location.PageId, location.SlotIndex, ownerValue, out _));
        var any = Should.Throw<StorageCorruptionException>(() => reopened.TryReadRecord(location.PageId, location.SlotIndex, out _));
        var prefix = Should.Throw<StorageCorruptionException>(() => reopened.TryReadRecordPrefix(location.PageId, location.SlotIndex, ownerValue, new byte[2], out _));

        // Assert
        prefix.PageId.ShouldBe(location.PageId);
        owned.PageId.ShouldBe(location.PageId);
        any.PageId.ShouldBe(location.PageId);
    }

    [Fact(DisplayName = "Cohesion Test [Storage] - Reclaimed records: a page that ends inside the stream throws instead of reading as reclaimed")]
    public void TryReadRecord_PageReadEndsEarly_ShouldThrowStorageIOException()
    {
        // Arrange: a clean shutdown, then the data stream cut inside the record's page.
        var data = new CrashSimulationStream(writeThrough: true);
        var journal = new CrashSimulationStream();
        var storage = RecordStorage.Create(data, journal);
        var location = Insert(storage, ownerValue, "alpha");
        storage.Dispose();
        var cut = new CrashSimulationStream(data.CaptureDurable(), writeThrough: true);
        using var reopened = RecordStorage.Open(cut, new CrashSimulationStream(journal.CaptureDurable()));
        cut.SetLength(((long)location.PageId * Page.Size) + (Page.Size / 2));

        // Act
        var failure = Should.Throw<StorageIOException>(() => reopened.TryReadRecord(location.PageId, location.SlotIndex, ownerValue, out _));

        // Assert
        reopened.FreeSpaceMap.IsAllocated(location.PageId).ShouldBeTrue();
        failure.Message.ShouldContain("Unexpected end of stream", Case.Sensitive);
    }

    [Fact(DisplayName = "Cohesion Test [Storage] - Reclaimed records: a slot that addresses bytes past the page throws instead of reading as reclaimed")]
    public void TryReadRecord_SlotAddressesBytesPastThePage_ShouldThrowStorageCorruptionException()
    {
        // Arrange: the slot entry's offset moved to the last byte of the page.
        using var storage = RecordStorage.Create(new CrashSimulationStream(), new CrashSimulationStream());
        var location = Insert(storage, ownerValue, "alpha");
        // Undo the intentional damage before the shutdown checkpoint audits the page.
        using var damage = storage.BeginTransaction();
        using (var handle = storage.OpenPageForWrite(damage, location.PageId))
        {
            var entry = handle.Page.AsSpan().Slice(Page.Size - ((location.SlotIndex + 1) * 4), 4);
            BinaryPrimitives.WriteUInt16LittleEndian(entry, Page.Size - 1);
            handle.MarkDirty();
        }

        // Act
        var failure = Should.Throw<StorageCorruptionException>(() => storage.TryReadRecord(location.PageId, location.SlotIndex, ownerValue, out _));
        var prefix = Should.Throw<StorageCorruptionException>(() => storage.TryReadRecordPrefix(location.PageId, location.SlotIndex, ownerValue, new byte[2], out _));

        // Assert
        failure.PageId.ShouldBe(location.PageId);
        prefix.PageId.ShouldBe(location.PageId);
    }

    [Theory(DisplayName = "Cohesion Test [Storage] - Record prefix: Should copy as much of the record as fits")]
    [InlineData(1, "a")]
    [InlineData(4, "alph")]
    [InlineData(5, "alpha")]
    [InlineData(9, "alpha")]
    [InlineData(0, "")]
    public void TryReadRecordPrefix_LiveRecord_ShouldCopyWhatFits(int size, string expected)
    {
        // Arrange
        using var storage = RecordStorage.Create(new CrashSimulationStream(), new CrashSimulationStream());
        Insert(storage, ownerValue, "before");
        var location = Insert(storage, ownerValue, "alpha");
        Insert(storage, ownerValue, "after");
        var prefix = new byte[size];

        // Act
        bool found = storage.TryReadRecordPrefix(location.PageId, location.SlotIndex, ownerValue, prefix, out int length);

        // Assert
        found.ShouldBeTrue();
        length.ShouldBe(expected.Length);
        Text(prefix.AsMemory(0, length)).ShouldBe(expected);
    }

    [Fact(DisplayName = "Cohesion Test [Storage] - Record prefix: Should tell a reclaimed record as the read of the whole record does")]
    public void TryReadRecordPrefix_ReclaimedRecord_ShouldReturnFalse()
    {
        // Arrange: a deleted slot beside a live one, a slot that never was, and a freed page.
        using var storage = RecordStorage.Create(new CrashSimulationStream(), new CrashSimulationStream());
        var kept = Insert(storage, ownerValue, "alpha");
        var deleted = Insert(storage, ownerValue, "beta");
        Delete(storage, deleted);
        var freed = Insert(storage, otherOwner, "gamma");
        Delete(storage, freed);
        var prefix = new byte[4];

        // Act and assert
        storage.TryReadRecordPrefix(kept.PageId, kept.SlotIndex, otherOwner, prefix, out int otherLength).ShouldBeFalse();
        storage.TryReadRecordPrefix(deleted.PageId, deleted.SlotIndex, ownerValue, prefix, out int deletedLength).ShouldBeFalse();
        storage.TryReadRecordPrefix(kept.PageId, 40, ownerValue, prefix, out int absentLength).ShouldBeFalse();
        storage.TryReadRecordPrefix(freed.PageId, freed.SlotIndex, otherOwner, prefix, out int freedLength).ShouldBeFalse();
        new[] { otherLength, deletedLength, absentLength, freedLength }.ShouldAllBe(length => length == 0);
        storage.TryReadRecordPrefix(kept.PageId, kept.SlotIndex, ownerValue, prefix, out _).ShouldBeTrue();
    }

    /// <summary>
    /// The page a reference names can be freed and reallocated between the read's allocation check
    /// and its pin. Before the fix the read caught the pin's "not allocated" failure and checked the
    /// map again, which by then allocated the page once more, so it threw a reclaimed record's page
    /// as an I/O error.
    /// </summary>
    [Fact(DisplayName = "Cohesion Test [Storage] - Reclaimed records: a read racing the free and reallocation of its page reads as reclaimed, never as an error")]
    public async Task TryReadRecord_PageFreedAndReallocatedConcurrently_ShouldNeverThrow()
    {
        // Arrange: one record, then a writer that keeps freeing its page and taking it back.
        using var storage = RecordStorage.Create(new CrashSimulationStream(), new CrashSimulationStream());
        var stale = Insert(storage, ownerValue, "alpha");
        Delete(storage, stale);
        using var stop = new CancellationTokenSource();
        long cycles = 0;
        var writer = DedicatedTestTask.Run(() =>
        {
            while (!stop.IsCancellationRequested)
            {
                Delete(storage, Insert(storage, otherOwner, "gamma"));
                Interlocked.Increment(ref cycles);
            }
        });

        // Act
        long reads = 0;
        long found = 0;
        Exception? failure = null;
        var elapsed = Stopwatch.StartNew();
        while (KeepRacing(elapsed, writer, failure, Interlocked.Read(ref cycles) >= 100 && reads >= 100))
        {
            try
            {
                if (storage.TryReadRecord(stale.PageId, stale.SlotIndex, ownerValue, out _))
                {
                    found++;
                }

                reads++;
            }
            catch (Exception exception)
            {
                failure = exception;
            }
        }

        stop.Cancel();
        await writer;

        // Assert: the record is gone for good, and its page always belonged to another owner or none.
        failure.ShouldBeNull();
        found.ShouldBe(0);
        Interlocked.Read(ref cycles).ShouldBeGreaterThanOrEqualTo(100);
        reads.ShouldBeGreaterThanOrEqualTo(100);
    }

    [Fact(DisplayName = "Cohesion Test [Storage] - Reclaimed records: a scan skips a slot deleted, a slot reverted and a page freed beneath its pinned page")]
    public void MoveNext_SlotsAndPageReclaimedBetweenCalls_ShouldSkipThem()
    {
        // Arrange: three records on one page, a fourth page-mate inserted and reverted, and the
        // scan standing on the first record with the page pinned.
        using var storage = RecordStorage.Create(new CrashSimulationStream(), new CrashSimulationStream());
        var first = Insert(storage, ownerValue, "alpha");
        var second = Insert(storage, ownerValue, "beta");
        var third = Insert(storage, ownerValue, "gamma");
        using var iterator = storage.GetUnitIterator(ownerValue);
        iterator.MoveNext().ShouldBeTrue();
        Text(iterator.Current.Data).ShouldBe("alpha");

        // Act: the purge deletes the second record, a failed statement's insert is reverted, and
        // then the purge deletes the rest, which frees the page under the scan's pin.
        Delete(storage, second);
        using (var bracket = storage.BeginTransaction())
        {
            storage.Insert(bracket, ownerValue, Bytes("delta"));
            bracket.Rollback();
        }

        bool movedToThird = iterator.MoveNext();
        string thirdText = Text(iterator.Current.Data);
        Delete(storage, first);
        Delete(storage, third);
        bool movedPastTheFreedPage = iterator.MoveNext();

        // Assert
        movedToThird.ShouldBeTrue();
        thirdText.ShouldBe("gamma");
        storage.FreeSpaceMap.IsAllocated(first.PageId).ShouldBeFalse();
        movedPastTheFreedPage.ShouldBeFalse();
    }

    /// <summary>
    /// A scan pins its page but takes no latch, so a writer deletes slots, reverts inserts and
    /// frees pages between the scan's checks of a slot and its read of it. Before the fix the scan
    /// read the slot count, the slot's length and the slot itself as three separate reads, and
    /// the allocation check and the pin as two, so a statement scanning beside the version purge
    /// failed with "Cannot read a deleted slot", an out-of-range slot index, or "Page N is not
    /// allocated". The writer here does what statements, failed statements and the purge do.
    /// </summary>
    [Fact(DisplayName = "Cohesion Test [Storage] - Reclaimed records: a scan racing deletes, reverted inserts and page frees skips what they reclaim instead of failing")]
    public async Task MoveNext_RacingReclamation_ShouldSkipWhatTheWriterReclaims()
    {
        // Arrange
        using var storage = RecordStorage.Create(new CrashSimulationStream(), new CrashSimulationStream());
        byte[] payload = new byte[900];
        using var stop = new CancellationTokenSource();
        long cycles = 0;
        var writer = DedicatedTestTask.Run(() =>
        {
            var live = new List<(PageId PageId, int SlotIndex)>();
            while (!stop.IsCancellationRequested)
            {
                using (var bracket = storage.BeginTransaction())
                {
                    for (int index = 0; index < 16; index++)
                    {
                        live.Add(storage.Insert(bracket, ownerValue, payload));
                    }

                    bracket.Commit();
                }

                using (var bracket = storage.BeginTransaction())
                {
                    storage.Insert(bracket, ownerValue, payload);
                    bracket.Rollback();
                }

                foreach (var location in live)
                {
                    Delete(storage, location);
                }

                live.Clear();
                Interlocked.Increment(ref cycles);
            }
        });

        // Act
        long scans = 0;
        Exception? failure = null;
        var elapsed = Stopwatch.StartNew();
        while (KeepRacing(elapsed, writer, failure, Interlocked.Read(ref cycles) >= 20 && scans >= 20))
        {
            try
            {
                using var iterator = storage.GetUnitIterator(ownerValue);
                while (iterator.MoveNext())
                {
                }

                scans++;
            }
            catch (Exception exception)
            {
                failure = exception;
            }
        }

        stop.Cancel();
        await writer;

        // Assert
        failure.ShouldBeNull();
        Interlocked.Read(ref cycles).ShouldBeGreaterThanOrEqualTo(20);
        scans.ShouldBeGreaterThanOrEqualTo(20);
    }

    /// <summary>
    /// Whether a race goes on: for at least <see cref="_raceMinimum"/>, then until it has done the
    /// work it needs, for at most <see cref="_raceCeiling"/> more, and never past a failure or a
    /// writer that stopped. A fixed window lets a starved writer finish no cycle on a small CI
    /// runner, and the race never happens.
    /// </summary>
    private static bool KeepRacing(Stopwatch elapsed, Task writer, Exception? failure, bool exercised)
        => failure is null
            && !writer.IsCompleted
            && (elapsed.Elapsed < _raceMinimum || (!exercised && elapsed.Elapsed < _raceMinimum + _raceCeiling));

    private static (PageId PageId, int SlotIndex) Insert(RecordStorage storage, ulong owner, string text)
    {
        using var bracket = storage.BeginTransaction();
        var location = storage.Insert(bracket, owner, Bytes(text));
        bracket.Commit();
        return location;
    }

    private static void Delete(RecordStorage storage, (PageId PageId, int SlotIndex) location)
    {
        using var bracket = storage.BeginTransaction();
        storage.Delete(bracket, location.PageId, location.SlotIndex);
        bracket.Commit();
    }

    private static void FlipRecordByte(byte[] image, PageId pageId, string text)
    {
        int pageStart = checked((int)((long)pageId * Page.Size));
        int at = image.AsSpan(pageStart, Page.Size).IndexOf(Bytes(text));
        at.ShouldBeGreaterThanOrEqualTo(Page.HeaderSize);
        image[pageStart + at] ^= 0x5A;
    }

    private static byte[] Bytes(string text) => Encoding.UTF8.GetBytes(text);

    private static string Text(ReadOnlyMemory<byte> record) => Encoding.UTF8.GetString(record.Span);

    /// <summary>A concrete storage exposing owner-scoped record writes; reads use the public base members.</summary>
    private sealed class RecordStorage : Storage
    {
        private RecordStorage(CrashSimulationStream data, CrashSimulationStream journal)
            : base(StorageModel.Custom, new StorageStream(data), new StorageStream(journal), new StorageStream(new MemoryStream()), bufferPoolCapacity: 16)
        {
        }

        public static RecordStorage Create(CrashSimulationStream data, CrashSimulationStream journal)
        {
            var storage = new RecordStorage(data, journal);
            storage.InitializeNew((Name)"reclamation");
            return storage;
        }

        public static RecordStorage Open(CrashSimulationStream data, CrashSimulationStream journal)
        {
            var storage = new RecordStorage(data, journal);
            storage.OpenExisting();
            return storage;
        }

        public (PageId PageId, int SlotIndex) Insert(StorageTransaction transaction, ulong ownerId, byte[] data)
            => InsertRecord(transaction, ownerId, data);

        public void Delete(StorageTransaction transaction, PageId pageId, int slotIndex)
            => DeleteRecord(transaction, pageId, slotIndex);
    }
}

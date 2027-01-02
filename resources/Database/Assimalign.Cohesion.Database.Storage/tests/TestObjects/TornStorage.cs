using System;
using System.Buffers.Binary;
using System.Linq;
using System.Collections.Generic;
using System.IO;
using System.Text;

namespace Assimalign.Cohesion.Database.Storage.Tests.TestObjects;

/// <summary>
/// A storage over crash-simulation streams that can share a <see cref="CrashPoint"/>: by default
/// every write reaches the media as soon as it is issued (the worst case for both the steal path
/// and a checkpoint), and a scheduled write can be torn. A journal can instead be flush-gated, so
/// its appends survive a power loss only once flushed. The data and journal handles can fail a
/// flush after a chosen write or on demand, or a write (<see cref="DataFaults"/>,
/// <see cref="JournalFaults"/>). A storage that lost power is abandoned, not disposed: its
/// shutdown would only throw again.
/// </summary>
internal sealed class TornStorage : Storage
{
    private readonly CrashSimulationStream _data;
    private readonly CrashSimulationStream _journal;

    private TornStorage(CrashSimulationStream data, CrashSimulationStream journal, int poolCapacity, DeviceFaults? faults = null)
        : this(data, journal, new FlushFaultingHandle(faults is null ? data : faults.WrapData(data)), new FlushFaultingHandle(journal), poolCapacity)
    {
    }

    private TornStorage(
        CrashSimulationStream data,
        CrashSimulationStream journal,
        FlushFaultingHandle dataFaults,
        FlushFaultingHandle journalFaults,
        int poolCapacity)
        : base(StorageModel.Custom, new StorageStream(dataFaults), new StorageStream(journalFaults), new StorageStream(new MemoryStream()), poolCapacity)
    {
        _data = data;
        _journal = journal;
        DataFaults = dataFaults;
        JournalFaults = journalFaults;
    }

    /// <summary>Gets the journal handle, which can fail a flush or a write.</summary>
    public FlushFaultingHandle JournalFaults { get; }

    /// <summary>Gets what the data and journal streams hold right now, durable or not.</summary>
    public (byte[] Data, byte[] Journal) CaptureLive() => (_data.CaptureLive(), _journal.CaptureLive());

    /// <summary>Gets the journal, for appending lifecycle records and reading it back.</summary>
    public StorageJournal Log => WriteAheadLog;

    /// <summary>
    /// Reads the writer list from the record named by the durable slot.
    /// </summary>
    public long[] CheckpointWriters
    {
        get
        {
            if (HeaderState.RedoLsn == 0) { return []; }
            var record = Log.ReadAll().First();
            var writers = new long[record.Payload.Length / sizeof(long)];
            for (int i = 0; i < writers.Length; i++)
            {
                writers[i] = BinaryPrimitives.ReadInt64LittleEndian(record.Payload.Span[(i * sizeof(long))..]);
            }
            return writers;
        }
    }

    /// <summary>Gets the data handle, which can fail a flush after a chosen write.</summary>
    public FlushFaultingHandle DataFaults { get; }

    /// <summary>Creates a file set.</summary>
    /// <param name="point">The scheduled power loss the data and journal streams share.</param>
    /// <param name="poolCapacity">The buffer pool's capacity in pages.</param>
    /// <param name="journalWriteThrough">
    /// False to make the journal flush-gated: an append survives a power loss only once a flush
    /// covered it, as an unsynced write in the operating system's cache.
    /// </param>
    /// <param name="dataWriteThrough">
    /// False to make the data file flush-gated too: a page write or an extension of the file
    /// survives a power loss only once a flush covered it.
    /// </param>
    /// <param name="consistencyChecks">True to turn the storage's debug consistency check on.</param>
    /// <param name="journalDurableFlushesOnly">
    /// True to let only a durable flush make the flush-gated journal durable, as an operating
    /// system's cache does: the flushes <c>CommitDurability.None</c> issues then survive no power loss.
    /// </param>
    /// <param name="durability">
    /// The commit durability, set before the storage is initialized: an initialized storage never
    /// enters or leaves <see cref="StorageCommitDurability.None"/>.
    /// </param>
    /// <param name="name">
    /// The storage's name, which its file header keeps and its events report as their
    /// <c>database</c>; a test that observes events gives each storage its own.
    /// </param>
    public static TornStorage Create(
        CrashPoint? point = null,
        int poolCapacity = 8,
        bool journalWriteThrough = true,
        bool dataWriteThrough = true,
        bool consistencyChecks = false,
        bool journalDurableFlushesOnly = false,
        StorageCommitDurability durability = StorageCommitDurability.Synchronous,
        string name = "torn-harness")
    {
        var storage = new TornStorage(
            new CrashSimulationStream(dataWriteThrough, point, "data"),
            new CrashSimulationStream(journalWriteThrough, point, "journal") { DurableFlushesOnly = journalDurableFlushesOnly },
            poolCapacity);
        if (consistencyChecks)
        {
            storage.EnableConsistencyChecks();
        }

        storage.CommitDurability = durability;
        storage.InitializeNew((Name)name);
        return storage;
    }

    /// <summary>
    /// Opens the durable images a crash left. The open-time checkpoint is deferred by default,
    /// so the recovered journal and checkpoint can be inspected.
    /// </summary>
    public static TornStorage Open((byte[] Data, byte[] Journal) images, CrashPoint? point = null, bool checkpointOnOpen = false, int poolCapacity = 8)
        => Open(
            new CrashSimulationStream(images.Data, writeThrough: true, point, "data"),
            new CrashSimulationStream(images.Journal, writeThrough: true, point, "journal"),
            checkpointOnOpen,
            poolCapacity);

    /// <summary>
    /// Opens a file set over streams the caller keeps, so it can inspect what the open wrote, or
    /// that it wrote nothing.
    /// </summary>
    public static TornStorage Open(
        CrashSimulationStream data,
        CrashSimulationStream journal,
        bool checkpointOnOpen = false,
        int poolCapacity = 8,
        bool consistencyChecks = false,
        DeviceFaults? faults = null)
    {
        var storage = new TornStorage(data, journal, poolCapacity, faults);
        if (consistencyChecks)
        {
            storage.EnableConsistencyChecks();
        }

        storage.OpenExisting(checkpointOnOpen);
        return storage;
    }

    /// <summary>Gets what a power loss right now would leave on the media.</summary>
    public (byte[] Data, byte[] Journal) CaptureDurable() => (_data.CaptureDurable(), _journal.CaptureDurable());

    /// <summary>Writes a header generation without a checkpoint, as <c>FlushChanges</c> does.</summary>
    public void FlushHeader() => Flush();

    /// <summary>Inserts one record per new page (each record nearly fills a page) in one committed bracket.</summary>
    public long[] FillPages(int count, ulong owner = 7)
    {
        var pages = new long[count];
        using var transaction = BeginTransaction();
        for (int i = 0; i < count; i++)
        {
            var record = new byte[7000];
            record.AsSpan().Fill((byte)(i + 1));
            pages[i] = (long)InsertRecord(transaction, owner, record).PageId;
        }

        transaction.Commit();
        return pages;
    }

    /// <summary>Deletes the record of each page <see cref="FillPages"/> filled in one committed bracket, which frees the pages.</summary>
    public void FreeAll(IEnumerable<long> pages)
    {
        using var transaction = BeginTransaction();
        foreach (long page in pages)
        {
            DeleteRecord(transaction, (PageId)page, 0);
        }

        transaction.Commit();
    }

    /// <summary>
    /// Releases an owner's pages in one bracket committed with the given durability, as a
    /// statement bracket under a logical transaction commits.
    /// </summary>
    /// <returns>The bracket's sequence.</returns>
    public long FreeOwner(ulong owner, bool awaitDurability)
    {
        using var transaction = BeginTransaction();
        FreeOwnerPages(transaction, owner);
        transaction.Commit(awaitDurability);
        return transaction.Sequence;
    }

    public (PageId PageId, int SlotIndex) Insert(string text)
    {
        using var transaction = BeginTransaction();
        var location = InsertRecord(transaction, Encoding.UTF8.GetBytes(text));
        transaction.Commit();
        return location;
    }

    public (PageId PageId, int SlotIndex) Insert(StorageTransaction transaction, string text)
        => InsertRecord(transaction, Encoding.UTF8.GetBytes(text));

    public void Update(StorageTransaction transaction, PageId pageId, int slotIndex, string text)
        => UpdateRecord(transaction, pageId, slotIndex, Encoding.UTF8.GetBytes(text));

    public void Update(StorageTransaction transaction, PageId pageId, int slotIndex, byte[] record)
        => UpdateRecord(transaction, pageId, slotIndex, record);

    public (PageId PageId, int SlotIndex) Insert(StorageTransaction transaction, ulong owner, byte[] record)
        => InsertRecord(transaction, owner, record);

    public void Delete(StorageTransaction transaction, PageId pageId, int slotIndex)
        => DeleteRecord(transaction, pageId, slotIndex);

    public byte[] ReadBytes(PageId pageId, int slotIndex) => ReadRecord(pageId, slotIndex).ToArray();

    /// <summary>Gets the LSN the buffer pool's copy of a page carries.</summary>
    public long PageLsn(PageId pageId)
    {
        using var handle = PageManager.GetPage(pageId);
        return handle.Page.Lsn;
    }

    /// <summary>Gets a copy of the buffer pool's page.</summary>
    public unsafe byte[] PageBytes(PageId pageId)
    {
        using var handle = PageManager.GetPage(pageId);
        return new ReadOnlySpan<byte>(handle.Page.Pointer, Units.Page.Size).ToArray();
    }

    /// <summary>Reads every record of an owner's chain, in page order.</summary>
    public List<byte[]> ScanOwner(ulong owner)
    {
        var results = new List<byte[]>();
        using var iterator = GetUnitIterator(owner);
        while (iterator.MoveNext())
        {
            results.Add(iterator.Current.Data.ToArray());
        }

        return results;
    }

    public string Read(PageId pageId, int slotIndex) => Encoding.UTF8.GetString(ReadRecord(pageId, slotIndex).Span);

    /// <summary>Reads every record of the shared space, in page order.</summary>
    public List<string> ScanText()
    {
        var results = new List<string>();
        using var iterator = GetUnitIterator(0);
        while (iterator.MoveNext())
        {
            results.Add(Encoding.UTF8.GetString(iterator.Current.Data.Span));
        }

        return results;
    }

    /// <summary>Counts the records an owner's chain holds.</summary>
    public int CountRecords(ulong owner)
    {
        int count = 0;
        using var iterator = GetUnitIterator(owner);
        while (iterator.MoveNext())
        {
            count++;
        }

        return count;
    }
}

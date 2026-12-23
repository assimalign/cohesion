using System;
using System.IO;

using Assimalign.Cohesion.FileSystem;

namespace Assimalign.Cohesion.Database.Storage.Tests.TestObjects;

/// <summary>
/// Minimal concrete storage exposing the journal for durability assertions.
/// </summary>
internal sealed class WorkerStorage : Storage
{
    private WorkerStorage(StorageStream data, StorageStream journal, StorageStream backup)
        : base(StorageModel.Sql, data, journal, backup) { }

    public StorageJournal Wal => WriteAheadLog;

    public static WorkerStorage Create(Stream data, Stream journal)
        => Create(data, new SimulatedDurableFileHandle(journal));

    public static WorkerStorage Create(Stream data, IFileSystemFileHandle journal)
        => Create(new StorageStream(new SimulatedDurableFileHandle(data)), new StorageStream(journal), StorageStream.FromInMemory());

    /// <summary>
    /// Initializes a storage over three handles whose ownership passes to the storage.
    /// </summary>
    internal static WorkerStorage Create(StorageStream data, StorageStream journal, StorageStream backup)
    {
        var storage = new WorkerStorage(data, journal, backup);
        storage.InitializeNew((Name)"worker-support");
        return storage;
    }

    public (PageId PageId, int SlotIndex) Insert(StorageTransaction transaction, ReadOnlySpan<byte> data)
        => InsertRecord(transaction, data);

    public (PageId PageId, int SlotIndex) Insert(ReadOnlySpan<byte> data)
        => InsertRecord(data);
}

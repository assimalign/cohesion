using Assimalign.Cohesion.Database.Storage;
using Assimalign.Cohesion.Database.Storage.Tests;

namespace Assimalign.Cohesion.Database.Transactions.Tests.TestObjects;

// A memory journal cannot confirm a durable commit. Give just the data file a durable
// handle in those cases so creation can finish and the commit itself has to refuse.
internal sealed class PageCommitMemoryStorage : Storage.Storage
{
    internal PageCommitMemoryStorage(StorageCommitDurability policy)
        : base(StorageModel.Custom,
            policy == StorageCommitDurability.None
                ? StorageStream.FromInMemory()
                : new StorageStream(new SimulatedDurableFileHandle()),
            StorageStream.FromInMemory(), StorageStream.FromInMemory())
    {
        CommitDurability = policy;
        InitializeNew((Name)"memory-pages");
    }

    internal StorageJournal Log => WriteAheadLog;

    internal void Insert(StorageTransaction bracket)
        => InsertRecord(bracket, 0, new byte[RecordVersionStamp.HeaderSize]);
}

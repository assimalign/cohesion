using System.Collections.Generic;
using System.IO;
using System.Runtime.CompilerServices;
using System.Threading;
using System.Threading.Tasks;

using Assimalign.Cohesion.Database.Indexing;
using Assimalign.Cohesion.Database.Storage;
using Assimalign.Cohesion.Database.Transactions;

namespace Assimalign.Cohesion.Database.Types.Spatial.Tests;

// Keep a single reader snapshot pinned from the first seek to the last.
internal sealed class CellTree : Storage.Storage
{
    private readonly TransactionManager _transactions = TransactionManager.Create(new LockManager(), VersionStore.CreateInMemory());
    private BTreeIndex _tree = null!;
    private TransactionContext _reader = null!;

    internal CellTree() : base(StorageModel.Custom, new StorageStream(new MemoryStream()),
        new StorageStream(new MemoryStream()), new StorageStream(new MemoryStream()), bufferPoolCapacity: 512)
    {
        CommitDurability = StorageCommitDurability.None;
        InitializeNew((Name)"cells");
    }

    internal async Task LoadAsync(SpatialCell[][] keys)
    {
        using var bracket = BeginTransaction();
        var manager = BTreeIndexManager.Create(new BTreeIndexManagerOptions
        {
            Storage = this,
            TransactionSource = _ => bracket
        });
        var writer = await _transactions.BeginAsync();
        _tree = await manager.CreateIndexAsync(writer, 1, new IndexDefinition("cells"));
        for (int i = 0; i < keys.Length; i++)
        {
            foreach (var cell in keys[i])
            {
                await _tree.InsertAsync(writer, new IndexKey(cell.EncodeKey()), (ulong)i);
            }
        }
        bracket.Commit();
        await _transactions.CommitAsync(writer);
        _reader = await _transactions.BeginAsync();
    }

    internal async IAsyncEnumerable<ulong> Scan(SpatialKeyRange range,
        [EnumeratorCancellation] CancellationToken cancellationToken = default)
    {
        var bounds = new IndexKeyRange(IndexKey.FromUInt64(range.Start), IndexKey.FromUInt64(range.End), true, true);
        await using var cursor = _tree.OpenCursor(_reader.Snapshot, bounds, cancellationToken: cancellationToken);
        while (await cursor.MoveNextAsync(cancellationToken)) { yield return cursor.CurrentEntryReference; }
    }

    internal async Task CloseReaderAsync()
    {
        await _transactions.CommitAsync(_reader);
        await _transactions.DisposeAsync();
    }
}

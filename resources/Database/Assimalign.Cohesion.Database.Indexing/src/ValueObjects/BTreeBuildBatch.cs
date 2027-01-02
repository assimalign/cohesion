using System.Threading;

using Assimalign.Cohesion.Database.Indexing.Internal;
using Assimalign.Cohesion.Database.Storage;

namespace Assimalign.Cohesion.Database.Indexing;

/// <summary>
/// One batch of a sorted build, which its caller writes in a storage transaction.
/// </summary>
/// <remarks>
/// A batch is valid until the build goes on. Write it once, in a fresh transaction on the storage
/// of the tree, and commit that transaction before taking the next batch.
/// </remarks>
public readonly struct BTreeBuildBatch
{
    private readonly BTreeIndex _index;
    private readonly BTreeBulkWriter _writer;
    private readonly bool _last;
    private readonly CancellationToken _cancellationToken;

    internal BTreeBuildBatch(BTreeIndex index, BTreeBulkWriter writer, int count, bool last, CancellationToken cancellationToken)
    {
        _index = index;
        _writer = writer;
        _last = last;
        _cancellationToken = cancellationToken;
        Count = count;
    }

    /// <summary>
    /// Gets the number of entries that the build has read for this batch.
    /// </summary>
    public int Count { get; }

    /// <summary>
    /// Writes the leaves that are complete. The last batch writes all other pages and installs the root.
    /// </summary>
    /// <param name="transaction">A fresh transaction on the storage of the tree.</param>
    /// <exception cref="IndexException">Another writer has put entries into the tree.</exception>
    /// <exception cref="System.OperationCanceledException">Cancellation was requested.</exception>
    public void Write(StorageTransaction transaction) => _index.WriteBatch(_writer, transaction, _last, _cancellationToken);
}

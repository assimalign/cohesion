using System;
using System.Buffers;
using System.Buffers.Binary;
using System.Diagnostics;
using System.Threading;
using System.Threading.Tasks;

using Assimalign.Cohesion.Database.Storage;
using Assimalign.Cohesion.Database.Transactions;

namespace Assimalign.Cohesion.Database.Indexing;

/// <summary>
/// Binds a row-number tree to the undo ledger. Each effect names a particular version.
/// Use <see cref="BTreeRecordVersionIndex"/> when a reference names a record location.
/// </summary>
[DebuggerDisplay("BTreeEntryUndo")]
[DebuggerTypeProxy(typeof(DebugView))]
public sealed class BTreeEntryUndo : RecordVersionIndex
{
    private const int suffix = sizeof(ulong) + sizeof(uint);
    private readonly BTreeIndex _index;

    private BTreeEntryUndo(BTreeIndex index)
    {
        _index = index;
    }

    /// <summary>
    /// Creates a binding for a tree whose references survive updates.
    /// </summary>
    /// <param name="index">The tree to undo through.</param>
    /// <returns>The binding for this tree.</returns>
    /// <exception cref="ArgumentNullException">The index is null.</exception>
    public static BTreeEntryUndo Create(BTreeIndex index)
    {
        ArgumentNullException.ThrowIfNull(index);
        return new BTreeEntryUndo(index);
    }

    /// <summary>
    /// Records an insertion in the creating writer's ledger.
    /// </summary>
    /// <param name="ledger">The version store of the statement.</param>
    /// <param name="key">The inserted key.</param>
    /// <param name="entryReference">The row number.</param>
    /// <param name="version">The inserted version.</param>
    /// <exception cref="ArgumentNullException">The ledger is null.</exception>
    public void RecordCreated(RecordSpaceVersionStore ledger, IndexKey key, ulong entryReference, BTreeEntryVersion version)
        => Record(ledger, key, entryReference, version, null);

    /// <summary>
    /// Records a tombstone in the deleting writer's ledger. For a replacement record
    /// this effect before the creation of the new version.
    /// </summary>
    /// <param name="ledger">The version store of the statement.</param>
    /// <param name="key">The key of the deleted version.</param>
    /// <param name="entryReference">The row number.</param>
    /// <param name="version">The version that received the tombstone.</param>
    /// <param name="deleter">The transaction that stamped it.</param>
    /// <exception cref="ArgumentNullException">The ledger is null.</exception>
    public void RecordDeleted(RecordSpaceVersionStore ledger, IndexKey key, ulong entryReference,
        BTreeEntryVersion version, TransactionSequence deleter)
        => Record(ledger, key, entryReference, version, deleter);

    private void Record(RecordSpaceVersionStore ledger, IndexKey key, ulong reference, BTreeEntryVersion version,
        TransactionSequence? deleter)
    {
        ArgumentNullException.ThrowIfNull(ledger);
        // Append copies the key synchronously. Keep the version in the key so that
        // savepoint duplicate detection distinguishes two deletes by the same writer.
        int length = checked(key.Length + suffix);
        var buffer = ArrayPool<byte>.Shared.Rent(length);
        try
        {
            key.Encoded.Span.CopyTo(buffer);
            BinaryPrimitives.WriteUInt64LittleEndian(buffer.AsSpan(key.Length), version.Writer.Value);
            BinaryPrimitives.WriteUInt32LittleEndian(buffer.AsSpan(key.Length + sizeof(ulong)), version.Step);
            var encoded = buffer.AsMemory(0, length);
            if (deleter.HasValue) { ledger.RecordIndexEntryTombstoned(deleter.Value, this, encoded, reference); }
            else { ledger.RecordIndexEntryCreated(version.Writer, this, encoded, reference); }
        }
        finally { ArrayPool<byte>.Shared.Return(buffer); }
    }

    private static BTreeEntryVersion Decode(ReadOnlySpan<byte> key)
        => new(new(BinaryPrimitives.ReadUInt64LittleEndian(key[^suffix..])),
            BinaryPrimitives.ReadUInt32LittleEndian(key[^sizeof(uint)..]));

    /// <inheritdoc />
    protected override ValueTask EraseCoreAsync(StorageTransaction transaction, ReadOnlyMemory<byte> key,
        ulong entryReference, TransactionSequence writer, CancellationToken cancellationToken)
    {
        var version = Decode(key.Span);
        return version.Writer == writer
            ? _index.EraseAsync(transaction, new IndexKey(key[..^suffix]), entryReference, version, cancellationToken)
            : default;
    }

    /// <inheritdoc />
    protected override ValueTask ClearDeleterCoreAsync(StorageTransaction transaction, ReadOnlyMemory<byte> key,
        ulong entryReference, TransactionSequence writer, CancellationToken cancellationToken)
        => _index.ClearDeleterAsync(transaction, new IndexKey(key[..^suffix]), entryReference,
            Decode(key.Span), writer, cancellationToken);

    /// <inheritdoc />
    public override bool Equals(object? obj)
        => obj is BTreeEntryUndo other && ReferenceEquals(_index.Latch, other._index.Latch);

    /// <inheritdoc />
    public override int GetHashCode() => _index.Latch.GetHashCode();

    private sealed class DebugView
    {
        public DebugView(BTreeEntryUndo value) { _ = value; }
    }
}

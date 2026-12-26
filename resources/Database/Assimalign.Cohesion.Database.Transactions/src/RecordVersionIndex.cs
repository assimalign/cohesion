using System;
using System.Threading;
using System.Threading.Tasks;

namespace Assimalign.Cohesion.Database.Transactions;

using Assimalign.Cohesion.Database.Storage;

/// <summary>
/// Supplies stamp-verified logical undo for an engine's index entries without
/// coupling the transaction substrate to an index model or key type.
/// </summary>
/// <remarks>
/// <para>
/// The version store's ledger records an index effect with the index's undo adapter and the
/// encoded key (<see cref="RecordSpaceVersionStore.RecordIndexEntryCreated"/>), and calls the
/// adapter back when the writer aborts. Transactions drives the type and never sees an index:
/// the adapters live in the assemblies that own the trees, which is why the constructor is
/// <c>protected</c> (<c>database-area.md</c>, rule 3).
/// </para>
/// <para>
/// The public members are non-virtual: they check their arguments and call the protected
/// cores, which a leaf implements.
/// </para>
/// <para>
/// Adapters recorded while undo markers are live must compare and hash equal by logical
/// index identity. The undo duplicate lookup calls Equals and GetHashCode outside the
/// database apply gate: neither may depend on mutable state protected by that gate.
/// Use immutable identity or stable latch identity.
/// </para>
/// </remarks>
// Deviates from the repo interface-first rule per design decision: Database engines are concrete-first — abstract bases with protected cores and sealed model leaves (owner, 2026-10-04; database-area.md).
public abstract class RecordVersionIndex
{
    /// <summary>
    /// Initializes the adapter.
    /// </summary>
    protected RecordVersionIndex()
    {
    }

    /// <summary>
    /// Initializes an adapter of model-owned memory whose before-images are the keys of its effects.
    /// </summary>
    /// <param name="restoresEntries">Whether a failed statement calls <see cref="OnEntryRolledBackCore"/>
    /// for each effect it recorded with the adapter.</param>
    protected RecordVersionIndex(bool restoresEntries)
    {
        RestoresEntries = restoresEntries;
    }

    internal bool RestoresEntries { get; }

    /// <summary>
    /// Physically erases an entry only when its current writer matches the
    /// aborted writer; an absent or differently stamped entry is unchanged.
    /// </summary>
    /// <param name="transaction">The active storage bracket.</param>
    /// <param name="key">The encoded index key copied when the effect was recorded.</param>
    /// <param name="entryReference">The entry's record reference.</param>
    /// <param name="writer">The aborted writer whose entry may be erased.</param>
    /// <param name="cancellationToken">Cancels the operation.</param>
    /// <returns>A task representing completion of the index mutation.</returns>
    /// <exception cref="ArgumentNullException"><paramref name="transaction"/> is null.</exception>
    public ValueTask EraseAsync(StorageTransaction transaction, ReadOnlyMemory<byte> key, ulong entryReference, TransactionSequence writer, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(transaction);
        return EraseCoreAsync(transaction, key, entryReference, writer, cancellationToken);
    }

    /// <summary>
    /// Clears an entry's deleter only when it matches the aborted writer; an
    /// absent or differently stamped entry is unchanged.
    /// </summary>
    /// <param name="transaction">The active storage bracket.</param>
    /// <param name="key">The encoded index key copied when the effect was recorded.</param>
    /// <param name="entryReference">The entry's record reference.</param>
    /// <param name="writer">The aborted writer whose tombstone may be cleared.</param>
    /// <param name="cancellationToken">Cancels the operation.</param>
    /// <returns>A task representing completion of the index mutation.</returns>
    /// <exception cref="ArgumentNullException"><paramref name="transaction"/> is null.</exception>
    public ValueTask ClearDeleterAsync(StorageTransaction transaction, ReadOnlyMemory<byte> key, ulong entryReference, TransactionSequence writer, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(transaction);
        return ClearDeleterCoreAsync(transaction, key, entryReference, writer, cancellationToken);
    }

    internal void StatementRolledBack() => OnStatementRolledBackCore();

    internal void EntryRolledBack(ReadOnlyMemory<byte> key, ulong entryReference, TransactionSequence writer)
        => OnEntryRolledBackCore(key, entryReference, writer);

    /// <summary>Compensates model-owned memory after the containing physical statement rolls back.</summary>
    /// <remarks>
    /// The pages are already restored. Index adapters can invalidate cached counts and reversible
    /// maintenance adapters can restore their before-images. Each action must be idempotent. An
    /// adapter runs once for a failed statement, however many effects the statement recorded with it.
    /// </remarks>
    protected internal virtual void OnStatementRolledBackCore() { }

    /// <summary>
    /// Restores the before-image of one effect after the containing physical statement rolls back.
    /// </summary>
    /// <param name="key">The before-image the effect was recorded with. It is valid for the call.</param>
    /// <param name="entryReference">The reference the effect was recorded with.</param>
    /// <param name="writer">The writer whose statement failed.</param>
    /// <remarks>
    /// Runs newest effect first, for an adapter created to restore its entries. Such an adapter records
    /// only while an undo marker is live: a before-image that cannot be read back from temporary
    /// storage keeps the transaction fenced until its owner rolls back to a marker or ends it.
    /// </remarks>
    protected virtual void OnEntryRolledBackCore(ReadOnlyMemory<byte> key, ulong entryReference, TransactionSequence writer) { }

    /// <summary>
    /// Erases the entry when its writer stamp is <paramref name="writer"/> (see <see cref="EraseAsync"/>).
    /// </summary>
    /// <param name="transaction">The active storage bracket; never null.</param>
    /// <param name="key">The encoded index key.</param>
    /// <param name="entryReference">The entry's record reference.</param>
    /// <param name="writer">The aborted writer.</param>
    /// <param name="cancellationToken">Cancels the operation.</param>
    /// <returns>A task representing completion of the index mutation.</returns>
    protected abstract ValueTask EraseCoreAsync(StorageTransaction transaction, ReadOnlyMemory<byte> key, ulong entryReference, TransactionSequence writer, CancellationToken cancellationToken);

    /// <summary>
    /// Clears the entry's deleter when it is <paramref name="writer"/> (see <see cref="ClearDeleterAsync"/>).
    /// </summary>
    /// <param name="transaction">The active storage bracket; never null.</param>
    /// <param name="key">The encoded index key.</param>
    /// <param name="entryReference">The entry's record reference.</param>
    /// <param name="writer">The aborted writer.</param>
    /// <param name="cancellationToken">Cancels the operation.</param>
    /// <returns>A task representing completion of the index mutation.</returns>
    protected abstract ValueTask ClearDeleterCoreAsync(StorageTransaction transaction, ReadOnlyMemory<byte> key, ulong entryReference, TransactionSequence writer, CancellationToken cancellationToken);
}

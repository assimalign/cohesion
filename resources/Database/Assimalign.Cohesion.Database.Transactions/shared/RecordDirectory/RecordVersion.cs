using System.Diagnostics;
using System.Threading;

// Deviates from the repo RootNamespace rule per design decision: the version directory of a catalog
// is compiled into each model. No instance crosses an assembly boundary.
namespace Assimalign.Cohesion.Database.Transactions.Internal;

/// <summary>
/// One stored version of a named record: its place, its content, the transaction that wrote it and the
/// one that deleted it.
/// </summary>
/// <typeparam name="TRecord">The content of the record without its parent and its name.</typeparam>
internal sealed class RecordVersion<TRecord>
{
    [DebuggerBrowsable(DebuggerBrowsableState.Never)]
    private ulong _deleter;

    public RecordVersion(ulong location, TransactionSequence writer, TRecord record)
    {
        Location = location;
        Writer = writer;
        Record = record;
    }

    /// <summary>
    /// Gets the packed page and slot of the stored record.
    /// </summary>
    public ulong Location { get; }

    /// <summary>
    /// Gets the transaction that wrote the version.
    /// </summary>
    public TransactionSequence Writer { get; }

    /// <summary>
    /// Gets or sets the transaction that replaced or deleted the version, or none.
    /// </summary>
    /// <remarks>
    /// A deletion is entered here after it is stored and before its transaction can commit. A snapshot
    /// that sees the transaction was taken after that, so it finds the deletion.
    /// </remarks>
    public TransactionSequence Deleter
    {
        get => new(Volatile.Read(ref _deleter));
        set => Volatile.Write(ref _deleter, value.Value);
    }

    /// <summary>
    /// Gets the content of the version. It never changes, so all readers share it.
    /// </summary>
    public TRecord Record { get; }

    /// <summary>
    /// Gets or sets the version that was written before this one. A version that leaves the history
    /// keeps it, so that a lookup that stands on that version goes on with the older ones.
    /// </summary>
    public RecordVersion<TRecord>? Previous { get; set; }

    /// <summary>
    /// Gets or sets the version that was written after this one. Only the holder of the directory's
    /// lock reads it.
    /// </summary>
    public RecordVersion<TRecord>? Next { get; set; }
}

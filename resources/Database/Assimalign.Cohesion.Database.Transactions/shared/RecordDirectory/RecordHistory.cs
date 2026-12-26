using System.Threading;

// Deviates from the repo RootNamespace rule per design decision: the version directory of a catalog
// is compiled into each model. No instance crosses an assembly boundary.
namespace Assimalign.Cohesion.Database.Transactions.Internal;

/// <summary>
/// The stored versions of one name, in the order in which they were written.
/// </summary>
/// <remarks>
/// A lookup walks from <see cref="Newest"/> back through <see cref="RecordVersion{TRecord}.Previous"/>
/// without a lock. All members that change something need the lock of the directory. A transaction that
/// writes a name keeps its other writers out until it ends, so the versions of one writer lie side by side.
/// </remarks>
/// <typeparam name="TRecord">The content of a version.</typeparam>
internal sealed class RecordHistory<TRecord>
{
    public RecordHistory(string name)
    {
        Name = name;
    }

    public string Name { get; }

    /// <summary>
    /// Gets the version that was written last, or null when no version is left.
    /// </summary>
    public RecordVersion<TRecord>? Newest
    {
        get => Volatile.Read(ref field);
        private set => Volatile.Write(ref field, value);
    }

    /// <summary>
    /// Gets the version that was written first, or null when no version is left.
    /// </summary>
    public RecordVersion<TRecord>? Oldest { get; private set; }

    /// <summary>
    /// Finds the version that a snapshot sees.
    /// </summary>
    /// <remarks>
    /// The newest version whose writer the snapshot sees decides. When the snapshot sees its deleter
    /// too, the name is deleted, and no older version counts.
    /// </remarks>
    public RecordVersion<TRecord>? Find(TransactionSnapshot snapshot)
    {
        for (var version = Newest; version is not null; version = version.Previous)
        {
            if (!snapshot.IsVisible(version.Writer)) { continue; }
            var deleter = version.Deleter;
            return deleter == TransactionSequence.None || !snapshot.IsVisible(deleter) ? version : null;
        }
        return null;
    }

    /// <summary>
    /// Adds a version as the newest one.
    /// </summary>
    /// <param name="version">The version, which is in no history yet.</param>
    /// <param name="keepOwn">
    /// Whether the earlier versions of the same writer stay in the history. Nobody can see a version
    /// that its own writer has replaced, unless the writer goes back to a savepoint.
    /// </param>
    public void Add(RecordVersion<TRecord> version, bool keepOwn)
    {
        var previous = Newest;
        while (!keepOwn && previous is not null && previous.Writer == version.Writer) { previous = previous.Previous; }
        version.Previous = previous;
        if (previous is null) { Oldest = version; }
        else { previous.Next = version; }

        // Last, because a lookup may take the new version at once.
        Newest = version;
    }

    /// <summary>
    /// Removes a version, when it is in the history.
    /// </summary>
    /// <param name="location">The packed place of the version.</param>
    /// <param name="writer">The transaction that wrote the version.</param>
    /// <param name="undo">Whether the writer takes the version back. Otherwise the purge removes it.</param>
    public void Remove(ulong location, TransactionSequence writer, bool undo)
    {
        if ((undo ? FindUndone(location, writer, writer) : FindPurged(location, writer)) is not { } version) { return; }
        var older = version.Previous;
        var newer = version.Next;
        if (newer is null) { Newest = older; }
        else { newer.Previous = older; }
        if (older is null) { Oldest = newer; }
        else { older.Next = newer; }
    }

    /// <summary>
    /// Takes the deletion of a version back, when the version is in the history.
    /// </summary>
    /// <param name="location">The packed place of the version.</param>
    /// <param name="writer">The transaction that wrote the version.</param>
    /// <param name="deleter">The transaction that takes its deletion back.</param>
    public void Restore(ulong location, TransactionSequence writer, TransactionSequence deleter)
    {
        if (FindUndone(location, writer, deleter) is { } version) { version.Deleter = TransactionSequence.None; }
    }

    // A transaction takes its changes back in reverse order. Its own versions are the newest ones, and
    // the version below them is the only other one that it can have deleted.
    private RecordVersion<TRecord>? FindUndone(ulong location, TransactionSequence writer, TransactionSequence undoing)
    {
        for (var version = Newest; version is not null; version = version.Previous)
        {
            if (version.Location == location && version.Writer == writer) { return version; }
            if (version.Writer != undoing) { return null; }
        }
        return null;
    }

    // The purge takes the oldest versions first. The search ends behind the versions of the writer.
    private RecordVersion<TRecord>? FindPurged(ulong location, TransactionSequence writer)
    {
        bool reached = false;
        for (var version = Oldest; version is not null; version = version.Next)
        {
            if (version.Writer != writer)
            {
                if (reached) { return null; }
                continue;
            }
            if (version.Location == location) { return version; }
            reached = true;
        }
        return null;
    }
}

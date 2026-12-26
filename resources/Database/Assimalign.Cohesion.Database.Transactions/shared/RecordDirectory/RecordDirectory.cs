using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Threading;

// Deviates from the repo RootNamespace rule per design decision: the version directory of a catalog
// is compiled into each model. No instance crosses an assembly boundary.
namespace Assimalign.Cohesion.Database.Transactions.Internal;

/// <summary>
/// All records of one kind in memory: their names, each under its parent, and the history of each name.
/// </summary>
/// <remarks>
/// <para>
/// A lookup takes no lock and reads nothing from the storage. A change and the copy of a portion of
/// names take one lock, which is held for that step alone and never across a storage read, a gate or an
/// await.
/// </para>
/// <para>
/// A reader may still hold the history of a name, or the names of a parent, after the last version is
/// gone and they have left the directory. To that reader the name is absent, as it should be: a version
/// written later commits after the reader's snapshot.
/// </para>
/// </remarks>
/// <typeparam name="TRecord">The content of a record without its parent and its name.</typeparam>
internal sealed class RecordDirectory<TRecord>
{
    private const int portionSize = 256;

    private readonly Lock _sync = new();
    private readonly ConcurrentDictionary<Guid, RecordNames<TRecord>> _parents = new(concurrencyLevel: 1, capacity: 16);

    /// <summary>
    /// Finds the version of a name that a snapshot sees.
    /// </summary>
    public RecordVersion<TRecord>? Find(Guid parent, string name, TransactionSnapshot snapshot) => FindHistory(parent, name)?.Find(snapshot);

    /// <summary>
    /// Finds the history of a name, whichever snapshot sees a version of it.
    /// </summary>
    public RecordHistory<TRecord>? FindHistory(Guid parent, string name) => _parents.TryGetValue(parent, out var names) ? names.Find(name) : null;

    /// <summary>
    /// Gets the number of names under a parent, whichever snapshot sees them.
    /// </summary>
    public int GetNameCount(Guid parent) => _parents.TryGetValue(parent, out var names) ? names.Count : 0;

    /// <summary>
    /// Counts the names of a range under a parent, whichever snapshot sees them. A large count is not exact.
    /// </summary>
    public (int Count, bool IsExact) GetNameCount(Guid parent, RecordNameRange range)
    {
        if (!_parents.TryGetValue(parent, out var names)) { return (0, true); }
        lock (_sync) { return names.GetCount(range); }
    }

    /// <summary>
    /// Adds a stored version of a name as its newest one.
    /// </summary>
    /// <param name="parent">The parent of the name.</param>
    /// <param name="name">The name.</param>
    /// <param name="version">The version.</param>
    /// <param name="keepOwn">Whether the earlier versions of the same writer stay, because it can go back to a savepoint.</param>
    public void Publish(Guid parent, string name, RecordVersion<TRecord> version, bool keepOwn)
    {
        lock (_sync)
        {
            if (!_parents.TryGetValue(parent, out var names)) { _parents[parent] = names = new RecordNames<TRecord>(); }
            var history = names.Find(name);
            if (history is null)
            {
                history = new RecordHistory<TRecord>(name);
                names.Add(history);
            }
            history.Add(version, keepOwn);
        }
    }

    /// <summary>
    /// Removes a version of a name, if it is there. A name without versions goes, and so does a
    /// parent without names.
    /// </summary>
    /// <param name="parent">The parent of the name.</param>
    /// <param name="name">The name.</param>
    /// <param name="location">The packed place of the version.</param>
    /// <param name="writer">The transaction that wrote the version.</param>
    /// <param name="undo">Whether the writer takes the version back. Otherwise the purge removes it.</param>
    public void Remove(Guid parent, string name, ulong location, TransactionSequence writer, bool undo)
    {
        lock (_sync)
        {
            if (!_parents.TryGetValue(parent, out var names) || names.Find(name) is not { } history) { return; }
            history.Remove(location, writer, undo);
            if (history.Newest is not null) { return; }
            names.Remove(history);
            if (names.Count == 0) { _parents.TryRemove(parent, out _); }
        }
    }

    /// <summary>
    /// Takes the deletion of a version back, if the version is there.
    /// </summary>
    /// <param name="parent">The parent of the name.</param>
    /// <param name="name">The name.</param>
    /// <param name="location">The packed place of the version.</param>
    /// <param name="writer">The transaction that wrote the version.</param>
    /// <param name="deleter">The transaction that takes its deletion back.</param>
    public void Restore(Guid parent, string name, ulong location, TransactionSequence writer, TransactionSequence deleter)
    {
        lock (_sync) { FindHistory(parent, name)?.Restore(location, writer, deleter); }
    }

    /// <summary>
    /// Enumerates the versions under a parent that a snapshot sees, in ordinal order of their names or
    /// in the reverse order.
    /// </summary>
    /// <remarks>
    /// The names are read in portions, and changes go on between two portions. A name that the
    /// snapshot sees cannot leave the directory in the meantime.
    /// </remarks>
    /// <param name="parent">The parent of the names.</param>
    /// <param name="snapshot">The snapshot of the reader.</param>
    /// <param name="range">The names to read, or null for all of them.</param>
    /// <param name="descending">Whether the last name comes first.</param>
    /// <param name="cancellationToken">Ends the enumeration between two names.</param>
    public IEnumerable<(string Name, RecordVersion<TRecord> Version)> Enumerate(Guid parent, TransactionSnapshot snapshot,
        RecordNameRange? range = null, bool descending = false, CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        foreach (var history in EnumerateHistories(parent, range, descending))
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (history.Find(snapshot) is { } version) { yield return (history.Name, version); }
        }
    }

    /// <summary>
    /// Enumerates the histories under a parent in ordinal order of their names or in the reverse order,
    /// whichever snapshot sees a version of them.
    /// </summary>
    /// <param name="parent">The parent of the names.</param>
    /// <param name="range">The names to read, or null for all of them.</param>
    /// <param name="descending">Whether the last name comes first.</param>
    public IEnumerable<RecordHistory<TRecord>> EnumerateHistories(Guid parent, RecordNameRange? range = null, bool descending = false)
    {
        if (!_parents.TryGetValue(parent, out var names)) { yield break; }

        // One place more than there are names: a portion that is not full is the last one.
        var portion = new RecordHistory<TRecord>[Math.Min(portionSize, names.Count + 1)];
        while (true)
        {
            int count;
            lock (_sync) { count = names.CopyTo(portion, range, descending); }
            for (int i = 0; i < count; i++) { yield return portion[i]; }
            if (count < portion.Length) { yield break; }

            // The rest of the range begins after the last name that was read.
            string last = portion[^1].Name;
            range ??= new RecordNameRange(null, false, null, false);
            range = descending ? range with { Upper = last, IncludesUpper = false } : range with { Lower = last, IncludesLower = false };
        }
    }

    /// <summary>
    /// Enumerates the place, the writer and the deleter of every version of every name.
    /// </summary>
    public IEnumerable<(ulong Location, TransactionSequence Writer, TransactionSequence Deleter)> EnumerateVersions()
    {
        foreach (var parent in _parents.Keys)
        {
            foreach (var history in EnumerateHistories(parent))
            {
                for (var version = history.Newest; version is not null; version = version.Previous)
                {
                    yield return (version.Location, version.Writer, version.Deleter);
                }
            }
        }
    }
}

using System;

using Assimalign.Cohesion.Database.Indexing.Internal;
using Assimalign.Cohesion.Database.Storage;
using Assimalign.Cohesion.Database.Transactions;

namespace Assimalign.Cohesion.Database.Indexing;

public sealed partial class BTreeIndex
{
    // A full node has twice the entries of one that was just split, so one sample is not enough.
    private const int estimateSamples = 8;

    /// <summary>
    /// Finds the entry of one key that a snapshot sees, without the cost of a cursor.
    /// </summary>
    /// <remarks>
    /// The lookup is one descent. It then reads the entries of the key from the last to the
    /// first, because a later version usually has the larger entry reference. When the snapshot
    /// sees several entries of the key, it returns the one with the largest reference.
    /// The caller retains the snapshot pin, as for a cursor.
    /// </remarks>
    /// <param name="snapshot">The visibility snapshot entries filter through.</param>
    /// <param name="key">The complete encoded key.</param>
    /// <param name="entryReference">The entry reference, or zero when no entry is visible.</param>
    /// <returns>True when the snapshot sees an entry of the key.</returns>
    /// <exception cref="ArgumentNullException"><paramref name="snapshot"/> is null.</exception>
    /// <exception cref="IndexCorruptionException">A tree page is damaged.</exception>
    public bool TryFindVisible(TransactionSnapshot snapshot, ReadOnlySpan<byte> key, out ulong entryReference)
        => FindVisible(snapshot, key, others: false, out entryReference, false, out _) != 0;

    /// <summary>
    /// Finds the entry of one key that a snapshot sees, and tells whether the snapshot sees another one.
    /// </summary>
    /// <remarks>
    /// A unique index has one live entry of a key, but a snapshot can see two. One case is a snapshot
    /// that is older than the index: rows it still sees can share a key. The other case is a
    /// transaction with a fixed snapshot that inserts a key again after another transaction deleted
    /// it, and that passes no held snapshot. The lookup reads the other entries of the key only where one of the two is possible. In an
    /// index that is not unique it always reads them. The caller retains the snapshot pin, as for a cursor.
    /// </remarks>
    /// <param name="snapshot">The visibility snapshot entries filter through.</param>
    /// <param name="key">The complete encoded key.</param>
    /// <param name="entryReference">The largest visible entry reference, or zero when no entry is visible.</param>
    /// <param name="hasOthers">True when the snapshot sees more than one entry of the key.</param>
    /// <returns>True when the snapshot sees an entry of the key.</returns>
    /// <exception cref="ArgumentNullException"><paramref name="snapshot"/> is null.</exception>
    /// <exception cref="IndexCorruptionException">A tree page is damaged.</exception>
    public bool TryFindVisible(TransactionSnapshot snapshot, ReadOnlySpan<byte> key, out ulong entryReference, out bool hasOthers)
    {
        int found = FindVisible(snapshot, key, others: true, out entryReference, false, out _);
        hasOthers = found > 1;
        return found != 0;
    }

    /// <summary>
    /// Reads the visible entry of a unique key, with its own copy of the payload.
    /// </summary>
    /// <param name="snapshot">The caller's pinned snapshot.</param>
    /// <param name="key">The complete encoded key.</param>
    /// <param name="entry">The visible entry, or the default value on a miss.</param>
    /// <returns>Whether a visible entry exists.</returns>
    /// <exception cref="ArgumentNullException">The snapshot is null.</exception>
    public bool TryReadVisible(TransactionSnapshot snapshot, ReadOnlySpan<byte> key, out BTreeEntry entry)
    {
        ArgumentNullException.ThrowIfNull(snapshot);
        return TryReadEntry(snapshot, key, null, copy: true, out entry);
    }

    /// <summary>
    /// Copies the last visible entry of a key and checks for another visible entry
    /// in the same descent. Historical versions may predate a uniqueness check.
    /// </summary>
    /// <param name="snapshot">The caller's pinned snapshot.</param>
    /// <param name="key">The complete encoded key.</param>
    /// <param name="entry">The visible entry and its payload, or the default value on a miss.</param>
    /// <param name="hasOthers">Whether the snapshot sees another entry with this key.</param>
    /// <returns>Whether a visible entry exists.</returns>
    /// <exception cref="ArgumentNullException">The snapshot is null.</exception>
    /// <exception cref="IndexCorruptionException">A tree page is damaged.</exception>
    public bool TryReadVisible(TransactionSnapshot snapshot, ReadOnlySpan<byte> key, out BTreeEntry entry, out bool hasOthers)
    {
        int found = FindVisible(snapshot, key, others: true, out _, true, out entry);
        hasOthers = found > 1;
        return found != 0;
    }

    /// <summary>
    /// Reads the version of a row visible to the caller's snapshot.
    /// </summary>
    /// <param name="snapshot">The caller's pinned snapshot.</param>
    /// <param name="key">The complete encoded key.</param>
    /// <param name="entryReference">The row to read.</param>
    /// <param name="entry">The visible entry, or the default value on a miss.</param>
    /// <returns>Whether a visible version exists.</returns>
    /// <exception cref="ArgumentNullException">The snapshot is null.</exception>
    public bool TryReadVisible(TransactionSnapshot snapshot, ReadOnlySpan<byte> key, ulong entryReference, out BTreeEntry entry)
    {
        ArgumentNullException.ThrowIfNull(snapshot);
        return TryReadEntry(snapshot, key, entryReference, copy: true, out entry);
    }

    /// <summary>
    /// Reads the live version of a row under the caller's row lock.
    /// </summary>
    /// <param name="key">The complete encoded key.</param>
    /// <param name="entryReference">The row to read.</param>
    /// <param name="entry">The live entry, or the default value on a miss.</param>
    /// <returns>Whether the row has a live version under this key.</returns>
    public bool TryReadLive(ReadOnlySpan<byte> key, ulong entryReference, out BTreeEntry entry)
        => TryReadEntry(null, key, entryReference, copy: true, out entry);

    /// <summary>
    /// Finds a row's visible version without copying its payload.
    /// </summary>
    /// <param name="snapshot">The caller's pinned snapshot.</param>
    /// <param name="key">The complete encoded key.</param>
    /// <param name="entryReference">The row to find.</param>
    /// <param name="version">The visible writer and step, or the default value on a miss.</param>
    /// <returns>Whether a visible version exists.</returns>
    /// <exception cref="ArgumentNullException">The snapshot is null.</exception>
    /// <exception cref="IndexCorruptionException">A tree page is damaged.</exception>
    public bool TryFindVisible(TransactionSnapshot snapshot, ReadOnlySpan<byte> key, ulong entryReference,
        out BTreeEntryVersion version)
    {
        ArgumentNullException.ThrowIfNull(snapshot);
        bool found = TryReadEntry(snapshot, key, entryReference, copy: false, out var entry);
        version = entry.Version;
        return found;
    }

    /// <summary>
    /// Finds a row's live version without copying its payload.
    /// </summary>
    /// <param name="key">The complete encoded key.</param>
    /// <param name="entryReference">The row to find.</param>
    /// <param name="version">The live writer and step, or the default value on a miss.</param>
    /// <returns>Whether the row has a live version under this key.</returns>
    /// <exception cref="IndexCorruptionException">A tree page is damaged.</exception>
    public bool TryFindLive(ReadOnlySpan<byte> key, ulong entryReference, out BTreeEntryVersion version)
    {
        bool found = TryReadEntry(null, key, entryReference, copy: false, out var entry);
        version = entry.Version;
        return found;
    }

    // A null snapshot asks for the latest state. Each visit releases its pin before the next.
    private bool TryReadEntry(TransactionSnapshot? snapshot, ReadOnlySpan<byte> key, ulong? reference,
        bool copy, out BTreeEntry entry)
    {
        var lookup = new EntryLookup
        {
            Tree = this,
            Snapshot = snapshot,
            Reference = reference,
            End = reference.HasValue ? BTreeSearchKey.AfterReference(key, reference.Value) : BTreeSearchKey.AfterKey(key),
            Copy = copy,
            FirstLeaf = true,
            Page = RootPageId
        };
        _latch.EnterRead();
        try
        {
            DescentStarted?.Invoke();
            while (lookup.Page >= 0)
            {
                _storage.PageManager.ReadPage((PageId)lookup.Page, ref lookup, ReadEntryPage);
            }
            entry = lookup.Entry;
            return lookup.Found;
        }
        finally { _latch.ExitRead(); }
    }

    private ref struct EntryLookup
    {
        public BTreeIndex Tree;
        public TransactionSnapshot? Snapshot;
        public ulong? Reference;
        public BTreeSearchKey End;
        public bool Copy;
        public bool FirstLeaf;
        public long Page;
        public bool Found;
        public BTreeEntry Entry;
    }

    private static void ReadEntryPage(scoped Span<byte> body, ref EntryLookup lookup)
    {
        var node = lookup.Tree.OpenNode(body, lookup.Page);
        if (!node.IsLeaf)
        {
            lookup.Page = node.GetChildAt(node.FindChildSlot(lookup.End));
            return;
        }

        lookup.Page = -1;
        int end = lookup.FirstLeaf ? node.FindLowerBound(lookup.End) : node.EntryCount;
        for (int index = end - 1; index >= 0; index--)
        {
            var candidate = node.GetLeafEntry(index);
            var position = candidate.Position;
            if (!position.Key.SequenceEqual(lookup.End.Key) ||
                lookup.Reference is { } reference && position.EntryReference != reference) { return; }
            var version = new BTreeEntryVersion(new(position.Writer), position.Step);
            if (lookup.Snapshot is not { } snapshot ? candidate.Deleter != 0
                : !snapshot.IsVisible(version.Writer) || candidate.Deleter != 0 && snapshot.IsVisible(new(candidate.Deleter)))
            { continue; }
            lookup.Entry = new BTreeEntry(position.EntryReference, version, lookup.Copy ? candidate.Payload.ToArray() : default);
            lookup.Found = true;
            return;
        }
        lookup.FirstLeaf = false;
        lookup.Page = node.PrevLeaf;
    }

    // The number of visible entries, at most two, and at most one when the caller does not ask for others.
    private int FindVisible(TransactionSnapshot snapshot, ReadOnlySpan<byte> key, bool others, out ulong entryReference,
        bool copy, out BTreeEntry entry)
    {
        entry = default;
        ArgumentNullException.ThrowIfNull(snapshot);
        var end = BTreeSearchKey.AfterKey(key);
        entryReference = 0;
        int found = 0;
        _latch.EnterRead();
        try
        {
            DescentStarted?.Invoke();
            long page = RootPageId;
            bool firstLeaf = true;
            while (page >= 0)
            {
                using var handle = _storage.PageManager.GetPage((PageId)page);
                var node = OpenNode(handle.Page.AsBodySpan(), page);
                if (!node.IsLeaf) { page = node.GetChildAt(node.FindChildSlot(end)); continue; }
                for (int index = (firstLeaf ? node.FindLowerBound(end) : node.EntryCount) - 1; index >= 0; index--)
                {
                    if (!node.GetKey(index).SequenceEqual(key)) { return found; }
                    if (!IsEntryVisible(node, index, snapshot)) { continue; }
                    if (found != 0) { return 2; }
                    entryReference = node.GetEntryReference(index);
                    if (copy)
                    {
                        var candidate = node.GetLeafEntry(index);
                        var version = new BTreeEntryVersion(new(candidate.Position.Writer), candidate.Position.Step);
                        entry = new BTreeEntry(entryReference, version, candidate.Payload.ToArray());
                    }
                    if (!others || IsOnlyVisible(node, index, snapshot)) { return 1; }
                    found = 1;
                }
                firstLeaf = false;
                page = node.PrevLeaf; // The leaf is empty, or the entries of the key start on the leaf before.
            }
            return found;
        }
        finally { _latch.ExitRead(); }
    }

    // Before a live entry was written to a unique index, every other entry of its key was deleted, and the
    // key lock kept the inserter waiting for the end of the deleter. A replacement keeps the same
    // row under this key. Its row lock orders it after the preceding writer, all the way back to
    // that insert. So a snapshot that sees the writer sees the deleters. Exceptions
    // are the snapshot's own writes, which it sees at any time, and entries from
    // before the index, because the build compares live rows only.
    private bool IsOnlyVisible(in BTreeNode node, int index, TransactionSnapshot snapshot)
        => IsUnique && node.GetDeleter(index) == 0 && node.GetWriter(index) != snapshot.Owner.Value &&
            (_creator is not { } creator || creator != snapshot.Owner && snapshot.IsVisible(creator));

    /// <summary>
    /// Estimates the physical entries of a range from at most ten pages on each level of the tree,
    /// whatever the size of the range.
    /// </summary>
    /// <remarks>
    /// The descents to the two bounds count what lies beside their paths. Up to eight nodes, evenly
    /// spread between them, sample how full a node of the level is. Dead entries count. Use
    /// <see cref="CountRange"/> where the number must be exact or must leave them out.
    /// </remarks>
    /// <param name="range">Key bounds.</param>
    /// <returns>An estimate, exact when at most eight nodes of each level lie between the two paths.</returns>
    /// <exception cref="IndexCorruptionException">A tree page is damaged.</exception>
    public long EstimateRange(IndexKeyRange range)
    {
        var low = range.Start is { } start
            ? range.IsStartInclusive ? BTreeSearchKey.AtKey(start.Encoded.Span) : BTreeSearchKey.AfterKey(start.Encoded.Span)
            : BTreeSearchKey.AtKey(default);
        var high = range.End is { } end
            ? range.IsEndInclusive ? BTreeSearchKey.AfterKey(end.Encoded.Span) : BTreeSearchKey.AtKey(end.Encoded.Span)
            : BTreeSearchKey.AtKey(default);
        Span<long> samples = stackalloc long[estimateSamples];
        Span<long> children = stackalloc long[estimateSamples];
        _latch.EnterRead();
        try
        {
            long first = RootPageId, last = RootPageId;
            double between = 0; // Nodes of the current level strictly between the two paths.
            int sampled = 0;
            while (true)
            {
                using var firstHandle = _storage.PageManager.GetPage((PageId)first);
                using var lastHandle = first == last ? null : _storage.PageManager.GetPage((PageId)last);
                var firstNode = OpenNode(firstHandle.Page.AsBodySpan(), first);
                var lastNode = lastHandle is null ? firstNode : OpenNode(lastHandle.Page.AsBodySpan(), last);
                bool leaf = firstNode.IsLeaf;
                int from = Position(firstNode, low, range.Start.HasValue, first: true);

                // On a shared page, check the neighbors of the lower bound before searching again.
                if (first == last)
                {
                    int count = firstNode.EntryCount;
                    if (leaf)
                    {
                        if (!range.End.HasValue) { return count - from; }
                        if (from == count || firstNode.CompareToEntry(high, from) <= 0) { return 0; }
                        if (from + 1 == count || firstNode.CompareToEntry(high, from + 1) <= 0) { return 1; }
                        return firstNode.FindLowerBound(high) - from;
                    }
                    if (from == count || range.End.HasValue && firstNode.CompareToSeparator(high, from) < 0)
                    {
                        // The end is in the same child or to its left.
                        if (range.End.HasValue && from > 0 && firstNode.CompareToSeparator(high, from - 1) < 0)
                        { return 0; }
                        first = last = firstNode.GetChildAt(from - 1);
                        continue;
                    }
                }
                int to = Position(lastNode, high, range.End.HasValue, first: false);

                // Beside the first path everything after it belongs to the range, beside the last one
                // everything before it.
                int after = first == last ? to - from - 1 : firstNode.EntryCount - from;
                int before = first == last ? 0 : to;
                double total = 0;
                for (int i = 0; i < sampled; i++) { total += Count(samples[i]); }
                double middle = sampled == 0 ? 0 : between * total / sampled;
                double inside = after + middle + before;
                if (leaf) { return (long)Math.Round(inside); }

                int chosen = (int)Math.Clamp(inside, 0, estimateSamples);
                for (int i = 0; i < chosen; i++)
                {
                    double position = (i + 0.5) * inside / chosen;
                    if (position < after) { children[i] = firstNode.GetChildAt(from + (int)position); }
                    else if (position >= after + middle) { children[i] = lastNode.GetChildAt(Math.Min((int)(position - after - middle), to - 1) - 1); }
                    else
                    {
                        double share = (position - after) / middle * sampled;
                        int sample = Math.Min((int)share, sampled - 1);
                        children[i] = Child(samples[sample], share - sample);
                    }
                }
                children.CopyTo(samples);
                sampled = chosen;
                between = inside;
                first = firstNode.GetChildAt(from - 1);
                last = lastNode.GetChildAt(to - 1);
            }
        }
        finally { _latch.ExitRead(); }

        // The ordinal of the child a bound descends into, or of the first entry at or after it on a leaf.
        static int Position(in BTreeNode node, in BTreeSearchKey bound, bool bounded, bool first)
            => node.IsLeaf ? bounded ? node.FindLowerBound(bound) : first ? 0 : node.EntryCount
                : bounded ? node.FindChildSlot(bound) + 1 : first ? 0 : node.EntryCount;

        // The entries of a leaf or the children of an interior node.
        int Count(long page)
        {
            using var handle = _storage.PageManager.GetPage((PageId)page);
            var node = OpenNode(handle.Page.AsBodySpan(), page);
            return node.EntryCount + (node.IsLeaf ? 0 : 1);
        }

        long Child(long page, double share)
        {
            using var handle = _storage.PageManager.GetPage((PageId)page);
            var node = OpenNode(handle.Page.AsBodySpan(), page);
            return node.GetChildAt(Math.Min((int)(share * (node.EntryCount + 1)), node.EntryCount) - 1);
        }
    }

    /// <summary>
    /// Reads the key of one entry at a place in the order of the index.
    /// </summary>
    /// <remarks>
    /// One descent finds the place. It takes all children of a node for equally large, so the place is
    /// near the asked one and not exact. Dead entries count. A few keys, each with
    /// <see cref="EstimateRange"/> over its first part, tell how many entries have this part in common.
    /// </remarks>
    /// <param name="place">The place, from 0 for the first entry to 1 for the last one.</param>
    /// <param name="key">A copy of the key, or the default when no entry was found.</param>
    /// <returns>False when the leaf at this place holds no entry.</returns>
    /// <exception cref="ArgumentOutOfRangeException"><paramref name="place"/> is not between 0 and 1.</exception>
    /// <exception cref="IndexCorruptionException">A tree page is damaged.</exception>
    public bool TrySampleKey(double place, out IndexKey key)
    {
        ArgumentOutOfRangeException.ThrowIfLessThan(place, 0);
        ArgumentOutOfRangeException.ThrowIfGreaterThan(place, 1);
        key = default;
        _latch.EnterRead();
        try
        {
            DescentStarted?.Invoke();
            long page = RootPageId;
            while (true)
            {
                using var handle = _storage.PageManager.GetPage((PageId)page);
                var node = OpenNode(handle.Page.AsBodySpan(), page);
                int count = node.EntryCount + (node.IsLeaf ? 0 : 1);
                if (count == 0) { return false; }
                place *= count;
                int index = Math.Min((int)place, count - 1);
                if (node.IsLeaf)
                {
                    key = new IndexKey(node.GetKey(index).ToArray());
                    return true;
                }
                place -= index;
                page = node.GetChildAt(index - 1);
            }
        }
        finally { _latch.ExitRead(); }
    }
}

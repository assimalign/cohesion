using System;
using System.Buffers.Binary;
using System.Diagnostics;
using System.Runtime.CompilerServices;

namespace Assimalign.Cohesion.Database.Indexing;

/// <summary>
/// Collects inserts and deletes for one tree. Change numbers start at zero and follow input
/// order, including when the tree applies the changes in a different order.
/// </summary>
/// <remarks>
/// The set copies the input bytes. Use it from one caller at a time and leave it unchanged
/// throughout application, including between ranges. Read results before calling
/// <see cref="Clear"/>.
/// </remarks>
[DebuggerDisplay("{Count} changes")]
[DebuggerTypeProxy(typeof(DebugView))]
public sealed class BTreeChangeSet
{
    private byte[] _bytes = [];
    private Change[] _changes = [];
    private int[] _order = [];
    private int _used;
    private bool _ascending = true;
    private bool _sorted;

    /// <summary>
    /// Gets the number of changes.
    /// </summary>
    public int Count { get; private set; }

    /// <summary>
    /// Gets the bytes retained in the set's buffers, including spare capacity and array
    /// headers on a 64-bit runtime. An unordered set can grow its sort buffer on first use.
    /// </summary>
    public long AllocatedBytes => BufferBytes(_bytes) + BufferBytes(_changes) + BufferBytes(_order);

    /// <summary>
    /// Adds an insertion and copies the key and payload.
    /// </summary>
    /// <param name="key">The encoded key.</param>
    /// <param name="entryReference">The reference to insert.</param>
    /// <param name="step">The step of the version being inserted.</param>
    /// <param name="payload">The optional leaf payload.</param>
    /// <returns>The change number.</returns>
    /// <exception cref="IndexException">The key or payload is too large.</exception>
    public int AddInsert(ReadOnlySpan<byte> key, ulong entryReference, uint step,
        ReadOnlySpan<byte> payload = default)
    {
        BTreeIndex.ValidateEntry(key.Length, payload.Length);
        return Add(key, entryReference, step, payload, delete: false);
    }

    /// <summary>
    /// Adds a deletion and copies the key.
    /// </summary>
    /// <param name="key">The encoded key.</param>
    /// <param name="entryReference">The reference whose live version should be marked.</param>
    /// <returns>The change number.</returns>
    public int AddDelete(ReadOnlySpan<byte> key, ulong entryReference)
        => Add(key, entryReference, 0, default, delete: true);

    /// <summary>
    /// Gets the original change number at a position in sorted order. Sorts on first use
    /// if the changes arrived out of order.
    /// </summary>
    /// <param name="position">The zero-based position in sorted order.</param>
    /// <returns>The number returned when adding the change.</returns>
    /// <exception cref="ArgumentOutOfRangeException">There is no such position.</exception>
    public int NumberAt(int position)
    {
        ArgumentOutOfRangeException.ThrowIfGreaterThanOrEqual((uint)position, (uint)Count,
            nameof(position));
        Sort();
        return _ascending ? position : _order[position];
    }

    /// <summary>
    /// Gets the key of a change. The borrowed bytes are valid until the set is cleared.
    /// </summary>
    /// <param name="number">The change number returned when adding the change.</param>
    /// <returns>The key, suitable for recording in the undo ledger.</returns>
    /// <exception cref="ArgumentOutOfRangeException">There is no such change.</exception>
    public IndexKey GetKey(int number)
    {
        ref var change = ref At(number);
        return new IndexKey(_bytes.AsMemory(change.Offset, change.KeyLength));
    }

    /// <summary>
    /// Gets the reference of a change.
    /// </summary>
    /// <param name="number">The change number returned when adding the change.</param>
    /// <returns>The entry reference.</returns>
    /// <exception cref="ArgumentOutOfRangeException">There is no such change.</exception>
    public ulong GetEntryReference(int number) => At(number).Reference;

    /// <summary>
    /// Gets the result of a delete after successful application.
    /// </summary>
    /// <param name="number">The change number returned when adding the change.</param>
    /// <returns>The marked version, or null if the change marked no entry.</returns>
    /// <exception cref="ArgumentOutOfRangeException">There is no such change.</exception>
    public BTreeEntryVersion? GetDeletedVersion(int number) => At(number).Deleted;

    /// <summary>
    /// Discards all changes and results, keeping the buffers for the next set.
    /// </summary>
    public void Clear()
    {
        Count = 0;
        _used = 0;
        _ascending = true;
        _sorted = false;
    }

    // A deterministic interleaving point for tests, outside the tree latch.
    internal Action? BetweenLeaves { get; set; }

    internal ref Change Ordered(int position)
        => ref _changes[_ascending ? position : _order[position]];

    internal bool SameGroup(int position, bool unique)
    {
        ref var left = ref Ordered(position - 1);
        ref var right = ref Ordered(position);
        return (unique || left.Reference == right.Reference)
            && left.Prefix == right.Prefix && Key(left).SequenceEqual(Key(right));
    }

    internal ReadOnlySpan<byte> Key(in Change change)
        => _bytes.AsSpan(change.Offset, change.KeyLength);

    internal ReadOnlySpan<byte> Payload(in Change change)
        => _bytes.AsSpan(change.Offset + change.KeyLength, change.PayloadLength);

    internal void Sort()
    {
        if (_ascending || _sorted) { return; }
        if (_order.Length < Count) { _order = new int[_changes.Length]; }
        for (int i = 0; i < Count; i++) { _order[i] = i; }
        _order.AsSpan(0, Count).Sort(Compare);
        _sorted = true;
    }

    private ref Change At(int number)
    {
        ArgumentOutOfRangeException.ThrowIfGreaterThanOrEqual((uint)number, (uint)Count);
        return ref _changes[number];
    }

    private int Add(ReadOnlySpan<byte> key, ulong reference, uint step, ReadOnlySpan<byte> payload,
        bool delete)
    {
        int end = checked(_used + key.Length + payload.Length);
        if (end > _bytes.Length) { Array.Resize(ref _bytes, Grow(_bytes.Length, end)); }
        if (Count == _changes.Length) { Array.Resize(ref _changes, Grow(Count, Count + 1)); }

        key.CopyTo(_bytes.AsSpan(_used));
        payload.CopyTo(_bytes.AsSpan(_used + key.Length));
        _changes[Count] = new Change
        {
            Prefix = Prefix(key),
            Offset = _used,
            KeyLength = key.Length,
            PayloadLength = delete ? -1 : payload.Length,
            Reference = reference,
            Step = step
        };
        if (_ascending && Count != 0 && Compare(Count - 1, Count) > 0) { _ascending = false; }
        _used = end;
        _sorted = false;
        return Count++;
    }

    private static int Grow(int capacity, int required)
        => Math.Max(required, (int)Math.Clamp(capacity * 2L, 16, Array.MaxLength));

    private static long BufferBytes<T>(T[] buffer)
        => buffer.Length == 0 ? 0 : (24L + buffer.LongLength * Unsafe.SizeOf<T>() + 7) & ~7L;

    private static ulong Prefix(ReadOnlySpan<byte> key)
    {
        if (key.Length >= sizeof(ulong)) { return BinaryPrimitives.ReadUInt64BigEndian(key); }
        ulong prefix = 0;
        foreach (byte value in key) { prefix = (prefix << 8) | value; }
        return prefix << (8 * (sizeof(ulong) - key.Length));
    }

    // A delete searches just past the reference, after every step. Equal deletes
    // keep input order so that the first of them receives the live version.
    private int Compare(int left, int right)
    {
        ref var a = ref _changes[left];
        ref var b = ref _changes[right];
        int comparison = a.Prefix.CompareTo(b.Prefix);
        if (comparison != 0) { return comparison; }
        comparison = Key(a).SequenceCompareTo(Key(b));
        if (comparison != 0) { return comparison; }
        comparison = a.Reference.CompareTo(b.Reference);
        if (comparison != 0) { return comparison; }
        if (a.IsDelete != b.IsDelete) { return a.IsDelete ? 1 : -1; }
        if (a.IsDelete) { return left.CompareTo(right); }
        comparison = a.Step.CompareTo(b.Step);
        return comparison != 0 ? comparison : left.CompareTo(right);
    }

    internal struct Change
    {
        internal ulong Prefix;
        internal ulong Reference;
        internal int Offset;
        internal int KeyLength;
        internal int PayloadLength;
        internal uint Step;
        private ulong _deletedWriter;
        internal readonly bool IsDelete => PayloadLength < 0;

        // Deletes have no payload. Reserve a second negative length for a marked
        // physical mapping, whose writer is zero just like a missing version.
        private const int markedPhysical = -2;

        internal BTreeEntryVersion? Deleted
        {
            readonly get => _deletedWriter != 0 || PayloadLength == markedPhysical
                ? new BTreeEntryVersion(new(_deletedWriter), Step) : null;
            set
            {
                _deletedWriter = value?.Writer.Value ?? 0;
                Step = value?.Step ?? 0;
                PayloadLength = value.HasValue && _deletedWriter == 0 ? markedPhysical : -1;
            }
        }
    }

    private sealed class DebugView
    {
        private readonly BTreeChangeSet _set;

        public DebugView(BTreeChangeSet set) { _set = set; }

        public int Count => _set.Count;
        public long AllocatedBytes => _set.AllocatedBytes;
    }
}

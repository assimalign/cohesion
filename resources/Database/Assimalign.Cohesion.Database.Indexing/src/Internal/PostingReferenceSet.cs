using System;
using System.Collections.Generic;
using System.Diagnostics;

namespace Assimalign.Cohesion.Database.Indexing.Internal;

/// <summary>
/// The document references of one sorted posting build, kept to prove that each posting belongs to a
/// document of the build.
/// </summary>
/// <remarks>
/// A model packs a page and a slot into a reference, so the documents of one page are close together.
/// One group of 16 bytes covers 64 neighboring references. The caller grants the memory of the groups.
/// After its first refusal the set keeps the references up to that point and no later one.
/// </remarks>
[DebuggerDisplay("Posting reference set")]
[DebuggerTypeProxy(typeof(DebugView))]
internal sealed class PostingReferenceSet
{
    internal const int SegmentGroups = 256;

    // An array header and its entry in the list come on top of the groups.
    internal const long SegmentBytes = SegmentGroups * 16L + 32;

    private readonly List<Group[]> _segments = [];
    private Func<long, bool>? _reserveMemory;
    private ulong _first;
    private ulong _last;
    private ulong _count;
    private int _groups;

    internal PostingReferenceSet(Func<long, bool>? reserveMemory)
    {
        _reserveMemory = reserveMemory;
    }

    /// <summary>
    /// Adds a reference. The caller adds them in strictly ascending order.
    /// </summary>
    internal void Add(ulong reference)
    {
        if (_count++ == 0) { _first = reference; }
        _last = reference;
        if (_reserveMemory is null) { return; }
        ulong number = reference >> 6;
        if (_groups == 0 || At(_groups - 1).Number != number)
        {
            if (_groups == _segments.Count * SegmentGroups)
            {
                if (!_reserveMemory(SegmentBytes)) { _reserveMemory = null; return; }
                _segments.Add(new Group[SegmentGroups]);
            }
            At(_groups++).Number = number;
        }
        At(_groups - 1).Members |= 1UL << (int)(reference & 63);
    }

    /// <summary>
    /// Tells whether the set knows that a reference was added. False also when it had no memory to keep it.
    /// </summary>
    internal bool Contains(ulong reference)
    {
        if (reference < _first || reference > _last) { return false; }
        // References without a gap need no group.
        if (_last - _first == _count - 1) { return true; }
        if (_groups == 0) { return false; }
        ulong number = reference >> 6;
        int low = 0, high = _groups - 1;
        while (low < high)
        {
            int middle = low + ((high - low) >> 1);
            if (At(middle).Number < number) { low = middle + 1; }
            else { high = middle; }
        }
        ref var group = ref At(low);
        return group.Number == number && (group.Members >> (int)(reference & 63) & 1) != 0;
    }

    private ref Group At(int index) => ref _segments[index / SegmentGroups][index % SegmentGroups];

    private struct Group
    {
        internal ulong Number;
        internal ulong Members;
    }

    private sealed class DebugView
    {
        private readonly PostingReferenceSet _target;

        public DebugView(PostingReferenceSet target)
        {
            _target = target;
        }

        public ulong Count => _target._count;
        public int Groups => _target._groups;
    }
}

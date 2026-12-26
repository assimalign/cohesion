using System;
using System.Diagnostics;
using System.Numerics;

namespace Assimalign.Cohesion.Database.Transactions.Internal;

// A set that can answer yes by chance and never answers no for a member. Sixteen bits and four
// probes a member keep the chance near one in 400. The size stops at 64 MiB, which holds 33
// million members at that rate. It starts at 8 KiB, so a few members have hardly any chance hit.
[DebuggerDisplay("TombstoneFilter")]
[DebuggerTypeProxy(typeof(DebugView))]
internal sealed class TombstoneFilter
{
    private const long minimumBits = 8 * 1024 * 8;
    private const long maximumBits = 64L * 1024 * 1024 * 8;
    private const int probes = 4;
    private readonly ulong[] _bits;

    internal TombstoneFilter(long members)
    {
        long bits = Math.Clamp(members, minimumBits / 16, maximumBits / 16) * 16;
        _bits = new ulong[BitOperations.RoundUpToPowerOf2((ulong)bits) / 64];
    }

    internal void Add(ulong hash)
    {
        var (bit, step) = Start(hash);
        for (int i = 0; i < probes; i++, bit += step) { Word(bit) |= 1UL << (int)(bit % 64); }
    }

    internal bool Contains(ulong hash)
    {
        var (bit, step) = Start(hash);
        for (int i = 0; i < probes; i++, bit += step)
        {
            if ((Word(bit) & (1UL << (int)(bit % 64))) == 0) { return false; }
        }
        return true;
    }

    private ref ulong Word(uint bit) => ref _bits[bit / 64 & (uint)(_bits.Length - 1)];

    // Spreads near values, such as the slots of one page, over the whole set.
    private static (uint Bit, uint Step) Start(ulong hash)
    {
        hash = (hash ^ hash >> 32) * 0x9E3779B97F4A7C15UL;
        hash = (hash ^ hash >> 29) * 0xBF58476D1CE4E5B9UL;
        hash ^= hash >> 32;
        return ((uint)hash, (uint)(hash >> 32) | 1);
    }

    private sealed class DebugView
    {
        public DebugView(TombstoneFilter value) { _ = value; }
    }
}

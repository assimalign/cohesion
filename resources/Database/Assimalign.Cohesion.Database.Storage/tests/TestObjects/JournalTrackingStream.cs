using System;
using System.IO;

namespace Assimalign.Cohesion.Database.Storage.Tests.TestObjects;

/// <summary>Exact cumulative work at a test journal's write and truncation points.</summary>
internal readonly record struct JournalCounters(long Written, int Truncations, long Largest);

/// <summary>A test journal whose complete checkpoint cycles remain observable.</summary>
internal class JournalTrackingStream : MemoryStream
{
    private readonly object _counterGate = new();
    private JournalCounters _counters;
    internal long UsedLength { get; private set; }

    internal JournalCounters Counters { get { lock (_counterGate) { return _counters; } } }

    public override void Write(byte[] buffer, int offset, int count)
    {
        lock (_counterGate)
        {
            long start = Position;
            base.Write(buffer, offset, count);
            // A zero fill reserves capacity, without advancing the end of the
            // log. A write at zero restarts a retained file without SetLength.
            if (count >= 65536 && buffer.AsSpan(offset, count).IndexOfAnyExcept((byte)0) < 0) { return; }
            bool restart = start == 0 && UsedLength != 0;
            UsedLength = start + count;
            _counters = _counters with
            {
                Written = _counters.Written + count,
                Truncations = _counters.Truncations + (restart ? 1 : 0),
                Largest = Math.Max(_counters.Largest, UsedLength),
            };
        }
    }

    // MemoryStream's derived-type span path calls the array overload; funnel explicitly so
    // all overloads count once, including the fault-injecting subclasses' successful writes.
    public override void Write(ReadOnlySpan<byte> buffer) => Write(buffer.ToArray(), 0, buffer.Length);
    public override void WriteByte(byte value) => Write([value], 0, 1);

    public override void SetLength(long value)
    {
        lock (_counterGate)
        {
            long previous = UsedLength;
            base.SetLength(value);
            UsedLength = Math.Min(UsedLength, value);
            _counters = _counters with
            {
                Truncations = _counters.Truncations + (value < previous ? 1 : 0),
                Largest = Math.Max(_counters.Largest, UsedLength),
            };
        }
    }
}

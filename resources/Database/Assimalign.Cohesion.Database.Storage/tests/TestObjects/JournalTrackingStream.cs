using System;
using System.Buffers.Binary;
using System.IO;

namespace Assimalign.Cohesion.Database.Storage.Tests.TestObjects;

/// <summary>Exact cumulative work at a test journal's write and truncation points.</summary>
internal readonly record struct JournalCounters(long Written, int Truncations, long Largest);

/// <summary>A test journal whose complete checkpoint cycles remain observable.</summary>
internal class JournalTrackingStream : MemoryStream
{
    private readonly object _counterGate = new();
    private JournalCounters _counters;
    private bool _pieceFile;
    private int _continued;
    private int _splitType = -1;
    private long _firstChanged = long.MaxValue;
    private long _endChanged;
    internal MemoryStream Confirmed { get; } = new();

    internal JournalCounters Counters { get { lock (_counterGate) { return _counters; } } }

    // Reuse can overwrite a lower slot while higher slots still hold confirmed
    // frames. Keep the confirmed contents, including any reservation and cuts.
    internal void Confirm()
    {
        lock (_counterGate)
        {
            Confirmed.SetLength(Length);
            long end = Math.Min(_endChanged, Length);
            if (_firstChanged < end)
            {
                Confirmed.Position = _firstChanged;
                Confirmed.Write(GetBuffer(), (int)_firstChanged, (int)(end - _firstChanged));
            }
            _firstChanged = long.MaxValue;
            _endChanged = 0;
        }
    }

    internal T CopyJournal<T>(T target, bool confirmedOnly = false) where T : JournalTrackingStream
    {
        lock (_counterGate)
        {
            target.Write(confirmedOnly ? Confirmed.ToArray() : ToArray());
            target.Position = 0;
            target.Confirmed.Write(Confirmed.ToArray());
            return target;
        }
    }

    public override void Write(byte[] buffer, int offset, int count)
    {
        lock (_counterGate)
        {
            long start = Position;
            base.Write(buffer, offset, count);
            _firstChanged = Math.Min(_firstChanged, start);
            _endChanged = Math.Max(_endChanged, Position);
            _counters = _counters with { Largest = Math.Max(_counters.Largest, Length) };

            var bytes = buffer.AsSpan(offset, count);
            if (count >= JournalFrames.PieceHeader && start % JournalFrames.PieceHeader == 0
                && BinaryPrimitives.ReadUInt32LittleEndian(bytes) == JournalFrames.PieceMark)
            {
                _pieceFile = true;
                // A longer write is a copy of a file on reopen.
                _continued = count == JournalFrames.PieceHeader ? BinaryPrimitives.ReadInt32LittleEndian(bytes[20..]) : 0;
                return;
            }
            if (_pieceFile && count == 24 && start % JournalFrames.PieceHeader == 32) { return; }
            if (_pieceFile && count > _continued && bytes.IndexOfAnyExcept((byte)0) < 0) { return; }
            int checkpoints = _pieceFile ? CountCheckpoints(bytes) : 0;
            _counters = _counters with
            {
                Written = _counters.Written + count,
                Truncations = _counters.Truncations + checkpoints,
            };
        }
    }

    // Count a checkpoint on the write of its type byte. Its prefix and
    // remaining payload can be in different physical slots.
    private int CountCheckpoints(ReadOnlySpan<byte> bytes)
    {
        const int typeOffset = 8 + 1 + 2 * sizeof(long);
        int count = 0;
        if (_splitType >= 0 && _splitType < _continued && _splitType < bytes.Length)
        {
            if (bytes[_splitType] == (byte)JournalRecordType.Checkpoint) { count++; }
        }
        _splitType = -1;
        int i = _continued;
        _continued = 0;
        while (i < bytes.Length)
        {
            var frame = bytes[i..];
            if (frame.Length <= typeOffset)
            {
                _splitType = typeOffset - frame.Length;
                break;
            }
            if (frame[typeOffset] == (byte)JournalRecordType.Checkpoint) { count++; }
            int body = BinaryPrimitives.ReadInt32LittleEndian(frame);
            if (body < 26 || body > frame.Length - 12) { break; }
            i += body + 12;
        }
        return count;
    }

    // MemoryStream's derived-type span path calls the array overload; funnel explicitly so
    // all overloads count once, including the fault-injecting subclasses' successful writes.
    public override void Write(ReadOnlySpan<byte> buffer) => Write(buffer.ToArray(), 0, buffer.Length);
    public override void WriteByte(byte value) => Write([value], 0, 1);

    public override void SetLength(long value)
    {
        lock (_counterGate)
        {
            long previous = Length;
            base.SetLength(value);
            _firstChanged = Math.Min(_firstChanged, Math.Min(previous, value));
            _endChanged = Math.Max(_endChanged, Math.Max(previous, value));
            _counters = _counters with
            {
                Truncations = _counters.Truncations + (!_pieceFile && value < previous ? 1 : 0),
                Largest = Math.Max(_counters.Largest, Length),
            };
        }
    }
}

using System;
using System.Buffers.Binary;
using System.Diagnostics;
using System.IO;
using System.Text;

namespace Assimalign.Cohesion.Database.Graph.Internal;

/// <summary>
/// Reads the fields of a stored graph record from its bytes, without a copy of them.
/// </summary>
/// <remarks>
/// Every field is checked against the bytes that are left before it is read. A damaged field ends in one of the
/// exceptions that <see cref="GraphRecordCodec"/> reports as a corrupt record.
/// </remarks>
[DebuggerDisplay("GraphRecordReader Position={Position} Remaining={Remaining}")]
[DebuggerTypeProxy(typeof(DebugView))]
internal ref struct GraphRecordReader
{
    private static readonly UTF8Encoding _utf8 = new(false, true);

    private readonly ReadOnlySpan<byte> _bytes;
    private readonly GraphRecordNames? _names;
    private int _position;

    internal GraphRecordReader(ReadOnlySpan<byte> bytes, int position, GraphRecordNames? names)
    {
        _bytes = bytes;
        _position = position;
        _names = names;
    }

    public readonly int Position => _position;

    public readonly int Remaining => _bytes.Length - _position;

    internal byte ReadByte() => Take(1)[0];

    internal short ReadInt16() => BinaryPrimitives.ReadInt16LittleEndian(Take(2));

    internal ushort ReadUInt16() => BinaryPrimitives.ReadUInt16LittleEndian(Take(2));

    internal int ReadInt32() => BinaryPrimitives.ReadInt32LittleEndian(Take(4));

    internal uint ReadUInt32() => BinaryPrimitives.ReadUInt32LittleEndian(Take(4));

    internal long ReadInt64() => BinaryPrimitives.ReadInt64LittleEndian(Take(8));

    internal ulong ReadUInt64() => BinaryPrimitives.ReadUInt64LittleEndian(Take(8));

    internal float ReadSingle() => BinaryPrimitives.ReadSingleLittleEndian(Take(4));

    internal double ReadDouble() => BinaryPrimitives.ReadDoubleLittleEndian(Take(8));

    internal decimal ReadDecimal()
    {
        ReadOnlySpan<int> parts = [ReadInt32(), ReadInt32(), ReadInt32(), ReadInt32()];
        return new decimal(parts);
    }

    internal Guid ReadGuid() => new(Take(16));

    internal string ReadString() => Text(Take(ReadLength()));

    // Reads a label, a relationship type or a property name.
    internal string ReadName()
    {
        var bytes = Take(ReadLength());
        return _names is null ? Text(bytes) : _names.Read(bytes);
    }

    internal static string Text(ReadOnlySpan<byte> bytes) => _utf8.GetString(bytes);

    internal ReadOnlySpan<byte> Take(int count)
    {
        if (count > Remaining) { throw new EndOfStreamException(ErrorMessages.RecordTruncated); }
        var bytes = _bytes.Slice(_position, count);
        _position += count;
        return bytes;
    }

    // The length before a string: seven bits in each byte, the lowest first.
    private int ReadLength()
    {
        uint length = 0;
        for (int shift = 0; shift < 35; shift += 7)
        {
            byte part = ReadByte();
            length |= (uint)(part & 127) << shift;
            if (part < 128) { return checked((int)length); }
        }
        throw new OverflowException(ErrorMessages.RecordPayloadInvalid);
    }

    private sealed class DebugView
    {
        public DebugView(GraphRecordReader reader)
        {
            Position = reader.Position;
            Remaining = reader.Remaining;
        }

        public int Position { get; }

        public int Remaining { get; }
    }
}

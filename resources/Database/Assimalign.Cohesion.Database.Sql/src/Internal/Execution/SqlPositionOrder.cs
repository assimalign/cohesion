using System;
using System.Buffers;
using System.Buffers.Binary;
using System.Collections.Generic;
using System.Numerics;
using System.Runtime.ExceptionServices;
using System.Text;
using System.Threading;

using Assimalign.Cohesion.Database.Types;
using Assimalign.Cohesion.Database.Types.Internal;

namespace Assimalign.Cohesion.Database.Sql.Internal;

/// <summary>
/// An ordering of row numbers. The two unsigned words compare in key order. Only an
/// equal 16-byte prefix ever needs the variable part, stored as length followed by bytes.
/// </summary>
[System.Diagnostics.DebuggerDisplay("SQL position order")]
[System.Diagnostics.DebuggerTypeProxy(typeof(DebugView))]
internal sealed class SqlPositionOrder
{
    private readonly record struct Record(ulong High, ulong Low, int Row, int Tail);

    private readonly Action<long> _reserve;
    private readonly Action<long> _release;
    private readonly CancellationToken _token;
    private readonly DatabaseType[] _types;
    private Record[] _records;
    private DatabaseType[]? _elements;
    private byte[] _scratch;
    private byte[] _tails = [];
    private int _used;
    private int _length;
    private bool _ordered = true;

    internal SqlPositionOrder(DatabaseType[] types, int count, Action<long> reserve, Action<long> release, CancellationToken token)
    {
        _reserve = reserve;
        _release = release;
        _types = types;
        _token = token;
        reserve(24L + 24L * count + 24 + 32);
        _records = new Record[count];
        _scratch = new byte[32];
    }

    internal int Row(int at) => _records[at].Row;

    internal void Release()
    {
        long bytes = 24L + 24L * _records.Length + BufferBytes(_scratch.Length) + BufferBytes(_tails.Length);
        if (_elements is not null) { bytes += BufferBytes(_elements.Length); _elements = null; }
        _records = [];
        _scratch = _tails = [];
        _release(bytes);
    }

    private static long BufferBytes(int length) => length == 0 ? 0 : 24L + ((length + 7L) & ~7L);

    private void Grow(ref byte[] buffer, int used, long needed)
    {
        if (needed > Array.MaxLength) { throw new OverflowException(); }
        int capacity = (int)Math.Min(Array.MaxLength, Math.Max(needed, Math.Max(128, 2L * buffer.Length)));
        _reserve(BufferBytes(capacity));
        var next = new byte[capacity];
        buffer.AsSpan(0, used).CopyTo(next);
        long prior = BufferBytes(buffer.Length);
        buffer = next;
        _release(prior);
    }

    // The sign bit of a signed integer changes sides. Negative IEEE values reverse
    // their magnitude order too. Both zeros and all NaNs have one representation.
    private static ulong FloatKey(double number)
    {
        if (double.IsNaN(number)) { return 0; }
        if (number == 0) { return 1UL << 63; }
        ulong bits = BitConverter.DoubleToUInt64Bits(number);
        return number < 0 ? ~bits : bits ^ (1UL << 63);
    }

    private static uint FloatKey(float number)
    {
        if (float.IsNaN(number)) { return 0; }
        if (number == 0) { return 1U << 31; }
        uint bits = BitConverter.SingleToUInt32Bits(number);
        return number < 0 ? ~bits : bits ^ (1U << 31);
    }

    // Includes the marker. A variable-length component has a one-byte NULL.
    private static int Width(DatabaseType type) => type switch
    {
        DatabaseType.Null => 1,
        DatabaseType.Int8 or DatabaseType.Boolean => 2,
        DatabaseType.Int16 => 3,
        DatabaseType.Int32 or DatabaseType.Float32 or DatabaseType.Date => 5,
        DatabaseType.Int64 or DatabaseType.Float64 or DatabaseType.Time or DatabaseType.TimeSpan or
            DatabaseType.DateTime or DatabaseType.DateTimeOffset => 9,
        DatabaseType.Guid => 17,
        DatabaseType.Decimal => 25,
        _ => 0,
    };

    internal bool Append(int column, object? value, SqlBoundOrdering order)
        => Component(column, _types[column], value, order, element: false);

    private bool Component(int column, DatabaseType type, object? value, SqlBoundOrdering order, bool element)
    {
        int width = Width(type);
        int start = _length;
        if (_scratch.Length - start < Math.Max(1, width)) { Grow(ref _scratch, start, (long)start + Math.Max(1, width)); }
        bool desc = !element && order.IsDescending;
        if (value is null)
        {
            _scratch[start] = !element && order.NullsFirst ? (byte)0 : (byte)255;
            if (width > 1) { _scratch.AsSpan(start + 1, width - 1).Clear(); }
            _length += Math.Max(1, width);
            return true;
        }
        _scratch[_length++] = 128;
        var bytes = _scratch.AsSpan(_length);
        switch (type)
        {
            case DatabaseType.Int32 when value is int i: BinaryPrimitives.WriteInt32BigEndian(bytes, i ^ int.MinValue); break;
            case DatabaseType.Int64 when value is long l: BinaryPrimitives.WriteInt64BigEndian(bytes, l ^ long.MinValue); break;
            case DatabaseType.Int16 when value is short s: BinaryPrimitives.WriteInt16BigEndian(bytes, (short)(s ^ short.MinValue)); break;
            case DatabaseType.Int8 when value is sbyte b: bytes[0] = (byte)(b ^ sbyte.MinValue); break;
            case DatabaseType.Boolean when value is bool flag: bytes[0] = flag ? (byte)1 : (byte)0; break;
            case DatabaseType.Float64 when value is double d:
                BinaryPrimitives.WriteUInt64BigEndian(bytes, element && double.IsNaN(d) ? ulong.MaxValue : FloatKey(d));
                break;
            case DatabaseType.Float32 when value is float f:
                BinaryPrimitives.WriteUInt32BigEndian(bytes, element && float.IsNaN(f) ? uint.MaxValue : FloatKey(f));
                break;
            case DatabaseType.Date when value is DateOnly day: BinaryPrimitives.WriteInt32BigEndian(bytes, day.DayNumber); break;
            case DatabaseType.Time when value is TimeOnly time: BinaryPrimitives.WriteInt64BigEndian(bytes, time.Ticks); break;
            case DatabaseType.DateTime when value is DateTime wall: BinaryPrimitives.WriteInt64BigEndian(bytes, wall.Ticks); break;
            case DatabaseType.DateTimeOffset when value is DateTimeOffset instant: BinaryPrimitives.WriteInt64BigEndian(bytes, instant.UtcTicks); break;
            case DatabaseType.TimeSpan when value is TimeSpan span: BinaryPrimitives.WriteInt64BigEndian(bytes, span.Ticks ^ long.MinValue); break;
            case DatabaseType.Guid when value is Guid id: id.TryWriteBytes(bytes, bigEndian: true, out _); break;
            case DatabaseType.Decimal when value is decimal number:
                // 96 significant bits times 10^28 fits in 191 signed bits.
                BigInteger scaled = SqlValueComparer.Scaled(number);
                int size = scaled.GetByteCount();
                bytes[..(24 - size)].Fill(scaled.Sign < 0 ? (byte)255 : (byte)0);
                scaled.TryWriteBytes(bytes[(24 - size)..], out _, isBigEndian: true);
                bytes[0] ^= 128;
                break;
            case DatabaseType.Binary when value is byte[] data && !SqlBinaryValue.IsApplicationValue(data):
                Escape(data);
                break;
            case DatabaseType.JsonBinary when value is SqlJsonbValue json:
                Escape(json.Key);
                break;
            case DatabaseType.Array when !element && value is SqlArray array:
                if (!ArrayKey(column, array, order)) { return false; }
                break;
            case DatabaseType.Json when value is string:
            case DatabaseType.String when value is string:
            case DatabaseType.Character when value is SqlCharacter:
                var collation = order.Collation.Resolve(null);
                if (collation is null || !Text(value is string text ? text : ((SqlCharacter)value).Text, collation)) { return false; }
                break;
            default: return false;
        }
        if (width == 0)
        {
            if (_scratch.Length - _length < 2) { Grow(ref _scratch, _length, _length + 2L); }
            _scratch[_length++] = 0;
            _scratch[_length++] = 0;
        }
        else { _length = start + width; }
        if (desc) { for (int i = start; i < _length; i++) { _scratch[i] ^= 255; } }
        return true;
    }

    // Elements compare ascending with NULL last and NaN above infinity, even
    // though scalar NaN sorts first. Escape the complete sequence as one component
    // so an embedded text terminator cannot end the array or the partition key.
    private bool ArrayKey(int column, SqlArray array, SqlBoundOrdering order)
    {
        if (_elements is null)
        {
            _reserve(BufferBytes(_types.Length));
            _elements = new DatabaseType[_types.Length];
        }
        var type = array.Element.Type;
        if (_elements[column] == DatabaseType.Null) { _elements[column] = type; }
        if (type == DatabaseType.Null || type != _elements[column]) { return false; }
        int start = _length;
        foreach (var value in array.Values)
        {
            _token.ThrowIfCancellationRequested();
            if (!Component(column, type, value, order, element: true)) { return false; }
        }
        int zeros = _scratch.AsSpan(start, _length - start).Count((byte)0);
        if (_scratch.Length - _length < zeros) { Grow(ref _scratch, _length, (long)_length + zeros); }
        int end = _length + zeros;
        for (int i = _length - 1; i >= start; i--)
        {
            byte b = _scratch[i];
            if (b == 0) { _scratch[--end] = 255; }
            _scratch[--end] = b;
        }
        _length += zeros;
        return true;
    }

    private bool Text(ReadOnlySpan<char> text, Collation collation)
    {
        Span<byte> utf8 = stackalloc byte[CollationUnicodeData.MaxSortKeyBytesPerRune];
        while (!text.IsEmpty)
        {
            if (Rune.DecodeFromUtf16(text, out var rune, out int consumed) != OperationStatus.Done) { return false; }
            Escape(utf8[..CollationUnicodeData.WriteSortKey(collation, rune, utf8)]);
            text = text[consumed..];
        }
        return true;
    }

    private void Escape(ReadOnlySpan<byte> bytes)
    {
        foreach (byte b in bytes)
        {
            if (_scratch.Length - _length < 2) { Grow(ref _scratch, _length, _length + 2L); }
            _scratch[_length++] = b;
            if (b == 0) { _scratch[_length++] = 255; }
        }
    }

    internal void Finish(int row)
    {
        int tail = -1;
        if (_length < 16) { _scratch.AsSpan(_length, 16 - _length).Clear(); }
        if (_length > 16)
        {
            int size = _length - 16;
            if (_tails.Length - _used < 4L + size) { Grow(ref _tails, _used, _used + 4L + size); }
            tail = _used;
            BinaryPrimitives.WriteInt32LittleEndian(_tails.AsSpan(tail), size);
            _scratch.AsSpan(16, size).CopyTo(_tails.AsSpan(tail + 4));
            _used += size + 4;
        }
        var record = new Record(BinaryPrimitives.ReadUInt64BigEndian(_scratch),
            BinaryPrimitives.ReadUInt64BigEndian(_scratch.AsSpan(8)), row, tail);
        _records[row] = record;
        if (_ordered && row != 0 && Compare(_records[row - 1], record) > 0) { _ordered = false; }
        _length = 0;
    }

    private ReadOnlySpan<byte> Tail(int offset) => offset < 0 ? [] :
        _tails.AsSpan(offset + 4, BinaryPrimitives.ReadInt32LittleEndian(_tails.AsSpan(offset)));

    private int Compare(Record a, Record b)
    {
        int result = a.High.CompareTo(b.High);
        if (result == 0) { result = a.Low.CompareTo(b.Low); }
        if (result == 0 && a.Tail != b.Tail) { result = Tail(a.Tail).SequenceCompareTo(Tail(b.Tail)); }
        return result;
    }

    internal void Sort()
    {
        _token.ThrowIfCancellationRequested();
        if (!_ordered) { Sort(0, _records.Length, ordinalOnly: false); }
    }

    internal void SortOrdinals(int first, int end) => Sort(first, end - first, ordinalOnly: true);

    private void Sort(int first, int length, bool ordinalOnly)
    {
        try { _records.AsSpan(first, length).Sort(new Comparer(this, ordinalOnly)); }
        catch (InvalidOperationException error) when (error.InnerException is OperationCanceledException canceled)
        { ExceptionDispatchInfo.Throw(canceled); }
    }

    private readonly struct Comparer : IComparer<Record>
    {
        private readonly SqlPositionOrder _order;
        private readonly bool _ordinalOnly;

        internal Comparer(SqlPositionOrder order, bool ordinalOnly)
        {
            _order = order;
            _ordinalOnly = ordinalOnly;
        }

        public int Compare(Record x, Record y)
        {
            _order._token.ThrowIfCancellationRequested();
            int result = _ordinalOnly ? 0 : _order.Compare(x, y);
            return result != 0 ? result : x.Row.CompareTo(y.Row);
        }
    }

    // A fixed prefix needs only a mask. If it contains text, walk the first
    // record's escaped components. No component is a prefix of another one.
    internal int Prefix(int components)
    {
        if (components == _types.Length) { return int.MaxValue; }
        int bytes = 0;
        for (int i = 0; i < components; i++)
        {
            int width = Width(_types[i]);
            if (width == 0) { return -components; }
            bytes += width;
        }
        return bytes;
    }

    internal bool Same(int at, int prefix)
    {
        var a = _records[at - 1];
        var b = _records[at];
        if (prefix == int.MaxValue) { return Compare(a, b) == 0; }
        if (prefix < 0) { prefix = PrefixLength(a, -prefix); }
        if (prefix == 0) { return true; }
        if (prefix <= 8) { return (a.High ^ b.High) >> (64 - prefix * 8) == 0; }
        if (a.High != b.High) { return false; }
        if (prefix <= 16) { return (a.Low ^ b.Low) >> (128 - prefix * 8) == 0; }
        return a.Low == b.Low && Tail(b.Tail).StartsWith(Tail(a.Tail)[..(prefix - 16)]);
    }

    private int PrefixLength(Record record, int count)
    {
        int length = 0;
        for (int i = 0; i < count; i++)
        {
            int width = Width(_types[i]);
            if (width != 0) { length += width; continue; }
            byte marker = At(length++);
            if (marker is 0 or 255) { continue; }
            byte escape = marker == 128 ? (byte)0 : (byte)255;
            while (At(length++) != escape || At(length++) != escape) { }
        }
        return length;

        byte At(int index) => index < 8 ? (byte)(record.High >> (56 - index * 8))
            : index < 16 ? (byte)(record.Low >> (120 - index * 8)) : _tails[record.Tail + 4 + index - 16];
    }

    private sealed class DebugView
    {
        public DebugView(SqlPositionOrder value) { _ = value; }
    }
}

using System;
using System.Buffers.Binary;
using System.Collections.Generic;
using System.Numerics;
using System.Runtime.ExceptionServices;
using System.Threading;

using Assimalign.Cohesion.Database.Types;

namespace Assimalign.Cohesion.Database.Sql.Internal;

/// <summary>
/// An ordering of row numbers. The two unsigned words compare in key order. Only an
/// equal 16-byte prefix ever needs the variable part, which can link to shared columns.
/// </summary>
[System.Diagnostics.DebuggerDisplay("SQL byte order")]
[System.Diagnostics.DebuggerTypeProxy(typeof(DebugView))]
internal sealed partial class SqlByteOrder
{
    private readonly record struct Record(ulong High, ulong Low, int Row, int Tail);

    private readonly object _owner;
    private readonly Action<long>? _release;
    private readonly CancellationToken _token;
    // A window receives one component at a time and keeps the fixed types.
    // A collector binds its columns once and reuses the same value vector.
    private Array _keyVector;
    private DatabaseType[]? Types => _keyVector as DatabaseType[];
    private Record[] _records = [];
    private DatabaseType[]? _elements;
    private string?[]? _enumNames;
    private uint _textColumns;
    private byte[] _scratch = [];
    private int _length;
    private bool _ordered = true;

    // Windows have a known count and require fixed component widths for NULLs.
    internal SqlByteOrder(DatabaseType[] types, int count, Action<long> reserve, Action<long> release, CancellationToken token)
    {
        _owner = reserve;
        _release = release;
        _keyVector = types;
        _token = token;
        reserve(24L + 24L * count + 24 + 32);
        _records = new Record[count];
        _scratch = new byte[32];
    }

    internal void Release()
    {
        ReleaseSegments();
        long bytes = 24L + 24L * _records.Length + BufferBytes(_scratch.Length) + ReleaseTails();
        if (_elements is not null) { bytes += BufferBytes(_elements.Length); _elements = null; }
        if (_enumNames is not null) { bytes += Slots(_enumNames.Length); _enumNames = null; }
        _records = [];
        _scratch = [];
        Return(bytes);
    }

    private static long BufferBytes(int length) => length == 0 ? 0 : 24L + ((length + 7L) & ~7L);

    // Makes room behind the bytes of the pending key.
    private void Grow(long needed, long target = 0)
    {
        if (needed > Array.MaxLength) { throw new OverflowException(); }
        int length = _scratch.Length;
        // One long key takes a large part of a small grant, so it gets little spare room.
        long larger = length < 16384 ? Math.Max(128, 2L * length) : length + (length >> 3);
        int capacity = (int)Math.Min(Array.MaxLength, Math.Max(needed, Math.Max(target, larger)));
        if (!_spilling)
        {
            try { Reserve(BufferBytes(capacity)); }
            catch (SqlExecutionException failure) when (SqlWindowInputSpool.IsMemoryRefusal(failure)
                && needed + needed / 8 < capacity)
            {
                capacity = (int)(needed + needed / 8);
                Reserve(BufferBytes(capacity));
            }
        }
        var next = new byte[capacity];
        _scratch.AsSpan(0, _length).CopyTo(next);
        _scratch = next;
        if (!_spilling) { Return(BufferBytes(length)); }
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
        _ => 0,
    };

    internal bool Append(int column, object? value, SqlBoundOrdering order, long budget = 0)
    {
        if (column == 0) { StartKey(); }
        return EncodeColumn(column, Types![column], value, order, budget);
    }

    private bool Component(int column, DatabaseType type, object? value, SqlBoundOrdering order, bool element)
    {
        int width = Width(type);
        if (_columns is not null && value is null) { width = 1; }
        int start = _length;
        if (_scratch.Length - start < Math.Max(1, width)) { Grow((long)start + Math.Max(1, width)); }
        bool desc = !element && order.IsDescending;
        if (value is null)
        {
            _scratch[start] = !element && order.NullsFirst ? (byte)0 : (byte)255;
            if (width > 1) { _scratch.AsSpan(start + 1, width - 1).Clear(); }
            _length += Math.Max(1, width);
            return true;
        }
        // Files use the same bytes. Exceptional numbers can have shorter
        // encodings than a fixed-width value, even for a BIGINT or DOUBLE.
        if (!element && _columns is not null && type is >= DatabaseType.Int8 and <= DatabaseType.Float64)
        {
            byte tag = value switch
            {
                int i => Sign(i), long l => Sign(l), short s => Sign(s), sbyte b => Sign(b),
                double d => FloatingTag(d), float f => FloatingTag(f), _ => 0,
            };
            if (tag == 0) { return false; }
            _scratch[_length++] = desc ? (byte)~tag : tag;
            if (tag is not (127 or 129)) { return true; }
            start++;
            width--;
        }
        else { _scratch[_length++] = 128; }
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
                DecimalKey(number);
                width = _length - start;
                break;
            case DatabaseType.String when value is SqlEnumValue label:
                // Enums bind as strings. Neither encounter order may silently
                // turn a mixed enum/text comparison into a byte comparison.
                if (column < 32 && (_textColumns & (1u << column)) != 0) { return false; }
                string name = EnumNames()[column] ??= label.TypeName;
                if (!string.Equals(name, label.TypeName, StringComparison.OrdinalIgnoreCase)) { return false; }
                if (_columns is not null) { _scratch[start] = 254; }
                Escape(label.Label.Key.Span);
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
                if (collation is null || _enumNames?[column] is { Length: > 0 }) { return false; }
                if (type == DatabaseType.String)
                {
                    if (column < 32) { _textColumns |= 1u << column; }
                    else { EnumNames()[column] = string.Empty; }
                }
                bool compact = _columns is not null && !element;
                if (compact) { _length--; }
                if (!Text(value is string text ? text : ((SqlCharacter)value).Text, collation)) { return false; }
                if (compact)
                {
                    // UTF-8 starts below 245. Reserve markers 0 and 255 for
                    // NULL, 1 for empty text and 254 for an enumeration.
                    if (_length == start) { _scratch[_length++] = 1; width = 1; }
                    else { _scratch[start] += 2; }
                }
                break;
            default: return false;
        }
        if (width == 0)
        {
            if (_scratch.Length - _length < 2) { Grow(_length + 2L); }
            _scratch[_length++] = 0;
            _scratch[_length++] = 0;
        }
        else { _length = start + width; }
        if (desc) { Complement(_scratch.AsSpan(start, _length - start)); }
        return true;
    }

    private string?[] EnumNames()
    {
        if (_enumNames is null)
        {
            int count = Types?.Length ?? _columns!.Count;
            Reserve(Slots(count));
            _enumNames = new string?[count];
        }
        return _enumNames;
    }

    // Elements compare ascending with NULL last and NaN above infinity, even
    // though scalar NaN sorts first. Escape the complete sequence as one component
    // so an embedded text terminator cannot end the array or the partition key.
    private bool ArrayKey(int column, SqlArray array, SqlBoundOrdering order)
    {
        if (_elements is null)
        {
            int count = Types?.Length ?? _columns!.Count;
            Reserve(BufferBytes(count));
            _elements = new DatabaseType[count];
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
        // A sort can stop on the first zero element marker. All element
        // markers are nonzero and each element is itself prefix-free.
        if (_columns is not null) { return true; }
        int zeros = _scratch.AsSpan(start, _length - start).Count((byte)0);
        if (_scratch.Length - _length < zeros) { Grow((long)_length + zeros); }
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

    private static byte Sign(long number) => number < 0 ? (byte)127 : number > 0 ? (byte)129 : (byte)128;

    private static byte FloatingTag(double value)
        => double.IsFinite(value) ? value == 0 ? (byte)128 : value < 0 ? (byte)127 : (byte)129
            : double.IsNaN(value) ? (byte)125 : value < 0 ? (byte)126 : (byte)130;

    // The base-100 point lies immediately after the leading digit. An odd
    // scale needs one extra decimal zero to align it with a digit boundary.
    // Remove low zero pairs without changing the position of the point.
    private void DecimalKey(decimal number)
    {
        Span<int> bits = stackalloc int[4];
        decimal.GetBits(number, bits);
        ulong low = ((ulong)(uint)bits[1] << 32) | (uint)bits[0];
        uint high = (uint)bits[2];
        if ((high | low) == 0)
        {
            if (_length == _scratch.Length) { Grow(_length + 1L); }
            _scratch[_length++] = 128;
            return;
        }
        int scale = number.Scale;
        Span<byte> digits = stackalloc byte[15];
        int first = digits.Length;
        if (high != 0 || low > ulong.MaxValue / 10)
        {
            UInt128 wide = ((UInt128)high << 64) | low;
            if ((scale & 1) != 0) { wide *= 10; }
            while (wide > ulong.MaxValue)
            {
                var quotient = wide / 100;
                digits[--first] = (byte)(wide - quotient * 100 + 1);
                wide = quotient;
            }
            low = (ulong)wide;
        }
        else if ((scale & 1) != 0) { low *= 10; }
        while (low != 0)
        {
            digits[--first] = (byte)(low % 100 + 1);
            low /= 100;
        }
        int count = digits.Length - first;
        int exponent = count - (scale + 1) / 2;
        while (digits[first + count - 1] == 1) { count--; }
        if (_scratch.Length - _length < count + 2) { Grow((long)_length + count + 2); }
        int start = _length;
        _scratch[_length++] = (byte)(160 + exponent);
        digits.Slice(first, count).CopyTo(_scratch.AsSpan(_length));
        _length += count;
        _scratch[_length++] = 0;
        if (bits[3] < 0) { for (int i = start; i < _length; i++) { _scratch[i] ^= 255; } }
    }

    internal void Finish(int row)
    {
        var record = Save(row);
        _records[row] = record;
        if (_ordered && row != 0 && Compare(_records[row - 1], record) > 0) { _ordered = false; }
        _length = 0;
        _count++;
    }

    private Record PrefixRecord(int row)
    {
        if (_length < 16) { _scratch.AsSpan(_length, 16 - _length).Clear(); }
        return new Record(BinaryPrimitives.ReadUInt64BigEndian(_scratch),
            BinaryPrimitives.ReadUInt64BigEndian(_scratch.AsSpan(8)), row, ~_length);
    }

    private Record Save(int row)
    {
        if (Outputs is not null) { return BorrowedRecord(row); }
        var record = PrefixRecord(row);
        if (_length <= 16) { return record; }
        if (Sharing is { Count: > 0 } segments) { return SaveLinked(record, segments); }
        int size = _length - 16;
        if (_end - _used < 4L + size) { AddRoom(4L + size); }
        int tail = _used;
        var bytes = Stored(tail);
        BinaryPrimitives.WriteInt32LittleEndian(bytes, size);
        _scratch.AsSpan(16, size).CopyTo(bytes[4..]);
        _used += size + 4;
        _stored += size + 4;
        return record with { Tail = tail };
    }

    private ReadOnlySpan<byte> Tail(int offset)
    {
        if (offset < 0) { return []; }
        var bytes = Stored(offset);
        return bytes.Slice(4, BinaryPrimitives.ReadInt32LittleEndian(bytes));
    }

    [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.AggressiveInlining)]
    private int Compare(Record a, Record b)
    {
        int result = a.High.CompareTo(b.High);
        if (result == 0) { result = a.Low.CompareTo(b.Low); }
        if (_backing is not null)
        {
            if ((result == 0 || a.Tail == int.MinValue || b.Tail == int.MinValue) && Outputs is not null)
            { return CompareOutputs(a.Row, b.Row); }
            return result == 0 && a.Tail != b.Tail ? CompareTails(a.Tail, b.Tail) : result;
        }
        if (result == 0 && a.Tail != b.Tail) { return Tail(a.Tail).SequenceCompareTo(Tail(b.Tail)); }
        return result;
    }

    internal void Sort()
    {
        _token.ThrowIfCancellationRequested();
        if (_ordered) { return; }
        if (_blocks is not null && !Consolidate()) { SortBlocks(); }
        else { Sort(0, _count, ordinalOnly: false); }
    }

    internal void SortOrdinals(int first, int end) => Sort(first, end - first, ordinalOnly: true);

    private void Sort(int first, int length, bool ordinalOnly)
    {
        try { _records.AsSpan(first, length).Sort(new Comparer(this, ordinalOnly)); }
        catch (InvalidOperationException error) when (error.InnerException is OperationCanceledException or DatabaseException)
        { ExceptionDispatchInfo.Throw(error.InnerException); }
    }

    private readonly struct Comparer : IComparer<Record>
    {
        private readonly SqlByteOrder _order;
        private readonly bool _ordinalOnly;

        internal Comparer(SqlByteOrder order, bool ordinalOnly)
        {
            _order = order;
            _ordinalOnly = ordinalOnly;
        }

        [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.AggressiveInlining)]
        public int Compare(Record x, Record y)
        {
            _order._token.ThrowIfCancellationRequested();
            int result = _ordinalOnly ? 0 : _order.Compare(x, y);
            return result != 0 ? result : _order.Ordinal(x.Row).CompareTo(_order.Ordinal(y.Row));
        }
    }

    // A fixed prefix needs only a mask. If it contains text, walk the first
    // record's escaped components. No component is a prefix of another one.
    internal int Prefix(int components)
    {
        if (components == Types!.Length) { return int.MaxValue; }
        int bytes = 0;
        for (int i = 0; i < components; i++)
        {
            int width = Width(Types![i]);
            if (width == 0) { return -components; }
            bytes += width;
        }
        return bytes;
    }

    internal bool Same(int at, int prefix)
    {
        int known = 0;
        return Same(at, prefix, ref known);
    }

    internal bool Same(int at, int prefix, ref int known)
    {
        var a = _records[at - 1];
        var b = _records[at];
        if (prefix == int.MaxValue) { return Compare(a, b) == 0; }
        if (prefix < 0)
        {
            int length = known != 0 ? known : PrefixLength(a, -prefix);
            bool equal = SamePrefix(a, b, length);
            known = equal ? length : 0;
            return equal;
        }
        return SamePrefix(a, b, prefix);
    }

    private bool SamePrefix(Record a, Record b, int prefix)
    {
        if (prefix == 0) { return true; }
        if (prefix <= 8) { return (a.High ^ b.High) >> (64 - prefix * 8) == 0; }
        if (a.High != b.High) { return false; }
        if (prefix <= 16) { return (a.Low ^ b.Low) >> (128 - prefix * 8) == 0; }
        return a.Low == b.Low && CompareTails(a.Tail, b.Tail, prefix - 16) == 0;
    }

    private int PrefixLength(Record record, int count)
    {
        Span<byte> first = stackalloc byte[16];
        BinaryPrimitives.WriteUInt64BigEndian(first, record.High);
        BinaryPrimitives.WriteUInt64BigEndian(first[8..], record.Low);
        var reader = new KeyReader(first, this, record.Tail);
        for (int i = 0; i < count; i++)
        {
            int width = Width(Types![i]);
            if (width != 0) { reader.Skip(width); continue; }
            byte marker = reader.Take();
            if (marker is 0 or 255) { continue; }
            byte escape = marker == 128 ? (byte)0 : (byte)255;
            if (Types[i] == DatabaseType.Decimal)
            {
                int exponent = reader.Take() ^ escape;
                if (exponent == 128) { continue; }
                if (exponent < 128) { escape ^= 255; }
                while (reader.Take() != escape) { }
            }
            else { reader.SkipVariable(escape); }
        }
        return reader.Consumed;
    }

    private ref struct KeyReader
    {
        private ReadOnlySpan<byte> _first;
        private TailReader _tail;
        internal int Consumed { get; private set; }

        internal KeyReader(ReadOnlySpan<byte> prefix, SqlByteOrder order, int tail)
        {
            _first = prefix;
            _tail = new TailReader(order, tail);
        }

        internal readonly ReadOnlySpan<byte> Bytes => _first.IsEmpty ? _tail.Bytes : _first;
        internal readonly int Segment => _first.IsEmpty ? _tail.Segment : -1;

        internal int Compare(ReadOnlySpan<byte> bytes)
        {
            if (!_first.IsEmpty)
            {
                int count = Math.Min(bytes.Length, _first.Length);
                int result = bytes[..count].SequenceCompareTo(_first[..count]);
                if (result != 0) { return result; }
                _first = _first[count..];
                bytes = bytes[count..];
            }
            return bytes.IsEmpty ? 0 : ComparePendingTail(ref _tail, bytes);
        }

        internal byte Take()
        {
            byte value = Bytes[0];
            Skip(1);
            return value;
        }

        internal void Skip(int length)
        {
            Consumed += length;
            int first = Math.Min(_first.Length, length);
            _first = _first[first..];
            length -= first;
            while (length > 0)
            {
                int part = Math.Min(length, _tail.Length);
                if (part == 0) { throw new InvalidOperationException(); }
                _tail.Advance(part);
                length -= part;
            }
        }

        internal void SkipVariable(byte escape)
        {
            while (true)
            {
                var bytes = Bytes;
                if (Segment >= 0) { Skip(bytes.Length); return; }
                int at = bytes.IndexOf(escape);
                if (at < 0) { Skip(bytes.Length); continue; }
                Skip(at + 1);
                if (Take() == escape) { return; }
            }
        }
    }

    private sealed class DebugView
    {
        public DebugView(SqlByteOrder value) { _ = value; }
    }
}

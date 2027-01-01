using System;
using System.Buffers.Binary;
using System.Collections.Generic;
using System.Text;

using Assimalign.Cohesion.Database.Types;

namespace Assimalign.Cohesion.Database.Sql.Internal;

internal sealed partial class SqlByteOrder
{
    internal object?[] Values(int at, object?[]? row, bool cache = true)
    {
        var values = new object?[_columns!.Count];
        if (row is not null && ReadsOutput)
        {
            for (int i = 0; i < values.Length; i++) { values[i] = SqlLargeValue.Read(row[_columns[i].OutputIndex]); }
            return values;
        }
        var key = Key(at).Span;
        int offset = 0;
        for (int i = 0; i < values.Length; i++)
        {
            var column = _columns[i];
            int segment = !cache || Sharing is null ? -1 : SegmentFor(At(at).Tail, i);
            int mask = column.IsDescending ? 255 : 0;
            bool returned = row is not null && column.OutputIndex >= 0;
            if (segment < 0) { values[i] = Read(key, ref offset, i, column.Type, mask, element: false); }
            else if (returned) { offset += Get(segment + 4); }
            else
            {
                // Recovery consumes the order. Keep one comparison value in
                // its existing slot until the value collector owns these rows.
                ref var slot = ref Sharing!.Table[Get(segment + 8)];
                if (!IsReference(slot)) { slot.Value = Read(key, ref offset, i, column.Type, mask, element: false); }
                else { offset += Get(segment + 4); }
                values[i] = slot.Value;
            }
            // The value list counts a text once when the key and the output share its object.
            if (returned) { values[i] = SqlLargeValue.Read(row![column.OutputIndex]); }
        }
        return values;
    }

    // These values are used exclusively for comparison. The projection still
    // owns the original spelling, time zone, scale and padding.
    private object? Read(ReadOnlySpan<byte> key, ref int offset, int column, DatabaseType type, int mask, bool element)
    {
        int marker = key[offset++] ^ mask;
        if (marker is 0 or 255) { return null; }
        if (!element && type is >= DatabaseType.Int8 and <= DatabaseType.Float64 && marker is not (127 or 129))
        {
            return marker switch { 125 => double.NaN, 126 => double.NegativeInfinity, 130 => double.PositiveInfinity, _ => 0d };
        }
        if (type == DatabaseType.Array)
        {
            var itemType = _elements![column];
            var items = new List<object?>();
            long size = 96;
            while ((key[offset] ^ mask) != 0)
            {
                _token.ThrowIfCancellationRequested();
                var item = Read(key, ref offset, column, itemType, mask, element: true);
                items.Add(item);
                size += 8 + SqlHashJoinTable.ValueBytes(item);
            }
            offset += 2;
            return SqlArray.FromResult(new DatabaseTypeInfo(itemType), items.ToArray(), size);
        }
        int width = Width(type);
        int start = offset;
        if (width != 0) { offset += width - 1; }
        else if (type == DatabaseType.Decimal)
        {
            int exponent = key[offset++] ^ mask;
            if (exponent == 128) { return 0m; }
            bool negative = exponent < 128;
            if (negative) { exponent ^= 255; mask ^= 255; }
            UInt128 coefficient = 0;
            int scale = 160 - exponent;
            while ((key[offset] ^ mask) != 0)
            {
                coefficient = coefficient * 100 + (uint)((key[offset++] ^ mask) - 1);
                scale++;
            }
            offset++;
            while (scale < 0) { coefficient *= 100; scale++; }
            scale *= 2;
            if ((coefficient >> 96) != 0) { coefficient /= 10; scale--; }
            return new decimal((int)coefficient, (int)(coefficient >> 32), (int)(coefficient >> 64), negative, (byte)scale);
        }
        else
        {
            bool compact = !element && marker != 254 && type is DatabaseType.String or DatabaseType.Character or DatabaseType.Json;
            if (compact)
            {
                if (marker == 1) { return string.Empty; }
                start = --offset;
                _scratch[start] = (byte)((marker - 2) ^ mask);
            }
            int end = start;
            while (true)
            {
                byte part = (byte)(key[offset++] ^ mask);
                if (part == 0 && (key[offset++] ^ mask) == 0) { break; }
                _scratch[end++] = part;
            }
            var data = key[start..end];
            if (type == DatabaseType.Binary) { return data.ToArray(); }
            if (type == DatabaseType.JsonBinary) { return SqlJsonbValue.ForComparison(data.ToArray()); }
            if (_enumNames?[column] is { } name && marker == 254)
            { return new SqlEnumValue(name, new SqlEnumLabel(0, string.Empty, data.ToArray())); }
            string text = Encoding.UTF8.GetString(data);
            return type == DatabaseType.Character ? new SqlCharacter(text) : text;
        }
        if (mask != 0) { for (int j = start; j < offset; j++) { _scratch[j] ^= 255; } }
        var partBytes = key[start..offset];
        long bits = width == 9 ? BinaryPrimitives.ReadInt64BigEndian(partBytes) : 0;
        int word = width == 5 ? BinaryPrimitives.ReadInt32BigEndian(partBytes) : 0;
        return type switch
        {
            DatabaseType.Int8 => (sbyte)(partBytes[0] ^ 128),
            DatabaseType.Int16 => (short)(BinaryPrimitives.ReadInt16BigEndian(partBytes) ^ short.MinValue),
            DatabaseType.Int32 => word ^ int.MinValue,
            DatabaseType.Int64 => bits ^ long.MinValue,
            DatabaseType.Float32 => BitConverter.Int32BitsToSingle(word < 0 ? word ^ int.MinValue : ~word),
            DatabaseType.Float64 => BitConverter.Int64BitsToDouble(bits < 0 ? bits ^ long.MinValue : ~bits),
            DatabaseType.Boolean => partBytes[0] != 0,
            DatabaseType.Date => DateOnly.FromDayNumber(word),
            DatabaseType.Time => new TimeOnly(bits),
            DatabaseType.DateTime => new DateTime(bits),
            DatabaseType.DateTimeOffset => new DateTimeOffset(bits, TimeSpan.Zero),
            DatabaseType.TimeSpan => new TimeSpan(bits ^ long.MinValue),
            DatabaseType.Guid => new Guid(partBytes, bigEndian: true),
            _ => throw new InvalidOperationException(),
        };
    }
}

using System;
using System.Buffers;
using System.Buffers.Binary;
using System.Collections.Generic;

using Assimalign.Cohesion.Database.Indexing;
using Assimalign.Cohesion.Database.Types;

namespace Assimalign.Cohesion.Database.Sql.Internal;

/// <summary>SQL's component order transform over the shared ascending, self-delimiting codec.</summary>
internal static class SqlIndexKeyEncoding
{
    internal static bool CanReconstruct(DatabaseTypeInfo type, Collation collation) => type.Type switch
    {
        // A key holds the number and no scale.
        DatabaseType.Decimal => type.Scale is not null,
        DatabaseType.Character => type.MaxLength is not null && collation == Collation.Binary,
        DatabaseType.String or DatabaseType.Json => collation == Collation.Binary,
        DatabaseType.Boolean or DatabaseType.Int8 or DatabaseType.Int16 or DatabaseType.Int32 or DatabaseType.Int64
            or DatabaseType.Binary or DatabaseType.Guid
            or DatabaseType.Date or DatabaseType.Time or DatabaseType.TimeSpan => true,
        _ => false,
    };

    internal static bool CanCompare(DatabaseType type) => type is DatabaseType.DateTime or DatabaseType.DateTimeOffset
        or DatabaseType.Float32 or DatabaseType.Float64 or DatabaseType.Decimal;

    internal static void DecodeCoveredKey(ReadOnlySpan<byte> key, SqlCatalogTable table, int[] keyOrdinals,
        IReadOnlyList<SqlCatalogIndexKeyOrder> orders, Collation defaultCollation, object?[] values, SqlReadColumns? reads = null, bool originals = false)
    {
        if (key.Length > BTreeIndex.MaxKeyLength) { throw new DatabaseTypeException(ErrorMessages.CoveredIndexTupleInvalid); }
        // Keep both directions available, so a composite with alternating directions
        // needs at most one complement pass. The cursor retains ownership of its key.
        Span<byte> reversed = stackalloc byte[key.Length];
        bool reversedReady = false;
        int offset = 0;
        for (int i = 0; i < keyOrdinals.Length; i++)
        {
            int ordinal = keyOrdinals[i];
            int order = (int)orders[i];
            if (offset == key.Length) { throw new DatabaseTypeException(ErrorMessages.CoveredIndexTupleInvalid); }
            if (key[offset] == ((order & 1) == 0 ? (byte)0 : (byte)255))
            {
                if (ordinal >= 0) { values[ordinal] = null; }
                offset++;
                continue;
            }

            bool descending = (order & 2) != 0;
            if (descending && !reversedReady)
            {
                for (int j = offset; j < key.Length; j++) { reversed[j] = (byte)~key[j]; }
                reversedReady = true;
            }
            ReadOnlySpan<byte> component = descending ? reversed[offset..] : key[offset..];
            if (ordinal < 0)
            {
                offset += SqlRowCodec.ComponentLength(component);
                continue;
            }
            var column = table.Columns[ordinal];
            DatabaseType type = column.Type.Type;
            var collation = column.Collation ?? defaultCollation;
            CheckComponent(component, column, defaultCollation);
            int length = i == keyOrdinals.Length - 1 ? component.Length : SqlRowCodec.ComponentLength(component);
            var reader = new DatabaseKeyReader(component[..length]);
            if (reads is not null && !reads.Contains(ordinal)) { reader.Skip(); }
            else if (column.Enum is { } definition) { values[ordinal] = definition.ReadKey(reader.ReadBinary()); }
            else if (!CanReconstruct(column.Type, collation) && (originals || reads is null || !CanCompare(type))) { reader.Skip(); }
            else if (type == DatabaseType.Decimal && column.Type.Scale is { } scale)
            { values[ordinal] = SqlCastConverter.AtScale(reader.ReadDecimal(), scale); }
            else if (type == DatabaseType.Character)
            { values[ordinal] = SqlCastConverter.ApplyModifiers(reader.ReadString(out _), column.Type); }
            else { values[ordinal] = SqlRowCodec.ReadValue(ref reader, type); }
            if (!reader.IsAtEnd) { throw new DatabaseTypeException(ErrorMessages.CoveredIndexTupleInvalid); }
            offset += length;
        }
        if (offset != key.Length) { throw new DatabaseTypeException(ErrorMessages.CoveredIndexTupleInvalid); }
    }

    internal static void CheckComponent(ReadOnlySpan<byte> component, SqlCatalogColumn column,
        Collation defaultCollation)
    {
        var type = column.Type.Type;
        var collation = column.Collation ?? defaultCollation;
        DatabaseType expected = column.Enum is not null ? DatabaseType.Binary : type switch
        {
            DatabaseType.Character or DatabaseType.Json => DatabaseType.String,
            DatabaseType.Array or DatabaseType.JsonBinary => DatabaseType.Binary,
            _ => type,
        };
        if (component[0] != (byte)expected || expected == DatabaseType.String &&
            (component.Length < 2 || component[1] != collation.Id))
        { throw new DatabaseTypeException(ErrorMessages.CoveredIndexTupleInvalid); }
    }

    internal static void Transform(Span<byte> component, SqlCatalogIndexKeyOrder order)
    {
        // SQL orders NaN below every other numeric and equates signed zeros.
        // The shared row codec deliberately preserves IEEE value representation.
        // Canonicalize only keys, before direction is applied.
        if (component[0] == (byte)DatabaseType.Float32)
        {
            uint value = BinaryPrimitives.ReadUInt32BigEndian(component[1..]);
            if (value == 0xFFC00000) { BinaryPrimitives.WriteUInt32BigEndian(component[1..], 0); }
            else if (value == 0x7FFFFFFF) { BinaryPrimitives.WriteUInt32BigEndian(component[1..], 0x80000000); }
        }
        else if (component[0] == (byte)DatabaseType.Float64)
        {
            ulong value = BinaryPrimitives.ReadUInt64BigEndian(component[1..]);
            if (value == 0xFFF8000000000000) { BinaryPrimitives.WriteUInt64BigEndian(component[1..], 0); }
            else if (value == 0x7FFFFFFFFFFFFFFF) { BinaryPrimitives.WriteUInt64BigEndian(component[1..], 0x8000000000000000); }
        }
        // The NULL marker is independent of value direction. All non-NULL type tags
        // are strictly between 0 and 255, both before and after complementing.
        if (component[0] == 0)
        {
            component[0] = ((int)order & 1) == 0 ? (byte)0 : (byte)255;
        }
        else if (((int)order & 2) != 0)
        {
            // Complement the complete component, including variable-width terminators.
            // Components of one storage type are prefix-free; concatenation therefore
            // reverses only this column, including strings that prefix another string.
            ReverseNonNull(component);
        }
    }

    // Reversing a prepared list changes the direction of each non-NULL
    // component without interpreting its value or repeating normalization.
    internal static void ReverseNonNull(Span<byte> component)
    {
        for (int i = 0; i < component.Length; i++) { component[i] = (byte)~component[i]; }
    }

    /// <summary>
    /// Gets how many bytes the first columns of a complete key take.
    /// </summary>
    internal static int PrefixLength(ReadOnlySpan<byte> key, IReadOnlyList<SqlCatalogIndexKeyOrder> orders, int columns)
    {
        if (columns == orders.Count) { return key.Length; }
        Span<byte> reversed = stackalloc byte[key.Length];
        int offset = 0;
        for (int i = 0; i < columns; i++)
        {
            int order = (int)orders[i];
            // The mark of a NULL is one byte, and it has no direction.
            if (key[offset] == ((order & 1) == 0 ? (byte)0 : (byte)255)) { offset++; continue; }
            scoped ReadOnlySpan<byte> rest = key[offset..];
            if ((order & 2) != 0)
            {
                rest.CopyTo(reversed);
                ReverseNonNull(reversed[..rest.Length]);
                rest = reversed[..rest.Length];
            }
            offset += SqlRowCodec.ComponentLength(rest);
        }
        return offset;
    }

    // Encodes an index key or its first columns. Positions gives the place of each column's value;
    // without it the values stand in the index's own order.
    internal static byte[] EncodeKey(DatabaseKeyWriter writer, SqlCatalogTable table, IReadOnlyList<SqlCatalogIndexKeyOrder>? orders,
        int[] indexOrdinals, IReadOnlyList<object?> values, int[]? positions, Collation defaultCollation)
    {
        int count = positions?.Length ?? values.Count;
        int[]? rented = null;
        Span<int> ends = count <= 64 ? stackalloc int[count] : (rented = ArrayPool<int>.Shared.Rent(count));
        writer.Reset();
        try
        {
            for (int i = 0; i < count; i++)
            {
                var column = table.Columns[indexOrdinals[i]];
                SqlRowCodec.AppendKeyValue(writer, column.Type.Type, values[positions?[i] ?? i], column.Collation ?? defaultCollation);
                ends[i] = writer.Length;
            }

            byte[] key = writer.ToArray();
            for (int i = 0, offset = 0; i < count; offset = ends[i++])
            {
                Transform(key.AsSpan(offset, ends[i] - offset), orders?[i] ?? default);
            }
            return key;
        }
        finally
        {
            if (rented is not null) { ArrayPool<int>.Shared.Return(rented); }
        }
    }

    internal static IndexKeyRange BuildSeekRange(SqlCatalogTable table, SqlIndexSeekPath seek,
        int[] indexOrdinals, Collation defaultCollation, int position = 0)
    {
        if (seek.Keys.Ranges is { } ranges) { return ranges[position].Physical(); }
        if (seek.Keys.Point is not { } values) { return IndexKeyRange.All; }
        var bytes = EncodeKey(new DatabaseKeyWriter(), table, seek.Index.KeyOrders, indexOrdinals,
            values, null, defaultCollation);
        return new IndexKeyRange(new IndexKey(bytes), PrefixSuccessor(bytes) is { } end ? new IndexKey(end) : null);
    }

    internal static byte[] Component(DatabaseKeyWriter writer, SqlCatalogColumn column, object? value,
        Collation collation, SqlCatalogIndexKeyOrder order, bool like = false)
    {
        writer.Reset();
        SqlRowCodec.AppendKeyValue(writer, column.Type.Type, value, collation);
        // Text components end in the two bytes escape, terminator. Complementing the
        // unterminated prefix also works for DESC, including an escaped embedded zero.
        byte[] bytes = like ? writer.WrittenSpan[..^2].ToArray() : writer.ToArray();
        Transform(bytes, order);
        return bytes;
    }

    /// <summary>
    /// Computes the smallest byte string greater than every string with the
    /// given prefix, or null when none exists (an all-0xFF prefix): increment
    /// the last non-0xFF byte and truncate behind it.
    /// </summary>
    internal static byte[]? PrefixSuccessor(byte[] prefix)
    {
        for (int i = prefix.Length - 1; i >= 0; i--)
        {
            if (prefix[i] != 0xFF)
            {
                var successor = new byte[i + 1];
                prefix.AsSpan(0, i + 1).CopyTo(successor);
                successor[i]++;
                return successor;
            }
        }

        return null;
    }
}

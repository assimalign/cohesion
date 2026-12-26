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
        DatabaseType.String or DatabaseType.Json => collation == Collation.Binary,
        DatabaseType.Boolean or DatabaseType.Int8 or DatabaseType.Int16 or DatabaseType.Int32 or DatabaseType.Int64
            or DatabaseType.Binary or DatabaseType.Guid
            or DatabaseType.Date or DatabaseType.Time or DatabaseType.TimeSpan => true,
        _ => false,
    };

    internal static void DecodeCoveredKey(ReadOnlySpan<byte> key, SqlCatalogTable table, int[] keyOrdinals,
        IReadOnlyList<SqlCatalogIndexKeyOrder> orders, Collation defaultCollation, object?[] values)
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
            var column = table.Columns[ordinal];
            int order = (int)orders[i];
            if (offset == key.Length) { throw new DatabaseTypeException(ErrorMessages.CoveredIndexTupleInvalid); }
            if (key[offset] == ((order & 1) == 0 ? (byte)0 : (byte)255))
            {
                values[ordinal] = null;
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
            DatabaseType type = column.Type.Type;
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

            int length = i == keyOrdinals.Length - 1 ? component.Length : SqlRowCodec.ComponentLength(component);
            var reader = new DatabaseKeyReader(component[..length]);
            if (column.Enum is { } definition) { values[ordinal] = definition.ReadKey(reader.ReadBinary()); }
            else if (!CanReconstruct(column.Type, collation)) { reader.Skip(); }
            else if (type == DatabaseType.Decimal) { values[ordinal] = SqlCastConverter.AtScale(reader.ReadDecimal(), column.Type.Scale!.Value); }
            else { values[ordinal] = SqlRowCodec.ReadValue(ref reader, type); }
            if (!reader.IsAtEnd) { throw new DatabaseTypeException(ErrorMessages.CoveredIndexTupleInvalid); }
            offset += length;
        }
        if (offset != key.Length) { throw new DatabaseTypeException(ErrorMessages.CoveredIndexTupleInvalid); }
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
            for (int i = 0; i < component.Length; i++) { component[i] = (byte)~component[i]; }
        }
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

    // Logical bounds are ascending SQL comparisons. Translate them to physical
    // order only after encoding every equality-prefix component.
    internal static IndexKeyRange BuildSeekRange(SqlCatalogTable table, SqlIndexSeekPath seek, int[] indexOrdinals, Collation defaultCollation)
    {
        // A proven partial-index subset scan (#1630, SQ-P2) has no prefix and no bounds:
        // it reads the whole tree, NULL keys included.
        if (seek.EqualityValues.Count == 0 && seek.Lower is null && seek.Upper is null) { return IndexKeyRange.All; }
        byte[] prefix = EncodeKey(new DatabaseKeyWriter(), table, seek.Index.KeyOrders, indexOrdinals, seek.EqualityValues, null, defaultCollation);
        if (seek.Lower is null && seek.Upper is null)
        {
            return new IndexKeyRange(
                new IndexKey(prefix),
                PrefixSuccessor(prefix) is { } successor ? new IndexKey(successor) : null,
                IsStartInclusive: true,
                IsEndInclusive: false);
        }

        int rangeOrdinal = indexOrdinals[seek.EqualityValues.Count];
        var rangeType = table.Columns[rangeOrdinal].Type.Type;
        var rangeCollation = table.Columns[rangeOrdinal].Collation ?? defaultCollation;

        IndexKey? start = seek.EqualityValues.Count > 0 ? new IndexKey(prefix) : null;
        bool startInclusive = true;
        IndexKey? end = seek.EqualityValues.Count > 0 && PrefixSuccessor(prefix) is { } prefixEnd ? new IndexKey(prefixEnd) : null;
        bool endInclusive = false;

        var rangeOrder = seek.Index.KeyOrders[seek.EqualityValues.Count];
        bool descending = ((int)rangeOrder & 2) != 0;
        bool nullsFirst = ((int)rangeOrder & 1) == 0;
        if ((descending ? seek.Upper : seek.Lower) is { } lower)
        {
            byte[] lowerKey = AppendComponent(prefix, rangeType, lower.Value, rangeCollation, rangeOrder);

            // Exclusive lower: skip every composite key whose range component
            // equals the bound — start at the bound's prefix successor.
            start = lower.Inclusive
                ? new IndexKey(lowerKey)
                : PrefixSuccessor(lowerKey) is { } lowerSuccessor ? new IndexKey(lowerSuccessor) : null;
            startInclusive = true;
        }
        else if (nullsFirst)
        {
            // Comparison bounds never contain NULL. Skip its entire component
            // block, including every suffix, when this physical side is open.
            start = new IndexKey(AppendMarker(prefix, 0x01));
        }

        if ((descending ? seek.Lower : seek.Upper) is { } upper)
        {
            byte[] upperKey = AppendComponent(prefix, rangeType, upper.Value, rangeCollation, rangeOrder);

            // Inclusive upper: admit every composite key whose range component
            // equals the bound — end (exclusively) at the bound's successor.
            end = upper.Inclusive
                ? PrefixSuccessor(upperKey) is { } upperSuccessor ? new IndexKey(upperSuccessor) : null
                : new IndexKey(upperKey);
            endInclusive = false;
        }
        else if (!nullsFirst)
        {
            end = new IndexKey(AppendMarker(prefix, 0xFF));
        }

        return new IndexKeyRange(start, end, startInclusive, endInclusive);
    }

    private static byte[] AppendMarker(byte[] prefix, byte marker)
    {
        var combined = new byte[prefix.Length + 1];
        prefix.CopyTo(combined, 0);
        combined[^1] = marker;
        return combined;
    }

    private static byte[] AppendComponent(byte[] prefix, DatabaseType type, object? value, Collation collation, SqlCatalogIndexKeyOrder order)
    {
        var writer = new DatabaseKeyWriter();
        SqlRowCodec.AppendKeyValue(writer, type, value, collation);
        byte[] component = writer.ToArray();
        Transform(component, order);

        var combined = new byte[prefix.Length + component.Length];
        prefix.CopyTo(combined, 0);
        component.CopyTo(combined, prefix.Length);
        return combined;
    }

    /// <summary>
    /// Computes the smallest byte string greater than every string with the
    /// given prefix, or null when none exists (an all-0xFF prefix): increment
    /// the last non-0xFF byte and truncate behind it.
    /// </summary>
    private static byte[]? PrefixSuccessor(byte[] prefix)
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

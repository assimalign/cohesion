using System;
using System.Collections;

// Deviates from the repo RootNamespace rule per shared-source design. SQL and
// the value codec use the same closed set of array shapes under NativeAOT.
namespace Assimalign.Cohesion.Database.Types.Internal;

internal static class ArrayElements
{
    internal const int MaximumCount = 65_535;

    // CLR byte[] casts also match sbyte[] and enums backed by byte or sbyte.
    internal static bool IsBinaryScalar(byte[] value)
    {
        var type = value.GetType();
        return type == typeof(byte[]) ||
            type.GetElementType() is { IsEnum: true } element && Enum.GetUnderlyingType(element) == typeof(byte);
    }

    // Exact identity matters here. CLR array casts can reinterpret unsigned and
    // enum arrays as arrays of the corresponding signed primitive.
    internal static DatabaseType Identify(Array value)
    {
        var type = value.GetType();
        if (type == typeof(bool[]) || type == typeof(bool?[])) { return DatabaseType.Boolean; }
        if (type == typeof(sbyte[]) || type == typeof(sbyte?[])) { return DatabaseType.Int8; }
        if (type == typeof(short[]) || type == typeof(short?[])) { return DatabaseType.Int16; }
        if (type == typeof(int[]) || type == typeof(int?[])) { return DatabaseType.Int32; }
        if (type == typeof(long[]) || type == typeof(long?[])) { return DatabaseType.Int64; }
        if (type == typeof(float[]) || type == typeof(float?[])) { return DatabaseType.Float32; }
        if (type == typeof(double[]) || type == typeof(double?[])) { return DatabaseType.Float64; }
        if (type == typeof(decimal[]) || type == typeof(decimal?[])) { return DatabaseType.Decimal; }
        if (type == typeof(string[])) { return DatabaseType.String; }
        if (type == typeof(byte[][])) { return DatabaseType.Binary; }
        if (type == typeof(DateOnly[]) || type == typeof(DateOnly?[])) { return DatabaseType.Date; }
        if (type == typeof(TimeOnly[]) || type == typeof(TimeOnly?[])) { return DatabaseType.Time; }
        if (type == typeof(DateTime[]) || type == typeof(DateTime?[])) { return DatabaseType.DateTime; }
        if (type == typeof(DateTimeOffset[]) || type == typeof(DateTimeOffset?[])) { return DatabaseType.DateTimeOffset; }
        if (type == typeof(TimeSpan[]) || type == typeof(TimeSpan?[])) { return DatabaseType.TimeSpan; }
        if (type == typeof(Guid[]) || type == typeof(Guid?[])) { return DatabaseType.Guid; }
        return DatabaseType.Null;
    }

    // Array CLR types carry physical scalar shapes. The SQL result header
    // supplies the logical element identity for CHAR, JSON and JSONB.
    internal static bool TrySetElementType(Span<byte> cell, DatabaseType element)
    {
        if (cell.Length < 6 || cell[0] != (byte)DatabaseType.Array) { return false; }
        DatabaseType physical = element switch
        {
            DatabaseType.Json or DatabaseType.Character => DatabaseType.String,
            DatabaseType.JsonBinary => DatabaseType.Binary,
            _ => element,
        };
        if ((DatabaseType)cell[1] != physical) { return false; }
        cell[1] = (byte)element;
        return true;
    }

    internal static DatabaseType ElementType(ReadOnlySpan<byte> cell)
        => cell.Length < 6 || cell[0] != (byte)DatabaseType.Array ? DatabaseType.Null : (DatabaseType)cell[1];

    // Binary supplies a prefix-free envelope. The end marker precedes
    // both element markers, and NULL follows every scalar. The caller
    // supplies the identity form (collation, temporal and JSONB rules).
    internal static void AppendKey(DatabaseKeyWriter writer, object?[] values, DatabaseType element, Collation collation,
        Action<DatabaseKeyWriter, DatabaseType, object?, Collation> append)
    {
        var payload = new System.Buffers.ArrayBufferWriter<byte>();
        var component = new DatabaseKeyWriter();
        foreach (object? item in values)
        {
            payload.GetSpan(1)[0] = item is null ? (byte)2 : (byte)1;
            payload.Advance(1);
            if (item is null) { continue; }
            component.Reset();
            // The scalar writer folds every NaN above positive infinity.
            // Both IEEE zero encodings belong to one array equality class.
            object identity = item switch
            {
                float single when single == 0 => 0f,
                double number when number == 0 => 0d,
                _ => item,
            };
            append(component, element, identity, collation);
            Span<byte> target = payload.GetSpan(component.Length)[..component.Length];
            component.WrittenSpan.CopyTo(target);
            payload.Advance(component.Length);
        }
        writer.AppendBinary(payload.WrittenSpan);
    }

    internal static IList Create(DatabaseType element, int count) => element switch
    {
        DatabaseType.Boolean => new bool?[count],
        DatabaseType.Int8 => new sbyte?[count],
        DatabaseType.Int16 => new short?[count],
        DatabaseType.Int32 => new int?[count],
        DatabaseType.Int64 => new long?[count],
        DatabaseType.Float32 => new float?[count],
        DatabaseType.Float64 => new double?[count],
        DatabaseType.Decimal => new decimal?[count],
        DatabaseType.String or DatabaseType.Character or DatabaseType.Json => new string?[count],
        DatabaseType.Binary or DatabaseType.JsonBinary => new byte[count][],
        DatabaseType.Date => new DateOnly?[count],
        DatabaseType.Time => new TimeOnly?[count],
        DatabaseType.DateTime => new DateTime?[count],
        DatabaseType.DateTimeOffset => new DateTimeOffset?[count],
        DatabaseType.TimeSpan => new TimeSpan?[count],
        DatabaseType.Guid => new Guid?[count],
        _ => throw new ArgumentOutOfRangeException(nameof(element)),
    };
}

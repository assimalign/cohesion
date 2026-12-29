using System;
using System.Collections.Generic;

using Assimalign.Cohesion.Database.Indexing;

namespace Assimalign.Cohesion.Database.Sql.Internal;

/// <summary>
/// Disjoint intervals in physical key order. Keep a lone point inline, including a key supplied
/// by a join or an outer row. It needs neither a range array nor a successor for a unique lookup.
/// </summary>
internal readonly record struct SqlKeySet(
    IReadOnlyList<object?>? Point, SqlKeySet.Intervals? Encoded, long Bytes)
{
    internal sealed record Intervals(SqlKeyRange[] Ranges, int FixedCount, int EqualityCount, int Depth);

    internal static SqlKeySet All => default;
    internal static SqlKeySet None { get; } = new(null, new([], 0, 0, 0), 0);

    internal static SqlKeySet Single(IReadOnlyList<object?> values)
        => new(values, null, 24 + 8L * values.Count);

    internal SqlKeyRange[]? Ranges => Encoded?.Ranges;
    internal int FixedCount => Encoded?.FixedCount ?? Point?.Count ?? 0;
    internal int EqualityCount => Encoded?.EqualityCount ?? Point?.Count ?? 0;
    internal int Depth => Encoded?.Depth ?? Point?.Count ?? 0;

    internal int Count => Ranges?.Length ?? 1;
    internal bool IsAll => Point is null && Ranges is null;
    internal bool HasRange => Depth > EqualityCount;

    internal bool Covers(SqlCatalogIndex index, string column)
    {
        for (int i = 0; i < Depth; i++)
        { if (string.Equals(column, index.ColumnNames[i], StringComparison.OrdinalIgnoreCase)) { return true; } }
        return false;
    }

    internal bool UniquePoint(SqlCatalogIndex index, int position)
    {
        if (!index.IsUnique) { return false; }
        var point = Point ?? (Ranges is not null && Ranges[position].IsPoint ? Ranges[position].Start.Values : null);
        if (point is null || point.Count != index.ColumnNames.Count) { return false; }
        for (int i = 0; i < point.Count; i++) { if (point[i] is null) { return false; } }
        return true;
    }

    internal bool AllUnique(SqlCatalogIndex index)
    {
        if (!index.IsUnique || EqualityCount != index.ColumnNames.Count) { return false; }
        for (int i = 0; i < Count; i++) { if (!UniquePoint(index, i)) { return false; } }
        return true;
    }
}

/// <summary>
/// A cut just before or just after all keys starting with Bytes. The two cuts of a point
/// share their tuple and encoding. A missing tuple denotes the corresponding infinity.
/// </summary>
internal readonly record struct SqlKeyBound(byte[]? Bytes, object?[]? Values, bool After, bool Like = false)
{
    internal static SqlKeyBound Last => new(null, null, true);

    internal int Compare(SqlKeyBound other)
    {
        if (Bytes is null) { return other.Bytes is null ? After.CompareTo(other.After) : After ? 1 : -1; }
        if (other.Bytes is null) { return other.After ? -1 : 1; }
        int length = Math.Min(Bytes.Length, other.Bytes.Length);
        int order = Bytes.AsSpan(0, length).SequenceCompareTo(other.Bytes.AsSpan(0, length));
        if (order != 0) { return order; }
        // A prefix surrounds its entire subtree, independent of the next component's direction.
        if (Bytes.Length != other.Bytes.Length)
        { return Bytes.Length == length ? After ? 1 : -1 : other.After ? -1 : 1; }
        return After.CompareTo(other.After);
    }

    internal IndexKey? Key()
        => (After && Bytes is not null ? SqlIndexKeyEncoding.PrefixSuccessor(Bytes) : Bytes) is { } bytes
            ? new IndexKey(bytes) : null;

    internal long Size => Bytes is null ? 0 : 48 + ((Bytes.LongLength + 7) & ~7L) + 8L * Values!.Length;
}

internal readonly record struct SqlKeyRange(SqlKeyBound Start, SqlKeyBound End)
{
    internal static SqlKeyRange All => new(default, SqlKeyBound.Last);
    internal static SqlKeyRange Point(SqlKeyBound value) => new(value, value with { After = true });

    internal bool IsAll => Start.Bytes is null && End.Bytes is null;
    internal bool IsPoint => !Start.After && End.After && !Start.Like && Start.Bytes is not null &&
        Start.Bytes.AsSpan().SequenceEqual(End.Bytes);
    internal long Size => 48 + Start.Size + (ReferenceEquals(Start.Bytes, End.Bytes) ? 0 : End.Size);
    internal IndexKeyRange Physical() => new(Start.Key(), End.Key());
}

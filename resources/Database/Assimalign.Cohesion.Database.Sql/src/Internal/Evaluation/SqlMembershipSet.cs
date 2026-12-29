using System;
using System.Diagnostics;
using System.Globalization;
using System.Numerics;
using System.Threading;

using Assimalign.Cohesion.Database.Sql.Language;
using Assimalign.Cohesion.Database.Types;

namespace Assimalign.Cohesion.Database.Sql.Internal;

// Positions refer to the original list. In particular an out-of-line value
// stays a marker and the planner can still enumerate the list in input order.
[DebuggerDisplay("SQL membership set")]
[DebuggerTypeProxy(typeof(DebugView))]
internal sealed class SqlMembershipSet
{
    internal const int LinearLimit = 4;
    private static readonly object _seen = new();
    private static readonly object _linear = new();

    private readonly object?[] _values;
    private readonly Collation _collation;
    private readonly bool _approximate;
    private readonly (int Hash, int Position)[] _slots;
    private readonly int _first = -1;
    private readonly int _minimum;
    private readonly int _maximum;
    private readonly bool _hasNull;
    private readonly ulong _textLengths;

    private SqlMembershipSet(object?[] values, Collation collation, bool approximate, int capacity,
        CancellationToken token)
    {
        _values = values;
        _collation = collation;
        _approximate = approximate;
        _textLengths = collation == Collation.Binary ? 0UL : ulong.MaxValue;
        _slots = capacity == 0 ? [] : new (int, int)[capacity];
        for (int i = 0; i < values.Length; i++)
        {
            token.ThrowIfCancellationRequested();
            if (Value(i) is not { } item) { _hasNull = true; continue; }
            if (_first < 0) { _first = _minimum = _maximum = i; }
            if (capacity == 0)
            {
                if (Compare(item, Value(_minimum)!) < 0) { _minimum = i; }
                if (Compare(item, Value(_maximum)!) > 0) { _maximum = i; }
            }
            else
            {
                // Equal binary strings have equal UTF-16 lengths. Track residues
                // modulo 64. A marker or other representation disables this test.
                if (_textLengths != ulong.MaxValue)
                { _textLengths |= item is string text ? 1UL << (text.Length & 63) : ulong.MaxValue; }
                int hash = Hash(item);
                int slot = Find(item, hash, token);
                // Zero is empty. A duplicate always keeps its original position.
                if (_slots[slot].Position == 0) { _slots[slot] = (hash, i + 1); }
            }
        }
    }

    private object? Value(int position) => Unwrap(_values[position]);

    private static object? Unwrap(object? item) => item switch
    {
        SqlBoundConstant constant => constant.Value,
        SqlBoundParameter parameter => parameter.Value,
        var value => value,
    };

    private static double Number(object value) => Convert.ToDouble(value, CultureInfo.InvariantCulture);

    private int Hash(object value) => _approximate ? SqlValueComparer.HashDouble(Number(value))
        : SqlValueComparer.GetHashCode(value, _collation);

    private int Compare(object left, object right)
    {
        SqlRowCollector.ObserveBuffer?.Invoke("membership-compare", right);
        return _approximate ? SqlExpressionEvaluator.CompareApproximate(Number(left), Number(right))
            : SqlValueComparer.Compare(left, right, _collation);
    }

    private int Find(object value, int hash, CancellationToken token)
    {
        int mask = _slots.Length - 1;
        int slot = hash & mask;
        while (_slots[slot].Position != 0)
        {
            token.ThrowIfCancellationRequested();
            if (_slots[slot].Hash == hash && Compare(value, Value(_slots[slot].Position - 1)!) == 0) { break; }
            slot = (slot + 1) & mask;
        }
        return slot;
    }

    // Check the first comparison even on a hash miss. It can reject incompatible
    // types, whereas a list of NULLs never compares anything.
    internal bool? Probe(object value, SqlBinaryOperator op, bool all, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        if (_first < 0) { return null; }
        int first = Compare(value, Value(_first)!);
        bool decisive;
        if (_slots.Length != 0)
        {
            // An impossible length rules out a match without hashing the entire string.
            bool possible = _textLengths == ulong.MaxValue || value is not string text ||
                (_textLengths & (1UL << (text.Length & 63))) != 0;
            decisive = first == 0 || possible && _slots[Find(value, Hash(value), token)].Position != 0;
        }
        else
        {
            // = ALL and <> ANY need to know whether both extrema equal the probe.
            bool greatest = op is SqlBinaryOperator.GreaterThan or SqlBinaryOperator.GreaterOrEqual
                ? all : !all;
            int position = greatest ? _maximum : _minimum;
            int order = position == _first ? first : Compare(value, Value(position)!);
            decisive = op is SqlBinaryOperator.Equal or SqlBinaryOperator.NotEqual
                ? order != 0 || Compare(value, Value(greatest ? _minimum : _maximum)!) != 0
                : SqlExpressionEvaluator.ComparisonMatches(op, order, null) != all;
        }
        return decisive ? !all : _hasNull ? null : all;
    }

    internal static int Capacity(int count, SqlBinaryOperator op, bool all)
    {
        if (op != (all ? SqlBinaryOperator.NotEqual : SqlBinaryOperator.Equal)) { return 0; }
        // At most two thirds full, with an empty slot even for a single hash.
        return count > 715827882 ? -1 : (int)BitOperations.RoundUpToPowerOf2((uint)(count + (count + 1) / 2));
    }

    internal static long Bytes(int capacity) => 256L + 8L * capacity;
    internal long ReservedBytes => Bytes(_slots.Length);

    // True when the statement's budget carries the set. The next operator that needs the
    // memory takes it back, and the list is then compared value by value.
    internal bool IsOptional { get; private init; }

    // Check compatibility before admission. Distinct named enums and arrays
    // with different element types can still fail within one comparison family.
    internal static bool Compatible(object?[] values, CancellationToken token)
    {
        byte family = 0;
        object? first = null;
        foreach (var item in values)
        {
            token.ThrowIfCancellationRequested();
            if (item is SqlBoundExpression and not (SqlBoundConstant or SqlBoundParameter)) { return false; }
            if (Unwrap(item) is not { } value) { continue; }
            byte next = SqlValueComparer.ComparisonFamily(value);
            if (next == 0 || family != 0 && family != next) { return false; }
            family = next;
            first ??= value;
            if (first is SqlArray a && value is SqlArray b && a.Element.Type != b.Element.Type ||
                first is SqlEnumValue x && value is SqlEnumValue y &&
                !string.Equals(x.TypeName, y.TypeName, StringComparison.OrdinalIgnoreCase)) { return false; }
        }
        return true;
    }

    internal static SqlMembershipSet Create(object?[] values, Collation collation, int capacity, bool optional,
        CancellationToken token)
        => new(values, collation, false, capacity, token) { IsOptional = optional };

    // The first lookup only marks the site. Build privately on the next one.
    // Racing sessions may finish their own copy, but only one reference wins.
    internal static SqlMembershipSet? Fixed(ref object? cache, object?[] values, SqlBoundCollation comparison,
        SqlBinaryOperator op, bool all, bool approximate, CancellationToken token, SqlBoundCollation[]? collations = null)
    {
        var current = Volatile.Read(ref cache);
        if (current is SqlMembershipSet ready) { return ready._approximate == approximate ? ready : null; }
        if (ReferenceEquals(current, _linear)) { return null; }
        if (current is null)
        {
            Interlocked.CompareExchange(ref cache, _seen, null);
            return null;
        }
        int capacity = Capacity(values.Length, op, all);
        object result = _linear;
        if (capacity >= 0 && comparison.IsFixed && Compatible(values, token))
        {
            var collation = comparison.Resolve(null);
            if (collations is not null)
            {
                foreach (var candidate in collations)
                {
                    token.ThrowIfCancellationRequested();
                    if (!candidate.IsFixed || candidate.Resolve(null) != collation)
                    {
                        Interlocked.CompareExchange(ref cache, _linear, _seen);
                        return null;
                    }
                }
            }
            result = new SqlMembershipSet(values, collation, approximate, capacity, token);
        }
        Interlocked.CompareExchange(ref cache, result, _seen);
        return result as SqlMembershipSet;
    }

    private sealed class DebugView
    {
        public DebugView(SqlMembershipSet value) { }
    }
}

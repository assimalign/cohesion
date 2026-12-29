using System;
using System.Collections.Generic;
using System.Runtime.CompilerServices;
using System.Threading;

using Assimalign.Cohesion.Database.Sql.Language;
using Assimalign.Cohesion.Database.Types;

namespace Assimalign.Cohesion.Database.Sql.Internal;

/// <summary>
/// Projects a bound predicate onto one index. Every operation gives a superset, including when
/// a term cannot be evaluated. In particular, negation changes the requested truth values before
/// projection. Complementing the projection of an unknown term would lose rows.
/// </summary>
internal static partial class SqlKeySetBuilder
{
    [Flags]
    internal enum Truth : byte
    {
        True = 1,
        False = 2,
        Unknown = 4,
        Any = True | False | Unknown,
    }

    private static readonly SqlKeyRange[] _all = [SqlKeyRange.All];

    internal static SqlKeySet Build(SqlCatalogTable table, SqlCatalogIndex? index, int offset,
        SqlBoundExpression condition, SqlExpressionEvaluator evaluator, Collation collation, CancellationToken token,
        long budget = 64L << 20, bool deferred = false, SqlSubqueryValues? frame = null,
        int listLimit = int.MaxValue, Truth wanted = Truth.True)
    {
        var context = new Context(table, index, offset, evaluator, collation, token, budget / 16,
            deferred, frame, listLimit, null);
        if (index is null)
        { return context.Match(condition, wanted, 0).Length == 0 ? SqlKeySet.None : SqlKeySet.All; }

        // Most lookups have one written key. Do not allocate a writer, endpoints or a list for it.
        if (wanted == Truth.True && condition is SqlBoundBinary { Operator: SqlBinaryOperator.Equal } equality &&
            context.Comparison(equality, 0, out var column, out var operand, out _) &&
            context.Value(operand, out var value))
        {
            if (value is null) { return SqlKeySet.None; }
            if (!context.ConvertValue(column, value, out var stored, out int side)) { return SqlKeySet.All; }
            return side == 0 ? SqlKeySet.Single([stored]) : SqlKeySet.None;
        }
        var ranges = context.Match(condition, wanted, 0);
        if (ranges.Length == 0) { return SqlKeySet.None; }
        if (ranges[0].IsAll) { return SqlKeySet.All; }
        if (ranges.Length == 1 && ranges[0].IsPoint) { return SqlKeySet.Single(ranges[0].Start.Values!); }
        long bytes = 64;
        int depth = index.ColumnNames.Count, equalities = depth;
        foreach (var range in ranges)
        {
            bytes += range.Size;
            depth = Math.Min(depth, Math.Max(range.Start.Values?.Length ?? 0, range.End.Values?.Length ?? 0));
            equalities = Math.Min(equalities, context.Common(range.Start, range.End));
        }
        int fixedCount = context.Common(ranges[0].Start, ranges[^1].End);
        return new(null, new(ranges, fixedCount, equalities, depth), bytes);
    }

    private static Truth Negate(Truth wanted, bool negate = true) => !negate ? wanted :
        (wanted & Truth.Unknown) | ((wanted & Truth.True) != 0 ? Truth.False : 0) | ((wanted & Truth.False) != 0 ? Truth.True : 0);

    private static Truth Test(Truth wanted, Truth test, bool negated)
    {
        wanted = Negate(wanted, negated);
        return ((wanted & Truth.True) != 0 ? test : 0) | ((wanted & Truth.False) != 0 ? Truth.Any ^ test : 0);
    }

    private static SqlKeyRange[] Constant(Truth wanted, Truth actual) => (wanted & actual) != 0 ? _all : [];

    private readonly partial record struct Context(SqlCatalogTable Table, SqlCatalogIndex? Index, int Offset,
        SqlExpressionEvaluator Evaluator, Collation DefaultCollation, CancellationToken Token, long Limit,
        bool Deferred, SqlSubqueryValues? Frame, int ListLimit, DatabaseKeyWriter? Writer)
    {
        private int Width => Index?.ColumnNames.Count ?? 0;

        private int Ordinal(int p)
        {
            string name = Index!.ColumnNames[p];
            for (int i = 0; i < Table.Columns.Count; i++)
            { if (string.Equals(name, Table.Columns[i].Name, StringComparison.OrdinalIgnoreCase)) { return i; } }
            return -1;
        }

        private bool Here(SqlBoundExpression operand, int p)
            => operand is SqlBoundColumn column && p < Width && column.Ordinal == Offset + Ordinal(p);

        internal int Common(SqlKeyBound start, SqlKeyBound end)
        {
            if (start.Values is not { } a || end.Values is not { } b) { return 0; }
            int n = Math.Min(a.Length - (start.Like ? 1 : 0), b.Length - (end.Like ? 1 : 0));
            for (int i = 0; i < n; i++)
            {
                if (ReferenceEquals(a[i], b[i])) { continue; }
                if (a[i] is not { } x || b[i] is not { } y ||
                    SqlValueComparer.Compare(x, y, Table.Columns[Ordinal(i)].Collation ?? DefaultCollation) != 0)
                { return i; }
            }
            return n;
        }

        internal SqlKeyRange[] Match(SqlBoundExpression expression, Truth wanted, int p)
        {
            RuntimeHelpers.EnsureSufficientExecutionStack();
            Token.ThrowIfCancellationRequested();
            if (wanted == Truth.Any) { return _all; }
            if (wanted == 0) { return []; }
            switch (expression)
            {
                case SqlBoundUnary { Operator: SqlUnaryOperator.Not } unary:
                    return Match(unary.Operand, Negate(wanted), p);
                case SqlBoundBooleanTest test:
                    var truth = test.TruthValue switch
                    {
                        SqlTruthValue.True => Truth.True,
                        SqlTruthValue.False => Truth.False,
                        _ => Truth.Unknown,
                    };
                    return Match(test.Operand, Test(wanted, truth, test.IsNegated), p);
                case SqlBoundIsNull test:
                    var mask = Test(wanted, Truth.Unknown, test.IsNegated);
                    if (test.Operand is SqlBoundColumn)
                    { return Here(test.Operand, p) ? NullTest(mask, p) : _all; }
                    return Match(test.Operand, mask, p);
                case SqlBoundLogical logical:
                    // In an OR one TRUE suffices and all terms must be FALSE for FALSE.
                    // UNKNOWN requires the absence of TRUE and at least one UNKNOWN.
                    var one = logical.IsOr ? Truth.True : Truth.False;
                    var every = logical.IsOr ? Truth.False : Truth.True;
                    if (wanted == one || wanted == (one | Truth.Unknown))
                    { return Either(logical, wanted, p); }
                    if (wanted == every || wanted == (every | Truth.Unknown))
                    { return Together(logical, wanted, p); }
                    return wanted == Truth.Unknown
                        ? Intersect(Together(logical, every | Truth.Unknown, p), Either(logical, Truth.Unknown, p))
                        : Unite(Together(logical, every, p), Either(logical, one, p));
                case SqlBoundColumn when Here(expression, p) && Table.Columns[Ordinal(p)].Type.Type == DatabaseType.Boolean:
                    var booleans = new List<SqlKeyRange>(3);
                    if ((wanted & Truth.True) != 0) { booleans.Add(SqlKeyRange.Point(Bound(true, p))); }
                    if ((wanted & Truth.False) != 0) { booleans.Add(SqlKeyRange.Point(Bound(false, p))); }
                    if ((wanted & Truth.Unknown) != 0 && Table.Columns[Ordinal(p)].IsNullable) { booleans.Add(SqlKeyRange.Point(Bound(null, p))); }
                    return Normalize(booleans);
                case SqlBoundBinary binary when IsComparison(binary.Operator):
                    if (Comparison(binary, p, out _, out var operand, out var op))
                    { return Compare(operand, op, wanted, p); }
                    if (binary.Left is SqlBoundConstant { Value: null } or SqlBoundParameter { Value: null } ||
                        binary.Right is SqlBoundConstant { Value: null } or SqlBoundParameter { Value: null })
                    { return Constant(wanted, Truth.Unknown); }
                    break;
                case SqlBoundDistinct distinct:
                    if (Here(distinct.Left, p) || Here(distinct.Right, p))
                    {
                        if (!Compatible(distinct.Collation, p) ||
                            !Value(Here(distinct.Left, p) ? distinct.Right : distinct.Left, out var value)) { return _all; }
                        var equality = Test(wanted, Truth.True, !distinct.IsNegated);
                        if (value is null) { return NullTest(Test(equality, Truth.Unknown, false), p); }
                        return CompareValue(value, SqlBinaryOperator.Equal,
                            (equality & Truth.False) != 0 ? equality | Truth.Unknown : equality, p);
                    }
                    break;
                case SqlBoundBetween between when Here(between.LowOperand, p) && Here(between.HighOperand, p):
                    return Between(between, Negate(wanted, between.IsNegated), p);
                case SqlBoundLike like when Here(like.Operand, p):
                    return Like(like, Negate(wanted, like.IsNegated), p);
                case SqlBoundIn list when Here(list.Operand, p):
                    return List(list, null, default, SqlBinaryOperator.Equal, false, Negate(wanted, list.IsNegated), p);
                case SqlBoundQuantifiedArrayComparison array when Here(array.Operand, p):
                    if (!Value(array.Array, out var items)) { return _all; }
                    return items is SqlArray values ? List(null, values.Values, array.Collation, array.Operator,
                        array.Quantifier == SqlComparisonQuantifier.All, wanted, p, values.Element.Type)
                        : Constant(wanted, Truth.Unknown);
                case SqlBoundInSubquery list when Here(list.Operand, p):
                    return QueryList(list.Slot, list.Collation, SqlBinaryOperator.Equal, false, Negate(wanted, list.IsNegated), p);
                case SqlBoundQuantifiedComparison query when Here(query.Operand, p):
                    return QueryList(query.Slot, query.Collation, query.Operator, query.All, wanted, p);
            }
            if (!Value(expression, out var result)) { return _all; }
            if (result is null) { return Constant(wanted, Truth.Unknown); }
            return result is bool b ? Constant(wanted, b ? Truth.True : Truth.False)
                : Constant(wanted, Truth.True | Truth.False);
        }

        // Binding already represents a flat AND/OR chain by one vector. Also flatten parenthesized
        // chains so that a long disjunction sorts once and conjunctions share each suffix.
        private static IEnumerable<SqlBoundExpression> Terms(SqlBoundLogical logical)
        {
            RuntimeHelpers.EnsureSufficientExecutionStack();
            foreach (var term in logical.Operands)
            {
                if (term is SqlBoundLogical child && child.IsOr == logical.IsOr)
                { foreach (var nested in Terms(child)) { yield return nested; } }
                else { yield return term; }
            }
        }

        private SqlKeyRange[] Either(SqlBoundLogical logical, Truth wanted, int p)
        {
            var union = new List<SqlKeyRange>();
            long bytes = 64;
            var context = WithWriter();
            foreach (var term in Terms(logical))
            {
                foreach (var range in context.Match(term, wanted, p))
                {
                    if (range.IsAll || (bytes += range.Size) > Limit) { return _all; }
                    union.Add(range);
                }
            }
            return Normalize(union);
        }

        private Context WithWriter() => Writer is null ? this with { Writer = new DatabaseKeyWriter() } : this;

        private SqlKeyRange[] Together(SqlBoundLogical logical, Truth wanted, int p)
        {
            // Extend a whole column at once. A later list can exceed the remaining
            // grant even when each shorter prefix fits comfortably.
            var context = Width == 0 ? this : WithWriter();
            var result = context.Constrain(logical, wanted, p);
            for (int next = p + 1; next < Width; next++)
            {
                int width = next - p;
                int points = 0;
                foreach (var range in result) { if (Extend(range, width)) { points++; } }
                if (points == 0) { break; }
                var suffix = context.Constrain(logical, wanted, next);
                if (suffix.Length == 1 && suffix[0].IsAll) { break; }
                long count = result.Length - points + (long)points * suffix.Length;
                if (count > Math.Min(int.MaxValue, Limit / 48)) { break; }
                var product = new SqlKeyRange[count];
                int position = 0;
                long bytes = 64;
                foreach (var range in result)
                {
                    Token.ThrowIfCancellationRequested();
                    if (!Extend(range, width))
                    {
                        if ((bytes += range.Size) > Limit) { return result; }
                        product[position++] = range;
                        continue;
                    }
                    foreach (var tail in suffix)
                    {
                        var start = Append(range.Start, tail.Start);
                        var extended = tail.IsPoint ? SqlKeyRange.Point(start) : new(start, Append(range.Start, tail.End));
                        if ((bytes += extended.Size) > Limit) { return result; }
                        product[position++] = extended;
                    }
                }
                result = product;
            }
            return result;

            static bool Extend(SqlKeyRange range, int width) => range.IsPoint && range.Start.Values!.Length == width;
            static SqlKeyBound Append(SqlKeyBound prefix, SqlKeyBound tail)
                => tail.Bytes is null ? prefix with { After = tail.After }
                    : new([.. prefix.Bytes!, .. tail.Bytes], [.. prefix.Values!, .. tail.Values!], tail.After, tail.Like);
        }

        private SqlKeyRange[] Constrain(SqlBoundLogical logical, Truth wanted, int p)
        {
            var result = _all;
            foreach (var term in Terms(logical))
            {
                result = Intersect(result, Match(term, wanted, p));
                if (result.Length == 0) { break; }
            }
            return result;
        }

        private SqlKeyRange[] Intersect(SqlKeyRange[] a, SqlKeyRange[] b)
        {
            if (ReferenceEquals(a, _all)) { return b; }
            if (ReferenceEquals(b, _all)) { return a; }
            if (a.Length == 0 || b.Length == 0) { return []; }
            var result = new List<SqlKeyRange>();
            long bytes = 64;
            for (int i = 0, j = 0; i < a.Length && j < b.Length;)
            {
                int end = a[i].End.Compare(b[j].End);
                var range = new SqlKeyRange(a[i].Start.Compare(b[j].Start) >= 0 ? a[i].Start : b[j].Start,
                    end <= 0 ? a[i].End : b[j].End);
                if (range.Start.Compare(range.End) < 0)
                {
                    if ((bytes += range.Size) > Limit) { return a.Length <= b.Length ? a : b; }
                    result.Add(range);
                }
                if (end <= 0) { i++; }
                if (end >= 0) { j++; }
            }
            return result.ToArray();
        }

        private SqlKeyRange[] Unite(SqlKeyRange[] a, SqlKeyRange[] b)
            => a.Length == 0 ? b : b.Length == 0 ? a : Normalize([.. a, .. b]);

        private SqlKeyRange[] Normalize(List<SqlKeyRange> ranges)
        {
            if (ranges.Count == 0) { return []; }
            ranges.Sort(static (left, right) => left.Start.Compare(right.Start));
            int last = 0;
            long bytes = 64;
            for (int i = 1; i < ranges.Count; i++)
            {
                var current = ranges[last];
                int overlap = ranges[i].Start.Compare(current.End);
                // Keep an adjacent NULL point explicit. It has a useful SQL rendering
                // and can still take its own suffix on the next column.
                if (overlap < 0 || overlap == 0 && !NullPoint(current) && !NullPoint(ranges[i]))
                {
                    if (ranges[i].End.Compare(current.End) > 0)
                    { ranges[last] = new(current.Start, ranges[i].End); }
                }
                else
                {
                    if ((bytes += current.Size) > Limit) { return _all; }
                    ranges[++last] = ranges[i];
                }
            }
            if (ranges[0].IsAll || bytes + ranges[last].Size > Limit) { return _all; }
            ranges.RemoveRange(last + 1, ranges.Count - last - 1);
            return ranges.ToArray();

            static bool NullPoint(SqlKeyRange range) => range.IsPoint && range.Start.Values![^1] is null;
        }
    }
}

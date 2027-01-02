using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Runtime.CompilerServices;

using Assimalign.Cohesion.Database.Sql.Language;
using Assimalign.Cohesion.Database.Types;

namespace Assimalign.Cohesion.Database.Sql.Internal;

/// <summary>
/// The comparisons of a stored scan or aggregate FILTER. Only immutable bindings and
/// fixed comparands live here. An outer cell still belongs to its execution frame.
/// </summary>
[DebuggerDisplay("Stored predicate ({_terms.Length} terms)")]
[DebuggerTypeProxy(typeof(DebugView))]
internal sealed class SqlStoredPredicate
{
    private readonly Term[] _terms;

    private SqlStoredPredicate(Term[] terms, bool complete)
    {
        _terms = terms;
        Complete = complete;
    }

    internal bool Complete { get; }

    internal static SqlStoredPredicate? Prepare(SqlBoundExpression? predicate, SqlReadColumns reads)
    {
        if (predicate is null) { return null; }
        if (predicate is not SqlBoundLogical { IsOr: false })
        {
            return Bind(predicate, reads) is { } single ? new([single], true) : null;
        }

        try { return PrepareConjunction(predicate, reads); }
        catch (InsufficientExecutionStackException) { return null; }
    }

    private static SqlStoredPredicate? PrepareConjunction(SqlBoundExpression predicate,
        SqlReadColumns reads)
    {
        var parts = SqlPredicateImplication.Conjuncts(predicate);
        List<Term> terms = [];
        var columns = reads.Table.Columns;
        int repeatable = parts.Count;
        foreach (var part in parts)
        {
            if (Bind(part, reads) is { } term)
            {
                if (term.Product is not null || CanFail(term.Ordinal))
                { repeatable = Math.Min(repeatable, terms.Count); }
                terms.Add(term);
            }
            else
            {
                // Only move past a locally proven comparison. An outer expression
                // can force a large value or depend on another execution frame.
                if (part is not SqlBoundBinary { Left: SqlBoundColumn, Right: SqlBoundColumn } ||
                    !SqlPlanner.CannotFail(part, columns, CanFail)) { break; }
            }
        }
        bool complete = terms.Count == parts.Count;
        // A partial check repeats the original AND on surviving rows. Keep any
        // overflow read or arithmetic failure in that evaluation alone.
        if (!complete && repeatable < terms.Count)
        { terms.RemoveRange(repeatable, terms.Count - repeatable); }
        return terms.Count == 0 ? null : new(terms.ToArray(), complete);

        // A read of an overflow chain can fail even on a comparison of two stored columns.
        bool CanFail(int ordinal) => columns[ordinal].Enum is not null ||
            columns[ordinal].Type.Type is DatabaseType.String or DatabaseType.Character or
                DatabaseType.Binary or DatabaseType.Json or DatabaseType.JsonBinary or
                DatabaseType.Array or DatabaseType.Geometry or DatabaseType.Geography;
    }

    internal bool Matches(ref SqlRowCodec.StoredRow row, SqlExpressionEvaluator evaluator)
    {
        if (_terms.Length == 1)
        {
            bool? answer = _terms[0].Test(ref row, evaluator);
            return answer ?? !Complete;
        }
        bool unknown = false;
        foreach (ref readonly var term in _terms.AsSpan())
        {
            bool? result = term.Test(ref row, evaluator);
            if (result is false) { return false; }
            unknown |= result is null;
        }
        // FALSE ends an AND. UNKNOWN still reaches every later effect, including a
        // failing expression. Leave such a row to the evaluator with the original AND.
        return !unknown || !Complete;
    }

    private static Term? Bind(SqlBoundExpression part, SqlReadColumns reads)
    {
        var column = part switch
        {
            SqlBoundColumn flag => flag,
            SqlBoundIsNull { Operand: SqlBoundColumn tested } => tested,
            SqlBoundBetween { LowOperand: SqlBoundColumn low, HighOperand: SqlBoundColumn high }
                when low.Ordinal == high.Ordinal => low,
            SqlBoundIn { Operand: SqlBoundColumn operand, Candidates.Length: > 0 and
                <= 256 } => operand,
            SqlBoundBinary binary when SqlPredicateImplication.IsStrictComparison(binary.Operator)
                => binary.Left as SqlBoundColumn ?? binary.Right as SqlBoundColumn ??
                    (binary.Left as SqlBoundBinary)?.Left as SqlBoundColumn,
            _ => null,
        };
        if (column is null || (uint)column.Ordinal >= (uint)reads.End ||
            !reads.Contains(column.Ordinal)) { return null; }
        int ordinal = column.Ordinal;
        var definition = reads.Table.Columns[ordinal];
        var type = definition.Type.Type;
        if (definition.IsVirtual) { return null; }
        if (part is SqlBoundIsNull) { return new(part, ordinal, []); }
        if (definition.Enum is not null || type is DatabaseType.Array or DatabaseType.JsonBinary
            or DatabaseType.Geometry or DatabaseType.Geography or DatabaseType.Vector)
        { return null; }

        bool trim = type == DatabaseType.Character;
        switch (part)
        {
            case SqlBoundColumn when type == DatabaseType.Boolean:
                return new(part, ordinal, []);
            case SqlBoundIn list:
                var items = new Candidate[list.Candidates.Length];
                for (int i = 0; i < items.Length; i++)
                {
                    if (BindValue(list.Candidates[i], type, list.Collations[i]) is not { } item)
                    { return null; }
                    items[i] = item;
                }
                return new(part, ordinal, items,
                    trim || list.ComparisonType == DatabaseType.Character,
                    Integer: type == DatabaseType.Int32 &&
                        Array.TrueForAll(items, static item => item.Value.Type == DatabaseType.Int32));
            case SqlBoundBetween range:
                if (BindValue(range.Low, type, range.LowCollation) is not { } lower ||
                    BindValue(range.High, type, range.HighCollation) is not { } upper)
                { return null; }
                return new(part, ordinal, [lower, upper], trim);
            case SqlBoundBinary binary:
                bool reverse = column == binary.Right;
                var other = reverse ? binary.Left : binary.Right;
                if (BindValue(other, type, binary.Collation) is not { } bound) { return null; }
                var op = reverse ? SqlPredicateImplication.Flip(binary.Operator) : binary.Operator;
                if (reverse || column == binary.Left)
                {
                    return new(part, ordinal, [bound], trim, op,
                        Integer: type == DatabaseType.Int32 && bound.Value.Type == DatabaseType.Int32);
                }

                // A decimal product with a fixed exact factor shares the evaluator's
                // arithmetic and overflow diagnostic. It must run in written order.
                if (type != DatabaseType.Decimal || binary.Left is not SqlBoundBinary
                    { Operator: SqlBinaryOperator.Multiply } product ||
                    !Fixed(product.Right, out var factor) ||
                    factor is not (sbyte or short or int or long or decimal)) { return null; }
                return new(part, ordinal, [bound], false, op, product, Convert.ToDecimal(factor));
            default:
                return null;
        }
    }

    private static bool Fixed(SqlBoundExpression expression, out object? value)
    {
        switch (expression)
        {
            case SqlBoundParameter parameter: value = parameter.Value; return true;
            case SqlBoundConstant constant: value = constant.Value; return true;
            default: value = null; return false;
        }
    }

    private static Candidate? BindValue(SqlBoundExpression expression, DatabaseType type,
        SqlBoundCollation comparison)
    {
        if (!comparison.IsFixed) { return null; }
        var collation = comparison.Resolve(null);
        if (expression is SqlBoundOuterColumn { Reference: { Value: SqlBoundColumn or SqlBoundSlot,
            Column.Enum: null } outer })
        {
            // An enclosing expression can yield malformed text. Retain the evaluator's
            // diagnosis in that case, and never force a deferred large value early.
            var other = outer.Column.Type.Type;
            if (other is DatabaseType.Null or DatabaseType.String or DatabaseType.Json or
                DatabaseType.Character or DatabaseType.Binary ||
                !SqlPlanner.Comparable(type, other, comparison)) { return null; }
            return new(default, collation, null, outer);
        }

        if (!Fixed(expression, out var value) || value is SqlLargeValue) { return null; }
        if (value is null) { return new(default, collation, null); }

        // Do not widen unsigned CLR parameters. SqlValue accepts them for function
        // arguments, whereas the predicate comparer only accepts signed SQL numbers.
        if (SqlValueComparer.ComparisonFamily(value) is < 1 or > 8) { return null; }
        var typed = SqlValue.FromObject(value);
        if (!SqlPlanner.Comparable(type, typed.Type, comparison)) { return null; }

        byte[]? bytes = value as byte[];
        if (value is string or SqlCharacter)
        {
            string text = value is SqlCharacter character ? character.Text : (string)value;
            try
            {
                // Binary compares Unicode scalars, including supplementary scalars
                // above every BMP value. Valid UTF-8 has exactly that byte order.
                if (collation == Collation.Binary) { bytes = collation.GetSortKey(text); }
                else { Collation.Binary.Normalize(text); }
            }
            catch (DatabaseTypeException) { return null; }
        }
        else if (type == DatabaseType.Int32 && value is long number &&
            number is >= int.MinValue and <= int.MaxValue)
        { typed = SqlValue.FromInt32((int)number); }
        else if (type == DatabaseType.Decimal && value is sbyte or short or int or long)
        { typed = SqlValue.FromDecimal(Convert.ToDecimal(value)); }
        return new(typed, collation, bytes);
    }

    private readonly record struct Term(SqlBoundExpression Source, int Ordinal, Candidate[] Values,
        bool Trim = false, SqlBinaryOperator Operator = default, SqlBoundBinary? Product = null,
        decimal Factor = default, bool Integer = false)
    {
        // Decide once. For instance, the two bounds of BETWEEN can have
        // different collations, and a NULL bound has no encoded bytes.
        [DebuggerBrowsable(DebuggerBrowsableState.Never)]
        private readonly bool _bytes = CanCompareBytes(Values);

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        internal bool? Test(ref SqlRowCodec.StoredRow row, SqlExpressionEvaluator evaluator)
        {
            if (!Integer) { return TestScalar(ref row, evaluator); }
            if (row.ReadInt32(Ordinal) is not int number) { return null; }
            if (Source is SqlBoundIn list) { return Contains(list, number); }
            int order = number.CompareTo(Values[0].Value.AsInt32());
            return SqlExpressionEvaluator.ComparisonMatches(Operator, order, null);
        }

        private bool Contains(SqlBoundIn list, int number)
        {
            foreach (ref readonly var candidate in Values.AsSpan())
            { if (number == candidate.Value.AsInt32()) { return !list.IsNegated; } }
            return list.IsNegated;
        }

        private bool? TestScalar(ref SqlRowCodec.StoredRow row, SqlExpressionEvaluator evaluator)
        {
            if (Source is SqlBoundIsNull test) { return row.IsNull(Ordinal) != test.IsNegated; }
            if (_bytes && row.TryBytes(Ordinal, out var bytes))
            {
                return Compare(default, Trim ? bytes.TrimEnd((byte)' ') : bytes, evaluator);
            }

            var value = row.Read(Ordinal);
            if (value.IsNull) { return null; }
            if (Source is SqlBoundColumn) { return value.AsBoolean(); }
            if (Trim && value.Type == DatabaseType.String)
            { value = SqlValue.FromString(value.AsString().TrimEnd(' ')); }
            if (Product is not null) { value = Multiply(value.AsDecimal()); }
            return Compare(value, default, evaluator);
        }

        private static bool CanCompareBytes(Candidate[] values)
        {
            bool found = false;
            foreach (ref readonly var value in values.AsSpan())
            {
                if (value.Bytes is not null) { found = true; }
                else if (!value.Value.IsNull || value.Outer is not null) { return false; }
            }
            return found;
        }

        private SqlValue Multiply(decimal value)
        {
            try
            {
                return SqlValue.FromDecimal(SqlExpressionEvaluator.ApplyDecimal(
                    SqlBinaryOperator.Multiply, value, Factor));
            }
            catch (SqlEvaluationException error) { throw error.At(Product!.Location); }
        }

        private bool? Compare(in SqlValue value, ReadOnlySpan<byte> bytes,
            SqlExpressionEvaluator evaluator)
        {
            if (Source is SqlBoundBinary)
            {
                return Values[0].Order(value, bytes, evaluator) is int order
                    ? SqlExpressionEvaluator.ComparisonMatches(Operator, order, null) : null;
            }
            if (Source is SqlBoundBetween range)
            {
                int? low = Values[0].Order(value, bytes, evaluator);
                if (!range.IsSymmetric && low < 0) { return range.IsNegated; }
                int? high = Values[1].Order(value, bytes, evaluator);
                if (range.IsSymmetric && (low is null || high is null)) { return null; }
                if (!range.IsSymmetric && high > 0) { return range.IsNegated; }
                if (low is null || high is null) { return null; }
                return (low >= 0 && high <= 0 || range.IsSymmetric && low <= 0 && high >= 0)
                    != range.IsNegated;
            }

            var list = (SqlBoundIn)Source;
            bool unknown = false;
            foreach (ref readonly var candidate in Values.AsSpan())
            {
                int? order = candidate.Order(value, bytes, evaluator);
                if (order == 0) { return !list.IsNegated; }
                unknown |= order is null;
            }
            return unknown ? null : list.IsNegated;
        }
    }

    private readonly record struct Candidate(SqlValue Value, Collation Collation, byte[]? Bytes,
        SqlOuterReference? Outer = null)
    {
        internal int? Order(in SqlValue left, ReadOnlySpan<byte> bytes,
            SqlExpressionEvaluator evaluator)
        {
            if (left.IsNull) { return Bytes is null ? null : bytes.SequenceCompareTo(Bytes); }
            if (Outer is null)
            {
                if (Value.IsNull) { return null; }
                if (left.Type == DatabaseType.Decimal && Value.Type == DatabaseType.Decimal)
                { return decimal.Compare(left.AsDecimal(), Value.AsDecimal()); }
                return SqlValueComparer.CompareStored(left, Value, Collation);
            }
            int ordinal = Outer.Value is SqlBoundColumn column ? column.Ordinal
                : ((SqlBoundSlot)Outer.Value).Ordinal;
            var frame = evaluator.SubqueryValues!.FindScope(Outer.Scope);
            var right = SqlValue.FromObject(SqlLargeValue.Read(frame.Row![ordinal]));
            return right.IsNull ? null : SqlValueComparer.CompareStored(left, right, Collation);
        }
    }

    private sealed class DebugView
    {
        public DebugView(SqlStoredPredicate predicate) { }
    }
}

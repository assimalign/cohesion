using System;
using System.Collections.Generic;
using System.Globalization;

using Assimalign.Cohesion.Database.Sql.Language;
using Assimalign.Cohesion.Database.Types;

namespace Assimalign.Cohesion.Database.Sql.Internal;

internal static partial class SqlKeySetBuilder
{
    private readonly partial record struct Context
    {
        private SqlKeyBound Bound(object? value, int p, bool like = false)
        {
            var column = Table.Columns[Ordinal(p)];
            var bytes = SqlIndexKeyEncoding.Component(Writer ?? new DatabaseKeyWriter(), column, value,
                column.Collation ?? DefaultCollation, Index!.KeyOrders[p], like);
            return new(bytes, [value], false, like);
        }

        private SqlKeyRange NonNull(int p)
        {
            if (!Table.Columns[Ordinal(p)].IsNullable) { return SqlKeyRange.All; }
            var marker = Bound(null, p);
            return ((int)Index!.KeyOrders[p] & 1) == 0
                ? new(marker with { After = true }, SqlKeyBound.Last) : new(default, marker);
        }

        private SqlKeyRange[] NullTest(Truth wanted, int p)
        {
            bool unknown = (wanted & Truth.Unknown) != 0;
            bool known = (wanted & (Truth.True | Truth.False)) != 0;
            if (known && unknown) { return _all; }
            if (known) { return NonNull(p) is { IsAll: false } range ? [range] : _all; }
            return unknown && Table.Columns[Ordinal(p)].IsNullable ? [SqlKeyRange.Point(Bound(null, p))] : [];
        }

        private SqlKeyRange[] Compare(SqlBoundExpression operand, SqlBinaryOperator op, Truth wanted, int p)
            => !Value(operand, out var value) ? _all : value is null ? Constant(wanted, Truth.Unknown)
                : CompareValue(value, op, wanted, p);

        private SqlKeyRange[] CompareValue(object value, SqlBinaryOperator op, Truth wanted, int p)
        {
            if (!ConvertValue(Table.Columns[Ordinal(p)], value, out var stored, out int side)) { return _all; }
            return Compared(stored, side, op, wanted, p);
        }

        private SqlKeyRange[] Compared(object? stored, int side, SqlBinaryOperator op, Truth wanted, int p)
        {
            if ((wanted & (Truth.True | Truth.False)) == (Truth.True | Truth.False) ||
                (wanted & (Truth.True | Truth.False)) == 0) { return NullTest(wanted, p); }
            if ((wanted & Truth.False) != 0) { op = Opposite(op); }
            SqlKeyRange[] result;
            if (stored is null)
            { result = Matches(op, side) ? NullTest(Truth.True, p) : []; }
            else
            {
                var cut = Bound(stored, p);
                if (side == 0 && op == SqlBinaryOperator.Equal) { result = [SqlKeyRange.Point(cut)]; }
                else if (side != 0 && op is SqlBinaryOperator.Equal or SqlBinaryOperator.NotEqual)
                { result = op == SqlBinaryOperator.Equal ? [] : NullTest(Truth.True, p); }
                else
                {
                    var domain = NonNull(p);
                    if (((int)Index!.KeyOrders[p] & 2) != 0) { op = Flip(op); side = -side; }
                    // The storage conversion may round up or down. Admit the rounded value
                    // exactly when it satisfies the original comparison.
                    var after = cut with { After = true };
                    result = op switch
                    {
                        SqlBinaryOperator.NotEqual => [new(domain.Start, cut), new(after, domain.End)],
                        SqlBinaryOperator.LessThan or SqlBinaryOperator.LessOrEqual =>
                            [new(domain.Start, Matches(op, side) ? after : cut)],
                        _ => [new(Matches(op, side) ? cut : after, domain.End)],
                    };
                }
            }
            return (wanted & Truth.Unknown) == 0 ? result : Unite(result, NullTest(Truth.Unknown, p));
        }

        private static bool Matches(SqlBinaryOperator op, int side) => op switch
        {
            SqlBinaryOperator.Equal => side == 0,
            SqlBinaryOperator.NotEqual => side != 0,
            SqlBinaryOperator.LessThan => side < 0,
            SqlBinaryOperator.LessOrEqual => side <= 0,
            SqlBinaryOperator.GreaterThan => side > 0,
            _ => side >= 0,
        };

        private static SqlBinaryOperator Opposite(SqlBinaryOperator op) => op switch
        {
            SqlBinaryOperator.Equal => SqlBinaryOperator.NotEqual,
            SqlBinaryOperator.NotEqual => SqlBinaryOperator.Equal,
            SqlBinaryOperator.LessThan => SqlBinaryOperator.GreaterOrEqual,
            SqlBinaryOperator.LessOrEqual => SqlBinaryOperator.GreaterThan,
            SqlBinaryOperator.GreaterThan => SqlBinaryOperator.LessOrEqual,
            _ => SqlBinaryOperator.LessThan,
        };

        private SqlKeyRange[] Between(SqlBoundBetween term, Truth wanted, int p)
        {
            if (!Compatible(term.LowCollation, p) || !Compatible(term.HighCollation, p) ||
                !Value(term.Low, out var low) || !Value(term.High, out var high)) { return _all; }
            if (low is null || high is null)
            {
                if (term.IsSymmetric || low is null && high is null) { return Constant(wanted, Truth.Unknown); }
                // With one NULL, FALSE wins over UNKNOWN.
                var mask = (wanted & Truth.False) | ((wanted & Truth.Unknown) != 0 ? Truth.True | Truth.Unknown : 0);
                return CompareValue(low ?? high!, low is null ? SqlBinaryOperator.LessOrEqual : SqlBinaryOperator.GreaterOrEqual, mask, p);
            }
            var known = wanted & (Truth.True | Truth.False);
            if (known is 0 or (Truth.True | Truth.False)) { return NullTest(wanted, p); }
            var result = Bounds(this, low, high, known, p);
            if (term.IsSymmetric)
            {
                var other = Bounds(this, high, low, known, p);
                result = known == Truth.True ? Unite(result, other) : Intersect(result, other);
            }
            return (wanted & Truth.Unknown) == 0 ? result : Unite(result, NullTest(Truth.Unknown, p));

            static SqlKeyRange[] Bounds(Context context, object low, object high, Truth known, int p)
            {
                var a = context.CompareValue(low, SqlBinaryOperator.GreaterOrEqual, known, p);
                var b = context.CompareValue(high, SqlBinaryOperator.LessOrEqual, known, p);
                return known == Truth.True ? context.Intersect(a, b) : context.Unite(a, b);
            }
        }

        private SqlKeyRange[] Like(SqlBoundLike like, Truth wanted, int p)
        {
            var column = Table.Columns[Ordinal(p)];
            var collation = column.Collation ?? DefaultCollation;
            if (!Compatible(like.Collation, p) || like.IsCaseInsensitive && collation == Collation.Binary ||
                column.Type.Type is not (DatabaseType.Character or DatabaseType.String)) { return _all; }
            var compiled = like.Compiled;
            if (compiled is null)
            {
                if (!Value(like.Pattern, out var pattern) || !Value(like.Escape, out var escape)) { return _all; }
                if (pattern is null || escape is null) { return Constant(wanted, Truth.Unknown); }
                try
                {
                    compiled = SqlLikePattern.Compile(System.Convert.ToString(pattern, CultureInfo.InvariantCulture)!,
                        System.Convert.ToString(escape, CultureInfo.InvariantCulture)!, Token).Normalize(collation, like.IsCaseInsensitive);
                }
                catch (DatabaseException) { return _all; }
            }
            if (compiled.Prefix is not { Length: > 0 } prefix) { return _all; }
            // CHAR is padded for LIKE. The key has already discarded its trailing spaces.
            if (column.Type.Type == DatabaseType.Character) { prefix = prefix.TrimEnd(' '); }
            if (prefix.Length == 0) { return _all; }
            if ((wanted & Truth.False) != 0)
            {
                if (column.Type.Type == DatabaseType.Character || !compiled.IsLiteral && !compiled.IsPrefix ||
                    collation == Collation.CaseAccentInsensitive) { return NullTest(wanted, p); }
                if ((wanted & Truth.True) != 0) { return NullTest(wanted, p); }
            }
            else if ((wanted & Truth.True) == 0) { return NullTest(wanted, p); }
            var bound = Bound(prefix, p, like: !compiled.IsLiteral);
            var result = new[] { SqlKeyRange.Point(bound) };
            if ((wanted & Truth.False) != 0) { result = Gaps(result, p); }
            return (wanted & Truth.Unknown) == 0 ? result : Unite(result, NullTest(Truth.Unknown, p));
        }

        private SqlKeyRange[] QueryList(int slot, SqlBoundCollation collation, SqlBinaryOperator op,
            bool all, Truth wanted, int p)
        {
            if (Frame is null || !Frame.TryGet(slot, out var items) || SqlMembershipVector.For(items) is not null)
            { return _all; }
            return List(null, items, collation, op, all, wanted, p);
        }

        // ALL(op) is NOT ANY(opposite). For ANY, a hit wins over a NULL and a NULL wins
        // over a miss. Only complement a fully known union of hits.
        private SqlKeyRange[] List(SqlBoundIn? list, object?[]? items, SqlBoundCollation collation,
            SqlBinaryOperator op, bool all, Truth wanted, int p, DatabaseType? element = null)
        {
            int count = list?.Candidates.Length ?? items!.Length;
            if (count == 0) { return Constant(wanted, all ? Truth.True : Truth.False); }
            if (all) { op = Opposite(op); wanted = Negate(wanted); }
            var column = Table.Columns[Ordinal(p)];
            bool hasNull = false;
            bool ieee = element is not null && (column.Type.Type is DatabaseType.Float32 or DatabaseType.Float64 ||
                element is DatabaseType.Float32 or DatabaseType.Float64);
            if (op is not (SqlBinaryOperator.Equal or SqlBinaryOperator.NotEqual) && count > 1)
            {
                // After converting ALL to ANY, only one extremum and the presence of
                // NULL matter. Do not encode or sort a range for every candidate.
                if (!Compatible(collation, p)) { return _all; }
                var order = column.Collation ?? DefaultCollation;
                bool greatest = op is SqlBinaryOperator.LessThan or SqlBinaryOperator.LessOrEqual;
                object? extreme = null;
                try
                {
                    foreach (var candidate in items!)
                    {
                        Token.ThrowIfCancellationRequested();
                        if (candidate is null) { hasNull = true; continue; }
                        object current = candidate;
                        if (ieee)
                        {
                            if (current is not (sbyte or short or int or long or decimal or double or float)) { return _all; }
                            current = System.Convert.ToDouble(current, CultureInfo.InvariantCulture);
                        }
                        int comparison = extreme is null ? 0 : element is null
                            ? SqlValueComparer.Compare(current, extreme, order)
                            : SqlArray.CompareElements(current, extreme, order);
                        if (extreme is null || (greatest ? comparison > 0 : comparison < 0)) { extreme = current; }
                    }
                }
                catch (DatabaseException) { return _all; }
                if (extreme is null) { return Constant(wanted, Truth.Unknown); }
                items = [extreme];
                count = 1;
            }
            if (count > Limit / 112 || items is not null && count > ListLimit && op == SqlBinaryOperator.Equal) { return _all; }
            var context = WithWriter();
            var hits = new List<SqlKeyRange>(count);
            long bytes = 64;
            for (int i = 0; i < count; i++)
            {
                Token.ThrowIfCancellationRequested();
                object? value;
                if (list is not null)
                {
                    if (!Value(list.Candidates[i], out value)) { return _all; }
                    value = SqlCharacter.Input(value, list.ComparisonType);
                    collation = list.Collations[i];
                }
                else { value = items![i]; }
                if (value is null) { hasNull = true; continue; }
                if (!Compatible(collation, p)) { return _all; }
                if (ieee)
                {
                    // Quantified array comparison promotes both arguments to double and
                    // places NaN last. Exact numerics can share a double rounding interval.
                    if (value is not (sbyte or short or int or long or decimal or double or float)) { return _all; }
                    double number = System.Convert.ToDouble(value, CultureInfo.InvariantCulture);
                    if (column.Type.Type == DatabaseType.Decimal && double.IsFinite(number)) { return _all; }
                    if (column.Type.Type == DatabaseType.Int64 && Math.Abs(number) >= 9007199254740992d)
                    {
                        hits.AddRange(context.RoundedIntegers(number, op, p));
                        continue;
                    }
                    value = number;
                }
                // Gaps must never complement the fallback for an unknown conversion.
                if (!ConvertValue(column, value, out var stored, out int side)) { return _all; }
                if (op == SqlBinaryOperator.Equal)
                {
                    if (side != 0) { continue; }
                    var point = SqlKeyRange.Point(context.Bound(stored, p));
                    if ((bytes += point.Size) > Limit) { return _all; }
                    hits.Add(point);
                    continue;
                }
                SqlKeyRange[] matched;
                if (ieee && value is double.NaN)
                {
                    matched = Matches(op, -1) ? context.NullTest(Truth.True, p) : [];
                    if (column.Type.Type is DatabaseType.Float32 or DatabaseType.Float64)
                    {
                        var nan = context.CompareValue(value, SqlBinaryOperator.Equal, Truth.True, p);
                        matched = Matches(op, 0) ? Unite(matched, nan) : Intersect(matched, Gaps(nan, p));
                    }
                }
                else
                {
                    matched = context.Compared(stored, side, op, Truth.True, p);
                    if (ieee && column.Type.Type is DatabaseType.Float32 or DatabaseType.Float64)
                    {
                        var nan = context.CompareValue(double.NaN, SqlBinaryOperator.Equal, Truth.True, p);
                        matched = Matches(op, 1) ? Unite(matched, nan) : Intersect(matched, Gaps(nan, p));
                    }
                }
                hits.AddRange(matched);
            }
            var miss = hasNull ? Truth.Unknown : Truth.False;
            bool takeHit = (wanted & Truth.True) != 0, takeMiss = (wanted & miss) != 0;
            if (takeHit == takeMiss)
            { return NullTest((takeHit ? Truth.True : 0) | (wanted & Truth.Unknown), p); }
            var result = Normalize(hits);
            if (ReferenceEquals(result, _all) && hits.Count != 0 && !hits[0].IsAll) { return _all; }
            if (takeMiss) { result = Gaps(result, p); }
            return (wanted & Truth.Unknown) == 0 ? result : Unite(result, NullTest(Truth.Unknown, p));
        }

        // Beyond 2^53 several BIGINTs can round to the same double. Find the two
        // cuts of that rounding interval, including the possible cut past long.MaxValue.
        private SqlKeyRange[] RoundedIntegers(double number, SqlBinaryOperator op, int p)
        {
            var lower = First(strict: false);
            var upper = First(strict: true);
            var context = this;
            return op switch
            {
                SqlBinaryOperator.Equal => Intersect(From(lower), Before(upper)),
                SqlBinaryOperator.NotEqual => Unite(Before(lower), From(upper)),
                SqlBinaryOperator.LessThan => Before(lower),
                SqlBinaryOperator.LessOrEqual => Before(upper),
                SqlBinaryOperator.GreaterThan => From(upper),
                _ => From(lower),
            };

            long? First(bool strict)
            {
                Int128 lo = long.MinValue, hi = (Int128)long.MaxValue + 1;
                while (lo < hi)
                {
                    Int128 mid = lo + (hi - lo) / 2;
                    double value = (long)mid;
                    if (strict ? value > number : value >= number) { hi = mid; }
                    else { lo = mid + 1; }
                }
                return lo > long.MaxValue ? null : (long)lo;
            }

            SqlKeyRange[] From(long? cut) => cut is long first
                ? context.Compared(first, 0, SqlBinaryOperator.GreaterOrEqual, Truth.True, p) : [];

            SqlKeyRange[] Before(long? cut) => cut is long first
                ? context.Compared(first, 0, SqlBinaryOperator.LessThan, Truth.True, p) : context.NullTest(Truth.True, p);
        }

        private SqlKeyRange[] Gaps(SqlKeyRange[] hits, int p)
        {
            var domain = NonNull(p);
            var start = domain.Start;
            var gaps = new List<SqlKeyRange>(hits.Length + 1);
            foreach (var hit in hits)
            {
                if (start.Compare(hit.Start) < 0) { gaps.Add(new(start, hit.Start)); }
                start = hit.End;
            }
            if (start.Compare(domain.End) < 0) { gaps.Add(new(start, domain.End)); }
            return gaps.ToArray();
        }
    }
}

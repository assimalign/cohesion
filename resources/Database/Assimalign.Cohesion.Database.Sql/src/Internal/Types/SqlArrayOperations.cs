using System;
using System.Collections.Generic;
using System.Globalization;
using System.Text;

using Assimalign.Cohesion.Database.Sql.Language;
using Assimalign.Cohesion.Database.Types;

namespace Assimalign.Cohesion.Database.Sql.Internal;

internal static class SqlArrayOperations
{
    internal static object? Evaluate(string name, object?[] args, DatabaseTypeInfo element, Collation collation, SqlJsonPathExecution work)
    {
        work.CheckCancellation();
        var array = args[0] as SqlArray;
        return name switch
        {
            "CARDINALITY" => array?.Values.Length,
            "ARRAY_LENGTH" => array is { Values.Length: > 0 } && Index(args[1]) == 1 ? array.Values.Length : null,
            "ARRAY_POSITION" => array is null ? null : Position(array, args, element, collation, work),
            "ARRAY_POSITIONS" => array is null ? null : Transform(array, args[1], null, element, collation, work, positions: true),
            "ARRAY_REMOVE" => array is null ? null : Transform(array, args[1], null, element, collation, work),
            "ARRAY_REPLACE" => array is null ? null : Transform(array, args[1], args[2], element, collation, work, replace: true),
            "ARRAY_APPEND" => Concatenate(array, null, element, work, args[1], append: true),
            "ARRAY_PREPEND" => Concatenate(null, args[1] as SqlArray, element, work, args[0], prepend: true),
            "ARRAY_CAT" => Concatenate(array, args[1] as SqlArray, element, work),
            "ARRAY_TO_STRING" => array is not null && Text(args[1]) is { } delimiter
                ? JoinText(array, delimiter, args.Length == 3 ? Text(args[2]) : null, work) : null,
            "STRING_TO_ARRAY" => Text(args[0]) is { } text
                ? SplitText(text, Text(args[1]), args.Length == 3 ? Text(args[2]) : null, work) : null,
            _ => throw new ArgumentOutOfRangeException(nameof(name)),
        };

        static string? Text(object? value) => value is null ? null : SqlCastText.Format(value);
    }

    internal static int? Index(object? value) => value is null ? null : Convert.ToInt32(value is decimal number ? decimal.Round(number, 0, MidpointRounding.AwayFromZero) : value, CultureInfo.InvariantCulture);

    internal static SqlArray Slice(SqlArray array, int lower, int upper, SqlJsonPathExecution work)
    {
        int start = Math.Max(1, lower), end = Math.Min(array.Values.Length, upper);
        int count = end < start ? 0 : end - start + 1;
        using var result = new Result(array.Element, work, count);
        for (int i = 0; i < count; i++) { result.Add(array.Values[start - 1 + i]); }
        return result.Complete();
    }

    internal static bool Contains(SqlArray left, SqlArray right, bool overlap, Collation collation, SqlJsonPathExecution work)
    {
        work.CheckCancellation();
        if (left.Element.Type != right.Element.Type)
        { throw new SqlExecutionException(SqlExecutionException.DatatypeMismatchCode, ErrorMessages.ArrayOperandTypes); }
        // The only array operation that takes more steps than its arrays have elements.
        using var evaluation = work.BeginEvaluation();
        foreach (var required in right.Values)
        {
            work.Visit();
            bool found = false;
            if (required is not null)
            {
                foreach (var candidate in left.Values)
                {
                    work.Visit();
                    if (candidate is not null && SqlArray.CompareElements(candidate, required, collation) == 0)
                    { found = true; break; }
                }
            }
            if (found == overlap) { return overlap; }
        }
        return !overlap;
    }

    internal static SqlArray? Concatenate(SqlArray? first, SqlArray? second, DatabaseTypeInfo element,
        SqlJsonPathExecution work, object? item = null, bool append = false, bool prepend = false)
    {
        work.CheckCancellation();
        if (first is null && second is null && !append && !prepend) { return null; }
        int count = (first?.Values.Length ?? 0) + (second?.Values.Length ?? 0) + (append || prepend ? 1 : 0);
        if (!append && !prepend)
        {
            var existing = first is null || first.Values.Length == 0 ? second ?? first
                : second is null || second.Values.Length == 0 ? first : null;
            if (existing is not null && SqlExpressionEvaluator.SameOutputTypeInfo(existing.Element, element)) { return existing; }
        }
        using var result = new Result(element, work, count);
        if (prepend) { result.Add(item); }
        Add(first);
        Add(second);
        if (append) { result.Add(item); }
        return result.Complete();

        void Add(SqlArray? array)
        {
            if (array is null) { return; }
            bool convert = array.Element.Type != element.Type;
            foreach (var value in array.Values) { result.Add(convert ? Coerce(value, element) : value); }
        }
    }

    private static int? Position(SqlArray array, object?[] args, DatabaseTypeInfo element, Collation collation, SqlJsonPathExecution work)
    {
        if (array.Values.Length == 0) { return null; }
        object? key = args[1];
        if (key is null)
        {
            bool hasNull = false;
            foreach (var value in array.Values)
            {
                work.CheckCancellation();
                if (value is null) { hasNull = true; break; }
            }
            if (!hasNull) { return null; }
        }
        int start = args.Length == 2 ? 1 : Index(args[2])
            ?? throw new SqlExecutionException("CS02099", ErrorMessages.ArrayPositionNullStart);
        bool convert = array.Element.Type != element.Type;
        for (int i = Math.Max(start, 1) - 1; i < array.Values.Length; i++)
        {
            work.CheckCancellation();
            object? value = array.Values[i];
            if (Matches(convert ? Coerce(value, element) : value, key, collation)) { return i + 1; }
        }
        return null;
    }

    private static SqlArray Transform(SqlArray array, object? key, object? replacement, DatabaseTypeInfo element,
        Collation collation, SqlJsonPathExecution work, bool replace = false, bool positions = false)
    {
        using var result = new Result(positions ? SqlArrayFunction.IntegerElement : element, work, replace ? array.Values.Length : 0);
        bool convert = array.Element.Type != element.Type;
        for (int i = 0; i < array.Values.Length; i++)
        {
            work.CheckCancellation();
            object? value = array.Values[i];
            if (convert) { value = Coerce(value, element); }
            if (Matches(value, key, collation))
            {
                if (positions) { result.Add(i + 1); }
                else if (replace) { result.Add(replacement); }
            }
            else if (!positions) { result.Add(value); }
        }
        return result.Complete();
    }

    private static bool Matches(object? value, object? key, Collation collation)
        => value is null || key is null ? value is null && key is null : SqlArray.CompareElements(value, key, collation) == 0;

    private static object? Coerce(object? value, DatabaseTypeInfo element)
    {
        if (value is null) { return null; }
        if (value is DateOnly date && element.Type is DatabaseType.DateTime or DatabaseType.DateTimeOffset)
        { value = date.ToDateTime(TimeOnly.MinValue); }
        return SqlPlanExecutor.CoerceForColumn(value, new SqlCatalogColumn("element", element));
    }

    private static string JoinText(SqlArray array, string delimiter, string? nullString, SqlJsonPathExecution work)
    {
        long mark = work.Reserved;
        try
        {
            work.ReserveArray(96);
            var result = new StringBuilder();
            bool first = true;
            foreach (var value in array.Values)
            {
                work.CheckCancellation();
                if (value is null && nullString is null) { continue; }
                long temporary = value switch
                {
                    byte[] binary => 32 + 4L * binary.Length,
                    SqlJsonbValue json => 32 + 2L * json.Text.Length,
                    _ => 0,
                };
                if (temporary != 0) { work.ReserveArray(temporary); }
                string piece = value is null ? nullString! : array.FormatElement(value);
                long added = piece.Length + (first ? 0L : delimiter.Length);
                work.ReserveArray(4 * added);
                if (!first) { result.Append(delimiter); }
                result.Append(piece);
                first = false;
                if (temporary != 0) { work.Release(temporary); }
            }
            return result.ToString();
        }
        finally { work.ReleaseTo(mark); }
    }

    private static SqlArray SplitText(string text, string? delimiter, string? nullString, SqlJsonPathExecution work)
    {
        using var result = new Result(SqlArrayFunction.TextElement, work, 0);
        work.CheckCancellation();
        if (text.Length == 0) { return result.Complete(); }
        if (delimiter is null)
        {
            for (int start = 0; start < text.Length;)
            {
                int length = char.IsSurrogatePair(text, start) ? 2 : 1;
                Add(text.AsSpan(start, length));
                start += length;
            }
        }
        else if (delimiter.Length == 0) { Add(text); }
        else
        {
            int start = 0;
            while (true)
            {
                work.CheckCancellation();
                int end = text.IndexOf(delimiter, start, StringComparison.Ordinal);
                Add(end < 0 ? text.AsSpan(start) : text.AsSpan(start, end - start));
                if (end < 0) { break; }
                start = end + delimiter.Length;
            }
        }
        return result.Complete();

        void Add(ReadOnlySpan<char> piece)
        {
            if (nullString is not null && piece.SequenceEqual(nullString)) { result.Add(null); }
            else { result.AddText(piece); }
        }
    }

    internal sealed class Result : IDisposable
    {
        private readonly DatabaseTypeInfo _element;
        private readonly SqlJsonPathExecution _work;
        private long _owned;
        private readonly List<object?> _items;
        private long _valueBytes = 96;

        internal Result(DatabaseTypeInfo element, SqlJsonPathExecution work, int capacity)
        {
            SqlArray.CheckCount(capacity);
            _element = element;
            _work = work;
            Reserve(_valueBytes + 8L * capacity);
            try { _items = new List<object?>(capacity); }
            catch (OutOfMemoryException) { Dispose(); throw; }
        }

        // Groups can grow and finish in any order. Release only this builder's
        // reservations, even when another group has grown in the meantime.
        private void Reserve(long bytes)
        {
            _work.ReserveArray(bytes);
            _owned += bytes;
        }

        internal void Add(object? value)
        {
            Admit(value is null ? 0 : SqlHashJoinTable.ValueBytes(value));
            _items.Add(value);
        }

        internal void AddText(ReadOnlySpan<char> text)
        {
            Admit(24 + 2L * text.Length);
            _items.Add(text.ToString());
        }

        private void Admit(long bytes)
        {
            _work.CheckCancellation();
            SqlArray.CheckCount(_items.Count + 1);
            Reserve(bytes);
            _valueBytes += bytes;
            if (_items.Count == _items.Capacity)
            {
                int previous = _items.Capacity;
                int capacity = Math.Min(SqlArray.MaximumCount, Math.Max(4, previous * 2));
                Reserve(8L * capacity);
                _items.Capacity = capacity;
                _work.Release(8L * previous);
                _owned -= 8L * previous;
            }
        }

        internal SqlArray Complete()
        {
            _work.CheckCancellation();
            // A growing window can request more than one immutable snapshot.
            long bytes = 8L * _items.Count;
            _work.ReserveArray(bytes);
            try { return SqlArray.FromResult(_element, _items.ToArray(), _valueBytes + bytes); }
            finally { _work.Release(bytes); }
        }

        public void Dispose()
        {
            _work.Release(_owned);
            _owned = 0;
        }
    }
}

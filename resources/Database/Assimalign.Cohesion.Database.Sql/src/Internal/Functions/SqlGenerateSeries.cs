using System;
using System.Collections.Generic;
using System.Threading;

using Assimalign.Cohesion.Database.Sql.Language;
using Assimalign.Cohesion.Database.Types;

namespace Assimalign.Cohesion.Database.Sql.Internal;

internal static class SqlGenerateSeries
{
    internal static SqlTableFunction Bind(SqlFunctionCallExpression call, SqlExpressionEvaluator evaluator)
    {
        var inputs = call.Arguments;
        if (inputs.Count is not (2 or 3)) { throw Signature(); }
        var type = DatabaseType.Null;
        for (int i = 0; i < inputs.Count; i++)
        {
            var next = inputs[i] is SqlLiteralExpression { LiteralType: SqlLiteralType.String }
                ? DatabaseType.Null : evaluator.TableArgumentType(inputs[i]);
            if (next == DatabaseType.Null) { continue; }
            if (next is DatabaseType.DateTime or DatabaseType.TimeSpan)
            {
                if (inputs.Count != 3 || (i == 2) != (next == DatabaseType.TimeSpan) ||
                    type is not (DatabaseType.Null or DatabaseType.DateTime)) { throw Signature(); }
                type = DatabaseType.DateTime;
                continue;
            }
            if (type == DatabaseType.DateTime ||
                next is not (DatabaseType.Int8 or DatabaseType.Int16 or DatabaseType.Int32 or DatabaseType.Int64 or DatabaseType.Decimal))
            { throw Signature(); }
            if (type == DatabaseType.Null && next == DatabaseType.Int32) { type = DatabaseType.Int32; }
            if (next == DatabaseType.Decimal || type != DatabaseType.Decimal && next == DatabaseType.Int64) { type = next; }
        }
        if (type == DatabaseType.Null) { throw Signature(); }
        var arguments = new SqlBoundExpression[inputs.Count];
        for (int i = 0; i < inputs.Count; i++)
        {
            arguments[i] = evaluator.BindRowValue(inputs[i], type == DatabaseType.DateTime && i == 2
                ? DatabaseType.TimeSpan : type, out _);
        }
        return type switch
        {
            DatabaseType.DateTime => new(type, arguments, Timestamps),
            DatabaseType.Decimal => new(type, arguments, Numerics),
            _ => new(type, arguments, Integers, CountIntegers),
        };

        SqlPlanningException Signature() => new("CS01095", ErrorMessages.SeriesArguments, call.Location);
    }

    // An extra sign bit covers the distance across zero and the successor
    // of either signed endpoint, including a step of long.MinValue.
    private static (Int128 Start, Int128 Stop, Int128 Step) IntegerRange(object?[] arguments)
    {
        long step = arguments.Length == 3 ? Convert.ToInt64(arguments[2]) : 1;
        if (step == 0) { throw new SqlExecutionException("CS02091", ErrorMessages.SeriesZeroStep); }
        return (Convert.ToInt64(arguments[0]), Convert.ToInt64(arguments[1]), step);
    }

    private static long CountIntegers(object?[] arguments)
    {
        var (start, stop, step) = IntegerRange(arguments);
        if (step > 0 ? start > stop : start < stop) { return 0; }
        Int128 count = (stop - start) / step + 1;
        if (count > long.MaxValue) { throw new SqlExecutionException("CS02092", ErrorMessages.SeriesOverflow); }
        return (long)count;
    }

    private static IEnumerable<object?> Integers(object?[] arguments, CancellationToken token)
    {
        var (start, stop, step) = IntegerRange(arguments);
        bool narrow = arguments[0] is int;
        for (Int128 value = start; step > 0 ? value <= stop : value >= stop; value += step)
        {
            token.ThrowIfCancellationRequested();
            yield return narrow ? (object)(int)value : (long)value;
        }
    }

    private static IEnumerable<object?> Numerics(object?[] arguments, CancellationToken token)
    {
        decimal value = (decimal)arguments[0]!, stop = (decimal)arguments[1]!;
        decimal step = arguments.Length == 3 ? (decimal)arguments[2]! : 1m;
        if (step == 0) { throw new SqlExecutionException("CS02091", ErrorMessages.SeriesZeroStep); }
        while (step > 0 ? value <= stop : value >= stop)
        {
            token.ThrowIfCancellationRequested();
            yield return value;
            if (value == stop) { yield break; }
            // Decimal addition can silently round when aligning the scales. Never
            // repeat a value or emit a rounded successor in an exact numeric series.
            try
            {
                decimal next = value + step;
                if (next - value != step) { throw new SqlExecutionException("CS02092", ErrorMessages.SeriesOverflow); }
                value = next;
            }
            catch (OverflowException error) { throw new SqlExecutionException("CS02092", ErrorMessages.SeriesOverflow, error); }
        }
    }

    private static IEnumerable<object?> Timestamps(object?[] arguments, CancellationToken token)
    {
        var value = (DateTime)arguments[0]!;
        var stop = (DateTime)arguments[1]!;
        var step = (TimeSpan)arguments[2]!;
        if (step == TimeSpan.Zero) { throw new SqlExecutionException("CS02091", ErrorMessages.SeriesZeroStep); }
        while (step > TimeSpan.Zero ? value <= stop : value >= stop)
        {
            token.ThrowIfCancellationRequested();
            yield return value;
            if (value == stop) { yield break; }
            try { value = value.Add(step); }
            catch (ArgumentOutOfRangeException error) { throw new SqlExecutionException("CS02092", ErrorMessages.SeriesOverflow, error); }
        }
    }
}

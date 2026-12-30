using System;
using System.Collections.Generic;
using System.Threading;

using Assimalign.Cohesion.Database.Sql.Language;
using Assimalign.Cohesion.Database.Types;

namespace Assimalign.Cohesion.Database.Sql.Internal;

internal static class SqlUnnest
{
    internal static SqlTableFunction Bind(SqlFunctionCallExpression call, SqlExpressionEvaluator evaluator)
    {
        int count = call.Arguments.Count;
        if (count == 0) { throw Signature(); }
        var arguments = new SqlBoundExpression[count];
        var outputs = new SqlTableFunction.Output[count];
        for (int i = 0; i < count; i++)
        {
            var input = call.Arguments[i];
            arguments[i] = evaluator.Bind(input, out SqlBoundCollation collation, out var candidate);
            var type = evaluator.ElementOf(input) ?? throw Signature();
            outputs[i] = new(type, true, type.Type is DatabaseType.String or DatabaseType.Character && collation.IsFixed && !candidate.IsIndeterminate
                ? collation.Resolve(null) : null);
        }
        return new SqlTableFunction(outputs, arguments, Scan, Count);

        SqlPlanningException Signature() => new("CS01095", ErrorMessages.UnnestArguments, call.Location);
    }

    private static long Count(object?[] arguments)
    {
        int length = 0;
        foreach (var value in arguments)
        { if (value is SqlArray array) { length = Math.Max(length, array.Values.Length); } }
        return length;
    }

    private static IEnumerable<object?> Scan(object?[] arguments, CancellationToken token)
    {
        if (arguments.Length == 1)
        {
            if (arguments[0] is not SqlArray array) { yield break; }
            foreach (var item in array.Values)
            {
                token.ThrowIfCancellationRequested();
                yield return item;
            }
            yield break;
        }

        // Each input advances once per output row. Exhausted and NULL inputs
        // contribute NULL until the longest input is exhausted.
        long length = Count(arguments);
        for (int row = 0; row < length; row++)
        {
            token.ThrowIfCancellationRequested();
            var values = new object?[arguments.Length];
            for (int column = 0; column < arguments.Length; column++)
            {
                if (arguments[column] is SqlArray input && row < input.Values.Length)
                { values[column] = input.Values[row]; }
            }
            yield return values;
        }
    }
}

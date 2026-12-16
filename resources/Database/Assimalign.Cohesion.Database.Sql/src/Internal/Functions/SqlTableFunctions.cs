using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Diagnostics.CodeAnalysis;
using System.Threading;

using Assimalign.Cohesion.Database.Sql.Language;
using Assimalign.Cohesion.Database.Types;

namespace Assimalign.Cohesion.Database.Sql.Internal;

// These are FROM-only builtins. A binder supplies the typed arguments and
// opens a fresh forward cursor on each rescan, with no scalar ABI or catalog row.
internal static class SqlTableFunctions
{
    private static readonly Dictionary<string, Func<SqlFunctionCallExpression, SqlExpressionEvaluator, SqlTableFunction>> _binders =
        new(StringComparer.OrdinalIgnoreCase)
        {
            ["GENERATE_SERIES"] = SqlGenerateSeries.Bind,
            ["UNNEST"] = SqlUnnest.Bind,
            ["REGEXP_MATCHES"] = SqlRegexpFunction.BindScan,
            ["REGEXP_SPLIT_TO_TABLE"] = SqlRegexpFunction.BindScan,
        };

    internal static IEnumerable<string> Names => _binders.Keys;
    internal static bool IsRegistered(string name) => _binders.ContainsKey(name);

    internal static bool TryBind(SqlFunctionCallExpression call, SqlExpressionEvaluator evaluator,
        [NotNullWhen(true)] out SqlTableFunction? function)
    {
        function = _binders.TryGetValue(call.FunctionName, out var binder) ? binder(call, evaluator) : null;
        return function is not null;
    }
}

[DebuggerDisplay("Table function ({Outputs.Length} columns)")]
[DebuggerTypeProxy(typeof(DebugView))]
internal sealed class SqlTableFunction
{
    internal SqlTableFunction(DatabaseType type, SqlBoundExpression[] arguments,
        Func<object?[], CancellationToken, IEnumerable<object?>> scan, Func<object?[], long>? count = null)
        : this([new Output(new DatabaseTypeInfo(type))], arguments, scan, count)
    {
    }

    internal SqlTableFunction(Output[] outputs, SqlBoundExpression[] arguments,
        Func<object?[], CancellationToken, IEnumerable<object?>> scan, Func<object?[], long>? count = null)
    {
        Outputs = outputs;
        Arguments = arguments;
        Scan = scan;
        Count = count;
    }

    internal readonly record struct Output(DatabaseTypeInfo Type, bool IsNullable = false, Collation? Collation = null);

    internal Output[] Outputs { get; }
    internal SqlBoundExpression[] Arguments { get; }
    internal Func<object?[], CancellationToken, IEnumerable<object?>> Scan { get; }
    internal Func<object?[], long>? Count { get; }

    private sealed class DebugView
    {
        public DebugView(SqlTableFunction value) { _ = value; }
    }
}

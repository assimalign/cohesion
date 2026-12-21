using System;
using System.Threading;

using Assimalign.Cohesion.Database.Types;

namespace Assimalign.Cohesion.Database.Sql.Internal;

/// <summary>
/// A scalar function call bound to the overload it resolved to, with its argument expressions
/// bound: the evaluator calls <see cref="Function"/> for every row instead of looking the written
/// name up and resolving the call again, which the binder did once (PostgreSQL's
/// <c>ExecInitFunc</c>, <c>src/backend/executor/execExpr.c</c>).
/// </summary>
/// <remarks>
/// The node also carries what each call needs and the binder already knew: the storage type each
/// argument converts to before the call (<see cref="Targets"/>), the collation the call's input
/// compares under, and the database whose statement makes the call, for the function's
/// <see cref="SqlFunctionContext"/>. <c>COALESCE</c> is a special form, not a call: it binds as
/// <see cref="SqlBoundCoalesce"/>.
/// </remarks>
[global::System.Diagnostics.DebuggerDisplay("SqlBoundCall")]
[global::System.Diagnostics.DebuggerTypeProxy(typeof(global::Assimalign.Cohesion.Database.Sql.Internal.SqlBoundCall.DebugView))]
internal class SqlBoundCall : SqlBoundExpression
{
    /// <summary>Initializes a bound call.</summary>
    /// <param name="function">The overload the call resolved to.</param>
    /// <param name="arguments">The bound arguments, as many as the overload accepts.</param>
    /// <param name="targets">The storage type each argument converts to, or null when none converts.</param>
    /// <param name="collation">The collation the call's input compares under.</param>
    /// <param name="database">The database whose statement makes the call.</param>
    /// <param name="cancellationToken">The operation binding this call; not retained by the node.</param>
    internal SqlBoundCall(SqlScalarFunction function, SqlBoundExpression[] arguments, DatabaseType[]? targets,
        SqlBoundCollation collation, DatabaseName database, CancellationToken cancellationToken, DateTimeOffset? transactionStart = null)
        : base(SqlBoundExpressionKind.Call)
    {
        TransactionStart = transactionStart;
        Function = function;
        Arguments = arguments;
        Targets = targets;
        FirstTarget = targets is { Length: > 0 } ? targets[0] : DatabaseType.Null;
        Collation = collation;
        Database = database;
        if (function is SqlExpressionFunction expression)
        {
            if (collation.IsFixed)
            {
                var fixedCollation = collation.Resolve(null);
                expression.PrepareBody(fixedCollation, cancellationToken);
                if (SqlWindowBinding.Collecting) { SqlWindowBinding.Include(expression.WindowUsage(fixedCollation)); }
            }
            else { SqlWindowBinding.Include(SqlWindowUsage.KeepBase); }
        }
    }

    // ANYELEMENT resolved to JSONB at bind time, including a call on a typed NULL.
    internal bool ReturnsJsonbElement { get; init; }

    /// <summary>Gets the overload the call resolved to.</summary>
    internal SqlScalarFunction Function { get; }

    internal DateTimeOffset? TransactionStart { get; }

    /// <summary>Gets the bound arguments.</summary>
    internal SqlBoundExpression[] Arguments { get; }

    /// <summary>
    /// Gets the storage type each argument converts to before the call
    /// (<see cref="DatabaseType.Null"/> for a pseudo-type parameter, which takes the value as it is),
    /// or null when every parameter is a pseudo-type, as for every standard-library scalar.
    /// </summary>
    internal DatabaseType[]? Targets { get; }

    /// <summary>
    /// Gets the storage type the first argument converts to (<see cref="DatabaseType.Null"/> when it
    /// converts to none), read by every row of a one-argument call without testing the array.
    /// </summary>
    internal DatabaseType FirstTarget { get; }

    /// <summary>Gets the collation the call's input compares under.</summary>
    internal SqlBoundCollation Collation { get; }

    /// <summary>Gets the database whose statement makes the call.</summary>
    internal DatabaseName Database { get; }

    private sealed class DebugView
    {
        public DebugView(global::Assimalign.Cohesion.Database.Sql.Internal.SqlBoundCall value)
        {
            _ = value;
        }
    }
}

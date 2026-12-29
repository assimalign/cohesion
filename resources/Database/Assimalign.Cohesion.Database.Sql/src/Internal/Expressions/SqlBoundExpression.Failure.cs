using System;

namespace Assimalign.Cohesion.Database.Sql.Internal;

/// <summary>
/// A node the evaluator cannot compute: an unsupported construct, a declared function that does not
/// execute yet, a call whose arguments its signature refuses, a parameter with no supplied value, an
/// unresolvable column, a literal its type cannot hold, or a stored definition that fails to bind.
/// Evaluation raises a fresh exception. A write can also require a valid predicate before it
/// begins processing rows.
/// </summary>
/// <remarks>
/// The raise is a delegate that reruns the failing step (the literal's parse, the column's
/// resolution, the signature match) or constructs the failure, so each evaluation throws a fresh
/// exception: a bound CHECK predicate is shared by every session, and one exception instance must
/// never be thrown on two threads.
/// </remarks>
[global::System.Diagnostics.DebuggerDisplay("SqlBoundFailure")]
[global::System.Diagnostics.DebuggerTypeProxy(typeof(global::Assimalign.Cohesion.Database.Sql.Internal.SqlBoundFailure.DebugView))]
internal class SqlBoundFailure : SqlBoundExpression
{
    private readonly Func<object?> _raise;

    /// <summary>Initializes a failing node.</summary>
    /// <param name="raise">Throws the failure; it never returns normally.</param>
    internal SqlBoundFailure(Func<object?> raise)
        : base(SqlBoundExpressionKind.Failure)
    {
        SqlStatementBinding.Include(SqlStatementUsage.UnknownRead);
        _raise = raise;
    }

    /// <summary>Throws the node's failure.</summary>
    /// <returns>Never returns.</returns>
    internal object? Raise() => _raise();

    private sealed class DebugView
    {
        public DebugView(global::Assimalign.Cohesion.Database.Sql.Internal.SqlBoundFailure value)
        {
            _ = value;
        }
    }
}

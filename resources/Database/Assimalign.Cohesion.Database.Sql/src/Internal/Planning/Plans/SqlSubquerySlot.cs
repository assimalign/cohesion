using Assimalign.Cohesion.Database.Sql.Catalog;
using Assimalign.Cohesion.Database.Types;

namespace Assimalign.Cohesion.Database.Sql.Internal;

/// <summary>
/// A subquery use site as the expression binder sees it: the slot its values fill, how its use site
/// reduces them, and the collation they carry, which a comparison against them uses.
/// </summary>
[System.Diagnostics.DebuggerDisplay("Subquery slot {Id}")]
[System.Diagnostics.DebuggerTypeProxy(typeof(DebugView))]
internal sealed class SqlSubquerySlot
{
    /// <summary>
    /// Describes the output of one subquery expression for its binder.
    /// </summary>
    /// <param name="id">The slot number across every nesting level of one statement.</param>
    /// <param name="kind">How the use site reduces the subquery's rows.</param>
    /// <param name="collation">The collation of the subquery's output column.</param>
    /// <param name="type">The output column's type, or BOOLEAN for <c>EXISTS</c>.</param>
    /// <param name="typeInfo">The output column's type modifiers, when available.</param>
    /// <param name="domainName">The domain of a scalar output column, when applicable.</param>
    internal SqlSubquerySlot(int id, SqlSubqueryKind kind, Collation collation, DatabaseType type, DatabaseTypeInfo? typeInfo, string? domainName)
    {
        Id = id;
        Kind = kind;
        Collation = collation;
        Type = type;
        TypeInfo = typeInfo;
        DomainName = domainName;
    }

    internal int Id { get; }
    internal SqlSubqueryKind Kind { get; }
    internal Collation Collation { get; }
    internal DatabaseType Type { get; }
    internal DatabaseTypeInfo? TypeInfo { get; }
    internal string? DomainName { get; }
    internal SqlSearchValue SearchValue { get; init; }

    /// <summary>Whether this output depends on an application call with no element type.</summary>
    internal bool HasUnresolvedResult { get; init; }
    internal SqlBoundExpression? Comparison { get; private set; }

    // Each subquery expression owns one slot, so binding its sole use site sets the comparison exactly once.
    internal SqlBoundExpression BindComparison(SqlBoundExpression expression)
    {
        Comparison = expression;
        return expression;
    }

    private sealed class DebugView { public DebugView(SqlSubquerySlot value) { } }
}

using Assimalign.Cohesion.Database.Language;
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
    /// <param name="output">The output column, or null for EXISTS.</param>
    /// <param name="type">The output column's type, or BOOLEAN for <c>EXISTS</c>.</param>
    /// <param name="typeInfo">The output column's type modifiers, when available.</param>
    /// <param name="domainName">The domain of a scalar output column, when applicable.</param>
    internal SqlSubquerySlot(int id, SqlSubqueryKind kind, SqlProjection? output, DatabaseType type, DatabaseTypeInfo? typeInfo, string? domainName)
    {
        Id = id;
        Kind = kind;
        _output = output;
        Type = type;
        TypeInfo = typeInfo;
        DomainName = domainName;
    }

    internal int Id { get; }
    internal SqlSubqueryKind Kind { get; }
    private readonly SqlProjection? _output;

    // A scalar or membership value is still part of the enclosing expression.
    // Only a FROM relation drops an indeterminate output's provenance.
    internal SqlCollationCandidate Collation(Location? location)
    {
        if (_output is null || (_output.ElementType ?? _output.Type) is not
            (DatabaseType.String or DatabaseType.Character or DatabaseType.Null)) { return default; }
        if (_output.Metadata?.Collation is { IsIndeterminate: true } conflict) { return conflict; }
        return new(_output.Collation.Resolve(null), 2, location);
    }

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

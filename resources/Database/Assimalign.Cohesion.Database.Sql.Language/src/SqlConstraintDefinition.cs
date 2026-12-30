using System.Collections.Generic;
using System.Diagnostics;

using Assimalign.Cohesion.Database.Sql.Language.Internal;

namespace Assimalign.Cohesion.Database.Sql.Language;

/// <summary>Describes a parsed constraint, normalized for column and table declarations.</summary>
public sealed class SqlConstraintDefinition
{
    [DebuggerBrowsable(DebuggerBrowsableState.Never)]
    private readonly SqlSyntaxList<string> _columns;
    [DebuggerBrowsable(DebuggerBrowsableState.Never)]
    private readonly SqlSyntaxList<string> _referencedColumns;

    internal SqlConstraintDefinition(
        string? name,
        SqlConstraintKind kind,
        SqlSyntaxList<string> columns,
        SqlTableReference? referencedTable = null,
        SqlSyntaxList<string>? referencedColumns = null,
        SqlReferentialAction onDelete = SqlReferentialAction.NoAction,
        SqlExpression? checkExpression = null,
        string? checkExpressionText = null,
        SqlReferentialAction onUpdate = SqlReferentialAction.NoAction,
        bool isDeferrable = false,
        bool initiallyDeferred = false)
    {
        Name = name;
        Kind = kind;
        _columns = columns;
        ReferencedTable = referencedTable;
        _referencedColumns = referencedColumns ?? [];
        OnDelete = onDelete;
        OnUpdate = onUpdate;
        IsDeferrable = isDeferrable;
        InitiallyDeferred = initiallyDeferred;
        CheckExpression = checkExpression;
        CheckExpressionText = checkExpressionText;
    }

    /// <summary>Gets the explicit constraint name, or null for a generated name.</summary>
    public string? Name { get; }

    /// <summary>
    /// Gets true for CLUSTERED, false for NONCLUSTERED and null when both are omitted.
    /// </summary>
    public bool? IsClustered { get; internal init; }

    /// <summary>Gets the constraint kind.</summary>
    public SqlConstraintKind Kind { get; }

    /// <summary>Gets the constrained columns in key order.</summary>
    public IReadOnlyList<string> Columns => _columns;

    /// <summary>Gets the parent table of a foreign key.</summary>
    public SqlTableReference? ReferencedTable { get; }

    /// <summary>Gets the parent key columns in matching order.</summary>
    public IReadOnlyList<string> ReferencedColumns => _referencedColumns;

    /// <summary>Gets the parent deletion action; omitted actions default to NO ACTION.</summary>
    public SqlReferentialAction OnDelete { get; }

    /// <summary>Gets the parent key update action; omitted actions default to NO ACTION.</summary>
    public SqlReferentialAction OnUpdate { get; }

    /// <summary>Gets whether the foreign key allows transaction-deferred validation.</summary>
    public bool IsDeferrable { get; }

    /// <summary>Gets whether each transaction starts with this foreign key deferred.</summary>
    public bool InitiallyDeferred { get; }

    /// <summary>Gets the predicate of a check constraint.</summary>
    public SqlExpression? CheckExpression { get; }

    /// <summary>Gets the check predicate's SQL source without the enclosing parentheses.</summary>
    public string? CheckExpressionText { get; }
}

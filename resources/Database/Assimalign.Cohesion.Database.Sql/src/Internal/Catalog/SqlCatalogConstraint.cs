using System;
using System.Collections.Generic;
using System.Linq;

namespace Assimalign.Cohesion.Database.Sql.Internal;

/// <summary>Describes a foreign-key or check constraint persisted with its owning table.</summary>
internal sealed class SqlCatalogConstraint
{
    /// <summary>Initializes an immutable constraint definition.</summary>
    /// <param name="name">The constraint name, unique within the table.</param>
    /// <param name="kind">The constraint kind.</param>
    /// <param name="columns">The constrained column names.</param>
    /// <param name="referencedSchema">The referenced SQL namespace for a foreign key.</param>
    /// <param name="referencedTable">The referenced table for a foreign key.</param>
    /// <param name="referencedColumns">The ordered referenced column names.</param>
    /// <param name="checkExpression">
    /// The SQL Boolean expression for a check constraint, as the canonical text the SQL engine
    /// renders from the parsed predicate. The catalog stores it as an opaque string.
    /// </param>
    /// <param name="checkFunctionCalls">Resolved normalized function signatures in expression preorder, retaining repeated calls.</param>
    /// <param name="onUpdate">The action when a referenced parent key is updated; defaults to NO ACTION.</param>
    /// <param name="onDelete">The action when a referenced parent row is deleted.</param>
    /// <exception cref="ArgumentException">The definition is incomplete or inconsistent.</exception>
    public SqlCatalogConstraint(
        string name,
        SqlCatalogConstraintKind kind,
        IReadOnlyList<string> columns,
        string? referencedSchema = null,
        string? referencedTable = null,
        IReadOnlyList<string>? referencedColumns = null,
        string? checkExpression = null,
        SqlCatalogReferentialAction onDelete = SqlCatalogReferentialAction.Restrict,
        IReadOnlyList<string>? checkFunctionCalls = null,
        SqlCatalogReferentialAction onUpdate = SqlCatalogReferentialAction.NoAction)
        : this(name, kind, columns, false, false, referencedSchema, referencedTable, referencedColumns,
            checkExpression, onDelete, checkFunctionCalls, onUpdate)
    {
    }

    // Format 40 stores these two flags for SQL-declared foreign keys.
    internal SqlCatalogConstraint(
        string name,
        SqlCatalogConstraintKind kind,
        IReadOnlyList<string> columns,
        bool isDeferrable,
        bool initiallyDeferred,
        string? referencedSchema = null,
        string? referencedTable = null,
        IReadOnlyList<string>? referencedColumns = null,
        string? checkExpression = null,
        SqlCatalogReferentialAction onDelete = SqlCatalogReferentialAction.Restrict,
        IReadOnlyList<string>? checkFunctionCalls = null,
        SqlCatalogReferentialAction onUpdate = SqlCatalogReferentialAction.NoAction)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(name);
        ArgumentNullException.ThrowIfNull(columns);
        if (kind is not SqlCatalogConstraintKind.Reference and not SqlCatalogConstraintKind.Check ||
            onDelete is < SqlCatalogReferentialAction.Restrict or > SqlCatalogReferentialAction.SetDefault ||
            onUpdate is < SqlCatalogReferentialAction.Restrict or > SqlCatalogReferentialAction.SetDefault)
        {
            throw new ArgumentException(ErrorMessages.SqlCatalogConstraintArgument);
        }

        if (initiallyDeferred && !isDeferrable || isDeferrable && kind != SqlCatalogConstraintKind.Reference)
        {
            throw new ArgumentException(ErrorMessages.ConstraintTimingInvalid);
        }
        if (kind == SqlCatalogConstraintKind.Reference)
        {
            ArgumentException.ThrowIfNullOrWhiteSpace(referencedSchema);
            ArgumentException.ThrowIfNullOrWhiteSpace(referencedTable);
            if (columns.Count == 0 || referencedColumns is null || referencedColumns.Count != columns.Count || checkExpression is not null)
            {
                throw new ArgumentException(ErrorMessages.SqlCatalogConstraintArgument2);
            }
        }
        else if (string.IsNullOrWhiteSpace(checkExpression) || referencedSchema is not null || referencedTable is not null ||
                 referencedColumns is { Count: > 0 } || onDelete != SqlCatalogReferentialAction.Restrict ||
                 onUpdate != SqlCatalogReferentialAction.NoAction)
        {
            throw new ArgumentException(ErrorMessages.SqlCatalogConstraintArgument3);
        }

        IsDeferrable = isDeferrable;
        InitiallyDeferred = initiallyDeferred;
        Name = name;
        Kind = kind;
        Columns = Snapshot(columns);
        ReferencedSchema = referencedSchema;
        ReferencedTable = referencedTable;
        ReferencedColumns = Snapshot(referencedColumns ?? Array.Empty<string>());
        CheckExpression = checkExpression;
        OnDelete = onDelete;
        OnUpdate = onUpdate;
        CheckFunctionCalls = Array.AsReadOnly((checkFunctionCalls ?? []).ToArray());
        if (CheckFunctionCalls.Any(string.IsNullOrWhiteSpace))
        {
            throw new ArgumentException(ErrorMessages.SqlCatalogConstraintArgument4, nameof(checkFunctionCalls));
        }
    }

    /// <summary>Gets the constraint name.</summary>
    public string Name { get; }
    /// <summary>Gets the constraint kind.</summary>
    public SqlCatalogConstraintKind Kind { get; }
    /// <summary>Gets the constrained column names.</summary>
    public IReadOnlyList<string> Columns { get; }
    /// <summary>Gets the referenced SQL namespace, when applicable.</summary>
    public string? ReferencedSchema { get; }
    /// <summary>Gets the referenced table, when applicable.</summary>
    public string? ReferencedTable { get; }
    /// <summary>Gets the ordered referenced column names.</summary>
    public IReadOnlyList<string> ReferencedColumns { get; }
    /// <summary>
    /// Gets the persisted SQL Boolean expression, when applicable: canonical SQL rendered from
    /// the parsed predicate (for example <c>qty &gt; 0 AND qty &lt; 100</c>), never the text as
    /// the user wrote it.
    /// </summary>
    public string? CheckExpression { get; }
    /// <summary>Gets each CHECK call's resolved normalized signature in expression preorder.</summary>
    public IReadOnlyList<string> CheckFunctionCalls { get; }
    /// <summary>Gets the action when a referenced parent row is deleted.</summary>
    public SqlCatalogReferentialAction OnDelete { get; }
    /// <summary>Gets the action when a referenced parent key is updated; defaults to NO ACTION.</summary>
    public SqlCatalogReferentialAction OnUpdate { get; }

    /// <summary>
    /// Gets whether this foreign key accepts SET CONSTRAINTS.
    /// </summary>
    internal bool IsDeferrable { get; }

    /// <summary>
    /// Gets whether a transaction starts with this foreign key deferred.
    /// </summary>
    internal bool InitiallyDeferred { get; }

    private static IReadOnlyList<string> Snapshot(IReadOnlyList<string> values)
    {
        var copy = new string[values.Count];
        var names = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        for (int index = 0; index < values.Count; index++)
        {
            ArgumentException.ThrowIfNullOrWhiteSpace(values[index]);
            if (!names.Add(values[index]))
            {
                throw new ArgumentException(string.Format(System.Globalization.CultureInfo.CurrentCulture, ErrorMessages.SqlCatalogConstraintSnapshotArgument, values[index]));
            }
            copy[index] = values[index];
        }
        return Array.AsReadOnly(copy);
    }
}

using System;
using System.Collections.Generic;
using System.Linq;

namespace Assimalign.Cohesion.Database.Sql.Internal;

/// <summary>
/// Describes a foreign-key or check constraint persisted with its owning table.
/// </summary>
internal sealed class SqlCatalogConstraint
{
    // CHECK predicates persist as opaque canonical SQL. Keep repeated calls in expression preorder.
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

    public string Name { get; }
    public SqlCatalogConstraintKind Kind { get; }
    public IReadOnlyList<string> Columns { get; }
    public string? ReferencedSchema { get; }
    public string? ReferencedTable { get; }
    public IReadOnlyList<string> ReferencedColumns { get; }
    /// <summary>
    /// The persisted SQL Boolean expression, when applicable: canonical SQL rendered from
    /// the parsed predicate (for example <c>qty &gt; 0 AND qty &lt; 100</c>), never the text as
    /// the user wrote it.
    /// </summary>
    public string? CheckExpression { get; }
    // Each CHECK call's resolved normalized signature in expression preorder.
    public IReadOnlyList<string> CheckFunctionCalls { get; }
    public SqlCatalogReferentialAction OnDelete { get; }
    public SqlCatalogReferentialAction OnUpdate { get; }

    // Whether this foreign key accepts SET CONSTRAINTS.
    internal bool IsDeferrable { get; }

    // Whether a transaction starts with this foreign key deferred.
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

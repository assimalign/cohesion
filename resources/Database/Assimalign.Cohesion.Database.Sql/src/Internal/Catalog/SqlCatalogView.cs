using System;
using System.Collections.Generic;
using System.Linq;

namespace Assimalign.Cohesion.Database.Sql.Internal;

/// <summary>
/// An immutable persisted, read-only SQL view definition.
/// </summary>
internal sealed class SqlCatalogView
{
    public SqlCatalogView(string schema, string name, string definition, IReadOnlyList<SqlCatalogColumn> columns,
        IReadOnlyList<ulong> tableDependencies, IReadOnlyList<string> dependencies, IReadOnlyList<string> functionCalls,
        DatabaseObjectOwner owner = DatabaseObjectOwner.Adhoc, string? owningSchema = null)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(schema);
        ArgumentException.ThrowIfNullOrWhiteSpace(name);
        ArgumentException.ThrowIfNullOrWhiteSpace(definition);
        ArgumentNullException.ThrowIfNull(columns);
        ArgumentNullException.ThrowIfNull(tableDependencies);
        ArgumentNullException.ThrowIfNull(dependencies);
        ArgumentNullException.ThrowIfNull(functionCalls);
        if (columns.Count == 0 || columns.Any(column => column is null) ||
            columns.Select(column => column.Name).Distinct(StringComparer.OrdinalIgnoreCase).Count() != columns.Count ||
            dependencies.Any(string.IsNullOrWhiteSpace) || functionCalls.Any(string.IsNullOrWhiteSpace) || tableDependencies.Contains(0UL))
        { throw new ArgumentException(ErrorMessages.ViewMetadataInvalid); }
        SqlCatalogOwnership.Validate(owner, owningSchema);
        Schema = schema; Name = name; Definition = definition; Owner = owner; OwningSchema = owningSchema;
        Columns = Array.AsReadOnly(columns.Select(column => new SqlCatalogColumn(column.Name, column.Type,
            collation: column.Collation, domainName: column.DomainName)).ToArray());
        TableDependencies = Array.AsReadOnly(tableDependencies.Distinct().ToArray());
        Dependencies = Array.AsReadOnly(dependencies.Distinct(StringComparer.OrdinalIgnoreCase).ToArray());
        FunctionCalls = Array.AsReadOnly(functionCalls.ToArray());
    }
    public string Schema { get; }
    public string Name { get; }
    // The canonical body, with projection stars expanded.
    public string Definition { get; }
    // The frozen output contract; view columns are always nullable.
    public IReadOnlyList<SqlCatalogColumn> Columns { get; }
    // The stored table identities the view reads directly.
    public IReadOnlyList<ulong> TableDependencies { get; }
    // Resolved view, column, function and domain identities.
    public IReadOnlyList<string> Dependencies { get; }
    // Resolved function identities in query traversal order.
    public IReadOnlyList<string> FunctionCalls { get; }
    public DatabaseObjectOwner Owner { get; }
    public string? OwningSchema { get; }
}

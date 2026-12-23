using System;
using System.Collections.Generic;
using System.Linq;

namespace Assimalign.Cohesion.Database.Sql.Internal;

/// <summary>
/// A persisted SQL domain definition.
/// </summary>
internal sealed class SqlCatalogDomain
{
    // A non-null descriptor, including one with no labels, selects the enum variant of kind 11.
    [System.Text.Json.Serialization.JsonInclude]
    [System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
    [System.Diagnostics.DebuggerBrowsable(System.Diagnostics.DebuggerBrowsableState.Never)]
    internal SqlEnumDefinition? Enum { get; init; }

    // Keep repeated calls in expression preorder so binding can replay each resolution.
    public SqlCatalogDomain(string name, string baseType, string? defaultLiteral, bool isNotNull, string? constraintName, string? checkExpression, IReadOnlyList<string> dependencies, DatabaseObjectOwner owner, string? owningSchema, IReadOnlyList<string>? checkFunctionCalls = null, IReadOnlyList<string>? defaultFunctionCalls = null)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(name);
        ArgumentException.ThrowIfNullOrWhiteSpace(baseType);
        ArgumentNullException.ThrowIfNull(dependencies);
        if (dependencies.Any(string.IsNullOrWhiteSpace) || constraintName is not null && string.IsNullOrWhiteSpace(checkExpression))
        {
            throw new ArgumentException(ErrorMessages.SqlCatalogDomainArgument);
        }
        SqlCatalogOwnership.Validate(owner, owningSchema);
        Name = name;
        BaseType = baseType;
        DefaultLiteral = defaultLiteral;
        IsNotNull = isNotNull;
        ConstraintName = constraintName;
        CheckExpression = checkExpression;
        ArgumentNullException.ThrowIfNull(dependencies);
        Dependencies = Array.AsReadOnly(dependencies.ToArray());
        CheckFunctionCalls = Array.AsReadOnly((checkFunctionCalls ?? []).ToArray());
        if (CheckFunctionCalls.Any(string.IsNullOrWhiteSpace))
        {
            throw new ArgumentException(ErrorMessages.SqlCatalogDomainArgument2, nameof(checkFunctionCalls));
        }
        DefaultFunctionCalls = Array.AsReadOnly((defaultFunctionCalls ?? []).ToArray());
        if (DefaultFunctionCalls.Any(string.IsNullOrWhiteSpace))
        {
            throw new ArgumentException(ErrorMessages.SqlCatalogDomainArgument2, nameof(defaultFunctionCalls));
        }
        Owner = owner;
        OwningSchema = owningSchema;
    }

    public string Name { get; }

    // The canonical base SQL type.
    public string BaseType { get; }

    // The canonical default literal, if any.
    public string? DefaultLiteral { get; }

    public bool IsNotNull { get; }

    public string? ConstraintName { get; }

    // The canonical CHECK predicate over VALUE, if any.
    public string? CheckExpression { get; }

    // The function signature dependency identities.
    public IReadOnlyList<string> Dependencies { get; }

    // The expression's resolved normalized function signatures in preorder.
    public IReadOnlyList<string> CheckFunctionCalls { get; }

    // The expression's resolved normalized function signatures in preorder.
    public IReadOnlyList<string> DefaultFunctionCalls { get; }

    public DatabaseObjectOwner Owner { get; }

    // The owning schema, or null for an ad-hoc definition.
    public string? OwningSchema { get; }
}

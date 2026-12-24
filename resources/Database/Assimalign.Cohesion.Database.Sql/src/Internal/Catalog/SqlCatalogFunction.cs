using System;
using System.Collections.Generic;
using System.Linq;

namespace Assimalign.Cohesion.Database.Sql.Internal;

/// <summary>
/// A persisted SQL function definition.
/// </summary>
internal sealed class SqlCatalogFunction
{
    // Normalize the overload identity with a double-quoted uppercase name, doubling
    // embedded quotes, followed by comma-separated storage type codes in parentheses.
    // Body calls retain repeated signatures in expression preorder.
    public SqlCatalogFunction(string name, string signature, IReadOnlyList<string> parameterNames, IReadOnlyList<string> parameterTypes, string returnType, string volatility, bool isStrict, string body, IReadOnlyList<string> dependencies, DatabaseObjectOwner owner, string? owningSchema, IReadOnlyList<string>? bodyFunctionCalls = null)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(name);
        ArgumentException.ThrowIfNullOrWhiteSpace(signature);
        ArgumentException.ThrowIfNullOrWhiteSpace(returnType);
        ArgumentException.ThrowIfNullOrWhiteSpace(body);
        ArgumentNullException.ThrowIfNull(parameterNames);
        ArgumentNullException.ThrowIfNull(parameterTypes);
        ArgumentNullException.ThrowIfNull(dependencies);
        if (volatility is not ("IMMUTABLE" or "STABLE" or "VOLATILE") || parameterNames.Count != parameterTypes.Count ||
            parameterNames.Any(string.IsNullOrWhiteSpace) || parameterTypes.Any(string.IsNullOrWhiteSpace) || dependencies.Any(string.IsNullOrWhiteSpace) ||
            parameterNames.Distinct(StringComparer.OrdinalIgnoreCase).Count() != parameterNames.Count)
        {
            throw new ArgumentException(ErrorMessages.SqlCatalogFunctionArgument);
        }
        SqlCatalogOwnership.Validate(owner, owningSchema);
        Name = name;
        Signature = signature;
        ArgumentNullException.ThrowIfNull(parameterNames);
        ParameterNames = Array.AsReadOnly(parameterNames.ToArray());
        ArgumentNullException.ThrowIfNull(parameterTypes);
        ParameterTypes = Array.AsReadOnly(parameterTypes.ToArray());
        ReturnType = returnType;
        Volatility = volatility;
        IsStrict = isStrict;
        Body = body;
        ArgumentNullException.ThrowIfNull(dependencies);
        Dependencies = Array.AsReadOnly(dependencies.ToArray());
        BodyFunctionCalls = Array.AsReadOnly((bodyFunctionCalls ?? []).ToArray());
        if (BodyFunctionCalls.Any(string.IsNullOrWhiteSpace))
        {
            throw new ArgumentException(ErrorMessages.SqlCatalogDomainArgument2, nameof(bodyFunctionCalls));
        }
        Owner = owner;
        OwningSchema = owningSchema;
    }

    public string Name { get; }

    public string Signature { get; }

    public IReadOnlyList<string> ParameterNames { get; }

    // The ordered canonical SQL type spellings, with domain names delimited by double quotes.
    public IReadOnlyList<string> ParameterTypes { get; }

    // The canonical SQL result declaration, including SETOF or named TABLE outputs when present.
    // Column and domain names are delimited by double quotes.
    public string ReturnType { get; }

    public string Volatility { get; }

    // Whether NULL arguments bypass execution.
    public bool IsStrict { get; }

    // The canonical SQL expression body.
    public string Body { get; }

    public IReadOnlyList<string> Dependencies { get; }

    // The expression's resolved normalized function signatures in preorder.
    public IReadOnlyList<string> BodyFunctionCalls { get; }

    public DatabaseObjectOwner Owner { get; }

    // The owning schema, or null for an ad-hoc definition.
    public string? OwningSchema { get; }
}

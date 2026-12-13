using System.Collections.Generic;

namespace Assimalign.Cohesion.Database.Sql.Language;

/// <summary>
/// A call in a SELECT's FROM or JOIN list. Its arguments have implicit LATERAL visibility.
/// </summary>
public sealed class SqlTableFunctionReference : SqlRelationReference
{
    internal SqlTableFunctionReference(SqlFunctionCallExpression call, bool withOrdinality, string? alias,
        IReadOnlyList<string> columns, IReadOnlyList<SqlFunctionParameter> definitions)
        : base(alias)
    {
        Call = call;
        WithOrdinality = withOrdinality;
        Columns = columns;
        Definitions = definitions;
    }

    /// <summary>
    /// Gets the invocation whose result supplies rows.
    /// </summary>
    public SqlFunctionCallExpression Call { get; }

    /// <summary>
    /// Gets whether to append a one-based BIGINT column to the function result.
    /// </summary>
    public bool WithOrdinality { get; }

    /// <summary>
    /// Gets the optional output aliases, including an alias for ordinality if supplied.
    /// </summary>
    public IReadOnlyList<string> Columns { get; }

    /// <summary>
    /// Gets the names and types declared for a record result, excluding ordinality.
    /// </summary>
    public IReadOnlyList<SqlFunctionParameter> Definitions { get; }
}

using System.Collections.Generic;
using System.Diagnostics;

using Assimalign.Cohesion.Database.Sql.Language.Internal;

namespace Assimalign.Cohesion.Database.Sql.Language;

/// <summary>
/// A call in a SELECT's FROM or JOIN list. Its arguments have implicit LATERAL visibility.
/// </summary>
public sealed class SqlTableFunctionReference : SqlRelationReference
{
    [DebuggerBrowsable(DebuggerBrowsableState.Never)]
    private readonly SqlSyntaxList<string> _columns;
    [DebuggerBrowsable(DebuggerBrowsableState.Never)]
    private readonly SqlSyntaxList<SqlFunctionParameter> _definitions;

    internal SqlTableFunctionReference(SqlFunctionCallExpression call, bool withOrdinality, string? alias,
        SqlSyntaxList<string> columns, SqlSyntaxList<SqlFunctionParameter> definitions, SqlJsonTablePath? jsonTable = null)
        : base(alias)
    {
        Call = call;
        WithOrdinality = withOrdinality;
        _columns = columns;
        _definitions = definitions;
        JsonTable = jsonTable;
    }

    /// <summary>
    /// Gets the JSON_TABLE root, if present. The call arguments enumerate its selectors
    /// and column expressions in output order for ordinary expression visitors.
    /// </summary>
    public SqlJsonTablePath? JsonTable { get; }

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
    public IReadOnlyList<string> Columns => _columns;

    /// <summary>
    /// Gets the names and types declared for a record result, excluding ordinality.
    /// </summary>
    public IReadOnlyList<SqlFunctionParameter> Definitions => _definitions;
}

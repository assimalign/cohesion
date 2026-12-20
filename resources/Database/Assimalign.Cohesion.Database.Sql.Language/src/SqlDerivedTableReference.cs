using System;
using System.Collections.Generic;
using System.Diagnostics;

using Assimalign.Cohesion.Database.Sql.Language.Internal;

namespace Assimalign.Cohesion.Database.Sql.Language;

/// <summary>
/// An aliased query used as a FROM or JOIN relation, with optional output names.
/// </summary>
public sealed class SqlDerivedTableReference : SqlRelationReference
{
    [DebuggerBrowsable(DebuggerBrowsableState.Never)]
    private readonly SqlSyntaxList<string> _columns;

    internal SqlDerivedTableReference(SqlQueryBodyExpression query, string alias, SqlSyntaxList<string> columns, bool isLateral = false)
        : base(alias)
    {
        ArgumentNullException.ThrowIfNull(query);
        ArgumentNullException.ThrowIfNull(alias);
        ArgumentNullException.ThrowIfNull(columns);
        IsLateral = isLateral;
        Query = query;
        _columns = columns;
    }

    /// <summary>
    /// Gets whether the body can bind preceding FROM items through LATERAL.
    /// An aliased join group carries this flag when one of its members uses LATERAL.
    /// </summary>
    public bool IsLateral { get; }

    /// <summary>
    /// Gets the query that produces this relation's rows.
    /// </summary>
    public SqlQueryBodyExpression Query { get; }

    /// <summary>
    /// Gets the derived column names, or an empty list when output names are inherited.
    /// </summary>
    public IReadOnlyList<string> Columns => _columns;
}

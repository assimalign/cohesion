using System.Collections.Generic;

using Assimalign.Cohesion.Database.Language;
using Assimalign.Cohesion.Database.Sql.Language.Internal;

namespace Assimalign.Cohesion.Database.Sql.Language;

/// <summary>A table or query export to the caller's standard output stream.</summary>
public sealed class SqlCopyToExpression : SqlQueryExpression
{
    private readonly SqlSyntaxList<string> _columns;

    private readonly object _source;

    internal SqlCopyToExpression(SqlTableReference? table, SqlSyntaxList<string> columns, SqlCopyOptions options,
        Location? location, SqlQueryBodyExpression? query = null)
        : base(SqlQueryCommandType.CopyTo, null, location)
    {
        _source = (object?)table ?? query!;
        _columns = columns;
        Options = options;
    }

    /// <summary>Gets the source table for a table export.</summary>
    public SqlTableReference? Table => _source as SqlTableReference;

    /// <summary>Gets the source query for a parenthesized query export.</summary>
    public SqlQueryBodyExpression? Query => _source as SqlQueryBodyExpression;

    /// <summary>Gets the ordered column list; empty selects every live column.</summary>
    public IReadOnlyList<string> Columns => _columns;

    /// <summary>Gets the validated export options, including defaults.</summary>
    public SqlCopyOptions Options { get; }
}

using System.Collections.Generic;

using Assimalign.Cohesion.Database.Language;
using Assimalign.Cohesion.Database.Sql.Language.Internal;

namespace Assimalign.Cohesion.Database.Sql.Language;

/// <summary>Represents a MERGE statement with ordered conditional actions.</summary>
public sealed class SqlMergeExpression : SqlQueryExpression
{
    private SqlSyntaxList<SqlCommonTableExpression> _commonTables = [];
    private readonly SqlSyntaxList<SqlMergeWhenClause> _actions;
    private readonly SqlSyntaxList<SqlSelectColumn>? _returning;

    internal SqlMergeExpression(SqlTableReference table, SqlFromItem source, SqlExpression condition,
        SqlSyntaxList<SqlMergeWhenClause> actions, SqlSyntaxList<SqlSelectColumn>? returning, Location? location)
        : base(SqlQueryCommandType.Merge, null, location)
    {
        Table = table;
        Source = source;
        Condition = condition;
        _actions = actions;
        _returning = returning;
    }

    /// <summary>Gets the WITH definitions in declaration order.</summary>
    public IReadOnlyList<SqlCommonTableExpression> CommonTables => _commonTables;

    internal void SetCommonTables(SqlSyntaxList<SqlCommonTableExpression> definitions) => _commonTables = definitions;

    /// <summary>Gets the stored target table and its optional alias.</summary>
    public SqlTableReference Table { get; }

    /// <summary>Gets the USING relation and its joins.</summary>
    public SqlFromItem Source { get; }

    /// <summary>Gets the ON search condition.</summary>
    public SqlExpression Condition { get; }

    /// <summary>Gets the WHEN clauses in written order.</summary>
    public IReadOnlyList<SqlMergeWhenClause> Actions => _actions;

    /// <summary>Gets the changed-row projection, or null when absent.</summary>
    public IReadOnlyList<SqlSelectColumn>? Returning => _returning;
}

using System.Collections.Generic;
using System.Diagnostics;

using Assimalign.Cohesion.Database.Sql.Language.Internal;

namespace Assimalign.Cohesion.Database.Sql.Language;

/// <summary>One comma-separated FROM item: a relation followed by its left-deep JOIN tree.</summary>
public sealed class SqlFromItem
{
    [DebuggerBrowsable(DebuggerBrowsableState.Never)]
    private readonly SqlSyntaxList<SqlJoinClause> _joins;

    internal SqlFromItem(SqlRelationReference table, SqlSyntaxList<SqlJoinClause> joins)
    {
        Table = table;
        _joins = joins;
    }

    /// <summary>Gets the first relation in this item.</summary>
    public SqlRelationReference Table { get; }

    /// <summary>Gets the joins in written order. Their ON scopes exclude other comma items.</summary>
    public IReadOnlyList<SqlJoinClause> Joins => _joins;
}

using System.Collections.Generic;

using Assimalign.Cohesion.Database.Language;
using Assimalign.Cohesion.Database.Sql.Language.Internal;

namespace Assimalign.Cohesion.Database.Sql.Language;

/// <summary>Represents CREATE [OR REPLACE] VIEW.</summary>
public sealed class SqlCreateViewExpression : SqlQueryExpression
{
    private readonly SqlSyntaxList<string> _columns;

    internal SqlCreateViewExpression(SqlTableReference view, SqlSyntaxList<string> columns, SqlQueryBodyExpression query, bool orReplace, Location location)
        : base(SqlQueryCommandType.Create, null, location)
    { View = view; _columns = columns; Query = query; OrReplace = orReplace; }

    /// <summary>Gets the view name and optional SQL namespace.</summary>
    public SqlTableReference View { get; }
    /// <summary>Gets the optional exact output column list.</summary>
    public IReadOnlyList<string> Columns => _columns;
    /// <summary>Gets the query defining the view.</summary>
    public SqlQueryBodyExpression Query { get; }
    /// <summary>Gets whether an existing view may be replaced.</summary>
    public bool OrReplace { get; }
}

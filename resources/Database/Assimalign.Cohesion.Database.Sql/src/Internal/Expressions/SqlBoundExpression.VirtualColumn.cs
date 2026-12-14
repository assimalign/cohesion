using System.Diagnostics;

using Assimalign.Cohesion.Database.Sql.Catalog;

namespace Assimalign.Cohesion.Database.Sql.Internal;

/// <summary>
/// Virtual inputs are already numbered in the caller's frame. The original
/// ordinal distinguishes a real all-NULL row from the absent side of a join.
/// </summary>
[DebuggerDisplay("SqlBoundVirtualColumn")]
[DebuggerTypeProxy(typeof(SqlBoundVirtualColumn.DebugView))]
internal sealed class SqlBoundVirtualColumn : SqlBoundExpression
{
    internal SqlBoundVirtualColumn(int ordinal, SqlCatalogColumn column, SqlBoundExpression value)
        : base(SqlBoundExpressionKind.VirtualColumn)
    {
        Ordinal = ordinal;
        Column = column;
        Value = value;
    }

    internal int Ordinal { get; }
    internal SqlCatalogColumn Column { get; }
    internal SqlBoundExpression Value { get; }

    private sealed class DebugView
    {
        public DebugView(SqlBoundVirtualColumn column)
        {
            _ = column;
        }
    }
}

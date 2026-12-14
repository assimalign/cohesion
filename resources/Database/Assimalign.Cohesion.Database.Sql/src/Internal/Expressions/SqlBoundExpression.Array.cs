using Assimalign.Cohesion.Database.Types;

namespace Assimalign.Cohesion.Database.Sql.Internal;

internal sealed class SqlBoundArray : SqlBoundExpression
{
    internal SqlBoundArray(DatabaseTypeInfo element, SqlBoundExpression[] items, bool explicitCast)
        : base(SqlBoundExpressionKind.Array)
    {
        Element = element;
        Items = items;
        ExplicitCast = explicitCast;
    }

    public DatabaseTypeInfo Element { get; }
    public SqlBoundExpression[] Items { get; }
    public bool ExplicitCast { get; }
}

using Assimalign.Cohesion.Database.Language;
using Assimalign.Cohesion.Database.Types;

namespace Assimalign.Cohesion.Database.Sql.Internal;

internal sealed class SqlBoundArrayCall : SqlBoundExpression
{
    internal SqlBoundArrayCall(string name, SqlBoundExpression[] arguments, DatabaseTypeInfo element,
        SqlBoundCollation collation, Location? location, bool isConcat = false) : base(SqlBoundExpressionKind.ArrayCall)
    {
        Name = name;
        Arguments = arguments;
        Element = element;
        Collation = collation;
        Location = location;
        IsConcat = isConcat;
    }

    internal string Name { get; }
    internal SqlBoundExpression[] Arguments { get; }
    internal DatabaseTypeInfo Element { get; }
    internal SqlBoundCollation Collation { get; }
    internal Location? Location { get; }
    internal bool IsConcat { get; }
}

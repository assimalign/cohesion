namespace Assimalign.Cohesion.Orm.Sql.Internal;

internal sealed record SqlForeignKey(string Column, string DefaultColumn, IOrmEntityNavigation Navigation, SqlTable Table, SqlColumn TargetColumn);

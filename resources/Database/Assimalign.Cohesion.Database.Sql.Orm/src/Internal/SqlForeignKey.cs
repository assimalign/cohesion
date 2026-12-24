using Assimalign.Cohesion.Orm;

namespace Assimalign.Cohesion.Database.Sql.Orm.Internal;

internal sealed record SqlForeignKey(string Column, string DefaultColumn, IOrmEntityNavigation Navigation, SqlTable Table, SqlColumn TargetColumn);

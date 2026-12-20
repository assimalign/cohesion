using Assimalign.Cohesion.Database.Types;

// Deviates from the repo RootNamespace rule per shared-source design: the stateless literal
// type mapping keeps its owning language namespace in the schema and engine assemblies.
namespace Assimalign.Cohesion.Database.Sql.Language.Internal;

internal static class SqlTypedLiteral
{
    // Only explicitly typed literals require this exact storage type in a DEFAULT.
    internal static DatabaseType? StorageType(SqlLiteralType kind) => kind switch
    {
        SqlLiteralType.Date => DatabaseType.Date,
        SqlLiteralType.Time => DatabaseType.Time,
        SqlLiteralType.Timestamp => DatabaseType.DateTime,
        SqlLiteralType.TimestampWithTimeZone => DatabaseType.DateTimeOffset,
        SqlLiteralType.Interval => DatabaseType.TimeSpan,
        SqlLiteralType.Binary => DatabaseType.Binary,
        _ => null,
    };
}

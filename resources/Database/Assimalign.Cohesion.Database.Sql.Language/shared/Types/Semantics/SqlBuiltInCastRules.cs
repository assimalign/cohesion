using Assimalign.Cohesion.Database.Types;

// Deviates from the repo RootNamespace rule per shared-source design: the engine and schema renderer use the same cast rules.
namespace Assimalign.Cohesion.Database.Sql.Language.Internal;

internal static class SqlBuiltInCastRules
{
    // The engine supplies SqlCastContext values when registering converters. The schema renderer
    // needs only a Boolean. Explicit casts and absent casts both lack an automatic path.
    internal static T AutomaticContext<T>(DatabaseType source, DatabaseType target,
        T implicitCast, T assignmentCast, T otherwise)
        => (source, target) switch
        {
            (DatabaseType.Character, DatabaseType.String) or
            (DatabaseType.String, DatabaseType.Character) => implicitCast,
            (>= DatabaseType.Boolean and <= DatabaseType.Character, DatabaseType.String or DatabaseType.Character) => assignmentCast,

            (>= DatabaseType.Int8 and <= DatabaseType.Int64, >= DatabaseType.Int8 and <= DatabaseType.Int64)
                => source < target ? implicitCast : assignmentCast,
            (>= DatabaseType.Int8 and <= DatabaseType.Int64, DatabaseType.Decimal or DatabaseType.Float32 or DatabaseType.Float64) or
            (DatabaseType.Decimal, DatabaseType.Float32 or DatabaseType.Float64) or
            (DatabaseType.Float32, DatabaseType.Float64) => implicitCast,
            (>= DatabaseType.Int8 and <= DatabaseType.Decimal, >= DatabaseType.Int8 and <= DatabaseType.Decimal) => assignmentCast,

            (DatabaseType.Date, DatabaseType.DateTime or DatabaseType.DateTimeOffset) or
            (DatabaseType.DateTime, DatabaseType.DateTimeOffset) or
            (DatabaseType.Time, DatabaseType.TimeSpan) => implicitCast,
            (DatabaseType.DateTime or DatabaseType.DateTimeOffset, DatabaseType.Date or DatabaseType.Time) or
            (DatabaseType.DateTimeOffset, DatabaseType.DateTime) or
            (DatabaseType.TimeSpan, DatabaseType.Time) => assignmentCast,

            (DatabaseType.Json, DatabaseType.JsonBinary) or
            (DatabaseType.JsonBinary, DatabaseType.Json) => assignmentCast,
            (DatabaseType.Geometry, DatabaseType.Geography) => implicitCast,
            (DatabaseType.Geometry or DatabaseType.Geography, DatabaseType.String) => assignmentCast,
            _ => otherwise,
        };
}

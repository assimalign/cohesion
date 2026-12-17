using System;
using System.Globalization;

using Assimalign.Cohesion.Database.Types;

namespace Assimalign.Cohesion.Database.Sql.Internal;

// Spatial constraints belong to SQL. They never occupy a scalar length,
// precision or scale in a shared descriptor or a result header.
internal sealed class SqlSpatialModifier
{
    internal SqlSpatialModifier(DatabaseGeometryKind kind, int? srid)
    {
        Kind = kind;
        Srid = srid;
    }

    internal DatabaseGeometryKind Kind { get; }
    internal int? Srid { get; }

    internal static bool IsSpatial(DatabaseType type) => type is DatabaseType.Geometry or DatabaseType.Geography;

    internal string Format(DatabaseType type)
    {
        string kind = Kind == default ? "GEOMETRY" : Kind.ToString().ToUpperInvariant();
        string family = type == DatabaseType.Geography ? "GEOGRAPHY" : "GEOMETRY";
        return Srid is null ? $"{family}({kind})" :
            string.Create(CultureInfo.InvariantCulture, $"{family}({kind},{Srid})");
    }
}

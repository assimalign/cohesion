using System;
using System.Globalization;

using Assimalign.Cohesion.Database.Sql.Language.Internal;
using Assimalign.Cohesion.Database.Types;

namespace Assimalign.Cohesion.Database.Sql.Internal;

// Parsing type names needs the SQL grammar. The catalog reads only the validated facets.
internal static class SqlSpatialModifierParser
{
    internal static SqlSpatialModifier? Parse(DatabaseType family, string declaration)
    {
        int open = declaration.IndexOf('(');
        if (open < 0 || !declaration.EndsWith(')') ||
            !declaration.AsSpan(0, open).Equals(SqlType.NameOf(family), StringComparison.OrdinalIgnoreCase)) { return null; }
        var arguments = declaration.AsSpan(open + 1, declaration.Length - open - 2);
        int comma = arguments.IndexOf(',');
        string name = (comma < 0 ? arguments : arguments[..comma]).Trim().ToString();
        if (!SqlTypeModifiers.TrySpatialKind(name, out var kind)) { return null; }
        int? srid = null;
        if (comma >= 0)
        {
            if (!int.TryParse(arguments[(comma + 1)..].Trim(), NumberStyles.None, CultureInfo.InvariantCulture, out int id))
            { return null; }
            srid = id;
        }
        if (family == DatabaseType.Geography && !SqlTypeModifiers.TryNormalizeGeographySrid(ref srid)) { return null; }
        return new SqlSpatialModifier(kind, srid);
    }
}

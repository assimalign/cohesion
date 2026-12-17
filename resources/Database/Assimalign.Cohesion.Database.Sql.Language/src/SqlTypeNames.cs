using System;

using Assimalign.Cohesion.Database.Sql.Language.Internal;
using Assimalign.Cohesion.Database.Types;

namespace Assimalign.Cohesion.Database.Sql.Language;

/// <summary>
/// The declared mapping between SQL type names and the shared type system
/// (<see cref="DatabaseType"/>). This is the single translation table catalogs,
/// planners, and tooling use — the authoritative prose matrix lives in
/// <c>docs/DIALECT.md</c> and must change in the same commit as this table.
/// </summary>
public static class SqlTypeNames
{
    /// <summary>
    /// Resolves a SQL type name (as written in DDL or CAST) to its shared type
    /// identity, honoring optional length/precision/scale arguments. FLOAT precision
    /// selects Float32 for 1..24 bits and Float64 for 25..53; bare FLOAT is Float64.
    /// </summary>
    /// <param name="name">The SQL type name without arguments, case-insensitive (e.g. <c>VARCHAR</c>, <c>DOUBLE PRECISION</c>, <c>NVARCHAR</c>).</param>
    /// <param name="length">The declared length argument, when one was written.</param>
    /// <param name="precision">The declared precision argument, when one was written.</param>
    /// <param name="scale">The declared scale argument, when one was written.</param>
    /// <param name="typeInfo">The resolved type identity and constraints.</param>
    /// <returns>True when the name and modifiers are valid and supported in the declared dialect; otherwise false.</returns>
    /// <exception cref="ArgumentNullException"><paramref name="name"/> is null.</exception>
    public static bool TryResolve(string name, int? length, int? precision, int? scale, out DatabaseTypeInfo typeInfo)
    {
        ArgumentNullException.ThrowIfNull(name);

        if (TryArrayName(name, out var scalar))
        {
            typeInfo = null!;
            if (scalar.Contains('[') || TryArrayName(scalar, out _)) { return false; }
            if (scalar.Contains('('))
            {
                if (length.HasValue || precision.HasValue || scale.HasValue ||
                    !SqlTypeModifiers.TrySplit(scalar, out scalar, out length, out scale)) { return false; }
            }
            if (!TryResolve(scalar, length, precision, scale, out var element) || element.Type is DatabaseType.Geometry or DatabaseType.Geography) { return false; }
            typeInfo = new DatabaseTypeInfo(DatabaseType.Array, elementType: element);
            return true;
        }

        DatabaseType? type = SqlTypeModifiers.StorageType(name);

        if (type is null)
        {
            typeInfo = null!;
            return false;
        }

        // DECIMAL(p[,s]) and FLOAT(p): a single argument is precision, not length.
        bool floating = string.Equals(name, "FLOAT", StringComparison.OrdinalIgnoreCase);
        if ((type == DatabaseType.Decimal || floating) && length is not null && precision is null)
        {
            precision = length;
            length = null;
        }

        if (floating)
        {
            if (length is not null || scale is not null ||
                SqlTypeModifiers.GetError(name, precision, null) is not null)
            {
                typeInfo = null!;
                return false;
            }

            typeInfo = new DatabaseTypeInfo(precision is <= 24 ? DatabaseType.Float32 : DatabaseType.Float64);
            return true;
        }

        if (SqlTypeModifiers.GetError(type, length, precision, scale) is not null ||
            type is DatabaseType.Time or DatabaseType.DateTime or DatabaseType.DateTimeOffset or DatabaseType.TimeSpan &&
            (length is not null || precision is not null || scale is not null))
        {
            typeInfo = null!;
            return false;
        }

        // An explicit precision implies scale zero; a bare DECIMAL remains unconstrained.
        typeInfo = new DatabaseTypeInfo(type.Value, type == DatabaseType.Character ? length ?? 1 : length, precision,
            SqlTypeModifiers.NormalizeScale(type, precision, scale));
        return true;
    }

    private static bool TryArrayName(string name, out string scalar)
    {
        scalar = name.TrimEnd();
        bool bracket = scalar.EndsWith(']');
        if (bracket)
        {
            int start = scalar.LastIndexOf('[');
            if (start <= 0) { return false; }
            foreach (char c in scalar.AsSpan(start + 1, scalar.Length - start - 2).Trim())
            {
                if (!char.IsAsciiDigit(c)) { return false; }
            }
            scalar = scalar[..start].TrimEnd();
        }
        if (scalar.Length > 5 && char.IsWhiteSpace(scalar[^6]) && scalar.EndsWith("ARRAY", StringComparison.OrdinalIgnoreCase))
        {
            scalar = scalar[..^5].TrimEnd();
            return true;
        }
        return bracket;
    }

    /// <summary>
    /// Resolves a SQL type name without arguments.
    /// </summary>
    /// <param name="name">The SQL type name, case-insensitive.</param>
    /// <param name="type">The resolved shared type identity.</param>
    /// <returns>True when the name is part of the declared dialect; otherwise false.</returns>
    public static bool TryResolve(string name, out DatabaseType type)
    {
        if (TryResolve(name, null, null, null, out var info))
        {
            type = info.Type;
            return true;
        }

        type = DatabaseType.Null;
        return false;
    }
}

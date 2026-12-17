using System;
using System.Collections.Frozen;
using System.Globalization;
using System.Linq;

using Assimalign.Cohesion.Database.Types;

// Deviates from the repo RootNamespace rule per shared-source design: stateless SQL type rules
// keep the owning language namespace when compiled into SQL, schema and SDK assemblies.
namespace Assimalign.Cohesion.Database.Sql.Language.Internal;

/// <summary>Declaration-time modifier rules, shared by SQL syntax, resolution and typed schemas.</summary>
internal static class SqlTypeModifiers
{
    internal const string DiagnosticCode = "CS00005";
    // PostgreSQL validates declaration lengths in src/backend/utils/adt/varchar.c:33-57;
    // MaxAttrSize is 10 Mi characters (src/include/access/htup_details.h:620-626). Binary uses
    // the same explicit ceiling here. Omitted bounds stay unbounded, and a bound allocates nothing.
    internal const int MaximumLength = 10_485_760;
    internal const int MaximumPrecision = 28;
    internal static string ArgumentShape => SqlTypeModifierErrorMessages.TypeArgumentShape;

    private static readonly (DatabaseType Type, string[] Names)[] _typeNames =
    [
        (DatabaseType.Boolean, ["BOOLEAN", "BOOL"]),
        (DatabaseType.Int8, ["TINYINT"]),
        (DatabaseType.Int16, ["SMALLINT", "INT2"]),
        (DatabaseType.Int32, ["INTEGER", "INT", "INT4"]),
        (DatabaseType.Int64, ["BIGINT", "INT8"]),
        (DatabaseType.Float32, ["REAL", "FLOAT4"]),
        (DatabaseType.Float64, ["DOUBLE", "FLOAT", "FLOAT8", "DOUBLE PRECISION"]),
        (DatabaseType.Decimal, ["NUMERIC", "DECIMAL"]),
        (DatabaseType.Character, ["CHAR", "CHARACTER", "NCHAR", "NATIONAL CHAR", "NATIONAL CHARACTER"]),
        (DatabaseType.String, ["TEXT", "VARCHAR", "NVARCHAR", "CHARACTER VARYING", "CHAR VARYING",
            "NCHAR VARYING", "NATIONAL CHAR VARYING", "NATIONAL CHARACTER VARYING"]),
        (DatabaseType.Binary, ["BINARY", "VARBINARY", "BLOB", "BYTEA", "BINARY VARYING"]),
        (DatabaseType.Date, ["DATE"]),
        (DatabaseType.Time, ["TIME", "TIME WITHOUT TIME ZONE"]),
        (DatabaseType.DateTime, ["TIMESTAMP", "DATETIME", "DATETIME2", "TIMESTAMP WITHOUT TIME ZONE"]),
        (DatabaseType.DateTimeOffset, ["TIMESTAMPTZ", "DATETIMEOFFSET", "TIMESTAMP WITH TIME ZONE"]),
        (DatabaseType.TimeSpan, ["INTERVAL"]),
        (DatabaseType.Guid, ["UUID", "GUID", "UNIQUEIDENTIFIER"]),
        (DatabaseType.Json, ["JSON"]),
        (DatabaseType.JsonBinary, ["JSONB"]),
        (DatabaseType.Geometry, ["GEOMETRY"]),
        (DatabaseType.Geography, ["GEOGRAPHY"]),
    ];

    private static readonly FrozenDictionary<string, DatabaseType> _storageTypes = _typeNames
        .SelectMany(entry => entry.Names.Select(name => (Name: name, entry.Type)))
        .ToFrozenDictionary(entry => entry.Name, entry => entry.Type, StringComparer.Ordinal);

    internal static DatabaseType? StorageType(string name)
        => _storageTypes.TryGetValue(name.ToUpperInvariant(), out var type) ? type : null;

    internal static ReadOnlySpan<string> TypeNames(DatabaseType type)
    {
        foreach (var entry in _typeNames)
        {
            if (entry.Type == type) { return entry.Names; }
        }
        return [];
    }

    // A bare decimal is unconstrained; an explicit precision implies scale zero everywhere.
    internal static int? NormalizeScale(DatabaseType? type, int? precision, int? scale)
        => type == DatabaseType.Decimal && precision is not null ? scale ?? 0 : scale;

    internal static bool IsSpatial(string name) =>
        name.Equals("GEOMETRY", StringComparison.OrdinalIgnoreCase) ||
        name.Equals("GEOGRAPHY", StringComparison.OrdinalIgnoreCase);

    // Only a declared subtype has a modifier. Bare GEOGRAPHY bypasses this rule.
    internal static bool TryNormalizeGeographySrid(ref int? srid)
    {
        if (srid is not (null or 0 or 4326)) { return false; }
        srid = 4326;
        return true;
    }

    internal static bool TrySpatialKind(string name, out DatabaseGeometryKind kind)
    {
        kind = name.ToUpperInvariant() switch
        {
            "POINT" => DatabaseGeometryKind.Point,
            "LINESTRING" => DatabaseGeometryKind.LineString,
            "POLYGON" => DatabaseGeometryKind.Polygon,
            "MULTIPOINT" => DatabaseGeometryKind.MultiPoint,
            "MULTILINESTRING" => DatabaseGeometryKind.MultiLineString,
            "MULTIPOLYGON" => DatabaseGeometryKind.MultiPolygon,
            "GEOMETRYCOLLECTION" => DatabaseGeometryKind.GeometryCollection,
            _ => default,
        };
        return kind != default || name.Equals("GEOMETRY", StringComparison.OrdinalIgnoreCase);
    }

    internal static bool AllowsMax(string name)
        => name.ToUpperInvariant() is "VARCHAR" or "NVARCHAR" or "VARBINARY";

    internal static string? Rejection(string name) => name.ToUpperInvariant() switch
    {
        "TIME WITH TIME ZONE" => SqlTypeModifierErrorMessages.TimeZoneStorageUnsupported,
        "BIT" => SqlTypeModifierErrorMessages.BitStorageUnsupported,
        "SMALLDATETIME" => SqlTypeModifierErrorMessages.SmallDateTimeUnsupported,
        "SERIAL" or "BIGSERIAL" or "SMALLSERIAL" => string.Format(CultureInfo.CurrentCulture, SqlTypeModifierErrorMessages.SerialTypeUnsupported, name.ToUpperInvariant()),
        _ => null,
    };

    internal static bool IsIdentifier(ReadOnlySpan<char> text)
    {
        if (text.Length == 0 || !(char.IsAsciiLetter(text[0]) || text[0] == '_'))
        {
            return false;
        }
        foreach (char character in text)
        {
            if (!(char.IsAsciiLetterOrDigit(character) || character == '_'))
            {
                return false;
            }
        }
        return true;
    }

    // Typed schemas recognize interval qualifiers to diagnose them, but never emit them as DDL.
    // Other typed names are identifiers or entries of the closed built-in name table;
    // SQL separately supports delimiters.
    internal static bool IsTypeName(string text)
    {
        int open = text.IndexOf('(');
        string name = open < 0 ? text : text[..open].TrimEnd();
        return (IsIdentifier(name) || StorageType(name) is not null || Rejection(name) is not null || IsIntervalQualifiedName(name)) &&
            (open < 0 || TrySplit(text, out _, out _, out _));
    }

    internal static bool IsIntervalField(string name)
        => name.ToUpperInvariant() is "YEAR" or "MONTH" or "DAY" or "HOUR" or "MINUTE" or "SECOND";

    internal static bool IsIntervalRange(string first, string last)
        => (first.ToUpperInvariant(), last.ToUpperInvariant()) is
            ("YEAR", "MONTH") or ("DAY", "HOUR" or "MINUTE" or "SECOND") or
            ("HOUR", "MINUTE" or "SECOND") or ("MINUTE", "SECOND");

    private static bool IsIntervalQualifiedName(string name)
    {
        if (name.Length <= 8 || !name.AsSpan(0, 8).Equals("INTERVAL", StringComparison.OrdinalIgnoreCase) ||
            !char.IsWhiteSpace(name[8]))
        {
            return false;
        }
        // PostgreSQL src/backend/parser/gram.y:15197-15267, opt_interval/interval_second.
        string[] words = name.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries);
        return words.Length == 2 && IsIntervalField(words[1]) ||
            words.Length == 4 && words[2].Equals("TO", StringComparison.OrdinalIgnoreCase) &&
            IsIntervalRange(words[1], words[3]);
    }

    internal static string? GetError(string name, int? first, int? second, bool isDelimited = false)
        => GetError(name, first, second, out string code, isDelimited) is { } error ? $"{code}: {error}" : null;

    internal static string? GetError(string name, int? first, int? second, out string code, bool isDelimited = false)
    {
        code = DiagnosticCode;
        if (!isDelimited && Rejection(name) is { } rejection)
        {
            if (name.ToUpperInvariant() is "SERIAL" or "BIGSERIAL" or "SMALLSERIAL") { code = "CK00001"; }
            return rejection;
        }
        if (!isDelimited && IsIntervalQualifiedName(name))
        {
            if (second is not null || first < 0 ||
                first is not null && !name.TrimEnd().EndsWith("SECOND", StringComparison.OrdinalIgnoreCase))
            {
                return SqlTypeModifierErrorMessages.IntervalPrecisionArgument;
            }
            code = "CK00001";
            string modifier = first is null ? name : string.Create(CultureInfo.InvariantCulture, $"{name}({first})");
            return string.Format(CultureInfo.CurrentCulture, SqlTypeModifierErrorMessages.IntervalFieldUnsupported, modifier);
        }
        DatabaseType? type = StorageType(name);
        if (string.Equals(name, "FLOAT", StringComparison.OrdinalIgnoreCase))
        {
            // PostgreSQL src/backend/parser/gram.y:14991-15016: precision selects storage.
            if (second is not null) { return SqlTypeModifierErrorMessages.FloatArgumentCount; }
            if (first is < 1) { return SqlTypeModifierErrorMessages.FloatPrecisionMinimum; }
            if (first is > 53) { return SqlTypeModifierErrorMessages.FloatPrecisionMaximum; }
            return null;
        }
        if (type is DatabaseType.Time or DatabaseType.DateTime or DatabaseType.DateTimeOffset or DatabaseType.TimeSpan &&
            first is not null)
        {
            if (first < 0 || second is not null)
            {
                return SqlTypeModifierErrorMessages.TemporalPrecisionArgument;
            }
            // PostgreSQL accepts temporal precision and clamps values above six with a warning:
            // date.c:57-81; timestamp.c:110-132,1096-1110. We do not implement that rounding yet.
            code = "CK00001";
            return string.Format(CultureInfo.CurrentCulture, SqlTypeModifierErrorMessages.TemporalPrecisionUnsupported, name, first.Value.ToString(CultureInfo.InvariantCulture));
        }
        return type == DatabaseType.Decimal
            ? GetError(type, null, first, second)
            : GetError(type, first, null, second);
    }

    internal static string? GetError(DatabaseType? type, int? length, int? precision, int? scale)
    {
        scale = NormalizeScale(type, precision, scale);
        if (type == DatabaseType.Decimal)
        {
            if (length is not null)
            {
                return SqlTypeModifierErrorMessages.DecimalLengthInvalid;
            }
            if (precision is < 1 or > MaximumPrecision)
            {
                return SqlTypeModifierErrorMessages.DecimalPrecisionInvalid;
            }
            if (scale is not null && (precision is null || scale < 0 || scale > precision))
            {
                return SqlTypeModifierErrorMessages.DecimalScaleInvalid;
            }
            return null;
        }
        if (type is DatabaseType.String or DatabaseType.Character or DatabaseType.Binary)
        {
            return length is < 1 or > MaximumLength || precision is not null || scale is not null
                ? SqlTypeModifierErrorMessages.TypeLengthInvalid
                : null;
        }
        return length is not null || precision is not null || scale is not null
            ? SqlTypeModifierErrorMessages.TypeArgumentsUnsupported
            : null;
    }

    internal static bool TrySplit(string text, out string name, out int? first, out int? second)
    {
        name = text.Trim();
        first = null;
        second = null;
        int open;
        if (name.StartsWith('"'))
        {
            int end = 1;
            while (end < name.Length)
            {
                if (name[end] != '"') { end++; continue; }
                if (end + 1 < name.Length && name[end + 1] == '"') { end += 2; continue; }
                break;
            }
            if (end == name.Length) { return false; }
            string quotedName = name[1..end].Replace("\"\"", "\"", StringComparison.Ordinal);
            string remainder = name[(end + 1)..].TrimStart();
            if (remainder.Length == 0)
            {
                name = quotedName;
                return name.Length > 0;
            }
            if (remainder[0] != '(') { return false; }
            name = quotedName + remainder;
            open = quotedName.Length;
        }
        else
        {
            open = name.IndexOf('(');
        }
        if (open >= 0)
        {
            string arguments = name[(open + 1)..];
            name = name[..open].TrimEnd();
            if (!arguments.EndsWith(')'))
            {
                return false;
            }

            if (arguments[..^1].Trim().Equals("MAX", StringComparison.OrdinalIgnoreCase) && AllowsMax(name))
            {
                return true;
            }

            var parts = arguments[..^1].Split(',', StringSplitOptions.TrimEntries);
            if (parts.Length > 2 ||
                !int.TryParse(parts[0], NumberStyles.None, CultureInfo.InvariantCulture, out int parsedFirst))
            {
                return false;
            }

            first = parsedFirst;
            if (parts.Length == 2)
            {
                if (!int.TryParse(parts[1], NumberStyles.None, CultureInfo.InvariantCulture, out int parsedSecond))
                {
                    return false;
                }

                second = parsedSecond;
            }
        }

        return name.Length > 0;
    }

}

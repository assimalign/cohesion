using System;
using System.Collections.Generic;
using System.Globalization;
using System.Text;
using System.Threading;

using Assimalign.Cohesion.Database.Types;
using Assimalign.Cohesion.Database.Types.Spatial;

namespace Assimalign.Cohesion.Database.Sql.Internal;

internal static class SqlSpatial
{
    internal static void RequireComparable(DatabaseType type)
    {
        if (SqlSpatialModifier.IsSpatial(type)) { throw new SqlPlanningException("CS05057", ErrorMessages.SpatialComparison); }
    }

    internal static long RetainedBytes(DatabaseGeometry shape)
    {
        // Charge the object and both array headers even for shared empty arrays.
        long bytes = 104L + 16L * shape.Coordinates.Length + 8L * shape.Parts.Length;
        foreach (var part in shape.Parts) { bytes += RetainedBytes(part); }
        return bytes;
    }

    internal static IEnumerable<SqlFunction> Functions()
    {
        var geometry = SqlType.Geometry;
        var number = SqlType.Double;
        var integer = SqlType.Integer;
        var text = SqlType.Text;
        var boolean = SqlType.Boolean;
        var binary = SqlType.Binary;

        yield return new SqlBuiltinScalarFunction("ST_GEOMFROMTEXT", [text], geometry);
        yield return new SqlBuiltinScalarFunction("ST_GEOMFROMTEXT", [text, integer], geometry);
        yield return new SqlBuiltinScalarFunction("ST_GEOMFROMEWKT", [text], geometry);
        yield return new SqlBuiltinScalarFunction("ST_GEOGFROMTEXT", [text], SqlType.Geography);
        yield return new SqlBuiltinScalarFunction("ST_GEOMFROMWKB", [binary], geometry);
        yield return new SqlBuiltinScalarFunction("ST_GEOMFROMWKB", [binary, integer], geometry);
        yield return new SqlBuiltinScalarFunction("ST_GEOMFROMEWKB", [binary], geometry);
        yield return new SqlBuiltinScalarFunction("ST_GEOMFROMGEOJSON", [text], geometry);
        yield return new SqlBuiltinScalarFunction("ST_MAKEPOINT", [number, number], geometry);
        yield return new SqlBuiltinScalarFunction("ST_MAKEPOINT", [number, number, number], geometry);
        yield return new SqlBuiltinScalarFunction("ST_POINT", [number, number], geometry);
        yield return new SqlBuiltinScalarFunction("ST_POINT", [number, number, integer], geometry);
        yield return new SqlBuiltinScalarFunction("ST_MAKEENVELOPE", [number, number, number, number], geometry);
        yield return new SqlBuiltinScalarFunction("ST_MAKEENVELOPE", [number, number, number, number, integer], geometry);

        foreach (var shape in new[] { geometry, SqlType.Geography })
        {
            yield return new SqlBuiltinScalarFunction("ST_SETSRID", [shape, integer], shape);
            foreach (string name in new[] { "ST_ASTEXT", "ST_ASEWKT", "ST_ASGEOJSON", "ST_GEOMETRYTYPE" })
            {
                yield return new SqlBuiltinScalarFunction(name, [shape], text);
            }
            yield return new SqlBuiltinScalarFunction("ST_ASBINARY", [shape], binary);
            yield return new SqlBuiltinScalarFunction("ST_ASEWKB", [shape], binary);
            yield return new SqlBuiltinScalarFunction("ST_SRID", [shape], integer);
            foreach (string name in new[] { "ST_X", "ST_Y", "ST_Z", "ST_AREA", "ST_LENGTH" })
            {
                yield return new SqlBuiltinScalarFunction(name, [shape], number);
            }
            yield return new SqlBuiltinScalarFunction("ST_ISEMPTY", [shape], boolean);
            yield return new SqlBuiltinScalarFunction("ST_ISVALID", [shape], boolean);
            yield return new SqlBuiltinScalarFunction("ST_DISTANCE", [shape, shape], number);
            foreach (string name in new[] { "ST_INTERSECTS", "ST_CONTAINS", "ST_WITHIN", "ST_COVERS", "ST_DISJOINT" })
            {
                yield return new SqlBuiltinScalarFunction(name, [shape, shape], boolean);
            }
            yield return new SqlBuiltinScalarFunction("ST_DWITHIN", [shape, shape, number], boolean);
        }
        var geography = SqlType.Geography;
        yield return new SqlBuiltinScalarFunction("ST_DISTANCE", [geography, geography, boolean], number);
        yield return new SqlBuiltinScalarFunction("ST_AREA", [geography, boolean], number);
        yield return new SqlBuiltinScalarFunction("ST_LENGTH", [geography, boolean], number);
        yield return new SqlBuiltinScalarFunction("ST_DWITHIN", [geography, geography, number, boolean], boolean);
    }

    internal static DatabaseGeometry Shape(object value)
        => value is DatabaseGeography geography ? geography.Geometry : (DatabaseGeometry)value;

    internal static object Input(object value, DatabaseType type, SqlSpatialModifier? modifier = null, string? column = null)
    {
        try
        {
            bool geographic = type == DatabaseType.Geography;
            int srid = modifier?.Srid ?? (geographic ? 4326 : 0);
            var shape = value switch
            {
                string text => DatabaseGeometry.Parse(text, srid),
                byte[] bytes => DatabaseGeometry.FromWkb(bytes, srid),
                DatabaseGeography geography => geography.Geometry,
                DatabaseGeometry geometry => geometry,
                _ => throw new SqlExecutionException(SqlExecutionException.DatatypeMismatchCode, ErrorMessages.SpatialInputRequired),
            };
            if (geographic)
            {
                var earth = NormalizeGeography(value as DatabaseGeography ?? DatabaseGeography.Create(shape));
                Check(earth.Geometry, type, modifier, column);
                return earth;
            }
            Check(shape, type, modifier, column);
            return shape;
        }
        catch (DatabaseTypeException error) { throw Invalid(error); }
    }

    internal static void Check(DatabaseGeometry shape, DatabaseType type, SqlSpatialModifier? modifier, string? column)
    {
        if (modifier is not null && (modifier.Kind != default && modifier.Kind != shape.Kind ||
            modifier.Srid is int srid && srid != shape.Srid))
        {
            throw new SqlExecutionException(SqlExecutionException.DatatypeMismatchCode,
                string.Format(CultureInfo.CurrentCulture, ErrorMessages.SpatialMismatch, column ?? SqlType.NameOf(type),
                    modifier.Format(type), shape.Kind, shape.Srid));
        }
    }

    private static SqlExecutionException Invalid(DatabaseTypeException error)
        => new(SqlEvaluationException.InvalidTextRepresentationCode,
            string.Format(CultureInfo.CurrentCulture, ErrorMessages.SpatialInvalid, error.Message), error);

    // The shared model also accepts SRID zero. SQL has one geography SRID,
    // including for values received from a client or an existing store.
    internal static DatabaseGeography NormalizeGeography(DatabaseGeography value)
        => value.Geometry.Srid == 0 ? DatabaseGeography.Create(SetSrid(value.Geometry, 4326)) : value;

    private static DatabaseGeometry SetSrid(DatabaseGeometry shape, int srid)
    {
        if (shape.Srid == srid) { return shape; }
        var parts = new DatabaseGeometry[shape.Parts.Length];
        for (int i = 0; i < parts.Length; i++) { parts[i] = SetSrid(shape.Parts[i], srid); }
        return DatabaseGeometry.Create(shape.Kind, shape.Coordinates, parts, srid);
    }

    // The overload resolver has already selected one family and applied strict NULL handling.
    internal static object? Invoke(string name, scoped in SqlArguments args)
    {
        var token = args.Context.CancellationToken;
        try
        {
            switch (name)
            {
                case "ST_GEOMFROMTEXT":
                case "ST_GEOMFROMEWKT":
                    var parsed = DatabaseGeometry.Parse(args.GetString(0));
                    return args.Count == 1 ? parsed : SetSrid(parsed, args.GetInt32(1));
                case "ST_GEOGFROMTEXT": return Input(args.GetString(0), DatabaseType.Geography);
                case "ST_GEOMFROMWKB":
                case "ST_GEOMFROMEWKB":
                    var decoded = DatabaseGeometry.FromWkb(args.GetBinary(0).Span);
                    return args.Count == 1 ? decoded : SetSrid(decoded, args.GetInt32(1));
                case "ST_GEOMFROMGEOJSON":
                    return DatabaseGeometry.FromGeoJson(Encoding.UTF8.GetBytes(args.GetString(0)), 4326);
                case "ST_MAKEPOINT" when args.Count == 3:
                    throw new SqlExecutionException(SqlExecutionException.UnsupportedCode, ErrorMessages.SpatialDimension);
                case "ST_MAKEPOINT":
                case "ST_POINT":
                    return DatabaseGeometry.Create(DatabaseGeometryKind.Point, [new(args.GetDouble(0), args.GetDouble(1))],
                        srid: args.Count == 3 ? args.GetInt32(2) : 0);
                case "ST_MAKEENVELOPE":
                    double x = args.GetDouble(0), y = args.GetDouble(1), right = args.GetDouble(2), top = args.GetDouble(3);
                    int srid = args.Count == 5 ? args.GetInt32(4) : 0;
                    var ring = DatabaseGeometry.Create(DatabaseGeometryKind.LineString,
                        [new(x, y), new(x, top), new(right, top), new(right, y), new(x, y)], srid: srid);
                    return DatabaseGeometry.Create(DatabaseGeometryKind.Polygon, parts: [ring], srid: srid);
            }

            object value = args[0].ToObject()!;
            var a = Shape(value);
            var geo = value as DatabaseGeography;
            switch (name)
            {
                case "ST_SETSRID":
                    int target = args.GetInt32(1);
                    if (geo is null) { return SetSrid(a, target); }
                    return target is 0 or 4326 ? geo : DatabaseGeography.Create(SetSrid(a, target));
                case "ST_ASTEXT": return a.ToWkt();
                case "ST_ASEWKT": return a.ToWkt(true);
                case "ST_ASBINARY": return a.ToWkb();
                case "ST_ASEWKB": return a.ToWkb(true);
                case "ST_ASGEOJSON": return Encoding.UTF8.GetString(a.ToGeoJson());
                case "ST_X":
                case "ST_Y":
                case "ST_Z":
                    if (a.Kind != DatabaseGeometryKind.Point)
                    {
                        throw new SqlExecutionException(SqlExecutionException.DatatypeMismatchCode,
                            string.Format(CultureInfo.CurrentCulture, ErrorMessages.SpatialPointRequired, name, args[0].Type, a.Kind));
                    }
                    if (a.IsEmpty || name == "ST_Z") { return null; }
                    return name == "ST_X" ? a.Coordinates[0].X : a.Coordinates[0].Y;
                case "ST_SRID": return a.Srid;
                case "ST_GEOMETRYTYPE": return "ST_" + a.Kind;
                case "ST_ISEMPTY": return a.IsEmpty;
                case "ST_ISVALID": return geo is null
                    ? PlanarGeometry.IsValid(a, out _, token) : SphericalGeography.IsValid(geo, out _, token);
                case "ST_AREA": return geo is null ? PlanarGeometry.Area(a, token) :
                    args.Count == 1 || args.GetBoolean(1) ? Wgs84Geography.Area(geo, token) :
                    SphericalGeography.Area(geo, SphericalGeography.PostGisRadius, token);
                case "ST_LENGTH": return geo is null ? PlanarGeometry.Length(a, token) :
                    args.Count == 1 || args.GetBoolean(1) ? Wgs84Geography.Length(geo, token) :
                    SphericalGeography.Length(geo, SphericalGeography.PostGisRadius, token);
            }
            return Pair(name, value, args[1].ToObject()!, token,
                name == "ST_DWITHIN" ? args.GetDouble(2) : 0,
                args[args.Count - 1].Type != DatabaseType.Boolean || args.GetBoolean(args.Count - 1));
        }
        catch (DatabaseTypeException error) { throw Invalid(error); }
        catch (SpatialException error) { throw OperationError(name, error); }
    }

    internal static object? Pair(string name, object first, object second, CancellationToken token,
        double threshold = 0, bool spheroid = true)
    {
        if (first is not (DatabaseGeometry or DatabaseGeography) ||
            second is not (DatabaseGeometry or DatabaseGeography) ||
            (first is DatabaseGeography) != (second is DatabaseGeography))
        {
            throw new SqlExecutionException(SqlExecutionException.DatatypeMismatchCode, ErrorMessages.SpatialPairRequired);
        }
        var a = Shape(first);
        var b = Shape(second);
        if (a.Srid != b.Srid)
        {
            throw new SqlExecutionException(SqlExecutionException.DatatypeMismatchCode,
                string.Format(CultureInfo.CurrentCulture, ErrorMessages.SpatialMixedSrid, name, a.Kind, a.Srid, b.Kind, b.Srid));
        }

        try
        {
            if (first is DatabaseGeography left && second is DatabaseGeography right)
            {
                const double radius = SphericalGeography.PostGisRadius;
                return name switch
                {
                    "ST_DISTANCE" or "<->" => spheroid ? Wgs84Geography.Distance(left, right, token) :
                        SphericalGeography.Distance(left, right, radius, token),
                    "ST_DWITHIN" => spheroid ? Wgs84Geography.WithinDistance(left, right, threshold, token) :
                        SphericalGeography.WithinDistance(left, right, threshold, radius, token),
                    "ST_INTERSECTS" => SphericalGeography.Intersects(left, right, token),
                    "ST_CONTAINS" => SphericalGeography.Contains(left, right, token),
                    "ST_WITHIN" => SphericalGeography.Within(left, right, token),
                    "ST_COVERS" => SphericalGeography.Covers(left, right, token),
                    "ST_DISJOINT" => SphericalGeography.Disjoint(left, right, token),
                    "&&" when a.IsEmpty || b.IsEmpty => false,
                    "&&" when a.Kind == DatabaseGeometryKind.Point && b.Kind == DatabaseGeometryKind.Point
                        => SphericalGeography.Covers(left, right, token),
                    _ => throw Unsupported(name, DatabaseType.Geography, a, b),
                };
            }

            return name switch
            {
                "ST_DISTANCE" or "<->" => PlanarGeometry.Distance(a, b, token),
                "ST_DWITHIN" => PlanarGeometry.WithinDistance(a, b, threshold, token),
                "ST_INTERSECTS" => PlanarGeometry.Intersects(a, b, token),
                "ST_CONTAINS" => PlanarGeometry.Contains(a, b, token),
                "ST_WITHIN" => PlanarGeometry.Within(a, b, token),
                "ST_DISJOINT" => PlanarGeometry.Disjoint(a, b, token),
                "ST_COVERS" => Covers(a, b, token),
                "&&" => PlanarGeometry.Envelope(a, token) is { } x && PlanarGeometry.Envelope(b, token) is { } y &&
                    x.Min.X <= y.Max.X && x.Max.X >= y.Min.X && x.Min.Y <= y.Max.Y && x.Max.Y >= y.Min.Y,
                _ => throw Unsupported(name, DatabaseType.Geometry, a, b),
            };
        }
        catch (SpatialException error) { throw OperationError(name, error); }
        catch (DatabaseTypeException error) { throw Invalid(error); }
    }

    private static bool Covers(DatabaseGeometry a, DatabaseGeometry b, CancellationToken token)
    {
        if (a.IsEmpty || b.IsEmpty) { return false; }
        if (b.Kind == DatabaseGeometryKind.Point) { return PlanarGeometry.Intersects(a, b, token); }
        // Within requires both full coverage and a common interior. Adding A to
        // the tested set supplies that interior without changing B subset A.
        var union = DatabaseGeometry.Create(DatabaseGeometryKind.GeometryCollection, parts: [a, b], srid: a.Srid);
        return PlanarGeometry.Within(union, a, token);
    }

    private static SqlExecutionException Unsupported(string name, DatabaseType family, DatabaseGeometry a, DatabaseGeometry b)
        => new(SqlExecutionException.UnsupportedCode,
            string.Format(CultureInfo.CurrentCulture, ErrorMessages.SpatialOperationUnsupported, name, family, a.Kind, b.Kind));

    private static SqlExecutionException OperationError(string name, SpatialException error)
        => new(SqlExecutionException.DatatypeMismatchCode,
            string.Format(CultureInfo.CurrentCulture, ErrorMessages.SpatialOperationInvalid, name, error.Code, error.Message), error);
}

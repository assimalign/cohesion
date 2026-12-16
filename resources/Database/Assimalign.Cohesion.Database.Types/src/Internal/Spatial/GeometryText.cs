using System;
using System.Collections.Generic;
using System.Globalization;
using System.Text;

namespace Assimalign.Cohesion.Database.Types.Internal;

internal static class GeometryText
{
    internal static string Name(DatabaseGeometryKind kind) => kind switch
    {
        DatabaseGeometryKind.Point => "Point",
        DatabaseGeometryKind.LineString => "LineString",
        DatabaseGeometryKind.Polygon => "Polygon",
        DatabaseGeometryKind.MultiPoint => "MultiPoint",
        DatabaseGeometryKind.MultiLineString => "MultiLineString",
        DatabaseGeometryKind.MultiPolygon => "MultiPolygon",
        DatabaseGeometryKind.GeometryCollection => "GeometryCollection",
        _ => throw new DatabaseTypeException(ErrorMessages.SpatialInvalid),
    };

    internal static DatabaseGeometry Read(ReadOnlySpan<char> text, int srid)
    {
        text = text.TrimStart();
        if (text.StartsWith("SRID", StringComparison.OrdinalIgnoreCase))
        {
            text = text[4..].TrimStart();
            Require(ref text, '=');
            int end = text.IndexOf(';');
            if (end < 0 || !int.TryParse(text[..end].Trim(), NumberStyles.None, CultureInfo.InvariantCulture, out srid))
            {
                throw new DatabaseTypeException(ErrorMessages.SpatialReference);
            }
            text = text[(end + 1)..].TrimStart();
        }
        var budget = new SpatialBudget();
        var result = ReadShape(ref text, ref budget, 1, srid, null);
        if (!text.IsEmpty) { throw new DatabaseTypeException(ErrorMessages.SpatialInvalid); }
        return result;
    }

    private static DatabaseGeometry ReadShape(ref ReadOnlySpan<char> text, ref SpatialBudget budget,
        int depth, int srid, DatabaseGeometryKind? parent)
    {
        budget.Enter(depth);
        bool ring = parent == DatabaseGeometryKind.Polygon;
        DatabaseGeometryKind kind = parent is null or DatabaseGeometryKind.GeometryCollection
            ? ReadKind(ref text) : DatabaseGeometry.ChildKind(parent.Value);

        if (!ring && text.StartsWith("EMPTY", StringComparison.OrdinalIgnoreCase))
        {
            text = text[5..].TrimStart();
            return new(kind, [], [], srid);
        }

        // Both MULTIPOINT(1 2,3 4) and MULTIPOINT((1 2),(3 4)) occur in WKT.
        bool bare = parent == DatabaseGeometryKind.MultiPoint && !text.StartsWith("(");
        if (!bare) { Require(ref text, '('); }
        DatabaseGeometry result;
        if (kind == DatabaseGeometryKind.Point)
        {
            budget.AddPoints(1);
            result = new(kind, [Position(ref text)], [], srid);
        }
        else if (kind == DatabaseGeometryKind.LineString)
        {
            var path = new List<DatabaseCoordinate>();
            do
            {
                budget.AddPoints(1);
                path.Add(Position(ref text));
            } while (Take(ref text, ','));
            SpatialBudget.ValidatePath(path.Count, ring, path[0], path[^1]);
            result = new(kind, path.ToArray(), [], srid);
        }
        else
        {
            var parts = new List<DatabaseGeometry>();
            do
            {
                parts.Add(ReadShape(ref text, ref budget, depth + 1, srid, kind));
            } while (Take(ref text, ','));
            result = new(kind, [], parts.ToArray(), srid);
        }
        if (!bare) { Require(ref text, ')'); }
        return result;
    }

    private static DatabaseGeometryKind ReadKind(ref ReadOnlySpan<char> text)
    {
        for (var kind = DatabaseGeometryKind.Point; kind <= DatabaseGeometryKind.GeometryCollection; kind++)
        {
            string name = Name(kind);
            if (!text.StartsWith(name, StringComparison.OrdinalIgnoreCase)) { continue; }
            text = text[name.Length..];
            bool separated = !text.IsEmpty && char.IsWhiteSpace(text[0]);
            text = text.TrimStart();
            if (!text.IsEmpty && text[0] is 'Z' or 'z' or 'M' or 'm')
            {
                throw new DatabaseTypeException(ErrorMessages.SpatialDimension);
            }
            if (!separated && !text.StartsWith("(")) { break; }
            return kind;
        }
        throw new DatabaseTypeException(ErrorMessages.SpatialInvalid);
    }

    private static DatabaseCoordinate Position(ref ReadOnlySpan<char> text)
    {
        double x = Number(ref text);
        if (text.IsEmpty || !char.IsWhiteSpace(text[0])) { throw new DatabaseTypeException(ErrorMessages.SpatialInvalid); }
        text = text.TrimStart();
        double y = Number(ref text);
        text = text.TrimStart();
        if (!text.IsEmpty && (text[0] is '+' or '-' or '.' || char.IsAsciiDigit(text[0])))
        {
            throw new DatabaseTypeException(ErrorMessages.SpatialDimension);
        }
        return new(x, y);
    }

    private static double Number(ref ReadOnlySpan<char> text)
    {
        int i = 0;
        while (i < text.Length && (char.IsAsciiDigit(text[i]) || text[i] is '+' or '-' or '.' or 'E' or 'e')) { i++; }
        if (i == 0 || !double.TryParse(text[..i], NumberStyles.Float, CultureInfo.InvariantCulture, out var value))
        {
            throw new DatabaseTypeException(ErrorMessages.SpatialInvalid);
        }
        text = text[i..];
        return value;
    }

    private static void Require(ref ReadOnlySpan<char> text, char expected)
    {
        if (!Take(ref text, expected)) { throw new DatabaseTypeException(ErrorMessages.SpatialInvalid); }
    }

    private static bool Take(ref ReadOnlySpan<char> text, char expected)
    {
        if (text.IsEmpty || text[0] != expected) { return false; }
        text = text[1..].TrimStart();
        return true;
    }

    internal static string Write(DatabaseGeometry geometry, bool includeSrid)
    {
        var builder = new StringBuilder();
        if (includeSrid) { builder.Append(CultureInfo.InvariantCulture, $"SRID={geometry.Srid};"); }
        WriteShape(builder, geometry, true);
        return builder.ToString();
    }

    private static void WriteShape(StringBuilder builder, DatabaseGeometry geometry, bool named)
    {
        if (named) { builder.Append(Name(geometry.Kind).ToUpperInvariant()); }
        if (geometry.Coordinates.IsEmpty && geometry.Parts.IsEmpty)
        {
            builder.Append(named ? " EMPTY" : "EMPTY");
            return;
        }
        builder.Append('(');
        for (int i = 0; i < geometry.Coordinates.Length; i++)
        {
            if (i > 0) { builder.Append(','); }
            builder.Append(geometry.Coordinates[i].ToString());
        }
        for (int i = 0; i < geometry.Parts.Length; i++)
        {
            if (i > 0) { builder.Append(','); }
            WriteShape(builder, geometry.Parts[i], geometry.Kind == DatabaseGeometryKind.GeometryCollection);
        }
        builder.Append(')');
    }
}

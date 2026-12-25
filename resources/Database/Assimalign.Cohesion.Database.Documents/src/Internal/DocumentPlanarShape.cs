using System;
using System.Text.Json;
using System.Threading;

using Assimalign.Cohesion.Database.Documents.Language;
using Assimalign.Cohesion.Database.Types;
using Assimalign.Cohesion.Database.Types.Internal;
using Assimalign.Cohesion.Database.Types.Spatial;

namespace Assimalign.Cohesion.Database.Documents.Internal;

internal readonly record struct DocumentPlanarShape(DatabaseGeometry Geometry, double Radius, bool Distance)
{
    internal static SpatialCellIndex Grid(DocumentPlanarOptions options)
        => SpatialCellIndex.CreatePlanar(new(options.Min, options.Min), new(options.Max, options.Max));

    internal static bool IsPredicate(string name) =>
        name is "PLANAR_WITHIN_BOX" or "PLANAR_WITHIN_CIRCLE" or "PLANAR_WITHIN_POLYGON";

    internal static bool IsFunction(string name) => name == "PLANAR_DISTANCE" || IsPredicate(name);

    internal static bool FixedArguments(OqlCallExpression call)
    {
        for (int i = 1; i < call.Arguments.Count; i++)
        {
            if (!Fixed(call.Arguments[i])) { return false; }
        }
        return true;

        static bool Fixed(OqlExpression expression)
        {
            if (expression is OqlArrayExpression array)
            {
                for (int i = 0; i < array.Elements.Count; i++) { if (!Fixed(array.Elements[i])) { return false; } }
                return true;
            }
            return expression is OqlObjectExpression or OqlLiteralExpression or OqlParameterExpression or OqlMissingExpression or
                OqlUnaryExpression { Operator: "-" or "+", Operand: OqlLiteralExpression or OqlParameterExpression };
        }
    }

    internal static DocumentPlanarShape Create(string name, object? first, object? second, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        if (name == "PLANAR_WITHIN_POLYGON")
        {
            if (first is not JsonElement { ValueKind: JsonValueKind.Array } polygon ||
                polygon.GetArrayLength() is < 3 or > 65_536) { throw Invalid(); }
            int count = polygon.GetArrayLength();
            var vertices = new DatabaseCoordinate[count + 1];
            int i = 0;
            foreach (var item in polygon.EnumerateArray())
            {
                token.ThrowIfCancellationRequested();
                vertices[i++] = DocumentPlanarOptions.Point(item) ?? throw Invalid();
            }
            if (vertices[count - 1] != vertices[0]) { vertices[count++] = vertices[0]; }
            if (count > 65_536) { throw Invalid(); }
            var shape = Polygon(vertices.AsSpan(0, count));
            if (!PlanarGeometry.IsValid(shape, out _, token)) { throw Invalid(); }
            return new(shape, 0, false);
        }

        var a = DocumentPlanarOptions.Point(first) ?? throw Invalid();
        if (name == "PLANAR_WITHIN_BOX")
        {
            var b = DocumentPlanarOptions.Point(second) ?? throw Invalid();
            // A collapsed closed box still has its edge or singleton.
            var box = a == b ? Point(a) : a.X == b.X || a.Y == b.Y
                ? DatabaseGeometry.Create(DatabaseGeometryKind.LineString, [a, b])
                : Polygon([a, new(b.X, a.Y), b, new(a.X, b.Y), a]);
            return new(box, 0, false);
        }
        if (name == "PLANAR_DISTANCE") { return new(Point(a), 0, true); }
        double radius = second switch
        {
            decimal number => (double)number,
            long number => number,
            double number => number,
            _ => throw Invalid()
        };
        if (!double.IsFinite(radius) || radius < 0) { throw Invalid(); }
        return new(Point(a), radius, false);
    }

    private static DatabaseGeometry Point(DatabaseCoordinate point)
        => DatabaseGeometry.Create(DatabaseGeometryKind.Point, [point]);

    private static DatabaseGeometry Polygon(ReadOnlySpan<DatabaseCoordinate> ring)
        => DatabaseGeometry.Create(DatabaseGeometryKind.Polygon,
            parts: [DatabaseGeometry.Create(DatabaseGeometryKind.LineString, ring)]);

    internal static DocumentPlanningException Invalid() => new("CD02033", ErrorMessages.PlanarShape);

    // The exact library materializes edges and exact arithmetic operands
    // for each operation, even when the validated geometry is cached.
    internal static long Workspace(int vertices) => 16_384L + 1024L * vertices;

    internal object? Evaluate(object? value, CancellationToken token, DocumentAggregateMemory? memory = null)
    {
        if (DocumentPlanarOptions.Point(value) is not { } coordinate) { return null; }
        using var scratch = memory?.Reserve();
        scratch?.Charge(Workspace(Geometry.Kind == DatabaseGeometryKind.Polygon
            ? Geometry.Parts[0].Coordinates.Length : Geometry.Coordinates.Length));
        var point = Point(coordinate);
        if (Distance) { return DecimalDistance(Measure(point, token)); }
        return Radius == 0 ? PlanarGeometry.Intersects(Geometry, point, token)
            : PlanarGeometry.WithinDistance(Geometry, point, Radius, token);
    }

    internal static decimal DecimalDistance(double distance)
    {
        try { return ApproximateNumber.ToDecimal(distance); }
        catch (OverflowException error)
        { throw new DocumentPlanningException("CD02007", ErrorMessages.ExpressionEvaluatorEvaluateFailure2, innerException: error); }
    }

    internal double Measure(DatabaseCoordinate point, CancellationToken token) => Measure(Point(point), token);

    private double Measure(DatabaseGeometry point, CancellationToken token)
        => PlanarGeometry.Distance(Geometry, point, token)!.Value;
}

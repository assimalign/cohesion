using System.Threading;

using Assimalign.Cohesion.Database.Types;

namespace Assimalign.Cohesion.Database.Types.Spatial.Internal;

internal static class GeographyMeasure
{
    internal static double Sum(DatabaseGeography geography, bool area, double? radius, CancellationToken token)
    {
        GeographyInput.Reference(geography, token);
        var sum = new CompensatedSum();
        Visit(geography.Geometry);
        if (!radius.HasValue) { return sum.Value; }
        double scaled = sum.Value * radius.Value;
        return area ? scaled * radius.Value : scaled;

        void Visit(DatabaseGeometry shape)
        {
            token.ThrowIfCancellationRequested();
            if (shape.Kind == DatabaseGeometryKind.Polygon)
            {
                var rings = SphericalSet.Rings(shape, token);
                if (!area) { return; }
                for (int i = 0; i < rings.Length; i++)
                {
                    double size = radius.HasValue
                        ? System.Math.Abs(rings[i].SignedArea)
                        : Geodesic.Area(shape.Parts[i].Coordinates, token);
                    sum.Add(i == 0 ? size : -size);
                }
                return;
            }
            if (shape.Kind == DatabaseGeometryKind.LineString)
            {
                var edges = SphericalSet.Path(shape, token);
                if (area) { return; }
                if (radius.HasValue)
                {
                    foreach (var edge in edges)
                    {
                        token.ThrowIfCancellationRequested();
                        sum.Add(edge.A.Angle(edge.B));
                    }
                }
                else
                {
                    var points = shape.Coordinates;
                    for (int i = 1; i < points.Length; i++)
                    {
                        token.ThrowIfCancellationRequested();
                        sum.Add(Geodesic.Distance(points[i - 1], points[i]));
                    }
                }
                return;
            }
            foreach (var part in shape.Parts) { Visit(part); }
        }
    }
}

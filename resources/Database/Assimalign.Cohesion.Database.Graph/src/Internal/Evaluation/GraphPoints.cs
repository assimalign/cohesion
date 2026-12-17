using System;

using Assimalign.Cohesion.Database.Graph.Protocol;
using Assimalign.Cohesion.Database.Types.Spatial;

namespace Assimalign.Cohesion.Database.Graph.Internal;

internal static class GraphPoints
{
    internal static double? Distance(GraphPoint a, GraphPoint b)
    {
        if (a.Srid != b.Srid) { return null; }
        double horizontal;
        if (a.Srid == 4326)
        { return SphericalGeography.Distance(a.Coordinate, b.Coordinate, SphericalGeography.Neo4jRadius); }
        if (a.Srid == 4979)
        {
            // Scale the central angle here so even a zero or negative mean radius is defined.
            double radius = SphericalGeography.Neo4jRadius + (a.Z!.Value * 0.5 + b.Z!.Value * 0.5);
            horizontal = SphericalGeography.Distance(a.Coordinate, b.Coordinate, 1) * radius;
        }
        else { horizontal = double.Hypot(a.X - b.X, a.Y - b.Y); }
        return a.Srid is 4979 or 9157 ? double.Hypot(horizontal, a.Z!.Value - b.Z!.Value) : horizontal;
    }

    internal static bool? WithinBox(GraphPoint point, GraphPoint lower, GraphPoint upper)
    {
        if (point.Srid != lower.Srid || point.Srid != upper.Srid) { return null; }
        if (point.Y < lower.Y || point.Y > upper.Y ||
            point.Srid is 4979 or 9157 && (point.Z < lower.Z || point.Z > upper.Z)) { return false; }
        return point.Srid is 4326 or 4979 && lower.X > upper.X
            ? point.X >= lower.X || point.X <= upper.X
            : point.X >= lower.X && point.X <= upper.X;
    }
}

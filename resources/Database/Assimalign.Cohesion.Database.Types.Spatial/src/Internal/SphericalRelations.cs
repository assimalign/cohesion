using System;
using System.Collections.Generic;
using System.Threading;

using Assimalign.Cohesion.Database.Types;

namespace Assimalign.Cohesion.Database.Types.Spatial.Internal;

internal static class SphericalRelations
{
    internal static bool Covered(DatabaseGeography first, DatabaseGeography second, bool requireInterior,
        CancellationToken token)
    {
        GeographyInput.Compare(first, second, token);
        var a = new SphericalSet(first, token);
        var b = new SphericalSet(second, token);
        if (first.Geometry.IsEmpty || second.Geometry.IsEmpty) { return false; }
        bool interior = !requireInterior;
        foreach (var point in a.Points)
        {
            token.ThrowIfCancellationRequested();
            var location = b.Locate(point);
            if (location == Location.Exterior) { return false; }
            interior |= location == Location.Interior;
        }

        // Closed-set continuity covers the ends of covered intervals.
        var cuts = new List<Ray>();
        foreach (var line in a.Lines)
        {
            foreach (var p in Intervals(line, b.Lines, b.Boundaries, cuts, token))
            {
                var location = b.Locate(p, interval: true);
                if (location == Location.Exterior) { return false; }
                interior |= location == Location.Interior;
            }
        }

        if (a.Polygons.Count == 0) { return interior; }
        if (b.Polygons.Count == 0) { return false; }
        // Every face is adjacent to an interval. Inspect both operands to
        // catch, in particular, a target hole wholly inside an input shell.
        foreach (var edges in new[] { a.Boundaries, b.Boundaries })
        {
            foreach (var edge in edges)
            {
                foreach (var p in Intervals(edge, a.Boundaries, b.Boundaries, cuts, token))
                {
                    if (Missing(p, edge.Normal) || Missing(p, -edge.Normal)) { return false; }
                }
            }
        }
        return true;

        bool Missing(Ray point, Ray shift) => a.AreaAt(point, shift) == Location.Interior &&
            b.AreaAt(point, shift) == Location.Exterior;
    }

    internal static IEnumerable<Ray> Intervals(Arc edge, IReadOnlyList<Arc> first, IReadOnlyList<Arc> second,
        List<Ray> cuts, CancellationToken token)
    {
        cuts.Clear();
        cuts.Add(edge.A);
        cuts.Add(edge.B);
        foreach (var other in first)
        {
            token.ThrowIfCancellationRequested();
            edge.Cut(other, cuts);
        }
        foreach (var other in second)
        {
            token.ThrowIfCancellationRequested();
            edge.Cut(other, cuts);
        }
        // All cuts lie on one arc shorter than pi. The sign of their turn
        // orders them, and their sum is a strict interior sample.
        cuts.Sort((a, b) => -edge.Normal.Side(a, b));
        for (int i = 1; i < cuts.Count; i++)
        {
            token.ThrowIfCancellationRequested();
            if (!cuts[i - 1].Same(cuts[i])) { yield return cuts[i - 1] + cuts[i]; }
        }
    }

    internal static double? Distance(DatabaseGeography first, DatabaseGeography second, double? radius,
        CancellationToken token)
    {
        GeographyInput.Compare(first, second, token);
        if (first.Geometry.Kind == DatabaseGeometryKind.Point && second.Geometry.Kind == DatabaseGeometryKind.Point)
        {
            if (first.Geometry.IsEmpty || second.Geometry.IsEmpty) { return null; }
            var p = first.Geometry.Coordinates[0];
            var q = second.Geometry.Coordinates[0];
            return radius.HasValue ? radius.Value * Ray.From(p).Angle(Ray.From(q)) : Geodesic.Distance(p, q);
        }
        var a = new SphericalSet(first, token);
        var b = new SphericalSet(second, token);
        if (first.Geometry.IsEmpty || second.Geometry.IsEmpty) { return null; }
        double best = double.PositiveInfinity;
        Ray from = default, to = default;
        if (Inside(a, b) || Inside(b, a)) { return 0; }
        foreach (var p in a.Points)
        {
            foreach (var q in b.Points)
            {
                token.ThrowIfCancellationRequested();
                Consider(p, q);
            }
        }
        if (PointEdges(a.Points, b.Lines) || PointEdges(a.Points, b.Boundaries) ||
            PointEdges(b.Points, a.Lines) || PointEdges(b.Points, a.Boundaries) ||
            Pairs(a.Lines, b.Lines) || Pairs(a.Lines, b.Boundaries) ||
            Pairs(a.Boundaries, b.Lines) || Pairs(a.Boundaries, b.Boundaries)) { return 0; }

        if (double.IsPositiveInfinity(best)) { return null; }
        return radius.HasValue ? best * radius.Value : Geodesic.Distance(from, to, best);

        void Consider(Ray p, Ray q)
        {
            double angle = p.Angle(q);
            if (angle < best) { best = angle; from = p; to = q; }
        }

        bool PointEdges(List<Ray> points, List<Arc> edges)
        {
            foreach (var point in points)
            {
                foreach (var edge in edges)
                {
                    token.ThrowIfCancellationRequested();
                    if (edge.Covers(point)) { return true; }
                    Consider(point, edge.Nearest(point));
                }
            }
            return false;
        }

        bool Pairs(List<Arc> left, List<Arc> right)
        {
            foreach (var x in left)
            {
                foreach (var y in right)
                {
                    token.ThrowIfCancellationRequested();
                    if (x.Intersects(y)) { return true; }
                    Consider(x.A, y.Nearest(x.A));
                    Consider(x.B, y.Nearest(x.B));
                    Consider(y.A, x.Nearest(y.A));
                    Consider(y.B, x.Nearest(y.B));
                }
            }
            return false;
        }
    }

    private static bool Inside(SphericalSet a, SphericalSet b)
    {
        if (b.Polygons.Count == 0) { return false; }
        foreach (var p in a.Points)
        {
            if (b.AreaAt(p) != Location.Exterior) { return true; }
        }
        foreach (var edge in a.Lines)
        {
            if (b.AreaAt(edge.A) != Location.Exterior) { return true; }
        }
        foreach (var polygon in a.Polygons)
        {
            if (polygon[0].Edges.Length > 0 && b.AreaAt(polygon[0].Edges[0].A) != Location.Exterior) { return true; }
        }
        return false;
    }
}

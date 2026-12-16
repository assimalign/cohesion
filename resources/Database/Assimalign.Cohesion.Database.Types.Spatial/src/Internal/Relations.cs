using System.Collections.Generic;
using System.Numerics;
using System.Threading;

namespace Assimalign.Cohesion.Database.Types.Spatial.Internal;

internal static class Relations
{
    internal static bool Within(PlanarSet a, PlanarSet b)
    {
        bool commonInterior = false;
        foreach (var point in a.Points)
        {
            a.Token.ThrowIfCancellationRequested();
            var location = b.Locate(Sample.At(point));
            if (location == Location.Exterior) { return false; }
            commonInterior |= location == Location.Interior;
        }

        // The target is closed, so covering every open interval covers their
        // endpoints by continuity. An isolated contact cannot cover an interval.
        var cuts = new List<Fraction>();
        foreach (var edge in a.Lines)
        {
            a.Token.ThrowIfCancellationRequested();
            if (b.Locate(Sample.At(edge.A)) == Location.Exterior ||
                b.Locate(Sample.At(edge.B)) == Location.Exterior) { return false; }
            Split(edge, b.Boundaries, b.Lines, cuts, a.Token);
            for (int i = 1; i < cuts.Count; i++)
            {
                if (cuts[i - 1].CompareTo(cuts[i]) == 0) { continue; }
                var location = b.Locate(edge.Between(cuts[i - 1], cuts[i]), includePoints: false);
                if (location == Location.Exterior) { return false; }
                commonInterior |= location == Location.Interior;
            }
        }

        if (a.Polygons.Count == 0) { return commonInterior; }
        if (b.Polygons.Count == 0) { return false; }

        // Every bounded face of the boundary arrangement is adjacent to an edge.
        // Sampling both sides also finds excluded faces wholly inside a shell.
        foreach (var edges in new[] { a.Boundaries, b.Boundaries })
        {
            foreach (var edge in edges)
            {
                Split(edge, a.Boundaries, b.Boundaries, cuts, a.Token);
                Vertex normal = new(-edge.Direction.Y, edge.Direction.X);
                for (int i = 1; i < cuts.Count; i++)
                {
                    a.Token.ThrowIfCancellationRequested();
                    if (cuts[i - 1].CompareTo(cuts[i]) == 0) { continue; }
                    var p = edge.Between(cuts[i - 1], cuts[i]);
                    if (Uncovered(p with { Shift = normal }) || Uncovered(p with { Shift = normal * -1 })) { return false; }
                }
            }
        }
        return commonInterior;

        bool Uncovered(Sample p)
        {
            if (a.LocateArea(p) != Location.Interior) { return false; }
            if (b.LocateArea(p) == Location.Exterior) { return true; }
            commonInterior = true;
            return false;
        }
    }

    internal static void Split(Edge edge, List<Edge> first, List<Edge> second, List<Fraction> cuts,
        CancellationToken token)
    {
        cuts.Clear();
        cuts.Add(Fraction.Zero);
        cuts.Add(Fraction.One);
        foreach (var other in first)
        {
            token.ThrowIfCancellationRequested();
            edge.AddCuts(other, cuts);
        }
        foreach (var other in second)
        {
            token.ThrowIfCancellationRequested();
            edge.AddCuts(other, cuts);
        }
        cuts.Sort();
    }

    // Test containment as well as edge intersection. For separate geometries
    // the minimum is attained by a pair of points or an endpoint and an edge.
    internal static Fraction Minimum(PlanarSet a, PlanarSet b, BigInteger? threshold)
    {
        Fraction best = default;
        if (Inside(a, b) || Inside(b, a)) { return Fraction.Zero; }

        foreach (var p in a.Points)
        {
            foreach (var q in b.Points)
            {
                a.Token.ThrowIfCancellationRequested();
                if (Consider(new((p - q).Squared, 1))) { return best; }
            }
        }

        if (PointEdges(a.Points, b.Lines) || PointEdges(a.Points, b.Boundaries) ||
            PointEdges(b.Points, a.Lines) || PointEdges(b.Points, a.Boundaries) ||
            EdgePairs(a.Lines, b.Lines) || EdgePairs(a.Lines, b.Boundaries) ||
            EdgePairs(a.Boundaries, b.Lines) || EdgePairs(a.Boundaries, b.Boundaries)) { return best; }
        return best;

        bool Consider(Fraction squared)
        {
            if (best.Bottom.IsZero || squared.CompareTo(best) < 0) { best = squared; }
            return best.Top.IsZero || threshold.HasValue && best.Top <= threshold.Value * best.Bottom;
        }

        bool PointEdges(List<Vertex> points, List<Edge> edges)
        {
            foreach (var point in points)
            {
                foreach (var edge in edges)
                {
                    a.Token.ThrowIfCancellationRequested();
                    if (edge.Covers(point)) { best = Fraction.Zero; return true; }
                    if (threshold != 0 && Consider(edge.SquaredDistance(point))) { return true; }
                }
            }
            return false;
        }

        bool EdgePairs(List<Edge> left, List<Edge> right)
        {
            foreach (var x in left)
            {
                foreach (var y in right)
                {
                    a.Token.ThrowIfCancellationRequested();
                    if (x.Intersects(y)) { best = Fraction.Zero; return true; }
                    if (threshold != 0 && (Consider(x.SquaredDistance(y.A)) || Consider(x.SquaredDistance(y.B)) ||
                        Consider(y.SquaredDistance(x.A)) || Consider(y.SquaredDistance(x.B)))) { return true; }
                }
            }
            return false;
        }
    }

    private static bool Inside(PlanarSet a, PlanarSet b)
    {
        if (b.Polygons.Count == 0) { return false; }
        foreach (var point in a.Points)
        {
            if (Covered(point)) { return true; }
        }
        foreach (var edge in a.Lines)
        {
            if (Covered(edge.A)) { return true; }
        }
        foreach (var polygon in a.Polygons)
        {
            if (polygon[0].Length > 0 && Covered(polygon[0][0].A)) { return true; }
        }
        return false;

        bool Covered(Vertex point) => b.LocateArea(Sample.At(point), classifySeams: false) != Location.Exterior;
    }
}

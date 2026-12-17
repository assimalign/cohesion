using System;
using System.Collections.Generic;
using System.Linq;

using Assimalign.Cohesion.Database.Types;

namespace Assimalign.Cohesion.Database.Types.Spatial.Tests;

// Exhaust the quarter-unit lattice instead of intersecting segments. For integral
// endpoints and slopes 0, infinity and +/-1 the only possible new vertices are
// half-integral. Each open edge and every triangular cell of the arrangement of
// all such lines contains a quarter-grid point. A nearest projection is at worst
// half-integral too. All predicates and distance comparisons below are integer.
internal sealed class GridOracle
{
    private const int scale = 4;
    private readonly HashSet<(int X, int Y)> _all = [];
    private readonly HashSet<(int X, int Y)> _interior = [];
    private readonly HashSet<(int X, int Y)> _endpoints = [];

    internal double Area { get; private set; }
    internal double Length { get; private set; }
    internal SpatialValidity Validity { get; private set; }

    internal GridOracle(DatabaseGeometry shape)
    {
        Add(shape);
        _interior.ExceptWith(_endpoints);
    }

    internal bool Within(GridOracle other) => _all.IsSubsetOf(other._all) && _interior.Overlaps(other._interior);

    internal int? SquaredDistance(GridOracle other)
    {
        if (_all.Count == 0 || other._all.Count == 0) { return null; }
        if (_all.Overlaps(other._all)) { return 0; }
        int best = int.MaxValue;
        foreach (var p in _all)
        {
            foreach (var q in other._all)
            {
                int x = p.X - q.X, y = p.Y - q.Y;
                best = Math.Min(best, x * x + y * y);
            }
        }
        return best;
    }

    private static (int X, int Y) Position(DatabaseCoordinate point) =>
        (checked((int)point.X * scale), checked((int)point.Y * scale));

    private void Add(DatabaseGeometry shape)
    {
        if (shape.IsEmpty) { return; }
        switch (shape.Kind)
        {
            case DatabaseGeometryKind.Point:
                var p = Position(shape.Coordinates[0]);
                _all.Add(p);
                _interior.Add(p);
                break;
            case DatabaseGeometryKind.LineString:
                var line = Walk(shape, false);
                if (line.Count < 2) { Validity = SpatialValidity.TooFewPoints; }
                _all.UnionWith(line);
                _interior.UnionWith(line);
                Toggle(Position(shape.Coordinates[0]));
                Toggle(Position(shape.Coordinates[^1]));
                break;
            case DatabaseGeometryKind.Polygon:
                Polygon(shape);
                break;
            default:
                foreach (var child in shape.Parts) { Add(child); }
                break;
        }
    }

    private void Toggle((int X, int Y) point)
    {
        if (!_endpoints.Add(point)) { _endpoints.Remove(point); }
    }

    private HashSet<(int X, int Y)> Walk(DatabaseGeometry shape, bool ring)
    {
        var points = new HashSet<(int X, int Y)>();
        var path = shape.Coordinates;
        for (int i = 1; i < path.Length; i++)
        {
            var a = Position(path[i - 1]);
            var b = Position(path[i]);
            int x = b.X - a.X, y = b.Y - a.Y;
            int steps = Math.Max(Math.Abs(x), Math.Abs(y));
            if (x != 0 && y != 0 && Math.Abs(x) != Math.Abs(y)) { throw new InvalidOperationException(); }
            if (!ring) { Length += (x == 0 || y == 0 ? 1 : Math.Sqrt(2)) * steps / scale; }
            for (int step = 0; step < steps; step++)
            {
                if (!points.Add((a.X + step * Math.Sign(x), a.Y + step * Math.Sign(y))) && ring)
                {
                    Validity = SpatialValidity.SelfIntersection;
                }
            }
        }
        if (!ring) { points.Add(Position(path[^1])); }
        return points;
    }

    private void Polygon(DatabaseGeometry polygon)
    {
        // The generated rings are convex. Horizontal spans between the first and
        // last boundary pixels fill them exactly. Count lattice points for area.
        var covered = new HashSet<(int X, int Y)>();
        var interior = new HashSet<(int X, int Y)>();
        for (int i = 0; i < polygon.Parts.Length; i++)
        {
            var boundary = Walk(polygon.Parts[i], true);
            var filled = new HashSet<(int X, int Y)>();
            foreach (var row in boundary.GroupBy(p => p.Y))
            {
                int last = row.Max(p => p.X);
                for (int x = row.Min(p => p.X); x <= last; x++) { filled.Add((x, row.Key)); }
            }
            double area = (filled.Count - 0.5 * boundary.Count - 1) / (scale * scale);
            if (i == 0)
            {
                Area += area;
                covered.UnionWith(filled);
                interior.UnionWith(filled);
                interior.ExceptWith(boundary);
            }
            else
            {
                if (!filled.IsSubsetOf(covered)) { Validity = SpatialValidity.HoleOutsideShell; }
                Area -= area;
                interior.ExceptWith(filled);
                filled.ExceptWith(boundary);
                covered.ExceptWith(filled);
            }
        }
        _all.UnionWith(covered);
        _interior.UnionWith(interior);
    }
}

using System;
using System.Linq;

using Assimalign.Cohesion.Database.Types;

namespace Assimalign.Cohesion.Database.Types.Spatial.Tests;

// Independent exhaustive search on integer-degree points, minor arcs and
// geodesically convex polygons. Decimal rotations avoid binary trig at the
// input. The grid is coarse enough to separate contacts from positive gaps.
internal sealed class SphereOracle
{
    private const decimal tolerance = 1e-19m;
    private readonly Direction[] _vertices;
    private readonly Segment[] _edges;
    private readonly Direction _center;

    internal SphereOracle(DatabaseGeography shape)
    {
        var geometry = shape.Geometry;
        bool polygon = geometry.Kind == DatabaseGeometryKind.Polygon;
        var path = polygon ? geometry.Parts[0].Coordinates[..^1] : geometry.Coordinates;
        _vertices = path.ToArray().Select(Direction.From).ToArray();
        _edges = new Segment[polygon ? path.Length : path.Length - 1];
        for (int i = 0; i < _edges.Length; i++)
        {
            _edges[i] = new(_vertices[i], _vertices[(i + 1) % path.Length]);
        }
        _center = _vertices.Aggregate((a, b) => a + b).Unit();
    }

    internal bool Covers(SphereOracle other, bool requireInterior)
    {
        // Convexity makes vertex inclusion sufficient. The normalized vertex
        // mean witnesses strict inclusion unless the whole object is on a face.
        foreach (var p in other._vertices)
        {
            if (!Includes(p, false)) { return false; }
        }
        return !requireInterior || Includes(other._center, true);
    }

    private bool Includes(Direction p, bool strict)
    {
        if (_edges.Length == 0) { return (_vertices[0] - p).Small(); }
        if (_edges.Length == 1)
        {
            var segment = _edges[0];
            return segment.Includes(p) && (!strict || !(segment.A - p).Small() && !(segment.B - p).Small());
        }
        foreach (var edge in _edges)
        {
            var n = edge.A.Cross(edge.B);
            decimal side = n.Dot(p) * Math.Sign(n.Dot(_center));
            if (strict ? side <= tolerance : side < -tolerance) { return false; }
        }
        return true;
    }

    internal double Distance(SphereOracle other)
    {
        if (_vertices.Any(p => other.Includes(p, false)) || other._vertices.Any(p => Includes(p, false))) { return 0; }
        foreach (var edge in _edges)
        {
            foreach (var second in other._edges)
            {
                if (edge.Crosses(second)) { return 0; }
            }
        }
        double best = double.PositiveInfinity;
        foreach (var a in _vertices)
        {
            foreach (var b in other._vertices) { best = Math.Min(best, a.Angle(b)); }
            foreach (var edge in other._edges) { best = Math.Min(best, edge.Distance(a)); }
        }
        foreach (var p in other._vertices)
        {
            foreach (var edge in _edges) { best = Math.Min(best, edge.Distance(p)); }
        }
        return best;
    }

    private readonly record struct Segment(Direction A, Direction B)
    {
        // Both endpoint dot products must reach cos(arc) on this circle.
        internal bool Includes(Direction p) => Math.Abs(A.Cross(B).Dot(p)) <= tolerance &&
            A.Dot(p) >= A.Dot(B) - tolerance && B.Dot(p) >= A.Dot(B) - tolerance;

        internal bool Crosses(Segment other)
        {
            // Test both actual plane intersections, without straddle tests.
            // Collinear overlaps were already found by vertex inclusion.
            var line = A.Cross(B).Cross(other.A.Cross(other.B));
            if (line.Small()) { return false; }
            var p = line.Unit();
            var q = p * -1;
            return Includes(p) && other.Includes(p) || Includes(q) && other.Includes(q);
        }

        internal double Distance(Direction p)
        {
            // Maximize the dot product in the two endpoint basis by solving
            // its 2 by 2 Gram system. Endpoints are enumerated separately.
            decimal ab = A.Dot(B), pa = p.Dot(A), pb = p.Dot(B);
            decimal x = pa - ab * pb, y = pb - ab * pa;
            if (x < 0 || y < 0 || x + y < tolerance) { return double.PositiveInfinity; }
            return p.Angle((A * x + B * y).Unit());
        }
    }

    private readonly record struct Direction(decimal X, decimal Y, decimal Z)
    {
        private static readonly (decimal Sin, decimal Cos)[] _angles = Rotations();

        private static (decimal, decimal)[] Rotations()
        {
            const decimal sin = 0.0174524064372835128194189785m;
            const decimal cos = 0.9998476951563912391570115588m;
            var angles = new (decimal, decimal)[181];
            decimal s = 0, c = 1;
            for (int i = 0; i < angles.Length; i++)
            {
                angles[i] = (s, c);
                (s, c) = (s * cos + c * sin, c * cos - s * sin);
            }
            return angles;
        }

        internal static Direction From(DatabaseCoordinate p)
        {
            var (s, c) = _angles[(int)Math.Abs(p.X)];
            var (z, r) = _angles[(int)Math.Abs(p.Y)];
            return new(r * c, Math.Sign(p.X) * r * s, Math.Sign(p.Y) * z);
        }

        public static Direction operator +(Direction a, Direction b) => new(a.X + b.X, a.Y + b.Y, a.Z + b.Z);
        public static Direction operator -(Direction a, Direction b) => a + b * -1;
        public static Direction operator *(Direction a, decimal k) => new(a.X * k, a.Y * k, a.Z * k);

        internal bool Small() => Math.Abs(X) + Math.Abs(Y) + Math.Abs(Z) < tolerance;
        internal decimal Dot(Direction b) => X * b.X + Y * b.Y + Z * b.Z;
        internal Direction Cross(Direction b) => new(Y * b.Z - Z * b.Y, Z * b.X - X * b.Z, X * b.Y - Y * b.X);
        internal Direction Unit()
        {
            decimal square = Dot(this);
            decimal norm = (decimal)Math.Sqrt((double)square);
            return this * (2 / (norm + square / norm));
        }
        private double Norm() => Math.Sqrt((double)Dot(this));
        internal double Angle(Direction b) => 2 * Math.Atan2((this - b).Norm(), (this + b).Norm());
    }
}

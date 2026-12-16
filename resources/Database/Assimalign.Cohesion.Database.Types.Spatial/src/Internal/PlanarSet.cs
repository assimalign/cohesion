using System.Collections.Generic;
using System.Diagnostics;
using System.Threading;

using Assimalign.Cohesion.Database.Types;

namespace Assimalign.Cohesion.Database.Types.Spatial.Internal;

internal enum Location { Exterior, Boundary, Interior }

// Preserve polygon grouping. Globally applying parity to a collection would
// turn the overlap of two polygon interiors into an exterior.
[DebuggerDisplay("PlanarSet")]
[DebuggerTypeProxy(typeof(DebugView))]
internal sealed class PlanarSet
{
    internal readonly List<Vertex> Points = [];
    internal readonly List<Edge> Lines = [];
    internal readonly List<Edge> Boundaries = [];
    internal readonly List<Edge[][]> Polygons = [];
    internal readonly HashSet<Vertex> OddEndpoints = [];
    internal readonly CancellationToken Token;

    internal PlanarSet(DatabaseGeometry geometry, ExactGrid grid, CancellationToken token)
    {
        Token = token;
        Add(geometry, grid);
    }

    private void Add(DatabaseGeometry geometry, ExactGrid grid)
    {
        Token.ThrowIfCancellationRequested();
        if (geometry.IsEmpty) { return; }
        switch (geometry.Kind)
        {
            case DatabaseGeometryKind.Point:
                Points.Add(grid.Convert(geometry.Coordinates[0]));
                break;
            case DatabaseGeometryKind.LineString:
                var path = Path(geometry, grid, Token);
                if (path.Length == 0) { Points.Add(grid.Convert(geometry.Coordinates[0])); break; }
                Toggle(path[0].A);
                Toggle(path[^1].B);
                Lines.AddRange(path);
                break;
            case DatabaseGeometryKind.Polygon:
                var rings = Rings(geometry, grid, Token);
                Polygons.Add(rings);
                foreach (var ring in rings) { Boundaries.AddRange(ring); }
                break;
            default:
                foreach (var part in geometry.Parts) { Add(part, grid); }
                break;
        }
    }

    private void Toggle(Vertex p)
    {
        if (!OddEndpoints.Add(p)) { OddEndpoints.Remove(p); }
    }

    internal static Edge[][] Rings(DatabaseGeometry geometry, ExactGrid grid, CancellationToken token)
    {
        var rings = new Edge[geometry.Parts.Length][];
        for (int i = 0; i < rings.Length; i++) { rings[i] = Path(geometry.Parts[i], grid, token); }
        return rings;
    }

    internal static Edge[] Path(DatabaseGeometry geometry, ExactGrid grid, CancellationToken token)
    {
        var path = geometry.Coordinates;
        if (path.Length < 2) { return []; }
        var edges = new List<Edge>(path.Length - 1);
        var a = grid.Convert(path[0]);
        foreach (var p in path[1..])
        {
            token.ThrowIfCancellationRequested();
            var b = grid.Convert(p);
            if (a != b) { edges.Add(new(a, b)); }
            a = b;
        }
        return edges.ToArray();
    }

    internal Location Locate(Sample p, bool includePoints = true)
    {
        var area = LocateArea(p);
        if (area != Location.Exterior) { return area; }
        // A dangling end can lie in the middle of an earlier segment. Check
        // the entire endpoint set before returning the first covering line.
        // Interval samples are split at every endpoint and cannot hit one.
        if (p.Denominator.IsOne && OddEndpoints.Contains(p.Numerator)) { return Location.Boundary; }
        foreach (var edge in Lines)
        {
            Token.ThrowIfCancellationRequested();
            if (edge.Covers(p)) { return Location.Interior; }
        }
        if (!includePoints) { return Location.Exterior; }
        foreach (var point in Points)
        {
            Token.ThrowIfCancellationRequested();
            if (p.EqualsPoint(point)) { return Location.Interior; }
        }
        return Location.Exterior;
    }

    internal Location LocateArea(Sample p, bool classifySeams = true)
    {
        int boundaries = 0;
        foreach (var polygon in Polygons)
        {
            Token.ThrowIfCancellationRequested();
            var local = LocatePolygon(polygon, p, Token);
            if (local == Location.Interior) { return local; }
            if (local == Location.Boundary)
            {
                if (!classifySeams) { return local; }
                boundaries++;
            }
        }
        if (boundaries == 0) { return Location.Exterior; }
        if (boundaries > 1 && p.Shift == default && Surrounds(p)) { return Location.Interior; }
        return Location.Boundary;
    }

    // In a heterogeneous collection adjacent polygons may share an entire
    // seam. It is interior precisely when every incident sector is covered.
    private bool Surrounds(Sample p)
    {
        var rays = new List<Vertex>();
        foreach (var edge in Boundaries)
        {
            Token.ThrowIfCancellationRequested();
            if (!edge.Covers(p)) { continue; }
            if (!p.EqualsPoint(edge.B)) { rays.Add(edge.Direction); }
            if (!p.EqualsPoint(edge.A)) { rays.Add(edge.A - edge.B); }
        }
        rays.Sort(CompareAngle);
        for (int i = 0; i < rays.Count; i++)
        {
            Token.ThrowIfCancellationRequested();
            var a = rays[i];
            var b = rays[(i + 1) % rays.Count];
            int turn = a.Cross(b).Sign;
            if (turn == 0 && a.Dot(b).Sign > 0) { continue; }
            // Sum points into the smaller sector. Reverse for a reflex sector
            // and use the left normal for exactly opposite directions.
            Vertex shift = turn == 0 ? new(-a.Y, a.X) : (a + b) * turn;
            if (LocateArea(p with { Shift = shift }) == Location.Exterior) { return false; }
        }
        return true;

        static int CompareAngle(Vertex a, Vertex b)
        {
            bool upperA = a.Y.Sign > 0 || a.Y.IsZero && a.X.Sign > 0;
            bool upperB = b.Y.Sign > 0 || b.Y.IsZero && b.X.Sign > 0;
            return upperA == upperB ? -a.Cross(b).Sign : upperB.CompareTo(upperA);
        }
    }

    internal static Location LocatePolygon(Edge[][] rings, Sample p, CancellationToken token)
    {
        var shell = LocateRing(rings[0], p, token);
        if (shell != Location.Interior) { return shell; }
        for (int i = 1; i < rings.Length; i++)
        {
            var hole = LocateRing(rings[i], p, token);
            if (hole == Location.Boundary) { return hole; }
            if (hole == Location.Interior) { return Location.Exterior; }
        }
        return Location.Interior;
    }

    internal static Location LocateRing(Edge[] ring, Sample p, CancellationToken token)
    {
        bool inside = false;
        foreach (var edge in ring)
        {
            token.ThrowIfCancellationRequested();
            int side = edge.Orientation(p);
            if (side == 0 && edge.Covers(p)) { return Location.Boundary; }
            // A half-open ray counts exactly one edge at an ordinary vertex.
            if ((p.CompareY(edge.A) < 0) != (p.CompareY(edge.B) < 0) && (side > 0) == (edge.B.Y > edge.A.Y))
            {
                inside = !inside;
            }
        }
        return inside ? Location.Interior : Location.Exterior;
    }

    private sealed class DebugView
    {
        public DebugView(PlanarSet value) { }
    }
}

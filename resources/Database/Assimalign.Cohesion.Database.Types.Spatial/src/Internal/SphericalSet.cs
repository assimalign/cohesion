using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Threading;

using Assimalign.Cohesion.Database.Types;

namespace Assimalign.Cohesion.Database.Types.Spatial.Internal;

[DebuggerDisplay("SphericalSet")]
[DebuggerTypeProxy(typeof(DebugView))]
internal sealed class SphericalSet
{
    internal readonly List<Ray> Points = [];
    internal readonly List<Arc> Lines = [];
    internal readonly List<Arc> Boundaries = [];
    internal readonly List<SphericalRing[]> Polygons = [];
    internal readonly CancellationToken Token;
    private readonly HashSet<Ray> _ends = [];

    internal SphericalSet(DatabaseGeography shape, CancellationToken token)
    {
        Token = token;
        Add(shape.Geometry);
    }

    private void Add(DatabaseGeometry shape)
    {
        Token.ThrowIfCancellationRequested();
        if (shape.IsEmpty) { return; }
        switch (shape.Kind)
        {
            case DatabaseGeometryKind.Point:
                Points.Add(Ray.From(shape.Coordinates[0]));
                break;
            case DatabaseGeometryKind.LineString:
                var path = Path(shape, Token);
                if (path.Length == 0) { Points.Add(Ray.From(shape.Coordinates[0])); break; }
                Toggle(path[0].A);
                Toggle(path[^1].B);
                Lines.AddRange(path);
                break;
            case DatabaseGeometryKind.Polygon:
                var rings = Rings(shape, Token);
                Polygons.Add(rings);
                foreach (var ring in rings) { Boundaries.AddRange(ring.Edges); }
                break;
            default:
                foreach (var child in shape.Parts) { Add(child); }
                break;
        }
    }

    private void Toggle(Ray p)
    {
        if (!_ends.Add(p)) { _ends.Remove(p); }
    }

    internal static Arc[] Path(DatabaseGeometry line, CancellationToken token)
    {
        var points = line.Coordinates;
        if (points.Length < 2) { return []; }
        var edges = new List<Arc>(points.Length - 1);
        var a = Ray.From(points[0]);
        foreach (var p in points[1..])
        {
            token.ThrowIfCancellationRequested();
            var b = Ray.From(p);
            if (a == b) { continue; }
            var arc = new Arc(a, b);
            if (arc.Normal == default)
            {
                throw new SpatialException(SpatialErrorCode.AntipodalEdge, ErrorMessages.AntipodalEdge);
            }
            edges.Add(arc);
            a = b;
        }
        return edges.ToArray();
    }

    internal static SphericalRing[] Rings(DatabaseGeometry polygon, CancellationToken token)
    {
        var rings = new SphericalRing[polygon.Parts.Length];
        for (int i = 0; i < rings.Length; i++)
        {
            token.ThrowIfCancellationRequested();
            rings[i] = SphericalRing.Create(Path(polygon.Parts[i], token), token);
            if (Math.Abs(rings[i].SignedArea) == 2 * Math.PI)
            {
                throw new SpatialException(SpatialErrorCode.AmbiguousHemisphere, ErrorMessages.AmbiguousHemisphere);
            }
        }
        return rings;
    }

    internal static Location LocatePolygon(SphericalRing[] rings, Ray p, CancellationToken token, Ray shift = default)
    {
        var shell = rings[0].Locate(p, token, shift);
        if (shell != Location.Interior) { return shell; }
        for (int i = 1; i < rings.Length; i++)
        {
            token.ThrowIfCancellationRequested();
            var hole = rings[i].Locate(p, token, shift);
            if (hole == Location.Boundary) { return hole; }
            if (hole == Location.Interior) { return Location.Exterior; }
        }
        return Location.Interior;
    }

    internal Location AreaAt(Ray p, Ray shift = default, bool classifySeams = false)
    {
        int count = 0;
        foreach (var polygon in Polygons)
        {
            var location = LocatePolygon(polygon, p, Token, shift);
            if (location == Location.Interior) { return location; }
            if (location == Location.Boundary)
            {
                if (!classifySeams) { return location; }
                count++;
            }
        }
        if (count == 0) { return Location.Exterior; }
        return count > 1 && Surrounded(p) ? Location.Interior : Location.Boundary;
    }

    internal Location Locate(Ray p, bool interval = false)
    {
        var area = AreaAt(p, classifySeams: true);
        if (area != Location.Exterior) { return area; }
        if (!interval && _ends.Contains(p)) { return Location.Boundary; }
        foreach (var line in Lines)
        {
            Token.ThrowIfCancellationRequested();
            if (line.Covers(p)) { return Location.Interior; }
        }
        return !interval && Points.Contains(p) ? Location.Interior : Location.Exterior;
    }

    // Sort outgoing tangents in the plane perpendicular to p. A shared
    // polygon boundary disappears exactly when all the sectors are filled.
    private bool Surrounded(Ray p)
    {
        var rays = new List<Ray>();
        foreach (var edge in Boundaries)
        {
            Token.ThrowIfCancellationRequested();
            if (!edge.Covers(p)) { continue; }
            var tangent = edge.Normal.Cross(p);
            if (!p.Same(edge.B)) { rays.Add(tangent); }
            if (!p.Same(edge.A)) { rays.Add(-tangent); }
        }
        var reference = rays[0];
        rays.Sort(Compare);
        for (int i = 0; i < rays.Count; i++)
        {
            Token.ThrowIfCancellationRequested();
            var a = rays[i];
            var b = rays[(i + 1) % rays.Count];
            int turn = p.Side(a, b);
            if (turn == 0 && a.Dot(b).Sign > 0) { continue; }
            Ray shift = turn == 0 ? p.Cross(a) : turn > 0 ? a + b : -(a + b);
            if (AreaAt(p, shift) == Location.Exterior) { return false; }
        }
        return true;

        bool Upper(Ray a)
        {
            int turn = p.Side(reference, a);
            return turn > 0 || turn == 0 && reference.Dot(a).Sign > 0;
        }

        int Compare(Ray a, Ray b) => Upper(a) == Upper(b) ? -p.Side(a, b) : Upper(b).CompareTo(Upper(a));
    }

    private sealed class DebugView
    {
        public DebugView(SphericalSet value) { }
    }
}

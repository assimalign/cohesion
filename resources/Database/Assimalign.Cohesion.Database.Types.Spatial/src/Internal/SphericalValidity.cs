using System.Collections.Generic;
using System.Threading;

using Assimalign.Cohesion.Database.Types;

namespace Assimalign.Cohesion.Database.Types.Spatial.Internal;

internal static class SphericalValidity
{
    internal static SpatialValidity Check(DatabaseGeometry geometry, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        switch (geometry.Kind)
        {
            case DatabaseGeometryKind.Point:
                return SpatialValidity.Valid;
            case DatabaseGeometryKind.LineString:
                return geometry.IsEmpty || SphericalSet.Path(geometry, token).Length > 0
                    ? SpatialValidity.Valid : SpatialValidity.TooFewPoints;
            case DatabaseGeometryKind.Polygon:
                return Polygon(geometry, SphericalSet.Rings(geometry, token), token);
        }

        var polygons = new List<SphericalRing[]>();
        foreach (var part in geometry.Parts)
        {
            token.ThrowIfCancellationRequested();
            if (geometry.Kind != DatabaseGeometryKind.MultiPolygon || part.IsEmpty)
            {
                var reason = Check(part, token);
                if (reason != SpatialValidity.Valid) { return reason; }
                continue;
            }
            var rings = SphericalSet.Rings(part, token);
            var result = Polygon(part, rings, token);
            if (result != SpatialValidity.Valid) { return result; }
            foreach (var previous in polygons)
            {
                if (Overlap(rings, previous, token)) { return SpatialValidity.OverlappingPolygons; }
            }
            polygons.Add(rings);
        }
        return SpatialValidity.Valid;
    }

    private static SpatialValidity Polygon(DatabaseGeometry polygon, SphericalRing[] rings, CancellationToken token)
    {
        var parents = new int[rings.Length];
        for (int i = 0; i < rings.Length; i++)
        {
            var points = polygon.Parts[i].Coordinates;
            if (points.Length < 4) { return SpatialValidity.TooFewPoints; }
            if (Ray.From(points[0]) != Ray.From(points[^1])) { return SpatialValidity.RingNotClosed; }
            var edges = rings[i].Edges;
            if (edges.Length < 3) { return SpatialValidity.TooFewPoints; }
            if (!Simple(edges, token) || rings[i].SignedArea == 0) { return SpatialValidity.SelfIntersection; }

            // A cycle in the graph of distinct contact junctions separates
            // the interior. A multi-way contact at one vertex is one junction.
            parents[i] = i;
            var junctions = new Dictionary<Ray, int>();
            for (int j = 0; j < i; j++)
            {
                if (CrossOrOverlap(edges, rings[j].Edges, token, junctions, j)) { return SpatialValidity.SelfIntersection; }
                var relation = Relative(edges, rings[j], token);
                if (relation == Location.Boundary) { return SpatialValidity.SelfIntersection; }
                if (j == 0)
                {
                    if (relation == Location.Exterior) { return SpatialValidity.HoleOutsideShell; }
                }
                else if (relation == Location.Interior || Relative(rings[j].Edges, rings[i], token) == Location.Interior)
                {
                    return SpatialValidity.NestedHoles;
                }
            }
            foreach (int index in junctions.Values)
            {
                token.ThrowIfCancellationRequested();
                int x = Root(i), y = Root(index);
                if (x == y) { return SpatialValidity.DisconnectedInterior; }
                parents[x] = y;
            }
        }
        return SpatialValidity.Valid;

        int Root(int index)
        {
            while (parents[index] != index)
            {
                parents[index] = parents[parents[index]];
                index = parents[index];
            }
            return index;
        }
    }

    private static bool Simple(Arc[] ring, CancellationToken token)
    {
        for (int i = 0; i < ring.Length; i++)
        {
            var a = ring[i];
            for (int j = i + 1; j < ring.Length; j++)
            {
                token.ThrowIfCancellationRequested();
                var b = ring[j];
                if (i + 1 == j || i == 0 && j == ring.Length - 1)
                {
                    if (a.Normal.Cross(b.Normal) == default && a.Normal.Dot(b.Normal).Sign < 0) { return false; }
                }
                else if (a.Intersects(b)) { return false; }
            }
        }
        return true;
    }

    private static bool CrossOrOverlap(Arc[] left, Arc[] right, CancellationToken token,
        Dictionary<Ray, int>? junctions = null, int index = 0)
    {
        foreach (var a in left)
        {
            foreach (var b in right)
            {
                token.ThrowIfCancellationRequested();
                if (!a.Intersects(b)) { continue; }
                Ray contact = default;
                if (b.Covers(a.A)) { contact = a.A; }
                if (b.Covers(a.B))
                {
                    if (contact != default) { return true; }
                    contact = a.B;
                }
                if (a.Covers(b.A))
                {
                    if (contact != default && contact != b.A) { return true; }
                    contact = b.A;
                }
                if (a.Covers(b.B))
                {
                    if (contact != default && contact != b.B) { return true; }
                    contact = b.B;
                }
                if (contact == default) { return true; }
                junctions?.TryAdd(contact, index);
            }
        }
        return false;
    }

    private static Location Relative(Arc[] path, SphericalRing ring, CancellationToken token)
    {
        var cuts = new List<Ray>();
        Location? result = null;
        foreach (var edge in path)
        {
            foreach (var p in SphericalRelations.Intervals(edge, ring.Edges, [], cuts, token))
            {
                var location = ring.Locate(p, token);
                if (result.HasValue && result != location) { return Location.Boundary; }
                result = location;
            }
        }
        return result ?? Location.Exterior;
    }

    private static bool Overlap(SphericalRing[] left, SphericalRing[] right, CancellationToken token)
    {
        foreach (var a in left)
        {
            foreach (var b in right)
            {
                if (CrossOrOverlap(a.Edges, b.Edges, token)) { return true; }
            }
        }
        return Inside(left, right) || Inside(right, left);

        bool Inside(SphericalRing[] path, SphericalRing[] target)
        {
            var edges = new List<Arc>();
            foreach (var ring in target) { edges.AddRange(ring.Edges); }
            var cuts = new List<Ray>();
            foreach (var ring in path)
            {
                foreach (var edge in ring.Edges)
                {
                    foreach (var p in SphericalRelations.Intervals(edge, edges, [], cuts, token))
                    {
                        if (SphericalSet.LocatePolygon(target, p, token) == Location.Interior) { return true; }
                    }
                }
            }
            return false;
        }
    }
}

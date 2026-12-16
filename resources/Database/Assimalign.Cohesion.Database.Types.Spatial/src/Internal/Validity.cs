using System.Collections.Generic;
using System.Threading;

using Assimalign.Cohesion.Database.Types;

namespace Assimalign.Cohesion.Database.Types.Spatial.Internal;

internal static class Validity
{
    internal static SpatialValidity Check(DatabaseGeometry geometry, ExactGrid grid, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        switch (geometry.Kind)
        {
            case DatabaseGeometryKind.Point:
                return SpatialValidity.Valid;
            case DatabaseGeometryKind.LineString:
                if (geometry.IsEmpty) { return SpatialValidity.Valid; }
                foreach (var p in geometry.Coordinates)
                {
                    token.ThrowIfCancellationRequested();
                    if (p != geometry.Coordinates[0]) { return SpatialValidity.Valid; }
                }
                return SpatialValidity.TooFewPoints;
            case DatabaseGeometryKind.Polygon:
                return Polygon(geometry, grid, token);
        }

        var polygons = new List<Edge[][]>();
        foreach (var part in geometry.Parts)
        {
            var result = Check(part, grid, token);
            if (result != SpatialValidity.Valid) { return result; }
            if (geometry.Kind != DatabaseGeometryKind.MultiPolygon || part.IsEmpty) { continue; }

            var current = PlanarSet.Rings(part, grid, token);
            foreach (var previous in polygons)
            {
                if (Overlap(current, previous, token)) { return SpatialValidity.OverlappingPolygons; }
            }
            polygons.Add(current);
        }
        return SpatialValidity.Valid;
    }

    private static SpatialValidity Polygon(DatabaseGeometry geometry, ExactGrid grid, CancellationToken token)
    {
        var rings = PlanarSet.Rings(geometry, grid, token);
        var parents = new int[rings.Length];
        for (int i = 0; i < rings.Length; i++)
        {
            var points = geometry.Parts[i].Coordinates;
            if (points.Length < 4) { return SpatialValidity.TooFewPoints; }
            if (points[0] != points[^1]) { return SpatialValidity.RingNotClosed; }
            if (rings[i].Length < 3) { return SpatialValidity.TooFewPoints; }
            if (!Simple(rings[i], token)) { return SpatialValidity.SelfIntersection; }
            parents[i] = i;
            var contacts = new Dictionary<Vertex, int>();
            var touches = new HashSet<Vertex>();
            for (int j = 0; j < i; j++)
            {
                if (CrossOrOverlap(rings[i], rings[j], touches, token)) { return SpatialValidity.SelfIntersection; }
                var relation = RelativeToRing(rings[i], rings[j], token);
                if (relation == Location.Boundary) { return SpatialValidity.SelfIntersection; }
                if (j == 0)
                {
                    if (relation == Location.Exterior) { return SpatialValidity.HoleOutsideShell; }
                }
                else if (relation == Location.Interior || RelativeToRing(rings[j], rings[i], token) == Location.Interior)
                {
                    return SpatialValidity.NestedHoles;
                }
                foreach (var point in touches) { contacts.TryAdd(point, j); }
                touches.Clear();
            }
            // Connect the ring to each distinct prior contact just once. Several
            // rings tangent at the same vertex constitute one junction, not a cycle.
            foreach (int index in contacts.Values)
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

    private static bool Simple(Edge[] ring, CancellationToken token)
    {
        for (int i = 0; i < ring.Length; i++)
        {
            for (int j = i + 1; j < ring.Length; j++)
            {
                token.ThrowIfCancellationRequested();
                var a = ring[i];
                var b = ring[j];
                if (i + 1 == j || i == 0 && j == ring.Length - 1)
                {
                    // A reversal of adjacent collinear edges retraces a nonzero interval.
                    if (a.Direction.Cross(b.Direction).IsZero && a.Direction.Dot(b.Direction).Sign < 0) { return false; }
                }
                else if (a.Intersects(b)) { return false; }
            }
        }
        return true;
    }

    // A contact has exactly one endpoint common to both closed segments. No
    // common endpoint implies a proper crossing, two imply a collinear overlap.
    private static bool CrossOrOverlap(Edge[] first, Edge[] second, HashSet<Vertex>? contacts, CancellationToken token)
    {
        foreach (var a in first)
        {
            foreach (var b in second)
            {
                token.ThrowIfCancellationRequested();
                if (!a.Intersects(b)) { continue; }
                Vertex? contact = null;
                if (b.Covers(a.A)) { contact = a.A; }
                if (b.Covers(a.B))
                {
                    if (contact.HasValue) { return true; }
                    contact = a.B;
                }
                if (a.Covers(b.A))
                {
                    if (contact.HasValue && contact != b.A) { return true; }
                    contact = b.A;
                }
                if (a.Covers(b.B))
                {
                    if (contact.HasValue && contact != b.B) { return true; }
                    contact = b.B;
                }
                if (!contact.HasValue) { return true; }
                contacts?.Add(contact.Value);
            }
        }
        return false;
    }

    // Once proper crossings and overlaps are excluded, only the other ring's
    // vertices can cut an edge. Test the open intervals between those vertices.
    private static Location RelativeToRing(Edge[] path, Edge[] ring, CancellationToken token)
    {
        Location? result = null;
        foreach (var p in Samples(path, [ring], token))
        {
            var location = PlanarSet.LocateRing(ring, p, token);
            if (result.HasValue && result != location) { return Location.Boundary; }
            result = location;
        }
        return result ?? Location.Exterior;
    }

    private static IEnumerable<Sample> Samples(Edge[] path, Edge[][] rings, CancellationToken token)
    {
        var cuts = new List<Fraction>();
        foreach (var edge in path)
        {
            cuts.Clear();
            cuts.Add(Fraction.Zero);
            cuts.Add(Fraction.One);
            foreach (var ring in rings)
            {
                foreach (var other in ring)
                {
                    token.ThrowIfCancellationRequested();
                    edge.AddCuts(other, cuts);
                }
            }
            cuts.Sort();
            for (int i = 1; i < cuts.Count; i++)
            {
                if (cuts[i - 1].CompareTo(cuts[i]) != 0) { yield return edge.Between(cuts[i - 1], cuts[i]); }
            }
        }
    }

    private static bool Overlap(Edge[][] first, Edge[][] second, CancellationToken token)
    {
        foreach (var a in first)
        {
            foreach (var b in second)
            {
                if (CrossOrOverlap(a, b, null, token)) { return true; }
            }
        }
        return InteriorContact(first, second, token) || InteriorContact(second, first, token);
    }

    private static bool InteriorContact(Edge[][] first, Edge[][] second, CancellationToken token)
    {
        foreach (var ring in first)
        {
            foreach (var p in Samples(ring, second, token))
            {
                if (PlanarSet.LocatePolygon(second, p, token) == Location.Interior) { return true; }
            }
        }
        return false;
    }
}

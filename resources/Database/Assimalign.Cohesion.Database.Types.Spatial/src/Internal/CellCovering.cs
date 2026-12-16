using System;
using System.Collections.Generic;
using System.Threading;

using Assimalign.Cohesion.Database.Types;

namespace Assimalign.Cohesion.Database.Types.Spatial.Internal;

internal static class CellCovering
{
    internal static SpatialCell[] Build(SpatialCellIndex index, DatabaseGeometry shape, double distance,
        CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        if (shape.Srid != index.Srid) { throw new SpatialException(SpatialErrorCode.MixedSrid, ErrorMessages.MixedSrid); }
        GeographyInput.Threshold(distance);
        if (shape.IsEmpty) { return []; }

        var rectangles = new List<CellRectangle>();
        long padding = index.IsGeography ? Padding(index, distance) : 0;
        Visit(shape);
        if (rectangles.Count == 1)
        {
            var box = rectangles[0];
            if (box.Left == box.Right && box.Bottom == box.Top)
            {
                return [new CellGrid(box.Face, box.Left, box.Bottom, SpatialCell.MaxLevel).Encode()];
            }
        }
        return Subdivide(rectangles, index.CoveringLimit, index.IsGeography, token);

        void Visit(DatabaseGeometry component)
        {
            token.ThrowIfCancellationRequested();
            if (component.IsEmpty) { return; }
            if (component.Kind > DatabaseGeometryKind.Polygon)
            {
                foreach (var part in component.Parts) { Visit(part); }
                return;
            }
            if (index.IsGeography)
            {
                var shell = component.Kind == DatabaseGeometryKind.Polygon ? component.Parts[0] : component;
                CellRectangle.AddGeography(rectangles, shell.Coordinates, padding, token);
            }
            else
            {
                var (min, max) = PlanarGeometry.Envelope(component, token)!.Value;
                var x = new PlanarAxis(index.Min.X, index.Max.X);
                var y = new PlanarAxis(index.Min.Y, index.Max.Y);
                rectangles.Add(new(0, x.Leaf(min.X, -distance), y.Leaf(min.Y, -distance),
                    x.Leaf(max.X, distance), y.Leaf(max.Y, distance)));
            }
        }
    }

    private static long Padding(SpatialCellIndex index, double distance)
    {
        // Include SphericalGeography.Intersects even when the caller requests no buffer.
        // Round up before division for subnormal spherical radii and distances.
        double angle = double.BitIncrement(distance) / index.DistanceScale;
        return (long)Math.Ceiling(Math.Min(2, (angle + SpatialCellIndex.AngleGuard) * 2.5) * CubeVector.Scale);
    }

    // Keep the pending and terminal cells within a single budget. Even with
    // no room for an extra cell, a single-child descent can still reach a leaf.
    private static SpatialCell[] Subdivide(List<CellRectangle> boxes, int limit, bool geography, CancellationToken token)
    {
        var pending = new Queue<CellGrid>();
        var result = new List<SpatialCell>();
        for (int face = 0; face < (geography ? 6 : 1); face++)
        {
            var root = new CellGrid(face, 0, 0, 0);
            if (Overlap(root) != 0) { pending.Enqueue(root); }
        }

        Span<CellGrid> children = stackalloc CellGrid[4];
        while (pending.TryDequeue(out var cell))
        {
            token.ThrowIfCancellationRequested();
            if (cell.Level == SpatialCell.MaxLevel || Overlap(cell) == 2)
            {
                result.Add(cell.Encode());
                continue;
            }

            int count = 0;
            for (int quadrant = 0; quadrant < 4; quadrant++)
            {
                var child = new CellGrid(cell.Face, 2 * cell.X + (quadrant & 1),
                    2 * cell.Y + (quadrant >> 1), cell.Level + 1);
                if (Overlap(child) != 0) { children[count++] = child; }
            }
            if (result.Count + pending.Count + count > limit)
            {
                result.Add(cell.Encode());
                continue;
            }
            foreach (var child in children[..count]) { pending.Enqueue(child); }
        }
        result.Sort();
        return result.ToArray();

        // Zero for disjoint, one for a partial overlap, two for full coverage.
        int Overlap(CellGrid cell)
        {
            int width = CellGrid.Size >> cell.Level;
            int x = cell.X * width, y = cell.Y * width;
            int overlap = 0;
            foreach (var box in boxes)
            {
                token.ThrowIfCancellationRequested();
                if (box.Face != cell.Face || box.Left >= x + width || box.Bottom >= y + width ||
                    box.Right < x || box.Top < y) { continue; }
                if (box.Left <= x && box.Bottom <= y && box.Right >= x + width - 1 && box.Top >= y + width - 1)
                {
                    return 2;
                }
                overlap = 1;
            }
            return overlap;
        }
    }
}

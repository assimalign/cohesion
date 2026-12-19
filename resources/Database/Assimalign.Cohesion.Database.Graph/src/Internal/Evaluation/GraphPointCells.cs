using System;
using System.Buffers.Binary;
using System.Linq;
using System.Threading;

using Assimalign.Cohesion.Database.Graph.Catalog;
using Assimalign.Cohesion.Database.Graph.Protocol;
using Assimalign.Cohesion.Database.Indexing;
using Assimalign.Cohesion.Database.Types;
using Assimalign.Cohesion.Database.Types.Spatial;

namespace Assimalign.Cohesion.Database.Graph.Internal;

internal static class GraphPointCells
{
    // Both geographic SRIDs use the same horizontal projection. Only the
    // B-tree prefix distinguishes their keys. Cover distances are radians.
    private static readonly SpatialCellIndex _sphere = SpatialCellIndex.CreateGeography(radius: 1);

    internal static IndexKey? Member(GraphIndexMetadata index, GraphRecord record)
    {
        if (index.ElementKind == GraphIndexElementKind.Node
            ? record.LabelIds is null || !record.LabelIds.Contains(index.DefinitionIds[0])
            : record.Relationship is null || record.TypeId != index.DefinitionIds[0]) { return null; }
        var properties = record.Node?.Properties ?? record.Relationship!.Value.Properties;
        if (!properties.TryGetValue(index.Properties[0], out var value) || value is not GraphPoint point) { return null; }
        var grid = Grid(point.Srid, index.Extent!);
        return Key(point.Srid, grid.CellAt(Clamp(grid, point.X, point.Y)).Id, record.Id);
    }

    internal static IndexKey Key(int srid, ulong cell, ulong element)
    {
        byte[] bytes = new byte[20];
        BinaryPrimitives.WriteInt32BigEndian(bytes, srid);
        BinaryPrimitives.WriteUInt64BigEndian(bytes.AsSpan(4), cell);
        BinaryPrimitives.WriteUInt64BigEndian(bytes.AsSpan(12), element);
        return new IndexKey(bytes);
    }

    private static SpatialCellIndex Grid(int srid, GraphPointExtent extent) => srid is 4326 or 4979 ? _sphere
        : SpatialCellIndex.CreatePlanar(new(extent.MinX, extent.MinY), new(extent.MaxX, extent.MaxY), srid);

    private static DatabaseCoordinate Clamp(SpatialCellIndex grid, double x, double y)
        => new(Math.Clamp(x, grid.Min.X, grid.Max.X), Math.Clamp(y, grid.Min.Y, grid.Max.Y));

    // A null cover requests the ordinary scan. An empty cover proves no match.
    internal static SpatialKeyRange[]? Cover(GraphPointExtent extent, GraphPoint point, GraphPoint? upper,
        double? distance, CancellationToken token)
    {
        var grid = Grid(point.Srid, extent);
        if (upper is null && distance is null)
        { return [grid.CellAt(Clamp(grid, point.X, point.Y)).LeafRange]; }

        if (upper is not null && (point.Srid != upper.Srid || point.Y > upper.Y ||
            !grid.IsGeography && point.X > upper.X || point.Srid is 4979 or 9157 && point.Z > upper.Z)) { return []; }

        SpatialCell[] cells;
        if (grid.IsGeography)
        {
            DatabaseCoordinate center = point.Coordinate;
            double angle;
            if (upper is not null)
            {
                // Travel along a meridian and then a parallel. Its length is
                // bounded by |delta latitude| + |delta longitude| on a unit sphere.
                double width = upper.X - point.X;
                if (point.X > upper.X) { width += 360; }
                double longitude = point.X + width * 0.5;
                if (longitude > 180) { longitude -= 360; }
                center = new(longitude, (point.Y + upper.Y) * 0.5);
                angle = (width + (upper.Y - point.Y)) * (Math.PI / 360);
            }
            else
            {
                double radius = SphericalGeography.Neo4jRadius;
                double limit = distance!.Value;
                if (point.Srid == 4979)
                {
                    // |dz| <= limit, so the mean height differs from the
                    // query height by at most limit/2. Allow for cancellation
                    // around -R before using this lower bound as a divisor.
                    double height = point.Z!.Value;
                    double guard = (radius + Math.Abs(height) + limit) * 1e-14;
                    radius = Math.Abs(radius + height) - limit * 0.5 - guard;
                    if (!(radius > 0)) { return null; }
                }
                angle = limit / radius;
            }
            // Spatial adds its own angular guard and rounds the padding out.
            if (angle >= Math.PI / 2) { return null; }
            var shape = DatabaseGeography.Create(DatabaseGeometry.Create(DatabaseGeometryKind.Point, [center], srid: grid.Srid));
            cells = grid.Cover(shape, double.BitIncrement(angle), token);
        }
        else
        {
            DatabaseCoordinate lower, higher;
            if (upper is not null)
            {
                lower = Clamp(grid, point.X, point.Y);
                higher = Clamp(grid, upper.X, upper.Y);
            }
            else
            {
                // Widen the rounded subtraction used in the residual and both
                // endpoints before clipping. Clamp the region even if wholly outside.
                double r = double.BitIncrement(distance!.Value);
                lower = Clamp(grid, double.BitDecrement(point.X - r), double.BitDecrement(point.Y - r));
                higher = Clamp(grid, double.BitIncrement(point.X + r), double.BitIncrement(point.Y + r));
            }
            if (lower == grid.Min && higher == grid.Max) { return null; }
            if (lower == higher) { return [grid.CellAt(lower).LeafRange]; }
            // Spatial covers the full planar envelope of a line.
            cells = grid.Cover(DatabaseGeometry.Create(DatabaseGeometryKind.LineString, [lower, higher], srid: grid.Srid),
                cancellationToken: token);
        }

        // Stored points are always leaves. The general Ranges operation also
        // seeks ancestor singletons for multi-level shapes, which cannot occur here.
        var ranges = new SpatialKeyRange[cells.Length];
        ulong covered = 0;
        for (int i = 0; i < cells.Length; i++)
        {
            ranges[i] = cells[i].LeafRange;
            covered += 1UL << (2 * (SpatialCell.MaxLevel - cells[i].Level));
        }
        return covered >= (grid.IsGeography ? 6UL : 1UL) << 60 ? null : ranges;
    }
}

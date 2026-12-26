using System;
using System.Threading;

using Assimalign.Cohesion.Database.Indexing;
using Assimalign.Cohesion.Database.Sql.Language;
using Assimalign.Cohesion.Database.Types;
using Assimalign.Cohesion.Database.Types.Spatial;

namespace Assimalign.Cohesion.Database.Sql.Internal;

internal static class SqlSpatialIndex
{
    // Stored keys. Changing the budget or covering requires a rebuild.
    internal const int CoveringLimit = 10;
    internal static readonly IndexKey Overflow = IndexKey.FromUInt64(0);

    // Every row has a posting, so a distance order can also find the rows without a distance.
    // The greatest cell id starts with face 5. No cell range reaches these keys.
    internal static readonly IndexKey Null = IndexKey.FromUInt64(ulong.MaxValue);
    internal static readonly IndexKey Empty = IndexKey.FromUInt64(ulong.MaxValue - 1);

    internal static SqlCatalogSpatial Declare(SqlCatalogColumn column, SqlSpatialExtent? extent)
    {
        if (column.Type.Type == DatabaseType.Geography)
        {
            if (extent.HasValue) { throw new SqlPlanningException("CS05113", ErrorMessages.GeographyIndexExtent); }
            return new SqlCatalogSpatial(Extent: null);
        }
        if (column.Type.Type != DatabaseType.Geometry)
        { throw new SqlPlanningException("CS05111", ErrorMessages.SpatialIndexColumn); }
        if (column.Spatial?.Srid is not int srid)
        { throw new SqlPlanningException("CS05112", ErrorMessages.SpatialIndexSrid); }
        if (extent is null && srid != 4326)
        { throw new SqlPlanningException("CS05113", ErrorMessages.SpatialIndexExtent); }
        return new(extent is { } box ? (box.XMin, box.YMin, box.XMax, box.YMax) : (-180, -90, 180, 90));
    }

    internal static SpatialCellIndex Grid(SqlCatalogSpatial spatial, SqlCatalogColumn column)
        => spatial.Extent is { } box
            ? SpatialCellIndex.CreatePlanar(new(box.XMin, box.YMin), new(box.XMax, box.YMax), column.Spatial!.Srid!.Value, CoveringLimit)
            : SpatialCellIndex.CreateGeography(4326, coveringLimit: CoveringLimit);

    internal static PostingTerm[] Terms(SpatialCellIndex grid, object? value, CancellationToken token)
    {
        if (value is null) { return [new(Null, default)]; }
        if (SqlSpatial.Shape(value).IsEmpty) { return [new(Empty, default)]; }

        bool overflow = false;
        SpatialCell[] cells;
        if (value is DatabaseGeography earth)
        {
            // SphericalSet can reject an antipodal edge or a half-sphere ring.
            // A whole-sphere cover forces every probe to evaluate such rows.
            cells = grid.Cover(earth, SphericalGeography.IsValid(earth, out _, token) ? 0 : double.MaxValue, token);
        }
        else
        {
            var shape = (DatabaseGeometry)value;
            cells = PlanarCover(grid, shape, 0, token, out overflow, stored: true);
            // ST_Covers may need an extra collection level even for disjoint sets.
            if (shape.Kind == DatabaseGeometryKind.GeometryCollection && !CanWrap(shape, token))
            { cells = [grid.CellAt(grid.Min, 0)]; }
        }

        var terms = new PostingTerm[cells.Length + (overflow ? 1 : 0)];
        int next = 0;
        if (overflow) { terms[next++] = new(Overflow, default); }
        foreach (var cell in cells) { terms[next++] = new(IndexKey.FromUInt64(cell.Id), default); }
        return terms;
    }

    // SQL && compares the entire envelope, including gaps between components.
    // The diagonal has exactly that rectangle as its shared planar covering.
    internal static SpatialCell[] PlanarCover(SpatialCellIndex grid, DatabaseGeometry shape, double distance,
        CancellationToken token, out bool overflow, bool stored = false)
    {
        var (low, high) = PlanarGeometry.Envelope(shape, token)!.Value;
        overflow = Beyond(-low.X, distance, -grid.Min.X) || Beyond(-low.Y, distance, -grid.Min.Y) ||
            Beyond(high.X, distance, grid.Max.X) || Beyond(high.Y, distance, grid.Max.Y);
        if (stored && (high.X < grid.Min.X || high.Y < grid.Min.Y || low.X > grid.Max.X || low.Y > grid.Max.Y))
        { return []; }
        if (!overflow && shape.Kind <= DatabaseGeometryKind.Polygon) { return grid.Cover(shape, distance, token); }
        DatabaseCoordinate Clip(DatabaseCoordinate p) =>
            new(Math.Clamp(p.X, grid.Min.X, grid.Max.X), Math.Clamp(p.Y, grid.Min.Y, grid.Max.Y));
        var a = Clip(low);
        var b = Clip(high);
        var envelope = a == b ? DatabaseGeometry.Create(DatabaseGeometryKind.Point, [a], srid: grid.Srid)
            : DatabaseGeometry.Create(DatabaseGeometryKind.LineString, [a, b], srid: grid.Srid);
        return grid.Cover(envelope, distance, token);
    }

    // If the sum rounds to the closed edge, recover the sign of the discarded
    // low bits with FastTwoSum. Even a subnormal buffer can cross that edge.
    private static bool Beyond(double value, double distance, double edge)
    {
        double sum = value + distance;
        if (sum != edge) { return sum > edge; }
        return Math.Abs(value) >= distance ? value - sum + distance > 0 : distance - sum + value > 0;
    }

    // Types admits depth 32, 65,536 positions and 4,096 parts, and a wrapped
    // shape counts twice. A larger shape takes the whole extent as its cover.
    internal static bool CanWrap(DatabaseGeometry shape, CancellationToken token)
    {
        int positions = 0, parts = 0;
        return Visit(shape, 1);

        bool Visit(DatabaseGeometry part, int depth)
        {
            token.ThrowIfCancellationRequested();
            positions += part.Coordinates.Length;
            if (depth >= 32 || positions > 32768 || ++parts > 2048) { return false; }
            foreach (var child in part.Parts)
            {
                if (!Visit(child, depth + 1)) { return false; }
            }
            return true;
        }
    }
}

using System;
using System.Linq;

using Shouldly;
using Xunit;

using Assimalign.Cohesion.Database.Types;

namespace Assimalign.Cohesion.Database.Types.Spatial.Tests;

public sealed class CellCoveringTests
{
    [Fact(DisplayName = "Cohesion Test [Database.Types.Spatial] - 50000 planar covers contain vertices, edge and interior samples")]
    public void Cover_PlanarShapes_ShouldRespectEveryBudget()
    {
        var random = new Random(81873);
        for (int i = 0; i < 50_000; i++)
        {
            var index = SpatialCellIndex.CreatePlanar(new(-10, -10), new(4100, 4100), coveringLimit: random.Next(1, 65));
            var origin = CellData.PlanarPosition(random, i);
            int side = random.Next(1, 33);
            var triangle = CellData.Triangle(origin, side);
            var shape = i % 2 == 0 ? triangle : GridShapes.Next(random);
            double distance = i % 3 == 0 ? random.NextDouble() * 3 : 0;

            var cells = index.Cover(shape, distance);
            CheckBudget(index, cells, index.Cover(shape, distance));
            Visit(shape);
            if (shape == triangle)
            {
                Check(new(origin.X + side / 3.0, origin.Y + side / 3.0));
                Check(new(origin.X - distance, origin.Y));
            }

            void Visit(DatabaseGeometry part)
            {
                var path = part.Coordinates;
                for (int j = 0; j < path.Length; j++)
                {
                    Check(path[j]);
                    if (j == 0) { continue; }
                    double t = random.NextDouble();
                    Check(new(path[j - 1].X + t * (path[j].X - path[j - 1].X),
                        path[j - 1].Y + t * (path[j].Y - path[j - 1].Y)));
                }
                foreach (var child in part.Parts) { Visit(child); }
            }

            void Check(DatabaseCoordinate p) => CheckSample(index, cells, p, i);
        }
    }

    [Fact(DisplayName = "Cohesion Test [Database.Types.Spatial] - 50000 globe covers contain minor arcs, convex interiors and buffered samples")]
    public void Cover_GreatCircleShapes_ShouldRespectEveryBudget()
    {
        var random = new Random(82839);
        for (int i = 0; i < 50_000; i++)
        {
            var p = CellData.GeographicPosition(random, i);
            var shape = (i % 5) switch
            {
                0 => CellData.GeographicRegion(p, random.Next(1, 29)),
                1 => DatabaseGeography.Create(DatabaseGeometry.Create(DatabaseGeometryKind.LineString,
                    [p, new(random.NextDouble() * 360 - 180, random.NextDouble() * 180 - 90)])),
                _ => SphereShapes.Next(random, random.Next(4))
            };
            var index = SpatialCellIndex.CreateGeography(shape.Srid, 1, random.Next(6, 65));
            double distance = i % 3 == 0 ? random.NextDouble() / 8 : 0;

            var cells = index.Cover(shape, distance);
            CheckBudget(index, cells, index.Cover(shape, distance));
            var geometry = shape.Geometry;
            bool polygon = geometry.Kind == DatabaseGeometryKind.Polygon;
            var path = polygon ? geometry.Parts[0].Coordinates : geometry.Coordinates;
            double x = 0, y = 0, z = 0;
            for (int j = 0; j < path.Length; j++)
            {
                Check(path[j]);
                if (distance > 0) { Check(new(path[j].X, Math.Min(90, path[j].Y + distance * 180 / Math.PI))); }
                var a = Direction(path[j]);
                x += a.X;
                y += a.Y;
                z += a.Z;
                if (j == 0) { continue; }
                var b = Direction(path[j - 1]);
                double t = random.NextDouble();
                Check(Position(t * a.X + (1 - t) * b.X, t * a.Y + (1 - t) * b.Y, t * a.Z + (1 - t) * b.Z));
            }
            if (polygon) { Check(Position(x, y, z)); }

            void Check(DatabaseCoordinate sample) => CheckSample(index, cells, sample, i);
        }

        static (double X, double Y, double Z) Direction(DatabaseCoordinate p)
        {
            var (sin, cos) = Math.SinCos(p.X * (Math.PI / 180));
            var (north, radius) = Math.SinCos(p.Y * (Math.PI / 180));
            return (cos * radius, sin * radius, north);
        }

        static DatabaseCoordinate Position(double x, double y, double z) => new(
            Math.Atan2(y, x) * (180 / Math.PI), Math.Atan2(z, double.Hypot(x, y)) * (180 / Math.PI));
    }

    [Fact(DisplayName = "Cohesion Test [Database.Types.Spatial] - Descendants and exact ancestors survive sorting and merging")]
    public void Ranges_TinyQuery_ShouldFindLargeStoredCell()
    {
        var index = SpatialCellIndex.CreatePlanar(default, new(1, 1));
        var point = index.CellAt(new(0.33, 0.75));
        var ranges = index.Ranges([point]);
        var root = index.CellAt(default, 0);
        Includes(root.Id).ShouldBeTrue();
        for (SpatialCell? p = point; p.HasValue; p = p.Value.Parent) { Includes(p.Value.Id).ShouldBeTrue(); }
        Includes(index.CellAt(new(0.75, 0.25)).Id).ShouldBeFalse();

        var first = root.Children()[0];
        var last = root.Children()[3];
        ranges = index.Ranges([last, first, first, .. last.Children()]);
        Includes(first.LeafRange.Start).ShouldBeTrue();
        Includes(last.LeafRange.End).ShouldBeTrue();
        Includes(root.Id).ShouldBeTrue();
        Includes(root.Children()[1].Id).ShouldBeFalse();
        CheckRanges(ranges, 7);

        bool Includes(ulong key) => ranges.Any(r => r.Start <= key && key <= r.End);
    }

    [Fact(DisplayName = "Cohesion Test [Database.Types.Spatial] - A covering includes both ends and the polar interior even at the minimum limit")]
    public void Cover_WideShapes_ShouldKeepAllExtremes()
    {
        var plane = SpatialCellIndex.CreatePlanar(default, new(8, 8), coveringLimit: 1);
        var cells = plane.Cover(DatabaseGeometry.Parse("LINESTRING(1 1,7 7)"));
        cells.ShouldBe(new[] { plane.CellAt(default, 0) });
        var globe = SpatialCellIndex.CreateGeography(coveringLimit: 6);
        var cap = DatabaseGeography.Parse("POLYGON((0 1,90 1,180 1,-90 1,0 1))");
        cells = globe.Cover(cap);
        CheckSample(globe, cells, new(30, 90), 0);
        CheckSample(globe, cells, new(90, 1), 0);
        CheckSample(globe, cells, new(22, 40), 0);
        globe.Cover(cap, double.MaxValue).Length.ShouldBe(6);
        var a = CellData.GeographicPoint(new(-0.00000000004, 0));
        var b = CellData.GeographicPoint(new(0.00000000004, 0));
        SphericalGeography.Intersects(a, b).ShouldBeTrue();
        CheckSample(globe, globe.Cover(a), b.Geometry.Coordinates[0], 0);
    }

    private static void CheckSample(SpatialCellIndex index, SpatialCell[] cells, DatabaseCoordinate sample, int number)
    {
        var leaf = index.CellAt(sample);
        foreach (var cell in cells)
        {
            if (cell.Contains(leaf)) { return; }
        }
        cells.ShouldContain(c => c.Contains(leaf), $"Missing position {sample} in case {number}");
    }

    private static void CheckBudget(SpatialCellIndex index, SpatialCell[] cells, SpatialCell[] again)
    {
        cells.Length.ShouldBeLessThanOrEqualTo(index.CoveringLimit);
        cells.ShouldBe(again);
        for (int j = 1; j < cells.Length; j++)
        {
            cells[j - 1].LeafRange.End.ShouldBeLessThan(cells[j].LeafRange.Start);
        }
        CheckRanges(index.Ranges(cells), cells.Length);
    }

    private static void CheckRanges(SpatialKeyRange[] ranges, int count)
    {
        ranges.Length.ShouldBeLessThanOrEqualTo((SpatialCell.MaxLevel + 1) * count);
        for (int i = 0; i < ranges.Length; i++)
        {
            ranges[i].Start.ShouldBeLessThanOrEqualTo(ranges[i].End);
            if (i > 0) { (ranges[i - 1].End + 1).ShouldBeLessThan(ranges[i].Start); }
        }
    }
}

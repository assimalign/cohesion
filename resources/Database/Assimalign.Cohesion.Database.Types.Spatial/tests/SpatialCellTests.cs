using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;

using Shouldly;
using Xunit;

using Assimalign.Cohesion.Database.Indexing;
using Assimalign.Cohesion.Database.Types;

namespace Assimalign.Cohesion.Database.Types.Spatial.Tests;

public sealed class SpatialCellTests
{
    [Theory(DisplayName = "Cohesion Test [Database.Types.Spatial] - Every coarse cell shares its corners with exactly its neighbours")]
    [InlineData(false)]
    [InlineData(true)]
    public void Neighbours_CoarseLevels_ShouldMatchSharedCorners(bool geography)
    {
        var index = geography ? SpatialCellIndex.CreateGeography() : SpatialCellIndex.CreatePlanar(default, new(1, 1));
        DatabaseCoordinate[] centres = [new(0, 0), new(90, 0), new(0, 90), new(180, 0), new(-90, 0), new(0, -90)];
        var cells = centres.Take(geography ? 6 : 1).Select(p => index.CellAt(p, 0)).ToArray();
        cells.All(cell => cell.Parent is null).ShouldBeTrue();
        for (int level = 0; level <= 5; level++)
        {
            var owners = new Dictionary<DatabaseCoordinate, HashSet<SpatialCell>>();
            foreach (var cell in cells)
            {
                foreach (var corner in index.Bounds(cell))
                {
                    if (!owners.TryGetValue(corner, out var group)) { owners.Add(corner, group = []); }
                    group.Add(cell);
                }
            }

            SpatialCell? previous = null;
            foreach (var cell in cells)
            {
                cell.Level.ShouldBe(level);
                CheckFamily(cell);
                var corners = index.Bounds(cell);
                var expected = corners.SelectMany(p => owners[p]).Where(other => other != cell).Distinct().Order().ToArray();
                var neighbours = index.Neighbours(cell);
                neighbours.ShouldBe(expected);
                if (previous is { } prior)
                {
                    CheckOrder(prior, cell);
                    prior.LeafRange.End.ShouldBeLessThan(cell.LeafRange.Start);
                    corners.Intersect(index.Bounds(prior)).Count().ShouldBe(2);
                }
                previous = cell;
            }
            cells = cells.SelectMany(cell => cell.Children()).ToArray();
        }
    }

    [Fact(DisplayName = "Cohesion Test [Database.Types.Spatial] - Fine levels preserve curve order and symmetric neighbours on all cube edges")]
    public void CellAt_FineLevels_ShouldRoundTripAcrossEverySeam()
    {
        var globe = SpatialCellIndex.CreateGeography();
        var plane = SpatialCellIndex.CreatePlanar(new(-2, -4), new(2, 4));
        var random = new Random(58913);
        var seams = new HashSet<(int, int)>();
        for (int i = 0; i < 3000; i++)
        {
            int level = random.Next(6, 31);
            double longitude = random.NextDouble() * 360 - 180;
            double latitude = random.NextDouble() * 180 - 90;
            if (i % 3 == 0)
            {
                longitude = 45 + 90 * random.Next(-2, 2);
                latitude = random.NextDouble() * 70 - 35;
            }
            else if (i % 3 == 1)
            {
                double radians = longitude * Math.PI / 180;
                double edge = Math.Max(Math.Abs(Math.Sin(radians)), Math.Abs(Math.Cos(radians)));
                latitude = (i % 2 == 0 ? 1 : -1) * Math.Atan(edge) * 180 / Math.PI;
            }
            Check(globe, new(longitude, latitude), level);
            Check(plane, new(longitude / 90, latitude / 25), level);
        }
        seams.Count.ShouldBe(12);

        void Check(SpatialCellIndex index, DatabaseCoordinate position, int level)
        {
            var cell = index.CellAt(position, level);
            index.CellAt(position, level - 1).ShouldBe(cell.Parent!.Value);
            cell.Contains(index.CellAt(position)).ShouldBeTrue();
            CheckFamily(cell);
            var corners = index.Bounds(cell);
            var neighbours = index.Neighbours(cell);
            neighbours.Distinct().Count().ShouldBe(neighbours.Length);
            foreach (var other in neighbours)
            {
                index.Neighbours(other).ShouldContain(cell);
                corners.Intersect(index.Bounds(other)).Count().ShouldBeInRange(1, 2);
                CheckOrder(cell, other);
                int a = (int)(cell.Id >> 61), b = (int)(other.Id >> 61);
                if (a != b) { seams.Add((Math.Min(a, b), Math.Max(a, b))); }
            }
        }
    }

    [Fact(DisplayName = "Cohesion Test [Database.Types.Spatial] - Internal boundaries round up and finite extremes preserve their owner")]
    public void CellAt_DyadicBoundaries_ShouldUseExactDifferences()
    {
        double max = double.MaxValue;
        var plane = SpatialCellIndex.CreatePlanar(new(-max, -max), new(max, max));
        var low = plane.CellAt(new(-double.Epsilon, -double.Epsilon));
        var high = plane.CellAt(default);
        low.ShouldNotBe(high);
        plane.Bounds(low)[2].ShouldBe(default);
        plane.Bounds(high)[0].ShouldBe(default);
        plane.CellAt(new(double.Epsilon, double.Epsilon)).ShouldBe(high);
        plane.Bounds(plane.CellAt(plane.Max))[2].ShouldBe(plane.Max);
        plane.Bounds(plane.CellAt(plane.Min))[0].ShouldBe(plane.Min);

        var tiny = SpatialCellIndex.CreatePlanar(default, new(double.Epsilon, double.Epsilon));
        tiny.CellAt(tiny.Min).ShouldNotBe(tiny.CellAt(tiny.Max));
        tiny.Bounds(tiny.CellAt(tiny.Min))[2].ShouldBe(tiny.Max);

        var globe = SpatialCellIndex.CreateGeography();
        globe.CellAt(new(-180, 12)).ShouldBe(globe.CellAt(new(180, 12)));
        globe.CellAt(new(10, 90)).ShouldBe(globe.CellAt(new(-140, 90)));
        globe.CellAt(new(12, -90)).ShouldBe(globe.CellAt(new(57, -90)));
    }

    [Fact(DisplayName = "Cohesion Test [Database.Types.Spatial] - Invalid extents, positions, identifiers, levels and budgets have stable codes")]
    public void Cover_InvalidInputs_ShouldReportSpatialCodes()
    {
        var max = new DatabaseCoordinate(1, 1);
        var plane = SpatialCellIndex.CreatePlanar(default, max);
        var globe = SpatialCellIndex.CreateGeography();
        Refuses(() => SpatialCellIndex.CreatePlanar(max, max), SpatialErrorCode.InvalidExtent);
        Refuses(() => SpatialCellIndex.CreatePlanar(new(2, 0), max), SpatialErrorCode.InvalidExtent);
        Refuses(() => SpatialCellIndex.CreateGeography(3857), SpatialErrorCode.UnsupportedSrid);
        Refuses(() => SpatialCellIndex.CreateGeography(radius: 0), SpatialErrorCode.InvalidRadius);
        Refuses(() => SpatialCellIndex.CreateGeography(coveringLimit: 5), SpatialErrorCode.InvalidCoveringLimit);
        foreach (int limit in new[] { 0, 65 })
        {
            Refuses(() => SpatialCellIndex.CreatePlanar(default, max, coveringLimit: limit), SpatialErrorCode.InvalidCoveringLimit);
        }
        Refuses(() => plane.Ranges(new SpatialCell[17]), SpatialErrorCode.InvalidCoveringLimit);
        Refuses(() => plane.CellAt(default, -1), SpatialErrorCode.InvalidLevel);
        Refuses(() => globe.CellAt(default, 31), SpatialErrorCode.InvalidLevel);
        Refuses(() => globe.CellAt(new(181, 0)), SpatialErrorCode.InvalidPosition);
        Refuses(() => plane.CellAt(new(0, -double.Epsilon)), SpatialErrorCode.OutsideExtent);
        Refuses(() => plane.Cover(DatabaseGeometry.Parse("LINESTRING(0 0,2 0)"), 5), SpatialErrorCode.OutsideExtent);
        Refuses(() => plane.Cover(DatabaseGeometry.Parse("SRID=4326;POINT EMPTY")), SpatialErrorCode.MixedSrid);
        Refuses(() => globe.Cover(DatabaseGeography.Parse("SRID=0;POINT EMPTY")), SpatialErrorCode.MixedSrid);
        Refuses(() => plane.Cover(DatabaseGeography.Parse("POINT EMPTY")), SpatialErrorCode.InvalidExtent);
        Refuses(() => globe.Cover(CellData.Point(default)), SpatialErrorCode.InvalidExtent);
        Refuses(() => globe.Cover(DatabaseGeography.Parse("POINT EMPTY"), double.NaN), SpatialErrorCode.InvalidDistance);
        Refuses(() => plane.Cover(CellData.Point(default), -1), SpatialErrorCode.InvalidDistance);
        plane.Cover(DatabaseGeometry.Parse("POINT EMPTY")).ShouldBeEmpty();
        globe.Ranges(globe.Cover(DatabaseGeography.Parse("POINT EMPTY"))).ShouldBeEmpty();
        Should.Throw<OperationCanceledException>(() => plane.Cover(CellData.Point(default), 0, new CancellationToken(true)));

        static void Refuses(Action action, SpatialErrorCode code) => Should.Throw<SpatialException>(action).Code.ShouldBe(code);
    }

    private static void CheckFamily(SpatialCell cell)
    {
        var children = cell.Children();
        if (cell.Level == SpatialCell.MaxLevel)
        {
            children.ShouldBeEmpty();
            cell.LeafRange.ShouldBe(new SpatialKeyRange(cell.Id, cell.Id));
            return;
        }
        children.Length.ShouldBe(4);
        children[0].LeafRange.Start.ShouldBe(cell.LeafRange.Start);
        children[3].LeafRange.End.ShouldBe(cell.LeafRange.End);
        for (int i = 0; i < children.Length; i++)
        {
            var child = children[i];
            child.Parent.ShouldBe(cell);
            cell.Contains(child).ShouldBeTrue();
            child.Contains(cell).ShouldBeFalse();
            CheckOrder(cell, child);
            if (i > 0)
            {
                (children[i - 1].LeafRange.End + 2).ShouldBe(child.LeafRange.Start);
                CheckOrder(children[i - 1], child);
            }
        }
    }

    private static void CheckOrder(SpatialCell a, SpatialCell b)
    {
        var key = new IndexKey(a.EncodeKey());
        key.ShouldBe(IndexKey.FromUInt64(a.Id));
        Math.Sign(key.CompareTo(new(b.EncodeKey()))).ShouldBe(Math.Sign(a.CompareTo(b)));
        Math.Sign(a.CompareTo(b)).ShouldBe(Math.Sign(a.Id.CompareTo(b.Id)));
    }
}

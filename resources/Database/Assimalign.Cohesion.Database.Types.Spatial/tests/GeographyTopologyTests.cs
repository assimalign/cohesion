using System;
using System.Linq;
using System.Threading;

using Shouldly;
using Xunit;

using Assimalign.Cohesion.Database.Types;

namespace Assimalign.Cohesion.Database.Types.Spatial.Tests;

public sealed class GeographyTopologyTests
{
    private const string frame = "POLYGON((0 0,10 0,10 10,0 10,0 0),(3 3,7 3,7 7,3 7,3 3))";

    private static DatabaseGeography Read(string text) => DatabaseGeography.Parse(text);

    [Theory(DisplayName = "Cohesion Test [Database.Types.Spatial] - Coverage checks whole arcs, holes and common interiors")]
    [InlineData("POINT(0 0)", true, true, false)]
    [InlineData("POINT(3 4)", true, true, false)]
    [InlineData("POINT(4 4)", false, false, false)]
    [InlineData("POINT(1 2)", true, true, true)]
    [InlineData("LINESTRING(0 0,10 0)", true, true, false)]
    [InlineData("LINESTRING(0 1,10 1)", true, true, true)]
    [InlineData("LINESTRING(1 5,9 5)", true, false, false)]
    [InlineData("LINESTRING(1 1,3 3,6 6,8 8)", true, false, false)]
    [InlineData("POLYGON((4 4,6 4,6 6,4 6,4 4))", false, false, false)]
    [InlineData("POLYGON((1 1,9 1,9 9,1 9,1 1))", true, false, false)]
    [InlineData("POLYGON((0 0,2 0,2 2,0 2,0 0))", true, true, true)]
    [InlineData("MULTIPOINT((0 0),(1 1))", true, true, true)]
    [InlineData("MULTIPOINT((0 0),(5 5))", true, false, false)]
    [InlineData(frame, true, true, true)]
    public void Contains_HolesAndBoundary_ShouldCheckEntireSet(string text, bool intersects, bool covers, bool contains)
    {
        var outer = Read(frame);
        var inner = Read(text);
        SphericalGeography.Intersects(outer, inner).ShouldBe(intersects);
        SphericalGeography.Disjoint(outer, inner).ShouldBe(!intersects);
        SphericalGeography.Covers(outer, inner).ShouldBe(covers);
        SphericalGeography.Contains(outer, inner).ShouldBe(contains);
        SphericalGeography.Within(inner, outer).ShouldBe(contains);
        Wgs84Geography.WithinDistance(inner, outer, 0).ShouldBe(intersects);
        (Wgs84Geography.Distance(inner, outer) == 0).ShouldBe(intersects);
        (SphericalGeography.Distance(inner, outer, 1) == 0).ShouldBe(intersects);
    }

    [Theory(DisplayName = "Cohesion Test [Database.Types.Spatial] - Collection endpoints, coincident edges and polygon seams use union membership")]
    [InlineData("POINT(10 0)", "MULTILINESTRING((5 0,10 0),(10 0,15 0))", true)]
    [InlineData("POINT(10 0)", "MULTILINESTRING((5 0,10 0),(10 0,15 0),(10 0,10 10))", false)]
    [InlineData("POINT(180 0)", "LINESTRING(180 0,-175 0,-180 0)", true)]
    [InlineData("POINT(0 90)", "MULTILINESTRING((0 0,0 90),(37 90,37 20))", true)]
    [InlineData("LINESTRING(0 0,10 0)", "MULTILINESTRING((0 0,4 0),(4 0,10 0))", true)]
    [InlineData("LINESTRING(0 0,10 0)", "MULTILINESTRING((0 0,4 0),(5 0,10 0))", false)]
    [InlineData("LINESTRING(0 0,10 0)", "MULTIPOINT(0 0,5 0,10 0)", false)]
    [InlineData("POINT(0 1)", "GEOMETRYCOLLECTION(POLYGON((-2 0,0 0,0 2,-2 0)),POLYGON((0 0,2 0,0 2,0 0)))", true)]
    [InlineData("POINT(0 0)", "GEOMETRYCOLLECTION(POLYGON((-2 0,0 0,0 2,-2 0)),POLYGON((0 0,2 0,0 2,0 0)))", false)]
    [InlineData("POLYGON((-2 0,2 0,0 2,-2 0))", "GEOMETRYCOLLECTION(POLYGON((-2 0,0 0,0 2,-2 0)),POLYGON((0 0,2 0,0 2,0 0)))", true)]
    public void Within_Union_ShouldCheckIntervalsAndParity(string a, string b, bool expected)
    {
        SphericalGeography.Within(Read(a), Read(b)).ShouldBe(expected);
    }

    [Theory(DisplayName = "Cohesion Test [Database.Types.Spatial] - Spherical validity handles aliases, degeneracy and contact topology")]
    [InlineData("LINESTRING(180 0,-180 0)", SpatialValidity.TooFewPoints)]
    [InlineData("LINESTRING(0 90,5 90)", SpatialValidity.TooFewPoints)]
    [InlineData("LINESTRING(0 0,0 0,0 5)", SpatialValidity.Valid)]
    [InlineData("POLYGON((0 0,0 0,0 0,0 0))", SpatialValidity.TooFewPoints)]
    [InlineData("POLYGON((0 0,2 0,3 0,0 0))", SpatialValidity.SelfIntersection)]
    [InlineData("POLYGON((0 0,4 4,0 4,4 0,0 0))", SpatialValidity.SelfIntersection)]
    [InlineData("POLYGON((178 0,-178 4,178 4,-178 0,178 0))", SpatialValidity.SelfIntersection)]
    [InlineData("POLYGON((0 0,1 0,1 0,1 1,0 0))", SpatialValidity.Valid)]
    [InlineData(frame, SpatialValidity.Valid)]
    [InlineData("POLYGON((0 0,2 0,2 2,0 0),(10 0,12 0,12 2,10 0))", SpatialValidity.HoleOutsideShell)]
    [InlineData("POLYGON((0 0,6 0,6 6,0 6,0 0),(0 3,2 2,2 4,0 3))", SpatialValidity.Valid)]
    [InlineData("POLYGON((0 0,6 0,6 6,0 6,0 0),(0 3,3 1,6 3,3 4,0 3))", SpatialValidity.DisconnectedInterior)]
    [InlineData("POLYGON((0 0,6 0,6 6,0 6,0 0),(1 1,5 1,5 5,1 5,1 1),(2 2,3 2,3 3,2 2))", SpatialValidity.NestedHoles)]
    [InlineData("MULTIPOLYGON(((0 0,2 0,2 2,0 0)),((2 2,4 2,4 4,2 2)))", SpatialValidity.Valid)]
    [InlineData("MULTIPOLYGON(((0 0,2 0,2 2,0 0)),((2 0,4 2,2 2,2 0)))", SpatialValidity.OverlappingPolygons)]
    public void IsValid_RingsAndParts_ShouldDiagnoseTopology(string text, SpatialValidity expected)
    {
        SphericalGeography.IsValid(Read(text), out var reason).ShouldBe(expected == SpatialValidity.Valid);
        reason.ShouldBe(expected);
    }

    [Fact(DisplayName = "Cohesion Test [Database.Types.Spatial] - Raw rings can close across longitude aliases")]
    public void IsValid_RawConstruction_ShouldCheckGeographicClosure()
    {
        var shape = Ring(new(180, 10));
        SphericalGeography.IsValid(shape, out _).ShouldBeTrue();
        SphericalGeography.IsValid(Ring(new(170, 10)), out var reason).ShouldBeFalse();
        reason.ShouldBe(SpatialValidity.RingNotClosed);

        static DatabaseGeography Ring(DatabaseCoordinate end) => DatabaseGeography.Create(DatabaseGeometry.Create(
            DatabaseGeometryKind.Polygon, parts: [DatabaseGeometry.Create(DatabaseGeometryKind.LineString,
                [new(-180, 10), new(-178, 10), new(-178, 12), end])]));
    }

    [Fact(DisplayName = "Cohesion Test [Database.Types.Spatial] - A reversed ring selects the same smaller region across the date line")]
    public void Area_LongWayRound_ShouldChooseComplement()
    {
        var box = Read("POLYGON((-170 -60,170 -60,170 60,-170 60,-170 -60))");
        var reverse = Read("POLYGON((-170 -60,-170 60,170 60,170 -60,-170 -60))");
        var center = Read("POINT(0 0)");
        SphericalGeography.IsValid(box, out _).ShouldBeTrue();
        SphericalGeography.Contains(box, center).ShouldBeFalse();
        SphericalGeography.Contains(reverse, Read("POINT(-180 0)")).ShouldBeTrue();
        SphericalGeography.Area(box, 1).ShouldBeLessThan(2 * Math.PI);
        SphericalGeography.Area(box, 1).ShouldBe(SphericalGeography.Area(reverse, 1), 1e-14);
        Wgs84Geography.Area(box).ShouldBe(Wgs84Geography.Area(reverse), 0.1);
    }

    [Fact(DisplayName = "Cohesion Test [Database.Types.Spatial] - Area subtracts holes and length excludes every ring")]
    public void Measure_Collection_ShouldRespectDimensions()
    {
        var group = Read($"GEOMETRYCOLLECTION({frame},LINESTRING(0 0,1 0,1 0),POINT(70 80))");
        var shell = Read("POLYGON((0 0,10 0,10 10,0 10,0 0))");
        var hole = Read("POLYGON((3 3,7 3,7 7,3 7,3 3))");
        SphericalGeography.Length(group, 1).ShouldBe(Math.PI / 180, 1e-16);
        Wgs84Geography.Length(group).ShouldBe(111319.49079327357, 1e-8);
        SphericalGeography.Area(group, 1).ShouldBe(SphericalGeography.Area(shell, 1) - SphericalGeography.Area(hole, 1), 1e-16);
        Wgs84Geography.Area(group).ShouldBe(Wgs84Geography.Area(shell) - Wgs84Geography.Area(hole), 1e-4);
    }

    [Fact(DisplayName = "Cohesion Test [Database.Types.Spatial] - Geography intersection tolerance and inclusive thresholds are distinct")]
    public void WithinDistance_NearContact_ShouldUseSuppliedThreshold()
    {
        var a = Read("POINT(0 0)");
        var b = Read("POINT(0 0.00000000008)");
        var c = Read("POINT(0 0.0000000001)");
        SphericalGeography.Intersects(a, b).ShouldBeTrue();
        SphericalGeography.Intersects(a, c).ShouldBeFalse();
        SphericalGeography.Covers(a, b).ShouldBeFalse();
        SphericalGeography.WithinDistance(a, b, 0, 1).ShouldBeFalse();
        double spherical = SphericalGeography.Distance(a, b, 1)!.Value;
        double geodesic = Wgs84Geography.Distance(a, b)!.Value;
        SphericalGeography.WithinDistance(a, b, spherical, 1).ShouldBeTrue();
        SphericalGeography.WithinDistance(a, b, double.BitDecrement(spherical), 1).ShouldBeFalse();
        Wgs84Geography.WithinDistance(a, b, geodesic).ShouldBeTrue();
        Wgs84Geography.WithinDistance(a, b, double.BitDecrement(geodesic)).ShouldBeFalse();
    }

    [Fact(DisplayName = "Cohesion Test [Database.Types.Spatial] - Empty geography has zero measure and no nearest pair")]
    public void Distance_Empty_ShouldHaveNoMinimum()
    {
        var p = Read("SRID=0;POINT(0 0)");
        foreach (var kind in Enum.GetValues<DatabaseGeometryKind>())
        {
            var empty = DatabaseGeography.Create(DatabaseGeometry.Create(kind));
            SphericalGeography.IsValid(empty, out _).ShouldBeTrue();
            SphericalGeography.Distance(empty, p, 1).ShouldBeNull();
            Wgs84Geography.Distance(p, empty).ShouldBeNull();
            SphericalGeography.WithinDistance(empty, p, 50, 1).ShouldBeFalse();
            Wgs84Geography.WithinDistance(p, empty, 1).ShouldBeFalse();
            SphericalGeography.Intersects(empty, p).ShouldBeFalse();
            SphericalGeography.Disjoint(empty, p).ShouldBeTrue();
            SphericalGeography.Contains(p, empty).ShouldBeFalse();
            SphericalGeography.Within(empty, empty).ShouldBeFalse();
            SphericalGeography.Covers(empty, empty).ShouldBeFalse();
            SphericalGeography.Length(empty, 1).ShouldBe(0);
            SphericalGeography.Area(empty, 1).ShouldBe(0);
            Wgs84Geography.Length(empty).ShouldBe(0);
            Wgs84Geography.Area(empty).ShouldBe(0);
        }
    }

    [Fact(DisplayName = "Cohesion Test [Database.Types.Spatial] - Geography rejects mixed SRIDs and invalid numeric inputs")]
    public void Compare_BadArguments_ShouldRefuseWithCode()
    {
        var a = Read("SRID=0;POINT EMPTY");
        var b = Read("POINT(0 0)");
        foreach (Action act in new Action[] { () => SphericalGeography.Distance(a, b, 1), () => Wgs84Geography.Distance(a, b),
            () => SphericalGeography.Intersects(a, b), () => SphericalGeography.Disjoint(a, b), () => SphericalGeography.Within(a, b),
            () => SphericalGeography.Contains(a, b), () => SphericalGeography.Covers(a, b), () => SphericalGeography.WithinDistance(a, b, 1, 1),
            () => Wgs84Geography.WithinDistance(a, b, 1) })
        {
            Should.Throw<SpatialException>(act).Code.ShouldBe(SpatialErrorCode.MixedSrid);
        }
        Should.Throw<DatabaseTypeException>(() => Read("SRID=3857;POINT(0 0)")).Message.ShouldContain("CK02014");
        Should.Throw<SpatialException>(() => SphericalGeography.Length(a, 0)).Code.ShouldBe(SpatialErrorCode.InvalidRadius);
        foreach (double invalid in new[] { -1, double.NaN, double.PositiveInfinity })
        {
            Should.Throw<SpatialException>(() => SphericalGeography.Distance(a, a, invalid)).Code.ShouldBe(SpatialErrorCode.InvalidRadius);
            Should.Throw<SpatialException>(() => SphericalGeography.WithinDistance(a, a, invalid, 1)).Code.ShouldBe(SpatialErrorCode.InvalidDistance);
            Should.Throw<SpatialException>(() => Wgs84Geography.WithinDistance(b, b, invalid)).Code.ShouldBe(SpatialErrorCode.InvalidDistance);
        }
        Should.Throw<SpatialException>(() => SphericalGeography.Distance(new DatabaseCoordinate(181, 5), default, 1)).Code
            .ShouldBe(SpatialErrorCode.InvalidPosition);
        Should.Throw<SpatialException>(() => Wgs84Geography.Distance(default, new DatabaseCoordinate(0, -91))).Code
            .ShouldBe(SpatialErrorCode.InvalidPosition);
    }

    [Fact(DisplayName = "Cohesion Test [Database.Types.Spatial] - Long geographic traversals honor cancellation")]
    public void Measure_LongPaths_ShouldObserveCancellation()
    {
        var a = Line(10);
        var b = Line(20);
        using var source = new CancellationTokenSource();
        source.CancelAfter(TimeSpan.FromMilliseconds(20));
        var token = source.Token;
        Should.Throw<OperationCanceledException>(() => SphericalGeography.Distance(a, b, 1, token));
        Should.Throw<OperationCanceledException>(() => SphericalGeography.Within(a, b, token));
        Should.Throw<OperationCanceledException>(() => SphericalGeography.IsValid(a, out _, token));
        Should.Throw<OperationCanceledException>(() => SphericalGeography.Length(a, 1, token));
        Should.Throw<OperationCanceledException>(() => SphericalGeography.Area(a, 1, token));
        Should.Throw<OperationCanceledException>(() => Wgs84Geography.Distance(a, b, token));
        Should.Throw<OperationCanceledException>(() => Wgs84Geography.Length(a, token));
        Should.Throw<OperationCanceledException>(() => Wgs84Geography.Area(a, token));

        static DatabaseGeography Line(double y) => DatabaseGeography.Create(DatabaseGeometry.Create(
            DatabaseGeometryKind.LineString, Enumerable.Range(0, 16000).Select(i => new DatabaseCoordinate(i / 100.0, y)).ToArray()));
    }
}

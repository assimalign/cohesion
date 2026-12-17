using System;
using System.Diagnostics.CodeAnalysis;
using System.Linq;
using System.Threading;

using Shouldly;
using Xunit;

using Assimalign.Cohesion.Database.Types;

namespace Assimalign.Cohesion.Database.Types.Spatial.Tests;

public sealed class PlanarGeometryTests
{
    private const string frame = "POLYGON((0 0,10 0,10 10,0 10,0 0),(3 3,3 7,7 7,7 3,3 3))";

    [Fact(DisplayName = "Cohesion Test [Database.Types.Spatial] - The planar child root references only Types within Database")]
    [UnconditionalSuppressMessage("Trimming", "IL2026", Justification = "This test inspects the untrimmed build output for assembly dependencies.")]
    public void References_ChildRoot_ShouldRemainIndependent()
    {
        typeof(PlanarGeometry).Assembly.GetReferencedAssemblies().Select(name => name.Name)
            .Where(name => name!.StartsWith("Assimalign.Cohesion", StringComparison.Ordinal))
            .ShouldBe(new[] { "Assimalign.Cohesion.Database.Types" });
    }

    [Theory(DisplayName = "Cohesion Test [Database.Types.Spatial] - Polygon boundaries intersect without supplying an interior witness")]
    [InlineData("POINT(0 5)", true, false, 0)]
    [InlineData("POINT(10 0)", true, false, 0)]
    [InlineData("POINT(3 4)", true, false, 0)]
    [InlineData("POINT(5 5)", false, false, 2)]
    [InlineData("POINT(2 5)", true, true, 0)]
    [InlineData("POINT(14 13)", false, false, 5)]
    [InlineData("MULTIPOINT(0 0,2 2)", true, true, 0)]
    [InlineData("MULTIPOINT(0 0,5 5)", true, false, 0)]
    [InlineData("LINESTRING(0 0,10 0)", true, false, 0)]
    [InlineData("LINESTRING(0 0,1 1)", true, true, 0)]
    [InlineData("LINESTRING(1 5,9 5)", true, false, 0)]
    [InlineData("LINESTRING(1 1,2 1,8 8,9 9)", true, false, 0)]
    [InlineData("POLYGON((4 4,6 4,6 6,4 6,4 4))", false, false, 1)]
    [InlineData("POLYGON((2 2,8 2,8 8,2 8,2 2))", true, false, 0)]
    [InlineData("POLYGON((0 0,2 0,2 2,0 2,0 0))", true, true, 0)]
    [InlineData(frame, true, true, 0)]
    public void Within_ShellAndHole_ShouldCheckTheWholeShape(string text, bool intersects, bool within, double distance)
    {
        var a = DatabaseGeometry.Parse(text);
        var b = DatabaseGeometry.Parse(frame);
        PlanarGeometry.Intersects(a, b).ShouldBe(intersects);
        PlanarGeometry.Disjoint(b, a).ShouldBe(!intersects);
        PlanarGeometry.Within(a, b).ShouldBe(within);
        PlanarGeometry.Contains(b, a).ShouldBe(within);
        PlanarGeometry.Distance(a, b).ShouldBe(distance);
        PlanarGeometry.WithinDistance(a, b, distance).ShouldBeTrue();
        if (distance > 0) { PlanarGeometry.WithinDistance(a, b, double.BitDecrement(distance)).ShouldBeFalse(); }
    }

    [Theory(DisplayName = "Cohesion Test [Database.Types.Spatial] - Lines use endpoint parity and every interval of a collection counts")]
    [InlineData("POINT(1 0.5)", "GEOMETRYCOLLECTION(POLYGON((0 0,1 0,1 1,0 1,0 0)),POLYGON((1 0,2 0,2 1,1 1,1 0)))", true)]
    [InlineData("POINT(1 0)", "GEOMETRYCOLLECTION(POLYGON((0 0,1 0,1 1,0 1,0 0)),POLYGON((1 0,2 0,2 1,1 1,1 0)))", false)]
    [InlineData("POINT(0 0)", "LINESTRING(0 0,2 2)", false)]
    [InlineData("POINT(0 0)", "LINESTRING(0 0,2 2,0 0)", true)]
    [InlineData("POINT(1 1)", "MULTILINESTRING((0 0,1 1),(1 1,2 2))", true)]
    [InlineData("POINT(1 1)", "MULTILINESTRING((0 0,1 1),(1 1,2 2),(1 1,1 2))", false)]
    [InlineData("POINT(1 0)", "MULTILINESTRING((0 0,2 0),(1 0,1 2))", false)]
    [InlineData("POINT(1 0)", "MULTILINESTRING((1 0,1 2),(0 0,2 0))", false)]
    [InlineData("POINT(1 0)", "MULTILINESTRING((0 0,2 0),(1 0,1 2),(1 0,1 -2))", true)]
    [InlineData("LINESTRING(0 0,2 2)", "MULTIPOINT(0 0,1 1,2 2)", false)]
    [InlineData("LINESTRING(0 0,2 2)", "MULTILINESTRING((0 0,1 1),(1 1,2 2))", true)]
    [InlineData("LINESTRING(0 0,3 3)", "MULTILINESTRING((0 0,1 1),(2 2,3 3))", false)]
    [InlineData("LINESTRING(0 2,4 2)", "POLYGON((0 0,4 0,4 3,3 3,3 1,1 1,1 3,0 3,0 0))", false)]
    [InlineData("LINESTRING(0 0,3 0)", "GEOMETRYCOLLECTION(LINESTRING(0 0,2 0),LINESTRING(1 0,3 0))", true)]
    [InlineData("POLYGON((0 0,2 0,2 1,0 1,0 0))", "GEOMETRYCOLLECTION(POLYGON((0 0,1 0,1 1,0 1,0 0)),POLYGON((1 0,2 0,2 1,1 1,1 0)))", true)]
    public void Within_CompositeCoverage_ShouldUseUnionAndLineParity(string input, string target, bool within)
    {
        PlanarGeometry.Within(DatabaseGeometry.Parse(input), DatabaseGeometry.Parse(target)).ShouldBe(within);
    }

    [Theory(DisplayName = "Cohesion Test [Database.Types.Spatial] - Simple features validity reports the topology condition")]
    [InlineData("POINT EMPTY", SpatialValidity.Valid)]
    [InlineData("LINESTRING(0 0,0 0)", SpatialValidity.TooFewPoints)]
    [InlineData("LINESTRING(0 0,2 2,0 2,2 0)", SpatialValidity.Valid)]
    [InlineData("POLYGON((0 0,2 2,0 2,2 0,0 0))", SpatialValidity.SelfIntersection)]
    [InlineData("POLYGON((0 0,1 1,1 2,1 1,0 0))", SpatialValidity.SelfIntersection)]
    [InlineData("POLYGON((0 0,3 0,3 0,3 3,0 0))", SpatialValidity.Valid)]
    [InlineData(frame, SpatialValidity.Valid)]
    [InlineData("POLYGON((0 0,2 0,2 2,0 2,0 0),(3 3,3 4,4 4,3 3))", SpatialValidity.HoleOutsideShell)]
    [InlineData("POLYGON((0 0,6 0,6 6,0 6,0 0),(0 3,2 2,2 4,0 3))", SpatialValidity.Valid)]
    [InlineData("POLYGON((0 0,6 0,6 6,0 6,0 0),(0 3,3 1,6 3,3 4,0 3))", SpatialValidity.DisconnectedInterior)]
    [InlineData("POLYGON((0 0,6 0,6 6,0 6,0 0),(0 3,2 2,2 4,0 3),(2 4,4 4,6 4,2 4))", SpatialValidity.SelfIntersection)]
    [InlineData("POLYGON((0 0,6 0,6 6,0 6,0 0),(1 1,5 1,5 5,1 5,1 1),(2 2,3 2,3 3,2 2))", SpatialValidity.NestedHoles)]
    [InlineData("POLYGON((0 0,6 0,6 6,0 6,0 0),(0 0,2 0,1 1,0 0))", SpatialValidity.SelfIntersection)]
    [InlineData("MULTIPOLYGON(((0 0,2 0,2 2,0 2,0 0)),((2 2,3 2,3 3,2 2)))", SpatialValidity.Valid)]
    [InlineData("MULTIPOLYGON(((0 0,2 0,2 2,0 2,0 0)),((2 0,3 0,3 2,2 2,2 0)))", SpatialValidity.OverlappingPolygons)]
    [InlineData("MULTIPOLYGON(((0 0,4 0,4 4,0 4,0 0)),((1 1,2 1,2 2,1 1)))", SpatialValidity.OverlappingPolygons)]
    public void IsValid_Topology_ShouldGiveReason(string text, SpatialValidity expected)
    {
        PlanarGeometry.IsValid(DatabaseGeometry.Parse(text), out var reason).ShouldBe(expected == SpatialValidity.Valid);
        reason.ShouldBe(expected);
    }

    [Fact(DisplayName = "Cohesion Test [Database.Types.Spatial] - Raw construction allows diagnosis of short or unclosed paths")]
    public void IsValid_PathStructure_ShouldDiagnoseBadRings()
    {
        var line = DatabaseGeometry.Create(DatabaseGeometryKind.LineString, [new(0, 0)]);
        PlanarGeometry.IsValid(line, out var reason).ShouldBeFalse();
        reason.ShouldBe(SpatialValidity.TooFewPoints);
        PlanarGeometry.IsValid(DatabaseGeometry.Create(DatabaseGeometryKind.Polygon, parts: [line]), out reason).ShouldBeFalse();
        reason.ShouldBe(SpatialValidity.TooFewPoints);
        var open = DatabaseGeometry.Create(DatabaseGeometryKind.LineString, [new(0, 0), new(2, 0), new(2, 2), new(0, 2)]);
        PlanarGeometry.IsValid(DatabaseGeometry.Create(DatabaseGeometryKind.Polygon, parts: [open]), out reason).ShouldBeFalse();
        reason.ShouldBe(SpatialValidity.RingNotClosed);
    }

    [Fact(DisplayName = "Cohesion Test [Database.Types.Spatial] - Point means skip empties, retain duplicates and scale before rounding")]
    public void PointCentroid_MultipleMembers_ShouldAverageFiniteOrdinates()
    {
        PlanarGeometry.PointCentroid(DatabaseGeometry.Parse("MULTIPOINT((2 1),EMPTY,(-1 4),(-1 4))"))!.Value
            .ShouldBe(new DatabaseCoordinate(0, 3));
        var point = DatabaseGeometry.Parse("POINT(1E308 -1E308)");
        PlanarGeometry.PointCentroid(point)!.Value.ShouldBe(point.Coordinates[0]);
        PlanarGeometry.PointCentroid(DatabaseGeometry.Create(DatabaseGeometryKind.MultiPoint, parts: [point, point]))!.Value
            .ShouldBe(point.Coordinates[0]);
        PlanarGeometry.PointCentroid(DatabaseGeometry.Parse("MULTIPOINT EMPTY")).ShouldBeNull();
        PlanarGeometry.PointCentroid(DatabaseGeometry.Parse(frame)).ShouldBeNull();
    }

    [Fact(DisplayName = "Cohesion Test [Database.Types.Spatial] - Empty sets have no nearest pair, extent or interior")]
    public void Distance_EmptyOperands_ShouldHaveNoMinimum()
    {
        var point = DatabaseGeometry.Parse("POINT(0 0)");
        foreach (var kind in Enum.GetValues<DatabaseGeometryKind>())
        {
            var empty = DatabaseGeometry.Create(kind);
            PlanarGeometry.Distance(empty, point).ShouldBeNull();
            PlanarGeometry.Envelope(empty).ShouldBeNull();
            PlanarGeometry.Intersects(empty, point).ShouldBeFalse();
            PlanarGeometry.Disjoint(point, empty).ShouldBeTrue();
            PlanarGeometry.Within(empty, empty).ShouldBeFalse();
            PlanarGeometry.Contains(point, empty).ShouldBeFalse();
            PlanarGeometry.WithinDistance(empty, point, double.MaxValue).ShouldBeFalse();
        }
    }

    [Fact(DisplayName = "Cohesion Test [Database.Types.Spatial] - Every binary operation refuses mixed SRIDs even on empty inputs")]
    public void Compare_MixedSrid_ShouldRefuse()
    {
        var a = DatabaseGeometry.Parse("SRID=4326;POINT(0 0)");
        var b = DatabaseGeometry.Parse("POINT EMPTY");
        foreach (Action compare in new Action[] { () => PlanarGeometry.Distance(a, b), () => PlanarGeometry.Within(a, b),
            () => PlanarGeometry.Contains(a, b), () => PlanarGeometry.Disjoint(a, b), () => PlanarGeometry.Intersects(a, b),
            () => PlanarGeometry.WithinDistance(a, b, 1) })
        {
            Should.Throw<SpatialException>(compare).Code.ShouldBe(SpatialErrorCode.MixedSrid);
        }
        foreach (double radius in new[] { -1, double.NaN, double.PositiveInfinity })
        {
            Should.Throw<SpatialException>(() => PlanarGeometry.WithinDistance(a, a, radius)).Code.ShouldBe(SpatialErrorCode.InvalidDistance);
        }
    }

    [Fact(DisplayName = "Cohesion Test [Database.Types.Spatial] - Long linear and quadratic traversals honor cancellation")]
    public void Measure_ManyPoints_ShouldObserveCancellation()
    {
        var points = Enumerable.Range(0, 16000).Select(i => new DatabaseCoordinate(i, i)).ToArray();
        var a = DatabaseGeometry.Create(DatabaseGeometryKind.LineString, points);
        var b = DatabaseGeometry.Create(DatabaseGeometryKind.LineString, points.Select(p => new DatabaseCoordinate(p.X, p.Y + 1)).ToArray());
        using var source = new CancellationTokenSource();
        source.CancelAfter(TimeSpan.FromMilliseconds(10));
        Should.Throw<OperationCanceledException>(() => PlanarGeometry.Distance(a, b, source.Token));
        Should.Throw<OperationCanceledException>(() => PlanarGeometry.IsValid(a, out _, source.Token));
        Should.Throw<OperationCanceledException>(() => PlanarGeometry.Within(a, b, source.Token));
        Should.Throw<OperationCanceledException>(() => PlanarGeometry.Length(a, source.Token));
        Should.Throw<OperationCanceledException>(() => PlanarGeometry.Area(a, source.Token));
        Should.Throw<OperationCanceledException>(() => PlanarGeometry.Envelope(a, source.Token));
    }

    [Fact(DisplayName = "Cohesion Test [Database.Types.Spatial] - Documented OGC and PostGIS coordinate examples retain planar units")]
    public void Measure_ReferenceExamples_ShouldMatchPublishedResults()
    {
        // OGC 06-103r4 table 6 and PostGIS ST_IsValid, ST_Distance and ST_Length.
        var polygon = DatabaseGeometry.Parse("Polygon ((10 10,10 20,20 20,20 15,10 10))");
        PlanarGeometry.Area(polygon).ShouldBe(75);
        PlanarGeometry.Length(polygon).ShouldBe(0);
        PlanarGeometry.IsValid(DatabaseGeometry.Parse("LINESTRING(0 0,1 1)"), out _).ShouldBeTrue();
        PlanarGeometry.IsValid(DatabaseGeometry.Parse("POLYGON((0 0,1 1,1 2,1 1,0 0))"), out _).ShouldBeFalse();
        var line = DatabaseGeometry.Parse("LineString (10 10,20 20,30 40)");
        PlanarGeometry.Length(line).ShouldBe(Math.Sqrt(200) + Math.Sqrt(500), 1e-12);
        var point = DatabaseGeometry.Parse("SRID=4326;POINT(-72.1235 42.3521)");
        var path = DatabaseGeometry.Parse("SRID=4326;LINESTRING(-72.1260 42.45,-72.123 42.1546)");
        PlanarGeometry.Distance(point, path)!.Value.ShouldBe(0.00150567726382282, 1e-14);
        var group = DatabaseGeometry.Parse("GEOMETRYCOLLECTION(POINT(10 10),POINT(30 30),LINESTRING(15 15,20 20))");
        PlanarGeometry.Envelope(group)!.Value.ShouldBe((new DatabaseCoordinate(10, 10), new DatabaseCoordinate(30, 30)));
        PlanarGeometry.Length(group).ShouldBe(Math.Sqrt(50), 1e-12);
        PlanarGeometry.Area(DatabaseGeometry.Parse(frame)).ShouldBe(84);

        const string parcel = "(743238 2967416,743238 2967450,743265 2967450,743265.625 2967416,743238 2967416)";
        PlanarGeometry.Area(DatabaseGeometry.Parse($"SRID=2249;POLYGON({parcel})")).ShouldBe(928.625);
        PlanarGeometry.Length(DatabaseGeometry.Parse($"SRID=2249;LINESTRING{parcel}")).ShouldBe(122.63074400009504, 1e-12);
        var origin = DatabaseGeometry.Parse("POINT(0 0)");
        PlanarGeometry.Disjoint(origin, DatabaseGeometry.Parse("LINESTRING(2 0,0 2)")).ShouldBeTrue();
        PlanarGeometry.Intersects(origin, DatabaseGeometry.Parse("LINESTRING(0 0,0 2)")).ShouldBeTrue();
        var coverage = DatabaseGeometry.Parse("POLYGON((150 90,135 55,100 40,65 55,50 90,65 125,100 140,135 125,150 90))");
        PlanarGeometry.WithinDistance(coverage, DatabaseGeometry.Parse("POINT(120 120)"), 0).ShouldBeTrue();
        PlanarGeometry.WithinDistance(coverage, DatabaseGeometry.Parse("POINT(170 90)"), 10).ShouldBeFalse();
    }
}

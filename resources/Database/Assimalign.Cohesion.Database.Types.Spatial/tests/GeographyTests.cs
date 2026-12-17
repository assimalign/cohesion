using System;

using Shouldly;
using Xunit;

using Assimalign.Cohesion.Database.Types;

namespace Assimalign.Cohesion.Database.Types.Spatial.Tests;

public sealed class GeographyTests
{
    private static DatabaseGeography Read(string text) => DatabaseGeography.Parse(text);

    [Fact(DisplayName = "Cohesion Test [Database.Types.Spatial] - The two-degree antimeridian edge and its endpoints agree in both models")]
    public void Length_Antimeridian_ShouldUseMinorArc()
    {
        var crossing = Read("LINESTRING(179 0,-179 0)");
        var seam = Read("POINT(180 0)");
        var box = Read("POLYGON((179 -1,-179 -1,-179 1,179 1,179 -1))");
        var ordinary = Read("POLYGON((-1 -1,1 -1,1 1,-1 1,-1 -1))");
        SphericalGeography.Length(crossing, 1).ShouldBe(Math.PI / 90, 1e-16);
        Wgs84Geography.Length(crossing).ShouldBe(222638.98158654713, 1e-8);
        SphericalGeography.Within(seam, crossing).ShouldBeTrue();
        SphericalGeography.Within(crossing, box).ShouldBeTrue();
        SphericalGeography.Disjoint(box, Read("POINT(0 0)")).ShouldBeTrue();
        SphericalGeography.Within(seam, box).ShouldBeTrue();
        SphericalGeography.Distance(seam, Read("POINT(-180 0)"), 1).ShouldBe(0);
        SphericalGeography.Area(box, 1).ShouldBe(SphericalGeography.Area(ordinary, 1), 1e-16);
        Wgs84Geography.Area(box).ShouldBe(Wgs84Geography.Area(ordinary), 1e-4);
        SphericalGeography.Intersects(crossing, Read("LINESTRING(0 -5,0 5)")).ShouldBeFalse();
    }

    [Theory(DisplayName = "Cohesion Test [Database.Types.Spatial] - Polar caps include their own pole regardless of winding")]
    [InlineData(1)]
    [InlineData(-1)]
    public void Within_PolarCap_ShouldSelectSmallerSide(int sign)
    {
        int y = 89 * sign;
        var cap = Read($"POLYGON((0 {y},90 {y},180 {y},-90 {y},0 {y}))");
        var reversed = Read($"POLYGON((0 {y},-90 {y},180 {y},90 {y},0 {y}))");
        var pole = Read($"POINT(74 {90 * sign})");
        var opposite = Read($"POINT(74 {-90 * sign})");
        SphericalGeography.IsValid(cap, out _).ShouldBeTrue();
        SphericalGeography.Within(pole, cap).ShouldBeTrue();
        SphericalGeography.Contains(reversed, pole).ShouldBeTrue();
        SphericalGeography.Disjoint(opposite, cap).ShouldBeTrue();
        SphericalGeography.Area(cap, 1).ShouldBe(SphericalGeography.Area(reversed, 1), 1e-17);
        SphericalGeography.Area(cap, 1).ShouldBe(8 * Math.Atan(Math.Pow(Math.Tan(Math.PI / 360), 2)), 1e-16);
        // GeographicLib published PlanimeterTest polar quadrilaterals, rounded square metres.
        Wgs84Geography.Area(cap).ShouldBe(24952305678, 1);
        Wgs84Geography.Area(reversed).ShouldBe(24952305678, 1);
        SphericalGeography.Distance(pole, Read($"POINT(-135 {90 * sign})"), 1).ShouldBe(0);
        Wgs84Geography.Distance(pole, opposite)!.Value.ShouldBe(20003931.458625447, 1.5e-8);
    }

    [Theory(DisplayName = "Cohesion Test [Database.Types.Spatial] - Opposite meridians meet at a pole on the open arc")]
    [InlineData(1)]
    [InlineData(-1)]
    public void Intersects_ThroughPole_ShouldIgnorePoleLongitude(int sign)
    {
        var line = Read($"LINESTRING(34 {70 * sign},-146 {80 * sign})");
        var across = Read($"LINESTRING(0 {65 * sign},180 {65 * sign})");
        var pole = Read($"POINT(17 {90 * sign})");
        var octant = Read($"POLYGON((29 {90 * sign},0 0,90 0,29 {90 * sign}))");
        SphericalGeography.Within(pole, line).ShouldBeTrue();
        SphericalGeography.Intersects(line, across).ShouldBeTrue();
        SphericalGeography.Length(line, 1).ShouldBe(Math.PI / 6, 1e-15);
        var triangle = Read($"POLYGON((-90 {80 * sign},90 {80 * sign},0 {70 * sign},-90 {80 * sign}))");
        var split = Read($"POLYGON((-90 {80 * sign},17 {90 * sign},90 {80 * sign},0 {70 * sign},-90 {80 * sign}))");
        SphericalGeography.IsValid(triangle, out _).ShouldBeTrue();
        SphericalGeography.Covers(triangle, pole).ShouldBeTrue();
        SphericalGeography.Contains(triangle, pole).ShouldBeFalse();
        SphericalGeography.Area(triangle, 1).ShouldBe(SphericalGeography.Area(split, 1), 1e-15);
        Wgs84Geography.Area(triangle).ShouldBe(Wgs84Geography.Area(split), 0.1);
        SphericalGeography.Covers(octant, pole).ShouldBeTrue();
        SphericalGeography.Contains(octant, pole).ShouldBeFalse();
        SphericalGeography.Area(octant, 1).ShouldBe(Math.PI / 2, 1e-15);
        // GeographicLib PlanimeterTest, one eighth of the WGS84 surface.
        Wgs84Geography.Area(octant).ShouldBe(63758202715511, 1);
    }

    [Fact(DisplayName = "Cohesion Test [Database.Types.Spatial] - A great circle between equal latitudes bows toward the pole")]
    public void Distance_Parallel_ShouldUseGreatCircle()
    {
        var line = Read("LINESTRING(-45 60,45 60)");
        var box = Read("POLYGON((-45 0,45 0,45 60,-45 60,-45 0))");
        var p = Read("POINT(0 60)");
        double peak = Math.Atan(Math.Tan(Math.PI / 3) / Math.Cos(Math.PI / 4));
        SphericalGeography.Distance(p, line, 1)!.Value.ShouldBe(peak - Math.PI / 3, 1e-15);
        SphericalGeography.Disjoint(line, p).ShouldBeTrue();
        SphericalGeography.Within(Read("POINT(0 65)"), box).ShouldBeTrue();
        SphericalGeography.Within(Read("POINT(0 70)"), box).ShouldBeFalse();
    }

    [Theory(DisplayName = "Cohesion Test [Database.Types.Spatial] - A rounded triple product loses the sign of a nearly flat arc")]
    [InlineData(45, 1e-7)]
    [InlineData(50, 1e-7)]
    public void Covers_NearlyCoplanar_ShouldKeepNegativeSign(double latitude, double halfWidth)
    {
        // For (+/-h, f) and (0, f) the determinant is
        // 2 cos²(f) sin(f) sin(h) (cos(h) - 1), strictly negative.
        double f = latitude * (Math.PI / 180), h = halfWidth * (Math.PI / 180);
        double x = Math.Cos(f), z = Math.Sin(f), a = x * Math.Cos(h), b = x * Math.Sin(h);
        double naive = (-2 * b * z) * x + (2 * a * b) * z;
        naive.ShouldBeGreaterThanOrEqualTo(0);
        var arc = Read(FormattableString.Invariant($"LINESTRING({-halfWidth} {latitude},{halfWidth} {latitude})"));
        var below = Read($"POINT(0 {latitude})");
        SphericalGeography.Covers(arc, below).ShouldBeFalse();
        SphericalGeography.WithinDistance(below, arc, 0, 1).ShouldBeFalse();
        SphericalGeography.Distance(below, arc, 1)!.Value.ShouldBeGreaterThan(0);
        // The closest projected latitude rounds to the input latitude. The
        // leading term of the angular gap is sin(f) cos(f) h² / 2.
        double e2 = 0.0066943799901413165;
        double meridian = 6378137 * (1 - e2) / Math.Pow(1 - e2 * z * z, 1.5);
        double gap = meridian * z * x * h * h / 2;
        Wgs84Geography.Distance(arc, below)!.Value.ShouldBe(gap, gap * 1e-10);
        Wgs84Geography.WithinDistance(arc, below, 0).ShouldBeFalse();
        SphericalGeography.Distance(arc, Read($"LINESTRING(0 {latitude},0 55)"), 1).ShouldBe(0);
        SphericalGeography.Distance(arc, Read($"LINESTRING(0 {latitude},0 40)"), 1)!.Value.ShouldBeGreaterThan(0);
    }

    [Fact(DisplayName = "Cohesion Test [Database.Types.Spatial] - Large finite radii preserve overflow and exact zero")]
    public void Measure_ExtremeRadius_ShouldScaleAfterSummation()
    {
        var line = Read("LINESTRING(0 0,120 0,160 0)");
        var triangle = Read("POLYGON((0 0,90 0,0 90,0 0))");
        SphericalGeography.Length(line, double.MaxValue).ShouldBe(double.PositiveInfinity);
        SphericalGeography.Area(triangle, double.MaxValue).ShouldBe(double.PositiveInfinity);
        SphericalGeography.Area(line, double.MaxValue).ShouldBe(0);
    }

    [Fact(DisplayName = "Cohesion Test [Database.Types.Spatial] - Angular distances resolve close positions and both antipodal limits")]
    public void Distance_ExtremeAngles_ShouldRetainSignificance()
    {
        var p = new DatabaseCoordinate(45, 0);
        var q = new DatabaseCoordinate(double.BitIncrement(45), 0);
        var antipode = new DatabaseCoordinate(-135, 0);
        SphericalGeography.Distance(p, q, 1).ShouldBe((q.X - p.X) * Math.PI / 180, 1e-30);
        Wgs84Geography.Distance(p, q).ShouldBe((q.X - p.X) * (Math.PI / 180) * 6378137, 1e-22);
        SphericalGeography.Distance(p, antipode, 1).ShouldBe(Math.PI);
        Wgs84Geography.Distance(p, antipode).ShouldBe(20003931.458625447, 1.5e-8);
        SphericalGeography.Distance(p, new DatabaseCoordinate(-134.999999, 0), 1).ShouldBe(179.999999 * Math.PI / 180, 1e-15);
        Wgs84Geography.Distance(Read("POINT(0 0)"), Read("POINT(179.999999 0)"))!.Value.ShouldBe(20003931.458625354, 1.5e-8);
        SphericalGeography.IsValid(Read("LINESTRING(0 0,179.999999 0)"), out _).ShouldBeTrue();
        SphericalGeography.IsValid(Read("LINESTRING(45 0,45.00000000000001 0)"), out _).ShouldBeTrue();
    }

    [Theory(DisplayName = "Cohesion Test [Database.Types.Spatial] - Ambiguous arcs and equal hemispheres have coded refusals")]
    [InlineData("LINESTRING(0 0,180 0)", SpatialErrorCode.AntipodalEdge, SpatialValidity.AntipodalEdge)]
    [InlineData("LINESTRING(0 90,36 -90)", SpatialErrorCode.AntipodalEdge, SpatialValidity.AntipodalEdge)]
    [InlineData("LINESTRING(-170 -20,10 20)", SpatialErrorCode.AntipodalEdge, SpatialValidity.AntipodalEdge)]
    [InlineData("POLYGON((0 0,120 0,-120 0,0 0))", SpatialErrorCode.AmbiguousHemisphere, SpatialValidity.AmbiguousHemisphere)]
    public void IsValid_UndefinedInteriorOrArc_ShouldRefuse(string text, SpatialErrorCode code, SpatialValidity validity)
    {
        var shape = Read(text);
        var empty = Read("POINT EMPTY");
        SphericalGeography.IsValid(shape, out var reason).ShouldBeFalse();
        reason.ShouldBe(validity);
        foreach (Action act in new Action[] { () => SphericalGeography.Length(shape, 1), () => SphericalGeography.Area(shape, 1),
            () => Wgs84Geography.Length(shape), () => Wgs84Geography.Area(shape), () => SphericalGeography.Covers(empty, shape),
            () => SphericalGeography.Distance(shape, empty, 1), () => Wgs84Geography.Distance(shape, empty) })
        {
            Should.Throw<SpatialException>(act).Code.ShouldBe(code);
        }
    }

    [Fact(DisplayName = "Cohesion Test [Database.Types.Spatial] - Published geography examples retain the reference Earth models")]
    public void Measure_ReferenceExamples_ShouldMatchPublishedAnswers()
    {
        // https://postgis.net/docs/ST_Distance.html, geography example (metres).
        var p = Read("POINT(-72.1235 42.3521)");
        var line = Read("LINESTRING(-72.1260 42.45,-72.123 42.1546)");
        Wgs84Geography.Distance(p, line)!.Value.ShouldBe(123.802076746848, 1e-6);
        SphericalGeography.Distance(p, line, SphericalGeography.PostGisRadius)!.Value.ShouldBe(123.475736916397, 1e-6);
        // https://postgis.net/docs/ST_Length.html, geography example (metres).
        var route = Read("LINESTRING(-72.1260 42.45,-72.1240 42.45666,-72.123 42.1546)");
        Wgs84Geography.Length(route).ShouldBe(34310.5703627284, 1e-6);
        SphericalGeography.Length(route, SphericalGeography.PostGisRadius).ShouldBe(34346.20609607416, 1e-6);
        // https://postgis.net/docs/ST_Intersects.html, geography example.
        SphericalGeography.Intersects(Read("LINESTRING(-43.23456 72.4567,-43.23456 72.4568)"),
            Read("POINT(-43.23456 72.4567772)")).ShouldBeTrue();
        // https://www.mongodb.com/docs/manual/reference/operator/aggregation/geonear/ (dist.calculated).
        SphericalGeography.Distance(new DatabaseCoordinate(-73.99279, 40.719296), new DatabaseCoordinate(-73.9928, 40.7193),
            SphericalGeography.MongoDbRadius).ShouldBe(0.9539931676365992, 2e-9);
        // https://neo4j.com/docs/cypher-manual/current/functions/spatial/ (point.distance, rounded metres).
        Math.Round(SphericalGeography.Distance(new DatabaseCoordinate(12.564590, 55.672874),
            new DatabaseCoordinate(12.994341, 55.611784), SphericalGeography.Neo4jRadius)).ShouldBe(27842);
    }
}

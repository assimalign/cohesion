using System;

using Shouldly;
using Xunit;

using Assimalign.Cohesion.Database.Types;

namespace Assimalign.Cohesion.Database.Spatial.Tests;

public sealed class RobustnessTests
{
    // Figure 2(a,c), Classroom Examples of Robustness Problems in Geometric Computations.
    // The exact determinant for (p,q,r) is (r.X - q.X) * (p.Y - p.X) > 0.
    [Theory(DisplayName = "Cohesion Test [Database.Spatial] - A rounded zero or reversed sign must not change the crossing")]
    [InlineData(0, 1, 12, 24)]
    [InlineData(41, 48, 12, 24)]
    [InlineData(0, 8, 8.8, 12.1)]
    public void Intersects_AlmostCollinear_ShouldKeepExactSide(int i, int j, double q, double r)
    {
        double unit = Math.ScaleB(1, -53);
        var p = new DatabaseCoordinate(0.5 + i * unit, 0.5 + j * unit);
        var naive = (q - p.X) * (r - p.Y) - (q - p.Y) * (r - p.X);
        naive.ShouldBeLessThanOrEqualTo(0);
        var line = DatabaseGeometry.Create(GeometryKind.LineString, [p, new(r, r)]);
        var point = DatabaseGeometry.Create(GeometryKind.Point, [new(q, q)]);
        var above = DatabaseGeometry.Create(GeometryKind.LineString, [new(q, q), new(q, q + 1)]);
        var below = DatabaseGeometry.Create(GeometryKind.LineString, [new(q, q), new(q, q - 1)]);

        Planar.Intersects(line, point).ShouldBeFalse();
        Planar.Intersects(line, above).ShouldBeTrue();
        Planar.Disjoint(line, below).ShouldBeTrue();
        Planar.Distance(line, point)!.Value.ShouldBeGreaterThan(0);
        Planar.WithinDistance(line, point, 0).ShouldBeFalse();
    }

    [Fact(DisplayName = "Cohesion Test [Database.Spatial] - Extreme scales preserve contact, signed areas and subnormal gaps")]
    public void Distance_ExponentExtremes_ShouldAvoidIntermediateOverflowAndUnderflow()
    {
        var diagonal = DatabaseGeometry.Create(GeometryKind.LineString,
            [new(-double.MaxValue, -double.MaxValue), new(double.MaxValue, double.MaxValue)]);
        var crossing = DatabaseGeometry.Parse("LINESTRING(0 1,1 0)");
        Planar.Intersects(diagonal, crossing).ShouldBeTrue();
        var tiny = DatabaseGeometry.Parse("POINT(0 5E-324)");
        Planar.WithinDistance(diagonal, tiny, 0).ShouldBeFalse();
        Planar.WithinDistance(diagonal, tiny, double.Epsilon).ShouldBeTrue();
        var horizontal = DatabaseGeometry.Parse("LINESTRING(-1 0,1 0)");
        Planar.Distance(tiny, horizontal).ShouldBe(double.Epsilon);
        var almost = DatabaseGeometry.Parse("LINESTRING(0 5E-324,5E-324 5E-324)");
        var baseLine = DatabaseGeometry.Parse("LINESTRING(0 0,5E-324 0)");
        Planar.Disjoint(almost, baseLine).ShouldBeTrue();
        Planar.Distance(almost, baseLine).ShouldBe(double.Epsilon);

        var box = DatabaseGeometry.Parse("POLYGON((1E16 1E16,10000000000000002 1E16,10000000000000002 10000000000000002,1E16 10000000000000002,1E16 1E16))");
        Planar.Area(box).ShouldBe(4);
        var origin = DatabaseGeometry.Parse("POINT(0 0)");
        var distant = DatabaseGeometry.Parse("POINT(1E300 1E300)");
        Planar.Distance(origin, distant)!.Value.ShouldBe(Math.Sqrt(2) * 1e300, 1e285);
        Planar.WithinDistance(origin, distant, 1e300).ShouldBeFalse();
    }
}

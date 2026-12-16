using System;

using Shouldly;
using Xunit;

using Assimalign.Cohesion.Database.Types;

namespace Assimalign.Cohesion.Database.Types.Spatial.Tests;

public sealed class SphericalGeographyOracleTests
{
    [Fact(DisplayName = "Cohesion Test [Database.Types.Spatial] - Decimal sphere oracle checks 20000 seeded geography pairs")]
    public void Compare_SeededPairs_ShouldMatchDecimalOracle()
    {
        var random = new Random(938517);
        for (int i = 0; i < 20_000; i++)
        {
            var a = SphereShapes.Next(random, i % 4);
            var b = SphereShapes.Next(random, random.Next(8) == 0 ? random.Next(4) : i % 4);
            Verify(a, b, i, random.Next(3) == 0 ? 0 : random.NextDouble());
        }
    }

    private static void Verify(DatabaseGeography a, DatabaseGeography b, int index, double limit)
    {
        var left = new SphereOracle(a);
        var right = new SphereOracle(b);
        double distance = left.Distance(right);
        string context = $"Pair {index}, {a} and {b}";

        SphericalGeography.IsValid(a, out _).ShouldBeTrue(context);
        SphericalGeography.IsValid(b, out _).ShouldBeTrue(context);
        SphericalGeography.Distance(a, b, 1)!.Value.ShouldBe(distance, 1e-13, context);
        SphericalGeography.Intersects(a, b).ShouldBe(distance == 0, context);
        SphericalGeography.Disjoint(a, b).ShouldBe(distance > 0, context);
        SphericalGeography.Within(a, b).ShouldBe(right.Covers(left, true), context);
        SphericalGeography.Contains(a, b).ShouldBe(left.Covers(right, true), context);
        SphericalGeography.Covers(a, b).ShouldBe(left.Covers(right, false), context);
        SphericalGeography.WithinDistance(a, b, limit, 1).ShouldBe(distance <= limit, context);
    }
}

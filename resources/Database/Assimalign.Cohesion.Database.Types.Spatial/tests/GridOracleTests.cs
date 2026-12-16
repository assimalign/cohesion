using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;

using Shouldly;
using Xunit;

using Assimalign.Cohesion.Database.Types;

namespace Assimalign.Cohesion.Database.Types.Spatial.Tests;

public sealed class GridOracleTests
{
    [Fact(DisplayName = "Cohesion Test [Database.Types.Spatial] - Exact lattice enumeration checks 20000 seeded pairs including shared boundaries")]
    public void Compare_SeededPairs_ShouldAgreeWithExactLattice()
    {
        var random = new Random(172937);
        for (int i = 0; i < 20_000; i++)
        {
            var a = GridShapes.Next(random);
            var b = GridShapes.Next(random);
            Verify(a, b, random.Next(0, 12), i);
        }
    }

    [Fact(DisplayName = "Cohesion Test [Database.Types.Spatial] - Text and binary fixtures agree with enumerated positions and all planar operations")]
    public void Compare_StoredPairs_ShouldReplayIndependentResults()
    {
        var shapes = new List<DatabaseGeometry>();
        foreach (var row in Rows("SHAPES.tsv"))
        {
            var geometry = DatabaseGeometry.Parse(row[0]);
            DatabaseGeometry.FromWkb(Convert.FromHexString(row[1])).ShouldBe(geometry);
            geometry.ToWkt().ShouldBe(row[0]);
            Convert.ToHexString(geometry.ToWkb()).ShouldBe(row[1]);
            var grid = new GridOracle(geometry);
            grid.Validity.ToString().ShouldBe(row[2]);
            PlanarGeometry.IsValid(geometry, out var reason).ShouldBe(grid.Validity == SpatialValidity.Valid);
            reason.ShouldBe(grid.Validity);
            if (reason == SpatialValidity.Valid)
            {
                grid.Area.ShouldBe(Number(row[3]));
                grid.Length.ShouldBe(Number(row[4]), 1e-12);
                PlanarGeometry.Area(geometry).ShouldBe(grid.Area);
                PlanarGeometry.Length(geometry).ShouldBe(grid.Length, 1e-12);
            }
            shapes.Add(geometry);
        }
        shapes.Count.ShouldBe(88);

        int count = 0;
        foreach (var row in Rows("PAIRS.tsv"))
        {
            var a = shapes[int.Parse(row[0], CultureInfo.InvariantCulture)];
            var b = shapes[int.Parse(row[1], CultureInfo.InvariantCulture)];
            var radius = Number(row[7]);
            Verify(a, b, (int)(4 * radius), count++);
            if (row[2] == "-") { PlanarGeometry.Distance(a, b).ShouldBeNull(); }
            else { PlanarGeometry.Distance(a, b)!.Value.ShouldBe(Number(row[2]), 1e-12); }
            PlanarGeometry.Intersects(a, b).ShouldBe(row[3] == "1");
            PlanarGeometry.Within(a, b).ShouldBe(row[4] == "1");
            PlanarGeometry.Contains(a, b).ShouldBe(row[5] == "1");
            PlanarGeometry.Disjoint(a, b).ShouldBe(row[6] == "1");
            PlanarGeometry.WithinDistance(a, b, radius).ShouldBe(row[8] == "1");
        }
        count.ShouldBe(512);

        static double Number(string text) => double.Parse(text, CultureInfo.InvariantCulture);
        static IEnumerable<string[]> Rows(string file) =>
            File.ReadLines(Path.Combine(AppContext.BaseDirectory, "TestObjects", file)).Skip(1).Select(line => line.Split('\t'));
    }

    private static void Verify(DatabaseGeometry a, DatabaseGeometry b, int quarterRadius, int index)
    {
        var left = new GridOracle(a);
        var right = new GridOracle(b);
        int? squared = left.SquaredDistance(right);
        bool within = left.Within(right);
        bool contains = right.Within(left);
        bool intersects = squared == 0;
        double? distance = squared.HasValue ? Math.Sqrt(squared.Value) / 4 : null;
        string context = string.Create(CultureInfo.InvariantCulture, $"Pair {index}, {a} and {b}, radius {quarterRadius}/4");
        PlanarGeometry.IsValid(a, out var reason).ShouldBe(left.Validity == SpatialValidity.Valid, context);
        reason.ShouldBe(left.Validity, context);
        PlanarGeometry.Area(a).ShouldBe(left.Area, 1e-12, context);
        PlanarGeometry.Length(a).ShouldBe(left.Length, 1e-12, context);
        PlanarGeometry.Intersects(a, b).ShouldBe(intersects, context);
        PlanarGeometry.Disjoint(a, b).ShouldBe(!intersects, context);
        PlanarGeometry.Within(a, b).ShouldBe(within, context);
        PlanarGeometry.Contains(a, b).ShouldBe(contains, context);
        PlanarGeometry.WithinDistance(a, b, quarterRadius / 4d).ShouldBe(squared <= quarterRadius * quarterRadius, context);
        if (distance.HasValue) { PlanarGeometry.Distance(a, b)!.Value.ShouldBe(distance.Value, 1e-12, context); }
        else { PlanarGeometry.Distance(a, b).ShouldBeNull(context); }
    }
}

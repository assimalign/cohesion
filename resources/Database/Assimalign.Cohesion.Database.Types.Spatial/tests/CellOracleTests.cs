using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Linq;
using System.Runtime.CompilerServices;
using System.Threading;
using System.Threading.Tasks;

using Shouldly;
using Xunit;
using Xunit.Abstractions;

using Assimalign.Cohesion.Database.Types;

namespace Assimalign.Cohesion.Database.Types.Spatial.Tests;

public sealed class CellOracleTests
{
    private readonly ITestOutputHelper _output;

    public CellOracleTests(ITestOutputHelper output) => _output = output;

    // Each data set runs as five cases of 1000 queries, which together cover queries
    // 0 to 4999. One case of 5000 ran close to the test host's hang limit on a slow machine.
    [Theory(DisplayName = "Cohesion Test [Database.Types.Spatial] - Cell scans agree with every planar row for 5000 queries of each kind")]
    [InlineData(0)]
    [InlineData(1000)]
    [InlineData(2000)]
    [InlineData(3000)]
    [InlineData(4000)]
    public async Task Scan_PlanarTree_ShouldMatchFullScan(int first)
    {
        var index = SpatialCellIndex.CreatePlanar(default, new(4096, 4096));
        var values = CellData.PlanarValues(new Random(94237), 20_000);
        await CompareAsync(index, values, 1000, (shape, d) => index.Cover(shape, d),
            i =>
            {
                var random = new Random(7381 + i);
                var p = CellData.PlanarPosition(random, i);
                return (p, CellData.Point(p), CellData.Triangle(p, random.Next(1, 33)), random.Next(81));
            },
            (a, b) => PlanarGeometry.Intersects(a, b), (a, b, d) => PlanarGeometry.WithinDistance(a, b, d),
            (a, b) => PlanarGeometry.Distance(a, b)!.Value, first);
    }

    [Theory(DisplayName = "Cohesion Test [Database.Types.Spatial] - Geographic cell scans agree with every row across seams and poles")]
    [InlineData(true, 0)]
    [InlineData(true, 1000)]
    [InlineData(true, 2000)]
    [InlineData(true, 3000)]
    [InlineData(true, 4000)]
    [InlineData(false, 0)]
    [InlineData(false, 1000)]
    [InlineData(false, 2000)]
    [InlineData(false, 3000)]
    [InlineData(false, 4000)]
    public async Task Scan_GeographyTree_ShouldMatchFullScan(bool spherical, int first)
    {
        const double radius = SphericalGeography.PostGisRadius;
        var index = SpatialCellIndex.CreateGeography(radius: spherical ? radius : null);
        var values = CellData.GeographicValues(new Random(72789), 256);
        await CompareAsync(index, values, 1000, (shape, d) => index.Cover(shape, d),
            i =>
            {
                var random = new Random((spherical ? 8435 : 13268) + i);
                var p = CellData.GeographicPosition(random, i);
                return (p, CellData.GeographicPoint(p), CellData.GeographicRegion(p, random.Next(1, 13)), random.Next(900_000));
            },
            (a, b) => SphericalGeography.Intersects(a, b),
            (a, b, d) => spherical ? SphericalGeography.WithinDistance(a, b, d, radius) : Wgs84Geography.WithinDistance(a, b, d),
            (a, b) => (spherical ? SphericalGeography.Distance(a, b, radius) : Wgs84Geography.Distance(a, b))!.Value, first);
    }

    private async Task CompareAsync<T>(SpatialCellIndex index, T[] values, int count, Func<T, double, SpatialCell[]> cover,
        Func<int, (DatabaseCoordinate Position, T Point, T Region, double Radius)> query,
        Func<T, T, bool> intersects, Func<T, T, double, bool> within, Func<T, T, double> distance, int first = 0)
    {
        using var tree = new CellTree();
        foreach (var value in values.Take(64)) { cover(value, 0); }
        var clock = Stopwatch.StartNew();
        var keys = values.Select(value => cover(value, 0)).ToArray();
        clock.Stop();
        await tree.LoadAsync(keys);
        string[] operations = ["intersects", "within distance", "nearest"];
        var costs = new Cost[count, operations.Length];

        await Parallel.ForEachAsync(Enumerable.Range(first, count), new ParallelOptions { MaxDegreeOfParallelism = 3 },
            async (i, token) =>
            {
                var (position, point, region, radius) = query(i);
                var target = i % 10 == 0 ? region : point;
                int k = 1 + i % 100;
                var intersections = new List<ulong>();
                var close = new List<ulong>();
                var all = new SpatialNearestMatch[values.Length];
                for (ulong id = 0; id < (ulong)values.Length; id++)
                {
                    if (intersects(region, values[id])) { intersections.Add(id); }
                    if (within(target, values[id], radius)) { close.Add(id); }
                    all[id] = new(id, distance(point, values[id]));
                }

                costs[i - first, 0] = await CheckAsync(cover(region, 0), id => intersects(region, values[id]), intersections, token);
                costs[i - first, 1] = await CheckAsync(cover(target, radius), id => within(target, values[id], radius), close, token);
                int reads = 0;
                var visited = new HashSet<ulong>();
                var nearest = await index.NearestAsync(position, index.Srid, k, int.MaxValue,
                    Scan, (id, _) => new(distance(point, values[id])), token);
                nearest.LimitReached.ShouldBeFalse();
                nearest.Matches.ShouldBe(all.OrderBy(m => m.Distance).ThenBy(m => m.EntryReference).Take(k).ToArray(),
                    $"nearest {i} at {position}");
                costs[i - first, 2] = new(reads, nearest.Candidates, visited.Count, k);

                // Only the test collects every reference, to measure duplicate reads.
                async IAsyncEnumerable<ulong> Scan(SpatialKeyRange range, [EnumeratorCancellation] CancellationToken ct)
                {
                    reads++;
                    await foreach (ulong id in tree.Scan(range, ct))
                    {
                        visited.Add(id);
                        yield return id;
                    }
                }

                async Task<Cost> CheckAsync(SpatialCell[] cells, Func<ulong, bool> confirm,
                    List<ulong> expected, CancellationToken cancellationToken)
                {
                    var ranges = index.Ranges(cells);
                    var candidates = new HashSet<ulong>();
                    int entries = 0;
                    foreach (var range in ranges)
                    {
                        await foreach (ulong id in tree.Scan(range, cancellationToken))
                        {
                            entries++;
                            candidates.Add(id);
                        }
                    }
                    candidates.Where(confirm).Order().ToArray().ShouldBe(expected.ToArray(), $"region or distance {i} at {position}");
                    return new(ranges.Length, entries, candidates.Count, expected.Count);
                }
            });
        await tree.CloseReaderAsync();

        string metric = index.IsGeography ? index.Radius.HasValue ? "Sphere" : "WGS84" : "Planar";
        _output.WriteLine($"Cost {metric} {values.Length} values, {clock.Elapsed.TotalMicroseconds / values.Length:F3} us per cover");
        for (int kind = 0; kind < operations.Length; kind++)
        {
            var rows = Enumerable.Range(0, count).Select(i => costs[i, kind]).ToArray();
            int entries = rows.Sum(c => c.Entries), answers = rows.Sum(c => c.Answers);
            int distinct = rows.Sum(c => c.Distinct);
            _output.WriteLine($"Cost {metric} {operations[kind]} {count} queries, {rows.Average(c => c.Ranges):F3} ranges, " +
                $"{entries} entries, {distinct} distinct, {answers} answers, " +
                $"{(double)entries / answers:F4} entries and {(double)distinct / answers:F4} distinct per answer");
        }
    }

    private readonly record struct Cost(int Ranges, int Entries, int Distinct, int Answers);
}

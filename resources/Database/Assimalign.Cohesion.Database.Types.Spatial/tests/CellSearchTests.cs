using System;
using System.Collections.Generic;
using System.Linq;
using System.Runtime.CompilerServices;
using System.Threading;
using System.Threading.Tasks;

using Shouldly;
using Xunit;

using Assimalign.Cohesion.Database.Types;

namespace Assimalign.Cohesion.Database.Types.Spatial.Tests;

public sealed class CellSearchTests
{
    [Fact(DisplayName = "Cohesion Test [Database.Types.Spatial] - A point just beyond the next boundary beats the far corner in the current ring")]
    public async Task Nearest_NextRing_ShouldNotStopAtTheFollowingBound()
    {
        var index = SpatialCellIndex.CreatePlanar(default, new(64, 64));
        var query = new DatabaseCoordinate(7.875, 7.875);
        // The unit neighbourhood includes the second point. A two-unit
        // stopping bound would discard the nearer point just outside it.
        await VerifyAsync(index, query, [new(9, 7.875), new(6.5, 7.5), new(35, 30)], 1);
        await VerifyAsync(index, query, [new(8.99, 8.99), new(6.01, 6.01), new(9.7, 7.9)], 1);
        await VerifyAsync(index, query, [new(6, 7), new(12, 30), new(35, 30)], 8);
        await VerifyAsync(index, query, [], 1);
    }

    [Fact(DisplayName = "Cohesion Test [Database.Types.Spatial] - Equidistant references in different rings keep unsigned reference order")]
    public async Task Nearest_EqualDistances_ShouldReplaceALaterReference()
    {
        var index = SpatialCellIndex.CreatePlanar(default, new(64, 64));
        await VerifyAsync(index, new(7.875, 7.875), [new(9.125, 7.875), new(6.625, 7.875)], 1);
        await VerifyAsync(index, new(32, 32), [new(33, 32), new(31, 32), new(32, 31), new(32, 33)], 3);
    }

    [Theory(DisplayName = "Cohesion Test [Database.Types.Spatial] - Nearest includes other faces, both poles, aliases and the opposite root")]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Nearest_GlobeSeams_ShouldMatchEveryDistance(bool spherical)
    {
        var index = SpatialCellIndex.CreateGeography(radius: spherical ? 1 : null);
        await VerifyAsync(index, new(44.99999, 0), [new(45.00001, 0), new(44.9, 0), new(43, 0)], 1);
        await VerifyAsync(index, new(179.999999, -10), [new(-179.999999, -10), new(179.98, -10)], 1);
        await VerifyAsync(index, new(-180, 0), [new(180, 0), new(-180, 0), new(-179, 0)], 2);
        await VerifyAsync(index, new(0, 0), [new(175, 0), new(-180, 0)], 1);
        foreach (int sign in new[] { -1, 1 })
        {
            await VerifyAsync(index, new(73, 90 * sign), [new(0, 89 * sign), new(-90, 89 * sign),
                new(180, 89 * sign), new(0, 80 * sign)], 2);
            await VerifyAsync(index, new(0, 89.999 * sign), [new(180, 89.999 * sign), new(0, 89 * sign)], 1);
            await VerifyAsync(index, new(-45, 35.26439 * sign),
                [new(-45.00001, 35.2644 * sign), new(-44, 35 * sign)], 1);
        }
    }

    [Fact(DisplayName = "Cohesion Test [Database.Types.Spatial] - Nearest does not stop before a nearer point on the globe")]
    public async Task Nearest_FewPointsInARing_ShouldMatchEveryDistance()
    {
        // Few points at a distance of one to two cells: one inside the area that the search has read can be
        // farther than one just outside it. Half of the origins are near the edge of a face.
        var index = SpatialCellIndex.CreateGeography();
        var random = new Random(2160);
        for (int i = 0; i < 3000; i++)
        {
            double cell = Math.Pow(2, 5 - 14 * random.NextDouble());
            double latitude = random.Next(-80, 81) + random.NextDouble();
            double longitude = i % 2 == 0 ? random.Next(-180, 180) + random.NextDouble()
                : random.Next(-2, 2) * 90 + 45 + (random.NextDouble() - 0.5) * cell;
            var points = new DatabaseCoordinate[4];
            for (int j = 0; j < points.Length; j++)
            {
                double angle = random.NextDouble() * 2 * Math.PI, distance = (1 + random.NextDouble()) * cell;
                points[j] = new(Math.IEEERemainder(longitude + distance * Math.Cos(angle) / Math.Cos(latitude * Math.PI / 180), 360),
                    Math.Clamp(latitude + distance * Math.Sin(angle), -90, 90));
            }
            await VerifyAsync(index, new(longitude, latitude), points, 1);
        }
    }

    [Fact(DisplayName = "Cohesion Test [Database.Types.Spatial] - Repeated keys, candidate exhaustion and cancellation release enumeration")]
    public async Task Nearest_BudgetAndCancellation_ShouldStopAndDispose()
    {
        var index = SpatialCellIndex.CreatePlanar(default, new(8, 8));
        var position = new DatabaseCoordinate(4, 4);
        var key = index.CellAt(position).Id;
        int visits = 0, evaluated = 0, disposed = 0;
        using var source = new CancellationTokenSource();

        var result = await index.NearestAsync(position, 0, 3, 3, Scan, Distance);
        result.LimitReached.ShouldBeTrue();
        result.Candidates.ShouldBe(3);
        result.Matches.ShouldBe(new SpatialNearestMatch[] { new(1, 0), new(ulong.MaxValue, 0) });
        evaluated.ShouldBe(2);
        visits.ShouldBe(3);
        disposed.ShouldBe(1);
        (await index.NearestAsync(position, 0, 1, 0, Scan, Distance)).LimitReached.ShouldBeTrue();
        (await index.NearestAsync(position, 0, 0, 1, Scan, Distance)).Matches.ShouldBeEmpty();
        visits.ShouldBe(3);
        Should.Throw<SpatialException>(() => index.NearestAsync(position, 1, 1, 2, Scan, Distance))
            .Code.ShouldBe(SpatialErrorCode.MixedSrid);
        Should.Throw<SpatialException>(() => index.NearestAsync(new(-1, 0), 0, 1, 2, Scan, Distance))
            .Code.ShouldBe(SpatialErrorCode.OutsideExtent);
        Should.Throw<ArgumentOutOfRangeException>(() => index.NearestAsync(position, 0, -1, 2, Scan, Distance));
        Should.Throw<ArgumentOutOfRangeException>(() => index.NearestAsync(position, 0, 1, -1, Scan, Distance));

        await Should.ThrowAsync<OperationCanceledException>(async () =>
            await index.NearestAsync(position, 0, 5, 10, Scan, Cancel, source.Token));
        disposed.ShouldBe(2);
        Should.Throw<OperationCanceledException>(() =>
            index.NearestAsync(position, 0, 5, 10, Scan, Distance, source.Token));

        async IAsyncEnumerable<ulong> Scan(SpatialKeyRange range, [EnumeratorCancellation] CancellationToken token)
        {
            if (key < range.Start || key > range.End) { yield break; }
            await Task.Yield();
            try
            {
                foreach (ulong id in new ulong[] { ulong.MaxValue, 1, 1, 0 })
                {
                    token.ThrowIfCancellationRequested();
                    visits++;
                    yield return id;
                }
            }
            finally { disposed++; }
        }

        ValueTask<double> Distance(ulong id, CancellationToken token)
        {
            evaluated++;
            return new(0.0);
        }

        ValueTask<double> Cancel(ulong id, CancellationToken token)
        {
            token.ShouldBe(source.Token);
            source.Cancel();
            return new(0.0);
        }
    }

    [Fact(DisplayName = "Cohesion Test [Database.Types.Spatial] - Replacing every heap entry keeps allocation independent of stream length")]
    public async Task Nearest_ImprovingCandidates_ShouldReuseWinnerSlots()
    {
        var index = SpatialCellIndex.CreatePlanar(default, new(1, 1));
        var position = new DatabaseCoordinate(0.5, 0.5);
        ulong key = index.CellAt(position).Id;
        await MeasureAsync(256);

        long small = await MeasureAsync(512);
        long large = await MeasureAsync(100_000);

        large.ShouldBeLessThanOrEqualTo(small + 16_384);

        async Task<long> MeasureAsync(ulong count)
        {
            // The range stream and distance callback both complete synchronously.
            long before = GC.GetAllocatedBytesForCurrentThread();
            var result = await index.NearestAsync(position, 0, 4, int.MaxValue, Scan, (_, _) => new(0.0));
            long allocated = GC.GetAllocatedBytesForCurrentThread() - before;
            result.Candidates.ShouldBe((int)count);
            result.Matches.ShouldBe(new SpatialNearestMatch[] { new(1, 0), new(2, 0), new(3, 0), new(4, 0) });
            return allocated;

            async IAsyncEnumerable<ulong> Scan(SpatialKeyRange range, [EnumeratorCancellation] CancellationToken token)
            {
                await Task.CompletedTask;
                if (range.Start > key || range.End < key) { yield break; }
                for (ulong i = count; i != 0; i--)
                {
                    token.ThrowIfCancellationRequested();
                    yield return i;
                }
            }
        }
    }

    private static async Task VerifyAsync(SpatialCellIndex index, DatabaseCoordinate position, DatabaseCoordinate[] points, int k)
    {
        var cells = points.Select(p => index.IsGeography ? index.Cover(CellData.GeographicPoint(p)) :
            index.Cover(CellData.Point(p))).ToArray();
        var reads = new List<SpatialKeyRange>();
        using var tree = new CellTree();
        await tree.LoadAsync(cells);
        var expected = points.Select((_, id) => new SpatialNearestMatch((ulong)id, Measure((ulong)id)))
            .OrderBy(row => row.Distance).ThenBy(row => row.EntryReference).Take(k).ToArray();

        var actual = await index.NearestAsync(position, index.Srid, k, 1000,
            (range, token) => { reads.Add(range); return tree.Scan(range, token); },
            (reference, _) => new(Measure(reference)));
        await tree.CloseReaderAsync();

        actual.LimitReached.ShouldBeFalse();
        actual.Matches.ShouldBe(expected);
        reads.Sort((a, b) => a.Start.CompareTo(b.Start));
        for (int i = 0; i < reads.Count; i++)
        {
            reads[i].Start.ShouldBeLessThanOrEqualTo(reads[i].End);
            if (i > 0) { reads[i - 1].End.ShouldBeLessThan(reads[i].Start); }
        }

        double Measure(ulong id)
        {
            if (!index.IsGeography) { return PlanarGeometry.Distance(CellData.Point(position), CellData.Point(points[id]))!.Value; }
            return index.Radius is { } r ? SphericalGeography.Distance(position, points[id], r) : Wgs84Geography.Distance(position, points[id]);
        }
    }
}

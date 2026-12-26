using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;

using Assimalign.Cohesion.Database.Types;

namespace Assimalign.Cohesion.Database.Types.Spatial.Internal;

internal static class CellSearch
{
    // Start with a 65536 by 65536 grid per face. Each initial range
    // already includes all finer descendants, avoiding fourteen sparse rings.
    internal const int InitialLevel = 16;

    private static readonly Comparer<SpatialNearestMatch> _worstFirst =
        Comparer<SpatialNearestMatch>.Create(static (left, right) => Compare(right, left));

    private static int Compare(SpatialNearestMatch left, SpatialNearestMatch right)
    {
        int order = left.Distance.CompareTo(right.Distance);
        return order == 0 ? left.EntryReference.CompareTo(right.EntryReference) : order;
    }

    internal static async ValueTask<SpatialNearestResult> FindAsync(
        SpatialCellIndex index, DatabaseCoordinate position, SpatialCell centre, int k, int candidateLimit,
        Func<SpatialKeyRange, CancellationToken, IAsyncEnumerable<ulong>> scan,
        Func<ulong, CancellationToken, ValueTask<double>> distance, CancellationToken cancellationToken = default)
    {
        if (k == 0 || candidateLimit == 0) { return new([], 0, k > 0); }

        // Reverse the priority comparison to keep the worst winner at the root.
        // Replace it in place, even if every new candidate improves the cutoff.
        var best = new PriorityQueue<ulong, SpatialNearestMatch>(_worstFirst);
        var retained = new HashSet<ulong>();
        int candidates = 0;
        SpatialKeyRange[] previous = [];
        while (true)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var neighbourhood = CellRanges.Merge([centre, .. index.Neighbours(centre)]);
            foreach (var range in CellRanges.Difference(neighbourhood, previous))
            {
                if (!await ReadAsync(range, cancellationToken).ConfigureAwait(false)) { return Finish(true); }
            }
            if (best.Count == k && best.TryPeek(out _, out var kth) &&
                LowerBound(index, position, centre) > kth.Distance) { break; }
            if (centre.Parent is not { } parent)
            {
                if (index.IsGeography)
                {
                    // A face and its four edge neighbours omit only the opposite face.
                    var opposite = new CellGrid((centre.Face + 3) % 6, 0, 0, 0).Encode();
                    if (!await ReadAsync(opposite.LeafRange, cancellationToken).ConfigureAwait(false)) { return Finish(true); }
                }
                break;
            }
            previous = neighbourhood;
            centre = parent;
        }
        return Finish(false);

        async ValueTask<bool> ReadAsync(SpatialKeyRange range, CancellationToken cancellationToken = default)
        {
            cancellationToken.ThrowIfCancellationRequested();
            await foreach (ulong reference in scan(range, cancellationToken).WithCancellation(cancellationToken).ConfigureAwait(false))
            {
                cancellationToken.ThrowIfCancellationRequested();
                candidates++;
                if (!retained.Contains(reference))
                {
                    double score = await distance(reference, cancellationToken).ConfigureAwait(false);
                    cancellationToken.ThrowIfCancellationRequested();
                    if (!(score >= 0))
                    {
                        throw new SpatialException(SpatialErrorCode.InvalidDistance, ErrorMessages.CandidateDistance);
                    }
                    // An evicted reference can never qualify again. Only current
                    // winners need to be remembered across keys of the same shape.
                    var candidate = new SpatialNearestMatch(reference, score);
                    if (best.Count < k)
                    {
                        best.Enqueue(reference, candidate);
                        retained.Add(reference);
                    }
                    else if (best.TryPeek(out _, out var worst) && Compare(candidate, worst) < 0)
                    {
                        retained.Remove(best.DequeueEnqueue(reference, candidate));
                        retained.Add(reference);
                    }
                }
                if (candidates == candidateLimit) { return false; }
            }
            return true;
        }

        SpatialNearestResult Finish(bool limited)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var matches = new SpatialNearestMatch[best.Count];
            while (best.TryDequeue(out _, out var match))
            {
                cancellationToken.ThrowIfCancellationRequested();
                matches[best.Count] = match;
            }
            return new(matches, candidates, limited);
        }
    }

    // Every unseen cell is separated in some grid axis by at least one
    // full cell width. Cube projection moves at most sqrt(6) per radian.
    private static double LowerBound(SpatialCellIndex index, DatabaseCoordinate position, SpatialCell centre)
    {
        double bound;
        var grid = CellGrid.Decode(centre);
        if (index.IsGeography)
        {
            double angle = FaceBound(position, grid) ?? 2.0 / (1 << grid.Level) / 2.5;
            bound = (angle - SpatialCellIndex.AngleGuard) * index.DistanceScale;
        }
        else
        {
            var x = new PlanarAxis(index.Min.X, index.Max.X);
            var y = new PlanarAxis(index.Min.Y, index.Max.Y);
            bound = Math.Min(x.Outside(position.X, grid.X, grid.Level), y.Outside(position.Y, grid.Y, grid.Level));
        }
        // Round down for floating metric comparisons, including subnormals.
        return Math.Max(0, double.BitDecrement(bound * (1 - 1e-12)));
    }

    // A neighbourhood inside one face has a smaller stretch than the whole cube, and its
    // edges are farther away than one width. Null when it reaches another face.
    private static double? FaceBound(DatabaseCoordinate position, CellGrid grid)
    {
        long size = 1L << grid.Level;
        if (Math.Min(grid.X, grid.Y) < 1 || Math.Max(grid.X, grid.Y) + 2 > size) { return null; }
        long width = 2 * CubeVector.Scale / size;
        var p = CubeVector.Project(Ray.From(position)).Local(grid.Face);
        var (gapX, farX) = Axis(p.X, grid.X);
        var (gapY, farY) = Axis(p.Y, grid.Y);
        // The norm of the gradient of u is sqrt((1 + u^2)(1 + u^2 + v^2)).
        double radius = 1 + farX * farX + farY * farY;
        return Math.Min(gapX / Math.Sqrt((1 + farX * farX) * radius), gapY / Math.Sqrt((1 + farY * farY) * radius));

        // The gap to the nearer edge, less one unit of projection error, and the largest ordinate.
        (double Gap, double Far) Axis(long value, int cell)
        {
            long low = (cell - 1) * width - CubeVector.Scale, high = low + 3 * width;
            return ((Math.Min(value - low, high - value) - 1) / (double)CubeVector.Scale,
                Math.Max(Math.Abs(low), Math.Abs(high)) / (double)CubeVector.Scale);
        }
    }
}

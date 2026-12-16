using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;

using Assimalign.Cohesion.Database.Types;

namespace Assimalign.Cohesion.Database.Indexing.Internal;

internal static class ExactVectorScan
{
    internal static async ValueTask<ReadOnlyMemory<VectorMatch>> FindNearestAsync(
        VectorMetric metric, DatabaseVector query, int k,
        IAsyncEnumerable<(ulong EntryReference, DatabaseVector Vector)> candidates,
        CancellationToken cancellationToken, bool retainAllForTest)
    {
        ArgumentNullException.ThrowIfNull(query);
        ArgumentNullException.ThrowIfNull(candidates);
        ArgumentOutOfRangeException.ThrowIfNegative(k);
        VectorDistanceKernel.ValidateMetric(metric);
        cancellationToken.ThrowIfCancellationRequested();
        if (k == 0)
        {
            return ReadOnlyMemory<VectorMatch>.Empty;
        }

        var heap = new TopKHeap<VectorMatch, VectorMatchComparer>(k);
        // The allocation regression test enables this mutation for a positive control.
        List<DatabaseVector>? retained = retainAllForTest ? new() : null;
        await foreach (var candidate in candidates.WithCancellation(cancellationToken).ConfigureAwait(false))
        {
            cancellationToken.ThrowIfCancellationRequested();
            double distance = VectorDistance.Measure(metric, query, candidate.Vector);
            heap.Consider(new(candidate.EntryReference, distance));
            retained?.Add(candidate.Vector);
        }
        cancellationToken.ThrowIfCancellationRequested();
        return heap.Finish();
    }
}

using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;

using Assimalign.Cohesion.Database.Indexing.Internal;
using Assimalign.Cohesion.Database.Types;

namespace Assimalign.Cohesion.Database.Indexing;

/// <summary>Finds exact nearest neighbors in a caller-supplied stream of visible entries.</summary>
public static class ExactVectorSearch
{
    /// <summary>Returns up to <paramref name="k"/> entries ordered by ascending distance, then by unsigned entry reference.</summary>
    /// <param name="metric">The distance definition.</param>
    /// <param name="query">The query vector.</param>
    /// <param name="k">The maximum number of results. Zero skips enumeration.</param>
    /// <param name="candidates">The entries to consider. A synchronous source can use <c>ToAsyncEnumerable()</c>.</param>
    /// <param name="cancellationToken">Cancellation passed to the source and checked between entries.</param>
    /// <returns>Owned result memory containing references and their measured distances.</returns>
    /// <exception cref="ArgumentNullException">The query, source or a candidate vector is null.</exception>
    /// <exception cref="ArgumentOutOfRangeException">The metric is unknown or k is negative.</exception>
    /// <exception cref="IndexException">A candidate and the query have different dimensions (CK02005).</exception>
    /// <exception cref="OperationCanceledException">Cancellation was requested.</exception>
    public static ValueTask<ReadOnlyMemory<(ulong EntryReference, double Distance)>> FindNearestAsync(
        VectorMetric metric, DatabaseVector query, int k,
        IAsyncEnumerable<(ulong EntryReference, DatabaseVector Vector)> candidates, CancellationToken cancellationToken = default)
        => ExactVectorScan.FindNearestAsync(metric, query, k, candidates, cancellationToken, retainAllForTest: false);
}

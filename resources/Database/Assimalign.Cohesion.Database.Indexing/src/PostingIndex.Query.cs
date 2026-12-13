using System;
using System.Threading;

using Assimalign.Cohesion.Database.Transactions;
using Assimalign.Cohesion.Database.Types.Text;

namespace Assimalign.Cohesion.Database.Indexing;

public sealed partial class PostingIndex
{
    /// <summary>Opens an ascending scan for a text query at a pinned snapshot.</summary>
    /// <param name="snapshot">Snapshot the caller keeps pinned until the scan is disposed.</param>
    /// <param name="query">Query with a positive posting source for every alternative.</param>
    /// <param name="visitLimit">Maximum physical dictionary and posting read steps over this scan.</param>
    /// <param name="memoryLimitBytes">Maximum charged scan workspace in bytes.</param>
    /// <param name="prefixTermLimit">Maximum number of populated terms in a prefix expansion.</param>
    /// <param name="prefixVisitLimit">Maximum dictionary seeks for prefix expansion, including empty terms.</param>
    /// <param name="startReference">First eligible reference, inclusive.</param>
    /// <param name="cancellationToken">Cancels opening and subsequent reads.</param>
    /// <returns>A resumable scan. Inspect its bound flag after the final move.</returns>
    /// <remarks>Opening a positional or weight-restricted query asserts that the index was populated
    /// with <see cref="PostingTerm.Encode"/>. Plain Boolean membership uses only the dictionary keys and stamps.</remarks>
    /// <exception cref="ArgumentNullException">The snapshot or query is null.</exception>
    /// <exception cref="ArgumentOutOfRangeException">A limit is nonpositive.</exception>
    /// <exception cref="IndexException">A prefix exceeds its limits or the query lacks a positive posting source.</exception>
    /// <exception cref="OperationCanceledException">Cancellation was requested.</exception>
    public PostingQueryScan OpenScan(TransactionSnapshot snapshot, TextQuery query, int visitLimit = 100_000,
        long memoryLimitBytes = 8 * 1024 * 1024, int prefixTermLimit = 128, int prefixVisitLimit = 1024,
        ulong startReference = 0, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(snapshot);
        ArgumentNullException.ThrowIfNull(query);
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(visitLimit);
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(memoryLimitBytes);
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(prefixTermLimit);
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(prefixVisitLimit);
        cancellationToken.ThrowIfCancellationRequested();
        return new PostingQueryScan(this, snapshot, query, visitLimit, memoryLimitBytes, prefixTermLimit,
            prefixVisitLimit, startReference, ranked: false, cancellationToken);
    }
}


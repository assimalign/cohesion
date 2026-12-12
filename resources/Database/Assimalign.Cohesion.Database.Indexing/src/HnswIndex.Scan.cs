using System;
using System.Threading;

using Assimalign.Cohesion.Database.Transactions;
using Assimalign.Cohesion.Database.Types;

namespace Assimalign.Cohesion.Database.Indexing;

public sealed partial class HnswIndex
{
    // One candidate, four int slots for lookup and queues, and a returned pair.
    internal const int ScanBytesPerVisit = 64;
    internal Action<long>? ScanStepTimedForTest { get; set; }

    /// <summary>
    /// Opens a strictly ordered, incremental scan of neighbors visible to a pinned statement snapshot.
    /// </summary>
    /// <param name="snapshot">The caller's pinned statement snapshot.</param>
    /// <param name="query">A vector with the index dimension.</param>
    /// <param name="maxVisits">Maximum lifetime visits, including upper-layer evaluations, invisible versions and re-expansions after repair. Defaults to 20,000.</param>
    /// <param name="maxMemoryBytes">Maximum scan array payload, including returned batches, in bytes. Defaults to 2 MiB.</param>
    /// <param name="efSearch">Maximum base expansions and ranked output per exploration step, from 1 through 4,096. Defaults to 200.</param>
    /// <param name="cancellationToken">Cancels opening and subsequent reads.</param>
    /// <returns>A scan that yields owned batches for the caller to filter.</returns>
    /// <remarks>
    /// Opening descends the upper layers and explores one step at the base. Later reads resume
    /// exploration as each set of ranked neighbors drains. A later discovery before the last
    /// returned distance and reference is omitted. The caller keeps the snapshot pin until disposal.
    /// </remarks>
    /// <exception cref="ArgumentNullException">The query or snapshot is null.</exception>
    /// <exception cref="IndexException">The query dimension differs from the index (CK02005).</exception>
    /// <exception cref="IndexCorruptionException">A graph page read during traversal is damaged.</exception>
    /// <exception cref="ArgumentOutOfRangeException">Either budget is nonpositive or the search breadth is outside its range.</exception>
    /// <exception cref="OperationCanceledException">Cancellation was requested.</exception>
    public HnswScan OpenScan(TransactionSnapshot snapshot, DatabaseVector query, int maxVisits = 20_000,
        int maxMemoryBytes = 2 * 1024 * 1024, int efSearch = DefaultEfSearch, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(snapshot);
        ValidateVector(query);
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(maxVisits);
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(maxMemoryBytes);
        ArgumentOutOfRangeException.ThrowIfLessThan(efSearch, 1);
        ArgumentOutOfRangeException.ThrowIfGreaterThan(efSearch, 4096);
        cancellationToken.ThrowIfCancellationRequested();
        return new HnswScan(this, snapshot, query, maxVisits, maxMemoryBytes, efSearch, cancellationToken);
    }
}

using System;
using System.Diagnostics;
using System.Threading;
using System.Threading.Tasks;

using Assimalign.Cohesion.Database.Indexing.Internal;
using Assimalign.Cohesion.Database.Transactions;
using Assimalign.Cohesion.Database.Types;

namespace Assimalign.Cohesion.Database.Indexing;

/// <summary>
/// Reads snapshot-visible neighbors in ascending distance and unsigned reference order.
/// </summary>
/// <remarks>
/// Apply the query predicate to each returned batch. Keep the caller's statement pin until disposal.
/// Each new exploration step may discover neighbors preceding the last match already returned.
/// The scan omits these late matches to preserve strict order. One reader at a time may advance
/// or dispose a scan. The snapshot owner collects its targets before mutating the index.
/// </remarks>
[DebuggerDisplay("StoppedAtBound = {StoppedAtBound}")]
[DebuggerTypeProxy(typeof(DebugView))]
public sealed class HnswScan : IAsyncDisposable
{
    private HnswScanState? _state;
    private HnswIndex? _index;
    private CancellationToken _openingToken;

    internal HnswScan(HnswIndex index, TransactionSnapshot snapshot, DatabaseVector query, int maxVisits,
        int maxMemoryBytes, int efSearch, CancellationToken openingToken)
    {
        _index = index;
        _openingToken = openingToken;
        var observe = index.ScanStepTimedForTest;
        index.Latch.EnterRead(openingToken);
        long started = observe is null ? 0 : Stopwatch.GetTimestamp();
        long elapsed;
        try
        {
            var (entry, top) = index.Pages.ReadHead();
            int capacity = entry == 0 ? 0 : (int)Math.Min(index.Pages.MaximumElementCount,
                Math.Min(maxVisits, maxMemoryBytes / HnswIndex.ScanBytesPerVisit));
            _state = new HnswScanState(index.Pages, snapshot, query, capacity, maxVisits, efSearch);
            _state.Open(entry, top, openingToken);
            StoppedAtBound = _state.StoppedAtBound;
            if (!_state.Finished) { index.Pages.RegisterScan(this); }
        }
        finally
        {
            elapsed = observe is null ? 0 : Stopwatch.GetTimestamp() - started;
            index.Latch.ExitRead();
        }
        try { observe?.Invoke(elapsed); }
        catch { Release(); throw; }
    }

    internal int UpperVisited => _state?.UpperVisited ?? 0;
    internal int BaseVisited => _state?.BaseVisited ?? 0;
    internal int Visited => UpperVisited + BaseVisited;
    internal int RepairRevisits => _state?.RepairRevisits ?? 0;
    internal int Steps => _state?.Steps ?? 0;
    internal int LateDrops => _state?.LateDrops ?? 0;
    internal int Yielded => _state?.Yielded ?? 0;
    internal int ReservedBytes => _state?.ReservedBytes ?? 0;

    internal void InvalidateSlot(uint address) => _state?.InvalidateSlot(address);
    internal void OnDetach(uint removed, uint older, uint newer) => _state?.OnDetach(removed, older, newer);

    /// <summary>
    /// Gets whether a visit or memory budget prevented further exploration.
    /// </summary>
    /// <remarks>Drain the remaining batches to receive the already discovered candidates that satisfy strict order.</remarks>
    public bool StoppedAtBound { get; private set; }

    /// <summary>
    /// Reads a batch of neighbors, resuming exploration when the previous ranked set has drained.
    /// </summary>
    /// <param name="maxCount">Positive maximum number of matches to return.</param>
    /// <param name="cancellationToken">Cancels latch acquisition and this read in addition to the token supplied at opening.</param>
    /// <returns>Owned memory containing <see cref="VectorMatch"/> values in strict order across reads.
    /// Empty memory marks the end of the scan.</returns>
    /// <exception cref="ArgumentOutOfRangeException">The batch limit is zero or negative.</exception>
    /// <exception cref="ObjectDisposedException">The scan has been disposed.</exception>
    /// <exception cref="IndexCorruptionException">A graph page read during traversal is damaged. The scan is disposed.</exception>
    /// <exception cref="OperationCanceledException">Either token was canceled. The scan is disposed.</exception>
    public ValueTask<ReadOnlyMemory<VectorMatch>> ReadBatchAsync(int maxCount,
        CancellationToken cancellationToken = default)
    {
        ObjectDisposedException.ThrowIf(_state is null, this);
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(maxCount);
        try
        {
            _openingToken.ThrowIfCancellationRequested();
            cancellationToken.ThrowIfCancellationRequested();
            using var linked = _openingToken.CanBeCanceled && cancellationToken.CanBeCanceled && _openingToken != cancellationToken
                ? CancellationTokenSource.CreateLinkedTokenSource(_openingToken, cancellationToken) : null;
            var token = linked?.Token ?? (_openingToken.CanBeCanceled ? _openingToken : cancellationToken);
            var index = _index!;
            while (_state.Available != 0 || !_state.Finished)
            {
                if (_state.Available != 0)
                {
                    var batch = _state.ReadRanked(maxCount, token);
                    if (!batch.IsEmpty) { return new(batch); }
                    continue;
                }
                var observe = index.ScanStepTimedForTest;
                index.Latch.EnterRead(token);
                long started = observe is null ? 0 : Stopwatch.GetTimestamp();
                long elapsed;
                try
                {
                    _state.ExploreStep(token);
                    StoppedAtBound = _state.StoppedAtBound;
                }
                finally
                {
                    elapsed = observe is null ? 0 : Stopwatch.GetTimestamp() - started;
                    index.Latch.ExitRead();
                }
                observe?.Invoke(elapsed);
            }
            return default;
        }
        catch
        {
            Release();
            throw;
        }
    }

    /// <summary>
    /// Releases the continuation, snapshot, query and slot-reuse registration. Repeated disposal is harmless.
    /// </summary>
    /// <returns>A completed task.</returns>
    public ValueTask DisposeAsync()
    {
        Release();
        return default;
    }

    private void Release()
    {
        _index?.Pages.UnregisterScan(this);
        _index = null;
        _state = null;
        _openingToken = default;
    }

    private sealed class DebugView
    {
        private readonly HnswScan _scan;
        public DebugView(HnswScan value) { _scan = value; }
        public bool StoppedAtBound => _scan.StoppedAtBound;
    }
}

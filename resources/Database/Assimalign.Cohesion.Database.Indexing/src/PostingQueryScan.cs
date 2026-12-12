using System;
using System.Diagnostics;
using System.Threading;
using System.Threading.Tasks;

using Assimalign.Cohesion.Database.Indexing.Internal;
using Assimalign.Cohesion.Database.Transactions;
using Assimalign.Cohesion.Database.Types.Text;

namespace Assimalign.Cohesion.Database.Indexing;

/// <summary>Streams exact matches in ascending unsigned entry-reference order.</summary>
[DebuggerDisplay("PostingQueryScan")]
[DebuggerTypeProxy(typeof(DebugView))]
public sealed class PostingQueryScan : IAsyncDisposable
{
    private PostingIndex? _index;
    private TransactionSnapshot? _snapshot;
    private TextQuery? _query;
    private PostingQueryPlan? _plan;
    private CancellationToken _openingToken;
    private readonly bool _ranked;
    private bool _positioned;
    private bool _finished;
    private ulong _reference;
    private long _vectorBytes;

    internal PostingQueryBudget Budget { get; }
    internal int NodeCount => _plan!.NodeCount;
    internal TextVector Vector { get; private set; } = TextVector.Empty;

    internal PostingQueryScan(PostingIndex index, TransactionSnapshot snapshot, TextQuery query, int visitLimit,
        long memoryLimitBytes, int prefixTermLimit, int prefixVisitLimit, ulong startReference, bool ranked,
        CancellationToken token)
    {
        _index = index;
        _snapshot = snapshot;
        _query = query;
        _openingToken = token;
        _ranked = ranked;
        Budget = new PostingQueryBudget(visitLimit, memoryLimitBytes);
        _plan = new PostingQueryPlan(index, snapshot, query, Budget, prefixTermLimit, prefixVisitLimit, startReference, token, ranked);
    }

    /// <summary>Gets the reference selected by the last successful move.</summary>
    public ulong CurrentEntryReference
    {
        get
        {
            ObjectDisposedException.ThrowIf(_index is null, this);
            if (!_positioned) { throw new InvalidOperationException(ErrorMessages.CursorNotPositioned); }
            return _reference;
        }
    }

    /// <summary>Gets whether the current match requires the caller to verify the document.</summary>
    public bool RequiresRecheck
    {
        get { _ = CurrentEntryReference; return false; }
    }

    /// <summary>Gets whether a lifetime visit or workspace limit prevented the scan from completing.</summary>
    public bool StoppedAtBound => Budget.StoppedAtBound;

    /// <summary>Advances to the next visible match, releasing the structure latch before returning.</summary>
    /// <param name="cancellationToken">Cancels this read in addition to the opening token.</param>
    /// <returns>True if positioned on a match.</returns>
    /// <exception cref="IndexCorruptionException">A required posting has invalid text data or a page is damaged.</exception>
    /// <exception cref="ObjectDisposedException">The scan is disposed.</exception>
    /// <exception cref="OperationCanceledException">Either token was canceled. The scan is disposed.</exception>
    public ValueTask<bool> MoveNextAsync(CancellationToken cancellationToken = default)
    {
        ObjectDisposedException.ThrowIf(_index is null, this);
        try
        {
            _openingToken.ThrowIfCancellationRequested();
            cancellationToken.ThrowIfCancellationRequested();
            using var linked = _openingToken.CanBeCanceled && cancellationToken.CanBeCanceled && _openingToken != cancellationToken
                ? CancellationTokenSource.CreateLinkedTokenSource(_openingToken, cancellationToken) : null;
            return new(TryMoveNext(linked?.Token ?? (_openingToken.CanBeCanceled ? _openingToken : cancellationToken)));
        }
        catch
        {
            Release();
            throw;
        }
    }

    internal bool TryMoveNext(CancellationToken token)
    {
        _positioned = false;
        ReleaseVector();
        while (!_finished && !Budget.StoppedAtBound && _plan!.TryNext(out _reference, token))
        {
            if (!_ranked && !_plan.RequiresPositions)
            {
                if (!_plan.MatchesPresence(_reference, token)) { continue; }
            }
            else
            {
                var vector = _plan.Project(_reference, token, out _vectorBytes);
                if (vector is null) { break; }
                if (!_query!.Matches(vector))
                {
                    ReleaseVector();
                    continue;
                }
                if (_ranked) { Vector = vector; }
                else { ReleaseVector(); }
            }
            _positioned = true;
            return true;
        }
        _finished = true;
        return false;
    }

    internal bool TryGetDocumentLength(CancellationToken token, out int length)
        => _index!.TryGetQueryDocumentLength(_snapshot!, _reference, Budget, token, out length);

    private void ReleaseVector()
    {
        Vector = TextVector.Empty;
        Budget.Release(_vectorBytes);
        _vectorBytes = 0;
    }

    /// <summary>Releases the snapshot reference, posting batches and query workspace.</summary>
    /// <returns>A completed task.</returns>
    public ValueTask DisposeAsync()
    {
        Release();
        return default;
    }

    internal void Release()
    {
        ReleaseVector();
        Budget.ReleaseLeafContinuations();
        _plan = null;
        _index = null;
        _query = null;
        _snapshot = null;
        _openingToken = default;
    }

    private sealed class DebugView
    {
        public DebugView(PostingQueryScan value) { _ = value; }
    }
}


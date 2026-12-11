using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;

using Assimalign.Cohesion.Database.Types;

namespace Assimalign.Cohesion.Database.Indexing.Tests;

internal sealed class VectorCandidateStream : IAsyncEnumerable<(ulong EntryReference, DatabaseVector Vector)>, IAsyncEnumerator<(ulong EntryReference, DatabaseVector Vector)>
{
    private readonly DatabaseVector _vector;
    private readonly int _count;
    private readonly CancellationTokenSource? _cancelOnFifth;
    private readonly bool _yieldAsynchronously;

    internal VectorCandidateStream(DatabaseVector vector, int count, CancellationTokenSource? cancelOnFifth = null, bool yieldAsynchronously = false)
    {
        _vector = vector;
        _count = count;
        _cancelOnFifth = cancelOnFifth;
        _yieldAsynchronously = yieldAsynchronously;
    }

    internal int Enumerations { get; private set; }
    internal int Yielded { get; private set; }
    internal bool Disposed { get; private set; }
    internal CancellationToken Token { get; private set; }
    public (ulong EntryReference, DatabaseVector Vector) Current => ((ulong)(_count - Yielded), _vector);

    public IAsyncEnumerator<(ulong EntryReference, DatabaseVector Vector)> GetAsyncEnumerator(CancellationToken cancellationToken = default)
    {
        if (++Enumerations > 1) { throw new InvalidOperationException("The source can be enumerated only once."); }
        Token = cancellationToken;
        return this;
    }

    public ValueTask<bool> MoveNextAsync()
        => _yieldAsynchronously ? AdvanceAsynchronously() : ValueTask.FromResult(Advance());

    private async ValueTask<bool> AdvanceAsynchronously()
    {
        await Task.Yield();
        return Advance();
    }

    private bool Advance()
    {
        if (Yielded == _count) { return false; }
        if (++Yielded == 5) { _cancelOnFifth?.Cancel(); }
        return true;
    }

    public ValueTask DisposeAsync()
    {
        Disposed = true;
        return ValueTask.CompletedTask;
    }
}

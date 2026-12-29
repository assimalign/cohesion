using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;

namespace Assimalign.Cohesion.Database.Transactions.Internal;

/// <summary>
/// In-memory transaction log for embedded working state and tests: appends are
/// trivially "durable" because the log shares the process lifetime.
/// </summary>
[global::System.Diagnostics.DebuggerDisplay("InMemoryTransactionLog")]
[global::System.Diagnostics.DebuggerTypeProxy(typeof(global::Assimalign.Cohesion.Database.Transactions.Internal.InMemoryTransactionLog.DebugView))]
internal sealed class InMemoryTransactionLog : TransactionLog
{
    private readonly List<(ulong Sequence, byte Kind)> _records = new();
    private readonly object _sync = new();

    private const byte begin = 1;
    private const byte commit = 2;
    private const byte abort = 3;

    /// <inheritdoc />
    public override ValueTask AppendBeginAsync(TransactionSequence sequence, CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        Append(sequence.Value, begin);
        return default;
    }

    /// <inheritdoc />
    public override ValueTask AppendCommitAsync(TransactionSequence sequence, bool blocking, CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        Append(sequence.Value, commit);
        return default;
    }

    /// <inheritdoc />
    public override ValueTask AppendAbortAsync(TransactionSequence sequence, CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        Append(sequence.Value, abort);
        return default;
    }

    private void Append(ulong sequence, byte kind)
    {
        lock (_sync)
        {
            _records.Add((sequence, kind));
        }
    }

    private sealed class DebugView
    {
        public DebugView(global::Assimalign.Cohesion.Database.Transactions.Internal.InMemoryTransactionLog value)
        {
            _ = value;
        }
    }
}

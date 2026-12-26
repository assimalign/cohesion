using Assimalign.Cohesion.Database.Transactions;

namespace Assimalign.Cohesion.Database.KeyValuePair.Internal;

/// <summary>
/// The per-command execution context: the MVCC transaction the command runs
/// under, the visibility snapshot captured once at command start, and the
/// database's transaction coordinator (the key lock in phase one, the gated
/// apply bracket in phase two). Under <c>IsolationLevel.ReadCommitted</c> the
/// context's snapshot re-captures per access, so capturing here is what gives
/// each command exactly one refreshed view; under <c>Snapshot</c> isolation the
/// same capture returns the begin-time snapshot for every command. A command that
/// writes takes a newer view once it holds its locks (<see cref="AfterLocks"/>).
/// </summary>
[global::System.Diagnostics.DebuggerDisplay("KeyValueStatementContext")]
[global::System.Diagnostics.DebuggerTypeProxy(typeof(global::Assimalign.Cohesion.Database.KeyValuePair.Internal.KeyValueStatementContext.DebugView))]
internal readonly struct KeyValueStatementContext
{
    private readonly bool _keepsSnapshot;

    internal KeyValueStatementContext(TransactionContext transaction, TransactionCoordinator coordinator, KeyValueStatisticsDelta? delta, bool keepsSnapshot)
    {
        _keepsSnapshot = keepsSnapshot;
        StatisticsDelta = delta;
        Transaction = transaction;
        Coordinator = coordinator;
        Snapshot = transaction.Snapshot;
    }

    /// <summary>
    /// Gets the MVCC transaction context the command executes under.
    /// </summary>
    internal TransactionContext Transaction { get; }

    /// <summary>
    /// Gets the database's transaction coordinator.
    /// </summary>
    internal TransactionCoordinator Coordinator { get; }

    /// <summary>
    /// Gets the visibility snapshot for the whole command.
    /// </summary>
    internal TransactionSnapshot Snapshot { get; }

    internal KeyValueStatisticsDelta? StatisticsDelta { get; }

    /// <summary>
    /// Gets the context a write runs under once it holds the locks of its keys. It sees what other
    /// transactions committed up to now, also the one the write waited for, and until this one ends no other
    /// transaction can change these keys. So the write cannot meet a version it does not see.
    /// </summary>
    /// <returns>
    /// The context, unchanged in an explicit transaction whose snapshot is fixed at its begin: its write
    /// fails with the write conflict instead of replacing a version its earlier reads did not return.
    /// </returns>
    internal KeyValueStatementContext AfterLocks()
        => _keepsSnapshot ? this : new(Transaction.PinCommittedSnapshot(), Coordinator, StatisticsDelta, keepsSnapshot: false);

    private sealed class DebugView
    {
        public DebugView(global::Assimalign.Cohesion.Database.KeyValuePair.Internal.KeyValueStatementContext value)
        {
            _ = value;
        }
    }
}

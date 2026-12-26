using System;

namespace Assimalign.Cohesion.Database.Transactions.Internal;

/// <summary>
/// What a transaction context stands for. Fixed when the context is made.
/// </summary>
[Flags]
internal enum TransactionContextKind : byte
{
    /// <summary>
    /// A transaction a session runs statements in.
    /// </summary>
    Transaction = 0,

    /// <summary>
    /// Holds the version-pruning horizon and runs no statement, so no snapshot has to know it is active.
    /// </summary>
    SnapshotPin = 1,

    /// <summary>
    /// A view of a transaction with the snapshot of one statement.
    /// </summary>
    StatementView = 2,

    /// <summary>
    /// A snapshot pin whose sequence other sessions test for visibility: a snapshot captured while it
    /// is active must not see it.
    /// </summary>
    VisibilityMarker = 4 | SnapshotPin,
}

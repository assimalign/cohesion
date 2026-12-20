using System.Collections.Generic;
using System.Diagnostics;

using Assimalign.Cohesion.Database.Sql.Language.Internal;

namespace Assimalign.Cohesion.Database.Sql.Language;

/// <summary>
/// Describes the row locks requested by a SELECT.
/// </summary>
public sealed class SqlLockingClause
{
    [DebuggerBrowsable(DebuggerBrowsableState.Never)]
    private readonly SqlSyntaxList<string> _tables;

    internal SqlLockingClause(bool isUpdate, SqlSyntaxList<string> tables, SqlLockWaitPolicy waitPolicy)
    {
        IsUpdate = isUpdate;
        _tables = tables;
        WaitPolicy = waitPolicy;
    }

    /// <summary>
    /// Gets whether the strength is FOR UPDATE. A false value means FOR SHARE.
    /// </summary>
    public bool IsUpdate { get; }

    /// <summary>
    /// Gets the unqualified relation names or aliases in OF order. An empty list requests all FROM relations.
    /// </summary>
    public IReadOnlyList<string> Tables => _tables;

    /// <summary>
    /// Gets the action to take when a row lock is unavailable.
    /// </summary>
    public SqlLockWaitPolicy WaitPolicy { get; }
}

/// <summary>
/// Specifies how a locking SELECT handles a row that another transaction has locked.
/// </summary>
public enum SqlLockWaitPolicy
{
    /// <summary>
    /// Wait for the lock, subject to cancellation and the lock timeout.
    /// </summary>
    Wait,

    /// <summary>
    /// Report an error immediately (NOWAIT).
    /// </summary>
    NoWait,

    /// <summary>
    /// Omit the row and continue (SKIP LOCKED).
    /// </summary>
    SkipLocked,
}

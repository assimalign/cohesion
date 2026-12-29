using System;

using Assimalign.Cohesion.Database.Transactions;

namespace Assimalign.Cohesion.Database.Sql.Internal;

/// <summary>
/// A row changed after the snapshot of the statement was captured. Only this conflict lets a statement begin again
/// (<see cref="SqlDatabaseSession"/>). Callers see it as <c>CS04005</c>, or as <c>CS04064</c> with this exception inside.
/// </summary>
internal sealed class SqlWriteConflictException : TransactionAbortedException
{
    /// <summary>
    /// Creates the conflict.
    /// </summary>
    /// <param name="message">The message.</param>
    /// <param name="row">The row version that lost, or null when the statement can begin again without a wait for it.</param>
    /// <param name="mode">The lock the statement needs on the row.</param>
    internal SqlWriteConflictException(string message, (SqlCatalogTable Table, SqlRowId Row)? row = null, LockMode mode = LockMode.Exclusive)
        : base(message)
    {
        Row = row;
        Mode = mode;
    }

    internal (SqlCatalogTable Table, SqlRowId Row)? Row { get; }

    internal LockMode Mode { get; }

    /// <summary>
    /// Returns the conflict a failure reports, or null when it is another failure.
    /// </summary>
    /// <param name="error">The failure of a statement.</param>
    /// <returns>The conflict.</returns>
    internal static SqlWriteConflictException? Find(Exception error)
        => error as SqlWriteConflictException ?? (error as DatabaseTransactionAbortedException)?.InnerException as SqlWriteConflictException;
}

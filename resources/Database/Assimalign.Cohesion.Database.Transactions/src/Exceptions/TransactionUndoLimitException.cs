using System;
using System.Globalization;

namespace Assimalign.Cohesion.Database.Transactions;

/// <summary>
/// The next undo record would exceed the transaction's in-memory undo ledger limit.
/// </summary>
public sealed class TransactionUndoLimitException : Exception
{
    internal TransactionUndoLimitException(long limit, long chargedBytes)
        : base(string.Format(CultureInfo.CurrentCulture, ErrorMessages.UndoLedgerLimit, limit, chargedBytes))
    {
        Limit = limit;
        ChargedBytes = chargedBytes;
    }

    /// <summary>
    /// Gets the maximum number of undo bytes allowed for the transaction.
    /// </summary>
    public long Limit { get; }

    /// <summary>
    /// Gets the bytes charged to the transaction before the rejected append.
    /// </summary>
    public long ChargedBytes { get; }
}

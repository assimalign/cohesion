using System;
using System.Globalization;

using Assimalign.Cohesion.Database.Storage;

namespace Assimalign.Cohesion.Database.Transactions;

/// <summary>
/// The transaction's undo ledger has no room for the next undo record: it reached its limit, or the
/// temporary files it continues in cannot grow.
/// </summary>
public sealed class TransactionUndoLimitException : Exception
{
    internal TransactionUndoLimitException(long limit, long chargedBytes)
        : base(string.Format(CultureInfo.CurrentCulture, ErrorMessages.UndoLedgerLimit, limit, chargedBytes))
    {
        Limit = limit;
        ChargedBytes = chargedBytes;
    }

    internal TransactionUndoLimitException(long chargedBytes, StorageTempException cause)
        : base(string.Format(CultureInfo.CurrentCulture, ErrorMessages.UndoSpillRefused, chargedBytes, cause.Message))
    {
        // An inner storage failure means a damaged database to the engines, and they abort the
        // transaction. Temporary files hold no database data, so the cause is exception data.
        Data[nameof(StorageTempException)] = cause;
        Limit = chargedBytes;
        ChargedBytes = chargedBytes;
    }

    /// <summary>
    /// Gets the maximum number of undo bytes the transaction can hold. When temporary files cannot
    /// grow, this is what the transaction holds.
    /// </summary>
    public long Limit { get; }

    /// <summary>
    /// Gets the bytes charged to the transaction before the rejected append.
    /// </summary>
    public long ChargedBytes { get; }
}

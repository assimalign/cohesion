using Assimalign.Cohesion.Database.Transactions;

namespace Assimalign.Cohesion.Database.Indexing;

/// <summary>
/// Raised when inserting a key into a unique index that already maps to a live entry, or
/// to an entry that the held snapshot of the writing transaction still shows.
/// </summary>
public sealed class IndexUniqueViolationException : IndexException
{
    /// <summary>
    /// Initializes a new <see cref="IndexUniqueViolationException"/>.
    /// </summary>
    /// <param name="indexName">The unique index that rejected the key.</param>
    /// <param name="key">The duplicate key.</param>
    public IndexUniqueViolationException(string indexName, IndexKey key)
        : base(string.Format(System.Globalization.CultureInfo.CurrentCulture, ErrorMessages.IndexUniqueViolationExceptionIndex, indexName, key))
    {
        IndexName = indexName;
        Key = key;
    }

    internal IndexUniqueViolationException(string indexName, IndexKey key, TransactionSequence deleter)
        : base(string.Format(System.Globalization.CultureInfo.CurrentCulture, ErrorMessages.IndexUniqueViolationExceptionHidden, indexName, key, deleter))
    {
        IndexName = indexName;
        Key = key;
        Deleter = deleter;
    }

    /// <summary>
    /// Gets the name of the unique index that rejected the key.
    /// </summary>
    public string IndexName { get; }

    /// <summary>
    /// Gets the duplicate key.
    /// </summary>
    public IndexKey Key { get; }

    /// <summary>
    /// Gets the committed transaction that deleted the entry the snapshot still shows, or
    /// <see cref="TransactionSequence.None"/> if the entry is live. With a deleter the key is free for a
    /// transaction with a newer snapshot, so a retry of the whole transaction can succeed.
    /// </summary>
    public TransactionSequence Deleter { get; }
}

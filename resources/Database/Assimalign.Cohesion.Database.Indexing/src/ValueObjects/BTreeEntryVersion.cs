using Assimalign.Cohesion.Database.Transactions;

namespace Assimalign.Cohesion.Database.Indexing;

/// <summary>
/// Identifies one version of a row, including repeated writes in one transaction.
/// </summary>
/// <param name="Writer">The transaction that wrote this version.</param>
/// <param name="Step">The zero-based step of this row in that transaction.</param>
public readonly record struct BTreeEntryVersion(TransactionSequence Writer, uint Step)
{
    /// <summary>
    /// Gets the next version of this row, even when its key changes.
    /// </summary>
    /// <param name="writer">The transaction replacing the row.</param>
    /// <returns>Step zero for a different writer, otherwise the next step.</returns>
    /// <exception cref="System.OverflowException">The same writer has used every step.</exception>
    public BTreeEntryVersion Next(TransactionSequence writer)
        => new(writer, writer == Writer ? checked(Step + 1) : 0);
}

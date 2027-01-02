using System;
using System.Collections.Generic;
using System.Threading;

namespace Assimalign.Cohesion.Database.Transactions;

using Assimalign.Cohesion.Database.Storage;

/// <summary>
/// Recovery-time analysis of the transaction lifecycle records in a storage journal.
/// </summary>
/// <remarks>
/// The rule recovery lives by: <b>a transaction committed if and only if its commit
/// record is durable in the journal.</b> Everything else — a begin without a commit,
/// an explicit rollback, a torn tail — is aborted, and its versions must be purged
/// (<see cref="VersionStore.PurgeWriterAsync"/>) before the store serves snapshots.
/// </remarks>
public static class TransactionRecovery
{
    /// <summary>
    /// Uses the verified journal summary to classify every transaction sequence it mentions.
    /// </summary>
    /// <param name="journal">The storage journal to analyze.</param>
    /// <param name="cancellationToken">Observed between journal identities.</param>
    /// <returns>The committed and aborted sequences, and the highest sequence observed.</returns>
    /// <exception cref="ArgumentNullException">A required argument is null.</exception>
    /// <exception cref="ObjectDisposedException">The journal was disposed.</exception>
    /// <exception cref="StorageOfflineException">Draining buffered appends failed.</exception>
    /// <exception cref="StorageFormatException">A verified frame has an unsupported version.</exception>
    /// <exception cref="OperationCanceledException">Classification was canceled; the journal was not changed.</exception>
    public static TransactionRecoveryPlan Analyze(StorageJournal journal, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(journal);
        cancellationToken.ThrowIfCancellationRequested();

        // The verified prefix starts with the checkpoint selected by page zero.
        // Its writer list replaces begin records the journal no longer needs.
        var committed = new HashSet<TransactionSequence>();
        var aborted = new HashSet<TransactionSequence>();
        var summary = journal.GetRecoverySummary(cancellationToken);
        foreach (long sequence in summary.CommittedSequences)
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (sequence > 0)
            {
                var writer = new TransactionSequence((ulong)sequence);
                committed.Add(writer);
            }
        }
        foreach (long sequence in summary.Sequences)
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (!summary.CommittedSequences.Contains(sequence))
            {
                aborted.Add(new TransactionSequence((ulong)sequence));
            }
        }

        return new TransactionRecoveryPlan(committed, aborted, new TransactionSequence((ulong)summary.MaxSequence));
    }
}

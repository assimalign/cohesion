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
        => Analyze(journal, [], cancellationToken);

    /// <summary>
    /// Uses the verified journal summary to classify every transaction sequence it mentions, and every
    /// writer the storage's checkpoint anchor recorded as in flight.
    /// </summary>
    /// <param name="journal">The storage journal to analyze.</param>
    /// <param name="checkpointActiveTransactions">
    /// The sequences the last checkpoint recorded in the storage's file header
    /// (<see cref="Storage.CheckpointActiveTransactions"/>): the coordinator's in-flight
    /// writers, the only transactions whose row versions can be in the data pages, in any
    /// number (a header slot chains anchor pages for those it cannot hold). Each one is
    /// classified exactly like a sequence a checkpoint record lists: aborted unless the
    /// journal holds its commit record. The anchor is what still names them when the
    /// checkpoint's own record was lost after the journal truncation. A reader is not
    /// listed and needs no classification; one that became a writer after the checkpoint
    /// appended its first begin record at apply admission, which the journal scan classifies.
    /// </param>
    /// <returns>The committed and aborted sequences, and the highest sequence observed.</returns>
    /// <remarks>
    /// <see cref="TransactionRecoveryPlan.MaxSequence"/> covers what the journal and the
    /// anchor name. A reader appends no lifecycle records and is in neither, so it is no
    /// floor for new sequences; the storage's persisted sequence floor
    /// (<see cref="Storage.ReserveTransactionSequence"/> resumes above it) is.
    /// </remarks>
    /// <param name="cancellationToken">Observed between anchor entries and journal identities.</param>
    /// <exception cref="ArgumentNullException">A required argument is null.</exception>
    /// <exception cref="ObjectDisposedException">The journal was disposed.</exception>
    /// <exception cref="StorageOfflineException">Draining buffered appends failed.</exception>
    /// <exception cref="StorageFormatException">A verified frame has an unsupported version.</exception>
    /// <exception cref="OperationCanceledException">Classification was canceled; the journal was not changed.</exception>
    public static TransactionRecoveryPlan Analyze(StorageJournal journal, IEnumerable<long> checkpointActiveTransactions,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(journal);
        ArgumentNullException.ThrowIfNull(checkpointActiveTransactions);
        cancellationToken.ThrowIfCancellationRequested();

        var committed = new HashSet<TransactionSequence>();
        var aborted = new HashSet<TransactionSequence>();
        ulong maxSequence = 0;

        foreach (long anchored in checkpointActiveTransactions)
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (anchored <= 0)
            {
                continue;
            }

            var anchoredSequence = new TransactionSequence((ulong)anchored);
            aborted.Add(anchoredSequence);

            if (anchoredSequence.Value > maxSequence)
            {
                maxSequence = anchoredSequence.Value;
            }
        }

        var summary = journal.GetRecoverySummary(cancellationToken);
        foreach (long sequence in summary.CommittedSequences)
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (sequence > 0)
            {
                var writer = new TransactionSequence((ulong)sequence);
                committed.Add(writer);
                aborted.Remove(writer);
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

        maxSequence = Math.Max(maxSequence, (ulong)summary.MaxSequence);
        return new TransactionRecoveryPlan(committed, aborted, new TransactionSequence(maxSequence));
    }
}

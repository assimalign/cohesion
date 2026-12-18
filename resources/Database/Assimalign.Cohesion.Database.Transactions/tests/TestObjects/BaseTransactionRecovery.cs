using System;
using System.Buffers.Binary;
using System.Collections.Generic;
using System.Threading;

using Assimalign.Cohesion.Database.Storage;

namespace Assimalign.Cohesion.Database.Transactions.Tests.TestObjects;

// Independent oracle for the original public-reader classification, including checkpoint payloads.
internal static class BaseTransactionRecovery
{
    internal static TransactionRecoveryPlan Analyze(StorageJournal journal, IEnumerable<long> checkpointActiveTransactions,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(journal);
        ArgumentNullException.ThrowIfNull(checkpointActiveTransactions);
        cancellationToken.ThrowIfCancellationRequested();

        var committed = new HashSet<TransactionSequence>();
        var seen = new HashSet<TransactionSequence>();
        ulong maxSequence = 0;

        foreach (long anchored in checkpointActiveTransactions)
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (anchored <= 0)
            {
                continue;
            }

            var anchoredSequence = new TransactionSequence((ulong)anchored);
            seen.Add(anchoredSequence);

            if (anchoredSequence.Value > maxSequence)
            {
                maxSequence = anchoredSequence.Value;
            }
        }

        foreach (var record in journal.ReadSequential())
        {
            cancellationToken.ThrowIfCancellationRequested();
            // A checkpoint record's payload lists the writers that were still in
            // flight when the journal was truncated — their begin records were
            // dropped by the truncation, so the checkpoint is their classification
            // anchor: a listed sequence with no later commit record is aborted,
            // exactly as if its begin record survived.
            if (record.Type == JournalRecordType.Checkpoint)
            {
                var payload = record.Payload.Span;

                for (int offset = 0; offset + sizeof(long) <= payload.Length; offset += sizeof(long))
                {
                    long active = BinaryPrimitives.ReadInt64LittleEndian(payload.Slice(offset, sizeof(long)));

                    if (active <= 0)
                    {
                        continue;
                    }

                    var activeSequence = new TransactionSequence((ulong)active);
                    seen.Add(activeSequence);

                    if (activeSequence.Value > maxSequence)
                    {
                        maxSequence = activeSequence.Value;
                    }
                }

                continue;
            }

            if (record.TransactionSequence <= 0)
            {
                continue;
            }

            var sequence = new TransactionSequence((ulong)record.TransactionSequence);
            seen.Add(sequence);

            if (sequence.Value > maxSequence)
            {
                maxSequence = sequence.Value;
            }

            if (record.Type == JournalRecordType.CommitTransaction)
            {
                committed.Add(sequence);
            }
        }

        var aborted = new HashSet<TransactionSequence>(seen);
        aborted.ExceptWith(committed);

        return new TransactionRecoveryPlan(committed, aborted, new TransactionSequence(maxSequence));
    }
}

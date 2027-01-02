using System;
using System.Buffers.Binary;
using System.Collections.Generic;
using System.Threading;

using Assimalign.Cohesion.Database.Storage;

namespace Assimalign.Cohesion.Database.Transactions.Tests.TestObjects;

// Independent oracle for the public-reader classification, including checkpoint payloads.
internal static class BaseTransactionRecovery
{
    internal static TransactionRecoveryPlan Analyze(StorageJournal journal,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(journal);
        cancellationToken.ThrowIfCancellationRequested();

        var committed = new HashSet<TransactionSequence>();
        var seen = new HashSet<TransactionSequence>();
        ulong maxSequence = 0;

        bool first = true;
        foreach (var record in journal.ReadSequential())
        {
            cancellationToken.ThrowIfCancellationRequested();
            bool atRedo = first;
            first = false;
            if (record.Type == JournalRecordType.Checkpoint)
            {
                if (!atRedo) { continue; }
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

using System;
using System.Buffers.Binary;
using System.Collections.Generic;
using System.Threading;

namespace Assimalign.Cohesion.Database.Storage.Internal;

// The physical sequence floor includes every record header. The logical maximum instead
// includes the members of checkpoint lists and ignores the checkpoint's own header.
internal sealed class StorageRecoverySequences
{
    private long _lastSequence;
    private bool _started;

    internal StorageRecoverySequences(bool checkpointSelected) => _started = !checkpointSelected;

    internal HashSet<long> Seen { get; } = [];
    internal HashSet<long> Committed { get; } = [];
    internal long Maximum { get; private set; }

    internal void Observe(in JournalRecord record, CancellationToken cancellationToken)
    {
        bool first = !_started;
        _started = true;
        if (record.Type == JournalRecordType.Checkpoint)
        {
            // A later checkpoint only reached BEGIN. Its writer list never
            // superseded the one selected by the durable data header.
            if (!first) { return; }
            var payload = record.Payload.Span;
            while (payload.Length >= sizeof(long))
            {
                cancellationToken.ThrowIfCancellationRequested();
                Add(BinaryPrimitives.ReadInt64LittleEndian(payload));
                payload = payload[sizeof(long)..];
            }
            return;
        }

        if (record.TransactionSequence != _lastSequence)
        {
            _lastSequence = record.TransactionSequence;
            Add(_lastSequence);
        }
        if (record.Type == JournalRecordType.CommitTransaction)
        {
            Committed.Add(record.TransactionSequence);
        }
    }

    private void Add(long sequence)
    {
        if (sequence > 0 && Seen.Add(sequence))
        {
            Maximum = Math.Max(Maximum, sequence);
        }
    }
}

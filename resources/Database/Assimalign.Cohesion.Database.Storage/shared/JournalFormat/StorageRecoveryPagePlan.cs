using System.Collections.Generic;

// Deviates from the repo RootNamespace rule: JournalFormat codec and analysis are compiled
// into Storage and each engine without exposing a public implementation bridge.
namespace Assimalign.Cohesion.Database.Storage.Internal;

// LastLsn follows file order even when verified LSNs go backwards. For the current
// writer keep both possible outcomes until the next writer or the end of the scan.
internal struct StorageRecoveryPagePlan
{
    private long _writer;
    private long _lastIfCommitted;
    private int _changes;

    internal long LastLsn { get; private set; }
    internal bool Committed { get; private set; }
    internal int RecordCount { get; private set; }

    internal void Observe(in JournalRecord record, HashSet<long> committed, HashSet<long> discarded)
    {
        if (_writer != record.TransactionSequence)
        {
            if (RecordCount != 0 && !Resolve(committed)) { discarded.Add(_writer); }
            _writer = record.TransactionSequence;
        }

        _lastIfCommitted = record.Lsn;
        if (record.Type == JournalRecordType.FullPageImage)
        {
            Include(record.Lsn, false);
        }
        else
        {
            _changes = checked(_changes + 1);
        }
    }

    internal bool Resolve(HashSet<long> committed)
    {
        bool proven = committed.Contains(_writer);
        if (proven)
        {
            Committed = true;
            LastLsn = _lastIfCommitted;
            RecordCount = checked(RecordCount + _changes);
        }
        _changes = 0;
        return proven;
    }

    internal void Include(long lsn, bool committed)
    {
        LastLsn = lsn;
        Committed |= committed;
        RecordCount = checked(RecordCount + 1);
    }
}

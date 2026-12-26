using System;
using System.Threading;

// Deviates from the repo namespace-matches-assembly rule: index maintenance is compiled into
// each model. No instance crosses an assembly boundary.
namespace Assimalign.Cohesion.Database.Indexing.Internal;

// Prunes the leaves that deletes filled with dead entries, and the full-text and vector indexes
// with many of them. It runs when one enters an empty queue, and then again until nothing waits.
// An entry that a snapshot still reads has to wait, so passes that prune nothing double the pause
// from 25 ms up to 800 ms.
internal abstract class DatabaseIndexMaintenanceWorker<TDatabase> : DatabaseWriteWorker<TDatabase>
    where TDatabase : class
{
    private const int shortestPauseMilliseconds = 25;
    private const int pauseDoublings = 5;

    private int _idlePasses;
    private int _pruned;

    protected DatabaseIndexMaintenanceWorker(string engineName, TimeSpan interval)
        : base(engineName + "/index-maintenance", DatabaseEngineWorkerKind.IndexMaintenance, interval) { }

    protected abstract BTreePruneQueue GetQueue(TDatabase database);

    protected sealed override TimeSpan TriggerTimeout
    {
        get
        {
            // At the cap only a runner that ends, or the backstop, gives the next lane.
            if (Lanes.IsSaturated) { return Interval < FailureBackoff ? Interval : FailureBackoff; }
            if (!HasWaitingLeaves()) { return Interval; }
            var pause = TimeSpan.FromMilliseconds(shortestPauseMilliseconds << Math.Max(0, _idlePasses - 1));
            return pause < Interval ? pause : Interval;
        }
    }

    protected sealed override bool IsDue(TDatabase database) => GetQueue(database).HasWork;

    protected sealed override DatabaseWriteResult RunDatabase(TDatabase database, CancellationToken cancellationToken)
    {
        DatabaseWriteResult result = default;
        TryWrite(() => GetQueue(database).Run(cancellationToken), ref result);
        if (result.Units != 0) { Volatile.Write(ref _pruned, 1); }
        return result;
    }

    protected sealed override void FinishPass(CancellationToken cancellationToken, DatabaseWorkerPass? pass)
        => _idlePasses = Interlocked.Exchange(ref _pruned, 0) != 0 || !HasWaitingLeaves()
            ? 0 : Math.Min(_idlePasses + 1, pauseDoublings + 1);

    private bool HasWaitingLeaves()
    {
        foreach (var database in GetDatabases())
        {
            if (!IsClosed(database) && !IsOffline(database) && !Lanes.IsRunning(database) && GetQueue(database).Count != 0)
            {
                return true;
            }
        }
        return false;
    }
}

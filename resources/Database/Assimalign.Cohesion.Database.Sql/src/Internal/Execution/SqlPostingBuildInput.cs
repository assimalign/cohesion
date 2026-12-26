using System;
using System.Diagnostics;
using System.Threading;

using Assimalign.Cohesion.Database.Indexing.Internal;
using Assimalign.Cohesion.Database.Storage;

namespace Assimalign.Cohesion.Database.Sql.Internal;

// The sort of a posting index build takes all memory of the statement that the lists leave when
// they are gone. It shares the statement's temporary quota.
[DebuggerDisplay("SQL posting build input")]
[DebuggerTypeProxy(typeof(DebugView))]
internal sealed class SqlPostingBuildInput : PostingBuildInput
{
    private readonly SqlStatementMetrics _metrics;
    private readonly SqlDatabaseEngine? _engine;
    private readonly long _budget;

    internal SqlPostingBuildInput(SqlStatementMetrics metrics, long budget, SqlDatabaseEngine? engine, CancellationToken token)
        : base(token)
    {
        _metrics = metrics;
        _budget = budget;
        _engine = engine;
    }

    protected override long GetFreeMemory(long wanted) => _metrics.RemainingHashMemory(_budget, wanted);

    protected override void ReserveMemory(long bytes) => _metrics.ReserveHashMemory(bytes, _budget);

    protected override void ReleaseMemory(long bytes) => _metrics.ReleaseHashMemory(bytes);

    protected override StorageTempStatement? OpenFiles() => _engine?.TempSpace?.CreateStatement(_engine.StatementTempSpaceQuota);

    protected override Exception Translate(StorageTempException failure) => SqlSpilledResultSet.Translate(failure);

    protected override void OnSorted(StorageTempStatement files, StorageTempSorter sorter) => SqlSortSpillMetrics.Record(_metrics, files, sorter);

    private sealed class DebugView
    {
        private readonly SqlPostingBuildInput _target;

        public DebugView(SqlPostingBuildInput target)
        {
            _target = target;
        }

        public long Count => _target.Count;
        public long Budget => _target._budget;
    }
}

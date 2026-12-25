using System;
using System.Threading;

using Assimalign.Cohesion.Database.Indexing;
using Assimalign.Cohesion.Database.Indexing.Internal;

namespace Assimalign.Cohesion.Database.Sql.Internal;

/// <summary>
/// Prunes reported B+Tree leaves and returns empty pages to storage.
/// </summary>
/// <remarks>
/// The queue wakes this worker when the first leaf arrives. The version purge
/// worker sweeps for missed leaves. A pruning failure costs space and leaves
/// the database online.
/// </remarks>
[global::System.Diagnostics.DebuggerDisplay("SqlIndexMaintenanceWorker {Name,nq}")]
[global::System.Diagnostics.DebuggerTypeProxy(typeof(global::Assimalign.Cohesion.Database.Sql.Internal.SqlIndexMaintenanceWorker.DebugView))]
internal sealed class SqlIndexMaintenanceWorker : DatabaseIndexMaintenanceWorker<SqlDatabase>
{
    private readonly SqlDatabaseEngine _engine;

    internal SqlIndexMaintenanceWorker(SqlDatabaseEngine engine)
        : base(engine.Name, engine.EngineOptions.MaintenanceInterval)
    {
        _engine = engine;
    }

    protected override ManualResetEventSlim LaneSignal => _engine.IndexMaintenanceSignal;
    protected override SqlDatabase[] GetDatabases() => _engine.GetInstanceSnapshot();
    protected override string GetName(SqlDatabase database) => database.Name;
    protected override bool IsClosed(SqlDatabase database) => database.IsClosed;
    protected override bool IsOffline(SqlDatabase database) => database.IsOffline;
    protected override bool IsOpen(SqlDatabase database) => _engine.IsOpen(database);
    protected override BTreePruneQueue GetQueue(SqlDatabase database) => database.IndexPruning;

    private sealed class DebugView
    {
        private readonly global::Assimalign.Cohesion.Database.Sql.Internal.SqlIndexMaintenanceWorker _target;

        public DebugView(global::Assimalign.Cohesion.Database.Sql.Internal.SqlIndexMaintenanceWorker value)
        {
            _target = value;
        }

        public global::Assimalign.Cohesion.Database.DatabaseWorkerLanes<global::Assimalign.Cohesion.Database.DatabaseWriteResult> Lanes => _target.Lanes;
        public bool CompletionOnly => _target.CompletionOnly;
        public string Name => _target.Name;
        public global::Assimalign.Cohesion.Database.DatabaseEngineWorkerKind Kind => _target.Kind;
        public global::System.TimeSpan Interval => _target.Interval;
    }
}

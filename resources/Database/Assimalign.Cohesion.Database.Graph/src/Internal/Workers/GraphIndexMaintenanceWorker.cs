using System;
using System.Threading;

using Assimalign.Cohesion.Database.Indexing;
using Assimalign.Cohesion.Database.Indexing.Internal;

namespace Assimalign.Cohesion.Database.Graph.Internal;

/// <summary>
/// Prunes reported B+Tree leaves and returns empty pages to storage.
/// </summary>
/// <remarks>
/// The queue wakes this worker when the first leaf arrives. The version purge
/// worker sweeps for missed leaves. A pruning failure costs space and leaves
/// the database online.
/// </remarks>
[global::System.Diagnostics.DebuggerDisplay("GraphIndexMaintenanceWorker {Name,nq}")]
[global::System.Diagnostics.DebuggerTypeProxy(typeof(global::Assimalign.Cohesion.Database.Graph.Internal.GraphIndexMaintenanceWorker.DebugView))]
internal sealed class GraphIndexMaintenanceWorker : DatabaseIndexMaintenanceWorker<GraphDatabase>
{
    private readonly GraphDatabaseEngine _engine;

    internal GraphIndexMaintenanceWorker(GraphDatabaseEngine engine)
        : base(engine.Name, engine.EngineOptions.MaintenanceInterval)
    {
        _engine = engine;
    }

    protected override ManualResetEventSlim LaneSignal => _engine.IndexMaintenanceSignal;
    protected override GraphDatabase[] GetDatabases() => _engine.GetInstanceSnapshot();
    protected override string GetName(GraphDatabase database) => database.Name;
    protected override bool IsClosed(GraphDatabase database) => database.IsClosed;
    protected override bool IsOffline(GraphDatabase database) => database.IsOffline;
    protected override bool IsOpen(GraphDatabase database) => _engine.IsOpen(database);
    protected override BTreePruneQueue GetQueue(GraphDatabase database) => database.Store.IndexPruning;

    private sealed class DebugView
    {
        private readonly global::Assimalign.Cohesion.Database.Graph.Internal.GraphIndexMaintenanceWorker _target;

        public DebugView(global::Assimalign.Cohesion.Database.Graph.Internal.GraphIndexMaintenanceWorker value)
        {
            _target = value;
        }

        public bool CompletionOnly => _target.CompletionOnly;
        public string Name => _target.Name;
        public global::Assimalign.Cohesion.Database.DatabaseEngineWorkerKind Kind => _target.Kind;
        public global::System.TimeSpan Interval => _target.Interval;
    }
}

using System;
using System.Threading;

using Assimalign.Cohesion.Database.Indexing;
using Assimalign.Cohesion.Database.Indexing.Internal;

namespace Assimalign.Cohesion.Database.KeyValuePair.Internal;

/// <summary>
/// Prunes reported B+Tree leaves and returns empty pages to storage.
/// </summary>
/// <remarks>
/// The queue wakes this worker when the first leaf arrives. The version purge
/// worker sweeps for missed leaves. A pruning failure costs space and leaves
/// the database online.
/// </remarks>
[global::System.Diagnostics.DebuggerDisplay("KeyValueIndexMaintenanceWorker {Name,nq}")]
[global::System.Diagnostics.DebuggerTypeProxy(typeof(global::Assimalign.Cohesion.Database.KeyValuePair.Internal.KeyValueIndexMaintenanceWorker.DebugView))]
internal sealed class KeyValueIndexMaintenanceWorker : DatabaseIndexMaintenanceWorker<KeyValueDatabase>
{
    private readonly KeyValueDatabaseEngine _engine;

    internal KeyValueIndexMaintenanceWorker(KeyValueDatabaseEngine engine)
        : base(engine.Name, engine.EngineOptions.MaintenanceInterval)
    {
        _engine = engine;
    }

    protected override ManualResetEventSlim LaneSignal => _engine.IndexMaintenanceSignal;
    protected override KeyValueDatabase[] GetDatabases() => _engine.GetInstanceSnapshot();
    protected override string GetName(KeyValueDatabase database) => database.Name;
    protected override bool IsClosed(KeyValueDatabase database) => database.IsClosed;
    protected override bool IsOffline(KeyValueDatabase database) => database.IsOffline;
    protected override bool IsOpen(KeyValueDatabase database) => _engine.IsOpen(database);
    protected override BTreePruneQueue GetQueue(KeyValueDatabase database) => database.IndexPruning;

    private sealed class DebugView
    {
        private readonly global::Assimalign.Cohesion.Database.KeyValuePair.Internal.KeyValueIndexMaintenanceWorker _target;

        public DebugView(global::Assimalign.Cohesion.Database.KeyValuePair.Internal.KeyValueIndexMaintenanceWorker value)
        {
            _target = value;
        }

        public bool CompletionOnly => _target.CompletionOnly;
        public string Name => _target.Name;
        public global::Assimalign.Cohesion.Database.DatabaseEngineWorkerKind Kind => _target.Kind;
        public global::System.TimeSpan Interval => _target.Interval;
    }
}

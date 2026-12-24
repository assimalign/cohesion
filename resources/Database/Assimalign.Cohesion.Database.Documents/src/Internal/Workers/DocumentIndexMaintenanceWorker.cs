using System;
using System.Threading;

using Assimalign.Cohesion.Database.Indexing;
using Assimalign.Cohesion.Database.Indexing.Internal;

namespace Assimalign.Cohesion.Database.Documents.Internal;

/// <summary>
/// Prunes reported B+Tree leaves and returns empty pages to storage.
/// </summary>
/// <remarks>
/// The queue wakes this worker when the first leaf arrives. The version purge
/// worker sweeps for missed leaves. A pruning failure costs space and leaves
/// the database online.
/// </remarks>
[global::System.Diagnostics.DebuggerDisplay("DocumentIndexMaintenanceWorker {Name,nq}")]
[global::System.Diagnostics.DebuggerTypeProxy(typeof(global::Assimalign.Cohesion.Database.Documents.Internal.DocumentIndexMaintenanceWorker.DebugView))]
internal sealed class DocumentIndexMaintenanceWorker : DatabaseIndexMaintenanceWorker<DocumentDatabase>
{
    private readonly DocumentDatabaseEngine _engine;

    internal DocumentIndexMaintenanceWorker(DocumentDatabaseEngine engine)
        : base(engine.Name, engine.EngineOptions.MaintenanceInterval)
    {
        _engine = engine;
    }

    protected override ManualResetEventSlim LaneSignal => _engine.IndexMaintenanceSignal;
    protected override DocumentDatabase[] GetDatabases() => _engine.GetInstanceSnapshot();
    protected override string GetName(DocumentDatabase database) => database.Name;
    protected override bool IsClosed(DocumentDatabase database) => database.IsClosed;
    protected override bool IsOffline(DocumentDatabase database) => database.IsOffline;
    protected override bool IsOpen(DocumentDatabase database) => _engine.IsOpen(database);
    protected override BTreePruneQueue GetQueue(DocumentDatabase database) => database.Catalog.IndexPruning;

    private sealed class DebugView
    {
        private readonly global::Assimalign.Cohesion.Database.Documents.Internal.DocumentIndexMaintenanceWorker _target;

        public DebugView(global::Assimalign.Cohesion.Database.Documents.Internal.DocumentIndexMaintenanceWorker value)
        {
            _target = value;
        }

        public bool CompletionOnly => _target.CompletionOnly;
        public string Name => _target.Name;
        public global::Assimalign.Cohesion.Database.DatabaseEngineWorkerKind Kind => _target.Kind;
        public global::System.TimeSpan Interval => _target.Interval;
    }
}

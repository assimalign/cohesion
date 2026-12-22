using System;
using System.Threading;

using Assimalign.Cohesion.Database.Transactions;

namespace Assimalign.Cohesion.Database.KeyValuePair.Internal;

/// <summary>
/// The engine checkpoints a database when its journal reaches
/// <see cref="KeyValueDatabaseEngineOptions.CheckpointJournalSize"/>, or when
/// <see cref="KeyValueDatabaseEngineOptions.CheckpointInterval"/> has passed since its last checkpoint
/// and its journal received records since (#1254). A checkpoint durably flushes all page state
/// and truncates the journal with continued LSNs (LSNs never restart across truncation).
/// </summary>
/// <remarks>
/// The pass, its lanes and its failure handling are the engines' shared checkpointer
/// (<see cref="DatabaseCheckpointWorker{TDatabase}"/>): each database's checkpoint runs on a lane of
/// its own, so a checkpoint that hangs or crawls in its device holds back its own database only,
/// and a failed checkpoint is that database's failure (#1268). The transaction coordinator
/// records all in-flight writers before the journal is truncated. If a statement or catalog
/// writer holds the gate, it takes over the checkpoint on release. Checkpointing requires
/// no catalog lock because the primary registration already names its fixed root (#1159).
/// </remarks>
[global::System.Diagnostics.DebuggerDisplay("KeyValueCheckpointWorker {Name,nq}")]
[global::System.Diagnostics.DebuggerTypeProxy(typeof(global::Assimalign.Cohesion.Database.KeyValuePair.Internal.KeyValueCheckpointWorker.DebugView))]
internal sealed class KeyValueCheckpointWorker : DatabaseCheckpointWorker<KeyValueDatabase>
{
    private readonly KeyValueDatabaseEngine _engine;

    internal KeyValueCheckpointWorker(KeyValueDatabaseEngine engine)
        : base(engine.Name, engine.EngineOptions.CheckpointInterval, engine.JournalSizeLimit)
    {
        _engine = engine;
    }

    /// <inheritdoc />
    protected override long GetJournalLength(KeyValueDatabase database)
        => database.DataStorage.JournalLength;

    /// <inheritdoc />
    protected override ManualResetEventSlim CheckpointNeededSignal => _engine.CheckpointNeededSignal;

    /// <inheritdoc />
    protected override KeyValueDatabase[] GetDatabases() => _engine.GetInstanceSnapshot();

    /// <inheritdoc />
    protected override string GetName(KeyValueDatabase database) => database.Name;

    /// <inheritdoc />
    protected override bool IsOffline(KeyValueDatabase database) => database.IsOffline;

    /// <inheritdoc />
    protected override bool IsOpen(KeyValueDatabase database) => _engine.IsOpen(database);

    /// <inheritdoc />
    /// <remarks>
    /// False for a database its holder closed (directly; a session's
    /// <see cref="KeyValueDatabaseSession.Database"/> is the same instance), which the engine keeps
    /// registered until its close ends, then forgets it. A close that was not idle (a writer the
    /// close kept in flight, #1226) leaves the journal untruncated, so the closed storage
    /// would stay due for a checkpoint it refuses, and a failure recorded for the database would
    /// never end.
    /// </remarks>
    protected override bool IsCheckpointDue(KeyValueDatabase database, TimeSpan interval, DatabaseWorkerPass.Visit? visit)
    {
        bool closed = database.IsClosed;
        var storage = database.DataStorage;
        bool due = !closed && (storage.IsCheckpointDue(interval)
            || TransactionCheckpointInterlock.ForStorage(storage).ObserveAdmissionPause());
        if (visit is not null)
        {
            visit.Due = new DatabaseWorkerPass.DueState(closed, due, false,
                storage.JournalLength, storage.CheckpointJournalSize);
        }
        return due;
    }

    /// <inheritdoc />
    protected override bool Checkpoint(KeyValueDatabase database, TimeSpan interval, CancellationToken cancellationToken)
        => !IsCheckpointDue(database, interval, null) || database.TryCheckpointDataStorage(cancellationToken);

    private sealed class DebugView
    {
        private readonly global::Assimalign.Cohesion.Database.KeyValuePair.Internal.KeyValueCheckpointWorker _target;

        public DebugView(global::Assimalign.Cohesion.Database.KeyValuePair.Internal.KeyValueCheckpointWorker value)
        {
            _target = value;
        }

        public bool CompletionOnly => _target.CompletionOnly;
        public string Name => _target.Name;
        public global::Assimalign.Cohesion.Database.DatabaseEngineWorkerKind Kind => _target.Kind;
        public global::System.TimeSpan Interval => _target.Interval;
    }
}

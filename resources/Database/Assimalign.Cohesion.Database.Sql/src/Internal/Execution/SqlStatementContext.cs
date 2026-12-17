using System;
using System.Threading;
using System.Threading.Tasks;

using Assimalign.Cohesion.Database.Execution;
using Assimalign.Cohesion.Database.Sql.Catalog;
using Assimalign.Cohesion.Database.Storage.Units;
using Assimalign.Cohesion.Database.Transactions;

namespace Assimalign.Cohesion.Database.Sql.Internal;

/// <summary>
/// The per-statement execution context: the MVCC transaction the statement runs
/// under, the visibility snapshot captured once at statement start, and the
/// database's transaction coordinator (row locks in phase one, the gated apply
/// bracket in phase two). Under <c>IsolationLevel.ReadCommitted</c> the
/// context's snapshot re-captures per access, so capturing here is what gives
/// each statement exactly one refreshed view; under <c>Snapshot</c> isolation
/// the same capture returns the begin-time snapshot for every statement.
/// </summary>
[global::System.Diagnostics.DebuggerDisplay("SqlStatementContext")]
[global::System.Diagnostics.DebuggerTypeProxy(typeof(global::Assimalign.Cohesion.Database.Sql.Internal.SqlStatementContext.DebugView))]
internal readonly struct SqlStatementContext
{
    private readonly long _transactionStartTicks;
    // Root execution can attach its session in the existing database-name identity slot.
    // Provisioning still shares its name pair. Neither contexts nor name pairs grow;
    // explicitly permitted nested SELECTs inherit that identity.
    private readonly object _names;

    internal SqlStatementContext(
        TransactionContext transaction,
        TransactionCoordinator coordinator,
        string? provisioningSchema = null,
        string databaseName = "",
        SqlCatalogSnapshot? catalogSnapshot = null,
        TransactionSequence? ddlLockOwner = null,
        Action<long, long?>? provisioningProgress = null,
        SqlCatalogScriptPublication? scriptReceipt = null,
        DateTimeOffset? transactionStart = null,
        SqlDdlInterlock? ddlInterlock = null,
        SqlResultPreparation? resultPreparation = null,
        TimeSpan metadataLockTimeout = default,
        bool checkpointCopy = false)
    {
        _transactionStartTicks = (transactionStart ?? DateTimeOffset.UtcNow).UtcTicks;
        _names = checkpointCopy ? new JointProvisioningNames(provisioningSchema, databaseName, metadataLockTimeout)
            : provisioningSchema is null && metadataLockTimeout == TimeSpan.Zero ? databaseName
            : new ProvisioningNames(provisioningSchema, databaseName, metadataLockTimeout);
        Transaction = transaction;
        Coordinator = coordinator;
        Snapshot = transaction.Snapshot;
        Metrics = new SqlStatementMetrics();
        Metrics.CatalogSnapshot = catalogSnapshot;
        DdlLockOwner = ddlLockOwner ?? transaction.Sequence;
        ProvisioningProgress = provisioningProgress;
        ScriptReceipt = scriptReceipt;
        DdlInterlock = ddlInterlock;
        Metrics.ResultPreparation = resultPreparation;
    }

    /// <summary>
    /// Gets the MVCC transaction context the statement executes under.
    /// </summary>
    internal TransactionContext Transaction { get; }

    // DateTime's maximum ticks are below bit 62. Membership children keep the
    // ordinary dispatcher and can hand their fully evaluated output to temp.
    private const long membershipBit = 1L << 62;
    internal DateTimeOffset TransactionStart => new(_transactionStartTicks & (membershipBit - 1), TimeSpan.Zero);
    internal SqlDatabaseSession? MembershipSession => (_transactionStartTicks & membershipBit) != 0 ? ExecutionSession : null;
    internal SqlStatementContext ForMembershipChild(bool nestedSpill) => new(this, _names, canSpill: nestedSpill, membership: true);

    // Joint jobs retain reservations through publication/discard. Ordinary session DDL
    // uses its transaction owner; tests may supply a retained owner across statements.
    internal TransactionSequence DdlLockOwner { get; }

    internal Action<long, long?>? ProvisioningProgress { get; }

    /// <summary>Gets the receipt published only by this statement's explicit commit.</summary>
    internal SqlCatalogScriptPublication? ScriptReceipt { get; }

    /// <summary>The session's metadata admission; direct executor probes may omit it.</summary>
    internal SqlDdlInterlock? DdlInterlock { get; }

    internal TimeSpan MetadataLockTimeout => (_names as ProvisioningNames)?.LockTimeout ?? TimeSpan.Zero;

    // Marker in the existing provisioning-only slot: ordinary context/metrics
    // sizes and allocation budgets stay unchanged, including nonzero lock timeouts.
    internal bool CheckpointCopy => _names is JointProvisioningNames;

    internal long CopyCheckpointBytes => ((JointProvisioningNames)_names).CheckpointBytes;

    internal Func<bool, CancellationToken, Task>? MigrationAdmission => (_names as JointProvisioningNames)?.Admission;

    internal void ConfigureMigrationAdmission(Func<bool, CancellationToken, Task> admission)
        => ((JointProvisioningNames)_names).Admission = admission;

    internal void ConfigureCopySpace(Action<long, long, long, long> check, Action<long> publication, Func<long> allocations,
        long checkpointBytes = SqlSchemaProvisioner.JointCopyCheckpointBytes)
    {
        var joint = (JointProvisioningNames)_names;
        joint.CheckSpace = check;
        joint.CheckPublication = publication;
        joint.CountAllocations = allocations;
        joint.CheckpointBytes = checkpointBytes;
    }

    internal void CheckCopySpace(long touches, long? allocations = null)
    {
        if (_names is JointProvisioningNames joint)
        {
            long pages = allocations ?? touches;
            joint.CheckSpace!(touches, pages, joint.UnflushedPages, checked(joint.PreparedPages + pages));
        }
    }

    internal void CheckPublicationSpace()
    {
        var joint = (JointProvisioningNames)_names;
        joint.CheckPublication!(checked(joint.UnflushedPages * Page.Size));
    }

    internal long CaptureCopyAllocations()
        => _names is JointProvisioningNames joint ? joint.CountAllocations!() : 0;

    internal void AddCopyAllocations(long start)
    {
        if (_names is not JointProvisioningNames joint) { return; }
        long pages = checked(joint.CountAllocations!() - start);
        joint.PreparedPages = checked(joint.PreparedPages + pages);
        joint.UnflushedPages = checked(joint.UnflushedPages + pages);
    }

    internal long AddCopyJournalBytes(long bytes)
    {
        var joint = (JointProvisioningNames)_names;
        return joint.JournalBytes = checked(joint.JournalBytes + Math.Max(0, bytes));
    }

    internal void SetCopyJournalBytes(long bytes) => ((JointProvisioningNames)_names).JournalBytes = bytes;

    internal void ObserveCopyJournalStart(long length)
    {
        if (_names is not JointProvisioningNames joint) { return; }
        // A checkpoint between brackets flushes all earlier allocations. Regrowth
        // by other writers past the previous end can hide truncation; that only
        // over-charges pending pages and can conservatively refuse a space check.
        if (joint.PreviousJournalLength is { } previous && length < previous) { joint.UnflushedPages = 0; }
    }

    internal void RememberCopyJournalEnd(long length) => ((JointProvisioningNames)_names).PreviousJournalLength = length;

    internal void ClearUnflushedCopyPages() => ((JointProvisioningNames)_names).UnflushedPages = 0;

    internal void ResetCopyJournalBytes()
    {
        var joint = (JointProvisioningNames)_names;
        joint.JournalBytes = 0;
        joint.UnflushedPages = 0;
    }

    /// <summary>
    /// Gets the database's transaction coordinator.
    /// </summary>
    internal TransactionCoordinator Coordinator { get; }

    /// <summary>
    /// Gets the visibility snapshot for the whole statement.
    /// </summary>
    internal TransactionSnapshot Snapshot { get; }

    /// <summary>
    /// Gets the statement's execution observability (access path, records
    /// examined) — the session exposes the last statement's instance to tests.
    /// </summary>
    internal SqlStatementMetrics Metrics { get; }

    internal SqlDeferredForeignKeys? DeferredForeignKeys => SqlDeferredForeignKeys.Find(Transaction);

    internal bool IsDeferred(SqlCatalogConstraint constraint)
        => constraint.IsDeferrable && (DeferredForeignKeys?.IsDeferred(constraint) ?? constraint.InitiallyDeferred);

    internal SqlDeferredForeignKeys GetOrCreateDeferredForeignKeys(SqlPlanExecutor executor)
        => DeferredForeignKeys ?? executor.CreateDeferredForeignKeys(Transaction, Coordinator);

    internal SqlStatementReferences References => Metrics.References ??= new SqlStatementReferences();

    /// <summary>Gets the applying compiled schema's name, or null for a live-session statement.</summary>
    internal string? ProvisioningSchema => (_names as ProvisioningNames)?.Schema;

    /// <summary>Gets the current database's catalog identifier for metadata rows.</summary>
    internal string DatabaseName
    {
        get
        {
            if (_names is string name) { return name; }
            if (_names is SqlDatabaseSession session) { return session.Database.Name.ToString(); }
            object identity = ((ProvisioningNames)_names).Database;
            return identity is SqlDatabaseSession owner ? owner.Database.Name.ToString() : (string)identity;
        }
    }

    // UTC ticks are nonnegative. Their unused sign bit suppresses inherited spill
    // permission without growing this struct or cloning a provisioning name pair.
    internal SqlDatabaseSession? Session => _transactionStartTicks < 0 ? null : ExecutionSession;
    internal SqlDatabaseSession? ExecutionSession => _names is ProvisioningNames names
        ? names.Database as SqlDatabaseSession : _names as SqlDatabaseSession;

    internal SqlStatementContext WithSession(SqlDatabaseSession session)
    {
        if (ReferenceEquals(Session, session)) { return this; }
        if (_names is ProvisioningNames names) { names.AttachSession(session); return new(this, names); }
        return new(this, session);
    }

    internal SqlStatementContext WithoutSession() => Session is null ? this
        : new(this, _names, canSpill: false);

    private SqlStatementContext(SqlStatementContext original, object names, bool canSpill = true, bool membership = false)
    {
        this = original; _names = names;
        _transactionStartTicks = (original._transactionStartTicks & (membershipBit - 1)) |
            (canSpill ? 0 : long.MinValue) | (membership ? membershipBit : 0);
    }

    /// <summary>Gets the catalog directory paired with this statement's visibility lifetime.</summary>
    internal SqlCatalogSnapshot? CatalogSnapshot => Metrics.CatalogSnapshot;

    /// <summary>Requires binding to have supplied the catalog image before execution, including empty inputs.</summary>
    internal SqlCatalogSnapshot RequireCatalogSnapshot()
        => CatalogSnapshot ?? throw DatabaseException.CreateEngineFailure(SqlExecutionException.InternalErrorCode, ErrorMessages.ContextRequireCatalogSnapshotDatabase);

    /// <summary>Captures lazily in the existing shared statement state; context copies use the same image.</summary>
    internal void CaptureCatalogSnapshot(SqlCatalog catalog) => Metrics.CaptureCatalogSnapshot(catalog);

    // DML calls this before its physical statement bracket can commit.
    internal ValueTask<DatabaseResult> PrepareResultAsync(DatabaseResult result, CancellationToken cancellationToken)
        => Metrics.ResultPreparation is { } preparation ? preparation.PrepareAsync(result, cancellationToken) : ValueTask.FromResult(result);

    [global::System.Diagnostics.DebuggerDisplay("ProvisioningNames")]
    [global::System.Diagnostics.DebuggerTypeProxy(typeof(global::Assimalign.Cohesion.Database.Sql.Internal.SqlStatementContext.ProvisioningNames.DebugView))]
    private class ProvisioningNames
    {
        internal ProvisioningNames(string? schema, object database, TimeSpan lockTimeout)
        {
            Schema = schema;
            Database = database;
            LockTimeout = lockTimeout;
        }

        internal string? Schema { get; }
        internal object Database { get; private set; }
        internal void AttachSession(SqlDatabaseSession session) => Database = session;
        internal TimeSpan LockTimeout { get; }

        private sealed class DebugView
        {
            public DebugView(global::Assimalign.Cohesion.Database.Sql.Internal.SqlStatementContext.ProvisioningNames value)
            {
                _ = value;
            }
        }
    }

    private sealed class JointProvisioningNames : ProvisioningNames
    {
        internal Func<bool, CancellationToken, Task>? Admission { get; set; }
        internal Action<long, long, long, long>? CheckSpace { get; set; }
        internal Action<long>? CheckPublication { get; set; }
        internal Func<long>? CountAllocations { get; set; }
        internal long JournalBytes { get; set; }
        internal long? PreviousJournalLength { get; set; }
        internal long UnflushedPages { get; set; }
        internal long PreparedPages { get; set; }
        internal long CheckpointBytes { get; set; } = SqlSchemaProvisioner.JointCopyCheckpointBytes;
        internal JointProvisioningNames(string? schema, object database, TimeSpan lockTimeout)
            : base(schema, database, lockTimeout)
        {
        }
    }

    private sealed class DebugView
    {
        public DebugView(global::Assimalign.Cohesion.Database.Sql.Internal.SqlStatementContext value)
        {
            _ = value;
        }
    }
}

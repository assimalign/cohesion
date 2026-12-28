using System;
using System.Threading;
using System.Threading.Tasks;

using Assimalign.Cohesion.Database.Execution;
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
    // Only roots that can spill attach an execution session in the database-name slot.
    // Keep the receipt with the other provisioning data so the separate authorization
    // session fits in the same statement footprint.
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
        SqlResultPreparation? resultPreparation = null,
        TransactionSnapshot? snapshot = null,
        SqlDatabaseSession? authorizationSession = null)
    {
        _transactionStartTicks = (transactionStart ?? DateTimeOffset.UtcNow).UtcTicks;
        _names = provisioningSchema is null && scriptReceipt is null ? databaseName
            : new ProvisioningNames(provisioningSchema, databaseName, scriptReceipt);
        Transaction = transaction;
        Coordinator = coordinator;
        Snapshot = snapshot ?? transaction.Snapshot;
        Metrics = new SqlStatementMetrics();
        Metrics.CatalogSnapshot = catalogSnapshot;
        DdlLockOwner = ddlLockOwner ?? transaction.Sequence;
        ProvisioningProgress = provisioningProgress;
        AuthorizationSession = authorizationSession;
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

    // DDL normally uses the transaction owner. A caller may retain the owner across statements.
    internal TransactionSequence DdlLockOwner { get; }

    internal Action<long, long?>? ProvisioningProgress { get; }

    /// <summary>Gets the receipt published only by this statement's explicit commit.</summary>
    internal SqlCatalogScriptPublication? ScriptReceipt => (_names as ProvisioningNames)?.Receipt;

    /// <summary>
    /// Gets the session responsible for permission checks, independent of spill eligibility.
    /// </summary>
    internal SqlDatabaseSession? AuthorizationSession { get; }

    /// <summary>
    /// Gets the database's transaction coordinator.
    /// </summary>
    internal TransactionCoordinator Coordinator { get; }

    /// <summary>
    /// Gets the visibility snapshot for the whole statement.
    /// </summary>
    internal TransactionSnapshot Snapshot { get; }

    /// <summary>
    /// Gets the snapshot that later statements of the transaction read through too, or null if they take a
    /// newer one or there are none.
    /// </summary>
    internal TransactionSnapshot? HeldSnapshot
        => Metrics.IsInTransaction && Transaction.IsolationLevel != IsolationLevel.ReadCommitted ? Snapshot : null;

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

    /// <summary>Gets the script's database ownership identifier, or null for a live-session statement.</summary>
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
    private sealed class ProvisioningNames
    {
        internal ProvisioningNames(string? schema, object database, SqlCatalogScriptPublication? receipt)
        {
            Schema = schema;
            Database = database;
            Receipt = receipt;
        }

        internal SqlCatalogScriptPublication? Receipt { get; }
        internal string? Schema { get; }
        internal object Database { get; private set; }
        internal void AttachSession(SqlDatabaseSession session) => Database = session;

        private sealed class DebugView
        {
            public DebugView(global::Assimalign.Cohesion.Database.Sql.Internal.SqlStatementContext.ProvisioningNames value)
            {
                _ = value;
            }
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

using System;
using System.Globalization;
using System.Threading;
using System.Threading.Tasks;

using Assimalign.Cohesion.Database.Transactions;

namespace Assimalign.Cohesion.Database.Sql.Internal;

/// <summary>
/// Orders SQL definition statements and keeps session DDL apart from a schema apply. The
/// definition lease is a lock of the database's lock manager on one reserved resource: ordinary
/// DDL takes it shared and a statement that rewrites definitions takes it exclusive, so the wait,
/// the lock timeout, cancellation, fair order and deadlock detection are the lock manager's. A
/// schema apply and session DDL refuse each other at once.
/// </summary>
[global::System.Diagnostics.DebuggerDisplay("SqlDdlInterlock")]
[global::System.Diagnostics.DebuggerTypeProxy(typeof(global::Assimalign.Cohesion.Database.Sql.Internal.SqlDdlInterlock.DebugView))]
internal sealed class SqlDdlInterlock
{
    private readonly object _sync = new();
    private string? _schema;
    private int _statements;

    /// <summary>
    /// The resource of the definition lease. The catalog never gives an object this id, so the
    /// lease meets no table, index or sequence lock.
    /// </summary>
    internal static readonly LockResource DefinitionResource = LockResource.Object(ulong.MaxValue);

    /// <summary>
    /// Test seam: runs after a lease request is queued behind a conflicting holder or waiter. It
    /// receives the database's lock manager, so a test can ignore other databases.
    /// </summary>
    internal static Action<LockManager, LockMode>? DefinitionLeaseQueued { get; set; }

    /// <summary>
    /// Test seam: runs after the lease is granted, before the statement binds. It receives the
    /// database's lock manager, so a test can ignore other databases.
    /// </summary>
    internal static Action<LockManager, LockMode>? DefinitionLeaseGranted { get; set; }

    /// <summary>
    /// Takes the definition lease as the transaction that runs the statement. Most statements
    /// take it before any object lock; DROP SCHEMA and ALTER or DROP SEQUENCE take it after
    /// theirs. The transaction keeps the lease until it ends.
    /// </summary>
    /// <param name="locks">The database's lock manager.</param>
    /// <param name="owner">The transaction that owns the statement's locks.</param>
    /// <param name="definition">True for a statement that rewrites definitions.</param>
    /// <param name="database">The database name, for the deadlock message.</param>
    /// <param name="cancellationToken">Cancels the wait.</param>
    /// <returns>A task that completes when the lease is granted.</returns>
    /// <exception cref="TransactionDeadlockException">The request was chosen as a deadlock victim.</exception>
    /// <exception cref="TransactionLockTimeoutException">The scoped lock timeout expired.</exception>
    internal static async ValueTask EnterDefinitionsAsync(LockManager locks, TransactionSequence owner, bool definition,
        string database, CancellationToken cancellationToken)
    {
        var mode = definition ? LockMode.Exclusive : LockMode.Shared;
        try
        {
            var request = locks.AcquireAsync(owner, DefinitionResource, mode, cancellationToken);
            if (!request.IsCompleted) { DefinitionLeaseQueued?.Invoke(locks, mode); }
            await request.ConfigureAwait(false);
        }
        catch (TransactionDeadlockException)
        {
            // The lock manager names the reserved id; name what it stands for instead.
            throw new TransactionDeadlockException(string.Format(CultureInfo.CurrentCulture,
                ErrorMessages.DefinitionLeaseDeadlock, owner, mode, database));
        }
        DefinitionLeaseGranted?.Invoke(locks, mode);
    }

    internal IDisposable EnterApply(string schema)
    {
        lock (_sync)
        {
            if (_schema is not null || _statements != 0)
            {
                throw new DatabaseObjectLockedException(schema, _schema ?? schema, "APPLY SCHEMA");
            }
            _schema = schema;
            return new Lease(this, apply: true);
        }
    }

    internal IDisposable EnterStatement(string database)
    {
        lock (_sync)
        {
            if (_schema is not null)
            {
                throw new DatabaseObjectLockedException(database, _schema, "DDL during APPLY SCHEMA");
            }
            _statements++;
            return new Lease(this, apply: false);
        }
    }

    [global::System.Diagnostics.DebuggerDisplay("Lease")]
    [global::System.Diagnostics.DebuggerTypeProxy(typeof(global::Assimalign.Cohesion.Database.Sql.Internal.SqlDdlInterlock.Lease.DebugView))]
    private sealed class Lease : IDisposable
    {
        private SqlDdlInterlock? _owner;
        private readonly bool _apply;

        internal Lease(SqlDdlInterlock owner, bool apply)
        {
            _owner = owner;
            _apply = apply;
        }

        public void Dispose()
        {
            if (_owner is not { } owner)
            {
                return;
            }
            lock (owner._sync)
            {
                if (_apply)
                {
                    owner._schema = null;
                }
                else
                {
                    owner._statements--;
                }
                _owner = null;
            }
        }

        private sealed class DebugView
        {
            public DebugView(global::Assimalign.Cohesion.Database.Sql.Internal.SqlDdlInterlock.Lease value)
            {
                _ = value;
            }
        }
    }

    private sealed class DebugView
    {
        public DebugView(global::Assimalign.Cohesion.Database.Sql.Internal.SqlDdlInterlock value)
        {
            _ = value;
        }
    }
}

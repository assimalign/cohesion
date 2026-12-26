using System;
using System.Threading;
using System.Threading.Tasks;

using Assimalign.Cohesion.Database.Sql.Internal;

namespace Assimalign.Cohesion.Database.Sql;

public sealed partial class SqlDatabase
{
    /// <summary>
    /// Rewrites a table's live rows with dense physical ordinals and rebuilds its indexes.
    /// </summary>
    /// <param name="schemaName">The decoded SQL schema name, for example <c>dbo</c>.</param>
    /// <param name="tableName">The decoded table name, without SQL delimiters.</param>
    /// <param name="cancellationToken">Cancels admission or preparation before publication.</param>
    /// <returns>Completion of the maintenance operation on the engine's provisioning worker.</returns>
    /// <exception cref="ArgumentException">A name is default or invalid.</exception>
    /// <exception cref="ObjectDisposedException">The database is closed.</exception>
    /// <exception cref="OperationCanceledException">Preparation was canceled.</exception>
    /// <exception cref="DatabaseOfflineException">The database is offline.</exception>
    /// <exception cref="DatabaseObjectLockedException">Session DDL, a declared script or another maintenance operation owns admission.</exception>
    /// <exception cref="SqlCatalogException">The table name does not resolve.</exception>
    /// <exception cref="SqlTimeoutException">
    /// The engine's configured lock timeout expired before the definition lease or the table lock was granted (CS04044).
    /// </exception>
    /// <exception cref="DatabaseTransactionDeadlockException">
    /// The wait for the definition lease or the table lock closed a deadlock cycle (CS04065).
    /// </exception>
    /// <remarks>
    /// This physical maintenance also accepts schema-owned tables. It preserves their logical
    /// definitions and identity allocation. If the table changes during the lock wait, the
    /// operation resolves its name again. Writers replan after a replacement. If DML still
    /// requires a retired table, run that statement in a new transaction (CS04006).
    /// Older read-only snapshots retain the original layout until their pins end. Cancellation
    /// after durable publication cannot undo it. Interrupted preparation leaves the old table
    /// current and durable reclamation work for the abandoned owner; retry explicitly.
    /// Admission takes the shared definition lease, then the source table lock, before queueing
    /// work. A transaction that has replaced a function holds the lease until it ends, and its
    /// COMMIT is refused while this operation waits. The engine's
    /// <see cref="SqlDatabaseEngineOptions.LockTimeout"/> bounds this wait when nonzero;
    /// otherwise the caller supplies cancellation when it may hold a conflicting transaction.
    /// </remarks>
    public ValueTask RewriteTableAsync(SqlObjectName schemaName, SqlObjectName tableName, CancellationToken cancellationToken = default)
    {
        ThrowIfDisposed();
        if (!SqlObjectName.IsValid(schemaName.ToString(), out var schemaError)) { throw new ArgumentException(schemaError, nameof(schemaName)); }
        if (!SqlObjectName.IsValid(tableName.ToString(), out var tableError)) { throw new ArgumentException(tableError, nameof(tableName)); }
        cancellationToken.ThrowIfCancellationRequested();
        ThrowIfOffline();
        return RewriteCurrentTableAsync(schemaName, tableName, cancellationToken);
    }

    // Exact immutable descriptions let dependent engine operations revalidate a prior bind.
    internal ValueTask RewriteTableAsync(SqlCatalogTable table, CancellationToken cancellationToken = default)
    {
        ThrowIfDisposed();
        ArgumentNullException.ThrowIfNull(table);
        cancellationToken.ThrowIfCancellationRequested();
        ThrowIfOffline();
        return Maintenance.RewriteAsync(table, cancellationToken);
    }

    private async ValueTask RewriteCurrentTableAsync(SqlObjectName schemaName, SqlObjectName tableName, CancellationToken cancellationToken)
    {
        while (true)
        {
            cancellationToken.ThrowIfCancellationRequested();
            ThrowIfOffline();
            if (!_catalog.TryGetTable(schemaName, tableName, out var table))
            {
                throw new SqlCatalogException("CS01051", string.Format(System.Globalization.CultureInfo.CurrentCulture,
                    ErrorMessages.TableMissing, schemaName, tableName));
            }
            try
            {
                await Maintenance.RewriteAsync(table, cancellationToken).ConfigureAwait(false);
                return;
            }
            catch (SqlDefinitionChangedException) { /* Resolve the name again under the new definition. */ }
        }
    }
}

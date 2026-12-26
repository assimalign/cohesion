using System;
using System.Diagnostics;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;

using Assimalign.Cohesion.Database.Storage;
using Assimalign.Cohesion.Database.Transactions;

namespace Assimalign.Cohesion.Database.Sql.Internal;

/// <summary>
/// One unpublished replacement owned by an otherwise read-only transaction.
/// </summary>
[DebuggerDisplay("Pending SQL function replacement")]
[DebuggerTypeProxy(typeof(DebugView))]
internal sealed class SqlFunctionReplacement : RecordVersionIndex
{
    private readonly SqlDatabase _database;
    private readonly TransactionContext _context;
    private readonly ulong _generation;
    private readonly SqlCatalogFunction _previous;
    private readonly SqlCatalogFunction _replacement;

    internal SqlFunctionReplacement(SqlDatabase database, SqlDatabaseTransaction transaction, ulong generation,
        SqlCatalogFunction previous, SqlCatalogFunction replacement, SqlBoundTableCache candidate)
    {
        _database = database;
        _context = transaction.Context;
        _generation = generation;
        _previous = previous;
        _replacement = replacement;
        Candidate = candidate;
        var image = transaction.CatalogSnapshot ?? database.Catalog.CaptureSnapshot();
        // Preserve the begin-time image of other objects under Snapshot isolation.
        var functions = image.Functions.Where(function => !string.Equals(function.Signature, previous.Signature,
            StringComparison.OrdinalIgnoreCase)).Append(replacement);
        Snapshot = new SqlCatalogSnapshot(image.Tables, image.Tables.SelectMany(table => image.GetIndexes(table.ObjectId)),
            image.DefaultCollation, functions, image.Domains, image.Namespaces, image.Views) { Sequences = image.Sequences };
    }

    internal SqlCatalogSnapshot Snapshot { get; }
    internal SqlBoundTableCache Candidate { get; }

    // Memory undo participates in ROLLBACK TO and drains under the same end gate
    // as DML. The context clears the callback on every full transaction end.
    internal void Stage(TransactionCoordinator coordinator, CancellationToken cancellationToken)
    {
        coordinator.ApplyMemoryChange(_context, this, () =>
        {
            _context.BeforeCommit = ValidateAsync;
            return true;
        }, cancellationToken);
    }

    private async ValueTask ValidateAsync(CancellationToken cancellationToken)
    {
        // DatabaseTransaction invokes this once before CommitCoreAsync. The
        // read-only coordinator end runs no validation callbacks of its own.
        cancellationToken.ThrowIfCancellationRequested();
        await _database.Catalog.WaitForAdmissionAsync(cancellationToken).ConfigureAwait(false);
        CheckGeneration();
    }

    private void CheckGeneration()
    {
        if (_database.Catalog.DdlGeneration != _generation)
        { throw new SqlExecutionException(SqlExecutionException.SerializationFailureCode, ErrorMessages.FunctionReplacementConflict); }
    }

    internal async ValueTask CommitAsync(TransactionCoordinator coordinator)
    {
        // Re-enter publication admission only for COMMIT. Keep any shared
        // partial-index grants through the one durable catalog publication.
        // Publication waits out any later checkpoint without the caller's token.
        // As with auto-commit DDL, the read-only kernel end then releases them.
        try
        {
            using var statement = _database.DdlInterlock.EnterStatement(_database.Name.ToString());
            // Staging took the exclusive definition lease as this transaction, so this is a
            // re-grant. A ROLLBACK TO that undoes the staging gives the lease back with it,
            // and then no replacement is pending and this commit does not run.
            await SqlDdlInterlock.EnterDefinitionsAsync(coordinator.LockManager, _context.Sequence, definition: true,
                _database.Name.ToString(), CancellationToken.None).ConfigureAwait(false);
            ObjectDisposedException.ThrowIf(_database.IsClosed, _database);
            if (_context.State != TransactionState.Active || !ReferenceEquals(_context.BeforeCommit?.Target, this))
            { throw new TransactionAbortedException(ErrorMessages.TransactionCommitAborted); }
            CheckGeneration();
            await _database.Catalog.ReplaceFunctionAsync(_previous, _replacement, null, () => _database.Definitions.Publish(Candidate),
                CancellationToken.None, _generation).ConfigureAwait(false);
            await coordinator.CommitAsync(_context, CancellationToken.None).ConfigureAwait(false);
        }
        catch
        {
            if (_context.State == TransactionState.Active && !_database.IsOffline)
            { await coordinator.RollbackAsync(_context, CancellationToken.None).ConfigureAwait(false); }
            throw;
        }
    }

    protected override void OnStatementRolledBackCore()
    {
        if (ReferenceEquals(_context.BeforeCommit?.Target, this)) { _context.BeforeCommit = null; }
    }

    // A memory before-image has no physical index entries.
    protected override ValueTask EraseCoreAsync(StorageTransaction transaction, ReadOnlyMemory<byte> key,
        ulong entryReference, TransactionSequence writer, CancellationToken cancellationToken) => default;

    protected override ValueTask ClearDeleterCoreAsync(StorageTransaction transaction, ReadOnlyMemory<byte> key,
        ulong entryReference, TransactionSequence writer, CancellationToken cancellationToken) => default;

    private sealed class DebugView
    {
        public DebugView(SqlFunctionReplacement value) { _ = value; }
    }
}

using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;

using Assimalign.Cohesion.Database.Execution;
using Assimalign.Cohesion.Database.Internal;
using Assimalign.Cohesion.Database.Sql.Internal;
using Assimalign.Cohesion.Database.Sql.Language;
using Assimalign.Cohesion.Database.Transactions;
using Assimalign.Cohesion.Database.Types;

namespace Assimalign.Cohesion.Database.Sql;

public sealed partial class SqlDatabaseSession
{
    private async ValueTask<DatabaseResult> ExecuteSetConstraintsAsync(SqlTransactionExpression control, CancellationToken cancellationToken)
    {
        var transaction = CurrentTransaction;
        if (transaction is not null && !transaction.TryBeginStatement()) { throw transaction.CreateStatementRefusal(); }
        LockStatementMark? mark = transaction is null ? null : _coordinator.LockManager.MarkStatement(transaction.Context.Sequence);
        try
        {
            HashSet<SqlCatalogConstraint>? selected = null;
            if (control.ConstraintNames.Count != 0)
            {
                // Resolve a name against every table in the named or default schema. The IS
                // grants retain the matching constraint identities across subsequent statements.
                var tables = new SortedDictionary<ulong, SqlCatalogTable>();
                selected = ResolveConstraints(control, tables, cancellationToken);
                if (transaction is not null)
                {
                    foreach (var table in tables.Values)
                    {
                        await _coordinator.LockManager.AcquireAsync(transaction.Context.Sequence, LockResource.Object(table.ObjectId),
                            LockMode.IntentShared, cancellationToken).ConfigureAwait(false);
                        if (!_database.Catalog.TryGetTable(table.Schema, table.Name, out var live) || !ReferenceEquals(live, table))
                        {
                            throw new SqlDefinitionChangedException(table);
                        }
                    }
                }
            }
            if (transaction is null)
            {
                return new SqlQueryResult(DatabaseResultStatus.Success, affectedCount: 0,
                    [new Diagnostic { Code = "CS04076", Message = ErrorMessages.SetConstraintsOutside, Severity = DiagnosticSeverity.Warning }]);
            }
            if (selected is not { Count: 0 })
            {
                var scope = new SqlStatementContext(transaction.Context, _coordinator, transactionStart: transaction.TransactionStart);
                await transaction.GetDeferredForeignKeys().SetModeAsync(scope, selected, control.DeferConstraints, cancellationToken).ConfigureAwait(false);
            }
            return transaction.CanPublishResult ? new SqlQueryResult(DatabaseResultStatus.Success, affectedCount: 0)
                : throw transaction.CreateStatementRefusal();
        }
        catch (Exception error)
        {
            if (error is not SqlDefinitionChangedException && transaction is not null && mark is { } start && !_database.IsOffline &&
                transaction.Context.State == TransactionState.Active && !TransactionCoordinator.IsPartialUndoPending(transaction.Context))
            { _coordinator.LockManager.ReleaseSince(start); }
            if (transaction?.EndedBefore(error) == true) { throw DatabaseFailure.ReportEnd(transaction.CreateStatementRefusal(), error); }
            if (error is TransactionDeadlockException deadlock) { throw SqlExecutionException.Deadlock(deadlock); }
            if (error is TransactionAbortedException aborted) { throw DatabaseTransactionAbortedException.CreateEngineAbort(SqlDatabaseTransaction.AbortedCode, aborted); }
            if (transaction is not null && SqlDatabase.IsStorageFailure(error))
            {
                var failure = transaction.RecordStorageFailure(_database.TranslateFailure(error));
                await transaction.AbortStorageFailureAsync().ConfigureAwait(false);
                throw failure;
            }
            throw;
        }
        finally { transaction?.EndStatement(); }
    }

    private HashSet<SqlCatalogConstraint> ResolveConstraints(SqlTransactionExpression control,
        SortedDictionary<ulong, SqlCatalogTable> tables, CancellationToken cancellationToken)
    {
        var snapshot = _database.Catalog.CaptureSnapshot();
        var selected = new HashSet<SqlCatalogConstraint>();
        long budget = _database.Definitions.StatementMemoryBudget;
        foreach (var (qualifier, name) in control.ConstraintNames)
        {
            string schema = qualifier ?? SqlPlanner.DefaultSchema;
            bool found = false;
            foreach (var table in snapshot.Tables)
            {
                cancellationToken.ThrowIfCancellationRequested();
                if (!string.Equals(table.Schema, schema, StringComparison.OrdinalIgnoreCase)) { continue; }
                foreach (var constraint in table.Constraints)
                {
                    if (!string.Equals(constraint.Name, name, StringComparison.OrdinalIgnoreCase)) { continue; }
                    found = true;
                    if (!constraint.IsDeferrable)
                    {
                        if (control.DeferConstraints) { throw Nondeferrable(name); }
                        continue;
                    }
                    if (selected.Contains(constraint)) { continue; }
                    // Bound the temporary name and lock directories even before the mode
                    // change is admitted and charged to the transaction.
                    if ((selected.Count + 1L) * 96L > budget) { throw SqlExecutionException.StatementMemoryBudget(budget); }
                    selected.Add(constraint);
                    tables.TryAdd(table.ObjectId, table);
                }
                if (SqlPlanExecutor.SystemKeyConstraints(snapshot, table).Any(key => string.Equals(key.Name, name, StringComparison.OrdinalIgnoreCase)))
                {
                    found = true;
                    if (control.DeferConstraints) { throw Nondeferrable(name); }
                }
            }
            if (!found)
            {
                throw new SqlExecutionException(SqlExecutionException.UndefinedObjectCode,
                    string.Format(CultureInfo.CurrentCulture, ErrorMessages.NamedConstraintMissing, name, schema));
            }
        }
        return selected;
    }

    private static SqlExecutionException Nondeferrable(string name)
        => new("CS03406", string.Format(CultureInfo.CurrentCulture, ErrorMessages.ConstraintNotDeferrable, name));
}

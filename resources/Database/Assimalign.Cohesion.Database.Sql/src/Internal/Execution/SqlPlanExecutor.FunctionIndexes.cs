using System.Globalization;
using System.Threading;

using Assimalign.Cohesion.Database.Sql.Catalog;
using Assimalign.Cohesion.Database.Transactions;

namespace Assimalign.Cohesion.Database.Sql.Internal;

internal sealed partial class SqlPlanExecutor
{
    // A write can finish planning or reading its INSERT source before acquiring table IX.
    // If publication won that race, the old predicate cannot decide membership for a new
    // version. Recheck on retry, including when the statement cached its live indexes.
    private void CheckStaleIndexPredicates(SqlCatalogTable table)
    {
        foreach (var index in _catalog.GetIndexes(table.ObjectId))
        {
            if (index.PredicateFunctionCalls.Count != 0)
            {
                throw new SqlExecutionException(SqlExecutionException.SerializationFailureCode,
                    string.Format(CultureInfo.CurrentCulture, ErrorMessages.FunctionIndexStale, index.Name));
            }
        }
    }

    private void ValidateReplacementIndex(SqlCatalogTable table, SqlCatalogIndex index, SqlBoundTableCache candidate,
        SqlStatementContext statement, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        // Binding pins the stored overload vector. A weakened registration is deferred on open,
        // but a proposed replacement must be refused even if the index has no entries.
        var proposed = candidate.GetIndexPredicate(table, index, cancellationToken);
        if (proposed is SqlBoundFailure)
        {
            throw new SqlExecutionException("CS05091", ErrorMessages.PartialPredicateInvalid);
        }

        // A shared table grant excludes every writer's IX through publication. Never wait for
        // it while holding a definition lease. Readers keep using their own catalog image.
        if (!statement.Coordinator.LockManager.TryAcquire(statement.DdlLockOwner, LockResource.Object(table.ObjectId), LockMode.Shared))
        {
            throw new SqlExecutionException(SqlExecutionException.SerializationFailureCode,
                string.Format(CultureInfo.CurrentCulture, ErrorMessages.FunctionIndexBusy, index.Name));
        }
        EnsureCurrentDefinition(table);
        var current = _definitions.GetIndexPredicate(table, index, cancellationToken);
        var evaluator = ExecutionEvaluator(null, cancellationToken, containsLike: true, transactionTimestamp: statement.TransactionStart);
        // Function publication cannot swap physical trees. Compare both predicates on every
        // live row, including rows absent from the index. FALSE and UNKNOWN both exclude a row.
        foreach (var (_, values) in Scan(table, statement, cancellationToken, ConstraintCurrentSnapshot(statement)))
        {
            if (evaluator.Matches(current, values) != evaluator.Matches(proposed, values))
            {
                throw new SqlExecutionException("CS03308",
                    string.Format(CultureInfo.CurrentCulture, ErrorMessages.FunctionIndexMembership, index.Name, table.Schema, table.Name));
            }
        }
    }
}

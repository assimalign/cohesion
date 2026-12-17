using System;
using System.Globalization;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;

using Assimalign.Cohesion.Database.Execution;
using Assimalign.Cohesion.Database.Sql.Catalog;
using Assimalign.Cohesion.Database.Types;

namespace Assimalign.Cohesion.Database.Sql.Internal;

internal sealed partial class SqlPlanExecutor
{
    private async Task<DatabaseResult> ExecuteAlterColumnAsync(SqlAlterColumnPlan plan, SqlStatementContext statement,
        CancellationToken cancellationToken)
    {
        await AcquireObjectLockAsync(statement, plan.Table.Schema, plan.Table.Name, "ALTER TABLE ALTER COLUMN", cancellationToken).ConfigureAwait(false);
        EnsureCurrentDefinition(plan.Table);
        int ordinal = FindColumnOrdinal(plan.Table, plan.Column.Name);
        SqlCatalogColumn previous = plan.Table.Columns[ordinal];
        var column = plan.Column;
        // Guarded DROP EXPRESSION on an ordinary column reuses the same descriptor.
        if (ReferenceEquals(previous, column)) { return new SqlQueryResult(DatabaseResultStatus.Success, 0); }
        if (plan.TypeChange || previous.Type != column.Type ||
            !string.Equals(previous.DomainName, column.DomainName, StringComparison.OrdinalIgnoreCase) ||
            (previous.Collation ?? _catalog.DefaultCollation).Id != (column.Collation ?? _catalog.DefaultCollation).Id)
        {
            EnsureGenerationIndependent(plan.Table, previous.Name, cancellationToken);
            foreach (var index in _catalog.GetIndexes(plan.Table.ObjectId))
            {
                if (index.PredicateColumns.Contains(column.Name, StringComparer.OrdinalIgnoreCase))
                { throw new SqlPlanningException("CS03083", string.Format(CultureInfo.CurrentCulture, ErrorMessages.PartialPredicateTypeChange, column.Name, index.Name)); }
            }
        }
        if (plan.Conversion is not null)
        {
            return await ExecuteAlterColumnTypeAsync(plan, statement, cancellationToken).ConfigureAwait(false);
        }
        if (plan.TypeChange) { EnsureNoViewReads(plan.Table, column.Name, rename: true); }
        // PostgreSQL tablecmds.c:15612-15624 refuses changing a type read by a view.
        if (previous.Type.Type != column.Type.Type || previous.Type.MaxLength != column.Type.MaxLength ||
            previous.Type.Precision != column.Type.Precision || previous.Type.Scale != column.Type.Scale) { EnsureNoViewReads(plan.Table, column.Name, rename: true); }
        if (previous.Identity is not null && previous.Type.Type != column.Type.Type)
        {
            throw SqlPlanningException.IdentityViolation(column.Name, ErrorMessages.IdentityTypeChangeForbidden);
        }
        if (previous.Type.Type != column.Type.Type || previous.Type.Scale != column.Type.Scale ||
            !string.Equals(previous.DomainName, column.DomainName, StringComparison.OrdinalIgnoreCase) ||
            (previous.Collation ?? _catalog.DefaultCollation).Id != (column.Collation ?? _catalog.DefaultCollation).Id ||
            !plan.AllowDefaultChange && !string.Equals(previous.DefaultLiteral,
                column.DefaultLiteral, StringComparison.Ordinal))
        {
            throw new SqlPlanningException("CS05013", string.Format(System.Globalization.CultureInfo.CurrentCulture, ErrorMessages.ExecuteAlterColumnAsyncSqlPlanning, column.Name));
        }
        if (column.IsNullable && plan.Table.PrimaryKeyColumns.Contains(column.Name, StringComparer.OrdinalIgnoreCase))
        {
            throw new SqlExecutionException(SqlExecutionException.InvalidTableCode, ErrorMessages.PrimaryKeyNullable);
        }
        SqlBoundExpression? declaredDefault = null;
        if (column.DefaultLiteral is not null)
        {
            declaredDefault = BindDefaultExpression(column, $"DEFAULT of column '{column.Name}' on '{plan.Table.Name}'", _definitions.Functions, _catalog.DefaultCollation, cancellationToken, declaring: true);
        }

        if (column.Type.Type is DatabaseType.String or DatabaseType.Character && column.MissingValueLiteral is { } missing &&
            previous.Type.MaxLength != column.Type.MaxLength)
        {
            // Character assignment may trim or pad. Keep that existing facet
            // contract; joint character-width changes use physical replacement.
            var frozen = new SqlCatalogColumn(column.Name, column.Type, true, missing, column.Collation) { Enum = column.Enum, Spatial = column.Spatial };
            try
            {
                BindDefaultExpression(frozen, $"Missing value of column '{column.Name}' on '{plan.Table.Name}'",
                    _definitions.Functions, _catalog.DefaultCollation, cancellationToken, declaring: true);
            }
            catch (SqlEvaluationException failure)
            {
                throw failure.WithContext(string.Format(CultureInfo.CurrentCulture,
                    ErrorMessages.MissingValueConversion, column.Name, column.Type.Type));
            }
            catch (DatabaseException failure)
            {
                throw new SqlPlanningException("CS05013", string.Format(System.Globalization.CultureInfo.CurrentCulture, ErrorMessages.ArgumentTypeMismatchSqlEvaluation, string.Format(CultureInfo.CurrentCulture,
                    ErrorMessages.MissingValueConversion, column.Name, column.Type.Type) + ". " + failure.Message));
            }
        }

        bool validatesValues = previous.IsNullable && !column.IsNullable ||
            column.Type.Type == DatabaseType.Character && column.Type.MaxLength != previous.Type.MaxLength ||
            column.Type.MaxLength is { } length && (previous.Type.MaxLength is null || length < previous.Type.MaxLength) ||
            column.Type.Precision is { } precision && (previous.Type.Precision is null || precision < previous.Type.Precision);
        if (validatesValues)
        {
            var snapshot = ConstraintCurrentSnapshot(statement);
            long total = statement.ProvisioningProgress is null ? 0 : Scan(plan.Table, statement, cancellationToken, snapshot).LongCount();
            statement.ProvisioningProgress?.Invoke(0, total);
            var virtualCheck = column.IsVirtual ? _definitions.Get(plan.Table, cancellationToken).GenerationAt(ordinal) : null;
            var evaluator = virtualCheck is null ? null : ExecutionEvaluator(null, cancellationToken);
            long processed = 0;
            foreach (var row in Scan(plan.Table, statement, cancellationToken, snapshot))
            {
                cancellationToken.ThrowIfCancellationRequested();
                if (virtualCheck is not null)
                {
                    ValidateVirtualNotNull(column, virtualCheck, row.Values, evaluator!);
                    statement.ProvisioningProgress?.Invoke(++processed, total);
                    continue;
                }
                object? value = row.Values[ordinal];
                object? converted = CoerceForColumn(value, column);
                // This is physical equality: even SQL-equal CHAR values need a rewrite if
                // their padding differs. New wrappers around the same padded string do not.
                if (!Equals(SqlCharacter.Output(value), SqlCharacter.Output(converted)))
                {
                    throw new SqlExecutionException(SqlExecutionException.UnsupportedCode, string.Format(System.Globalization.CultureInfo.CurrentCulture, ErrorMessages.AlterColumnRewrite, column.Name));
                }
                statement.ProvisioningProgress?.Invoke(++processed, total);
            }
        }

        var columns = plan.Table.Columns.ToArray();
        columns[ordinal] = column;
        var replacement = new SqlCatalogTable(plan.Table.ObjectId, plan.Table.Schema, plan.Table.Name, columns,
            plan.Table.PrimaryKeyColumns, plan.Table.Owner, plan.Table.OwningSchema, plan.Table.Constraints, plan.Table.DroppedColumnOrdinals);
        var defaults = _definitions.Get(plan.Table, cancellationToken).DefaultValues.ToArray();
        defaults[ordinal] = declaredDefault;
        _definitions.GetDeclared(replacement, defaults, cancellationToken);
        await SelfCommitAsync(statement, (statement.ScriptReceipt is null ? _catalog.PublishTableAsync(replacement, [], PublishedRegistrations([]),
            replaceExisting: true, cancellationToken) : _catalog.PublishTableAsync(replacement, [], PublishedRegistrations([]),
            replaceExisting: true, statement.ScriptReceipt, cancellationToken))).ConfigureAwait(false);
        return new SqlQueryResult(DatabaseResultStatus.Success, affectedCount: 0);
    }
}

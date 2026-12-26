using System;
using System.Collections.Generic;
using System.IO;
using System.Threading;
using System.Threading.Tasks;

using Assimalign.Cohesion.Database.Execution;
using Assimalign.Cohesion.Database.Sql.Language;
using Assimalign.Cohesion.Database.Storage;
using Assimalign.Cohesion.Database.Types;

namespace Assimalign.Cohesion.Database.Sql.Internal;

internal sealed partial class SqlQueryExecutor
{
    private Task<DatabaseResult> ExecuteCopyAsync(SqlCopyToExpression copy, SqlStatementContext statement,
        Stream destination, SqlDatabaseSession session, CancellationToken cancellationToken)
    {
        var functions = _definitions.Functions.At(statement.TransactionStart);
        var collation = _catalog.DefaultCollation;
        string table = CopyIdentifier(copy.Table!.SchemaName ?? SqlPlanner.DefaultSchema) + "." + CopyIdentifier(copy.Table.TableName);
        SqlPlan Bind(string projection)
        {
            var syntax = SqlQueryRequest.FromSql("SELECT " + projection + " FROM " + table);
            return new SqlPlanner(_catalog, null, functions, cancellationToken, statement)
                .Plan(syntax.Statement.SqlExpression, statement.Snapshot);
        }
        if (Bind("*") is not SqlSelectPlan source)
        { throw new SqlExecutionException("CK00001", ErrorMessages.CopyPhysicalTableRequired); }
        // PostgreSQL CopyGetAttnums omits generated attributes only in the
        // implicit list. Keep them in the lookup for the explicit-list diagnostic.
        var columns = copy.Columns.Count == 0
            ? source.Table.Columns.FindAll(column => column.Generation is null).MapToArray(column => column.Name)
            : copy.Columns.CopyToArray();
        var available = new Dictionary<string, SqlCatalogColumn>(source.Table.Columns.Count, StringComparer.OrdinalIgnoreCase);
        foreach (var column in source.Table.Columns) { available.Add(column.Name, column); }
        var unique = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        for (int i = 0; i < columns.Length; i++)
        {
            if (!available.TryGetValue(columns[i], out var column))
            {
                throw new SqlPlanningException("CS01015", string.Format(System.Globalization.CultureInfo.CurrentCulture,
                    ErrorMessages.ColumnNameMissing, source.Table.Schema, source.Table.Name, columns[i]), copy.Location);
            }
            if (column.Generation is not null)
            {
                throw new SqlPlanningException(SqlEvaluationException.ColumnReferenceNotAllowedCode,
                    string.Format(System.Globalization.CultureInfo.CurrentCulture, ErrorMessages.CopyGeneratedColumn, column.Name), copy.Location);
            }
            if (!unique.Add(column.Name)) { throw new SqlExecutionException("CS01071", ErrorMessages.CopyColumnInvalid, location: copy.Location); }
            columns[i] = column.Name;
        }
        var forced = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (string column in copy.Options.ForceQuote)
        {
            if (!unique.Contains(column) || !forced.Add(column)) { throw new SqlExecutionException("CS01071", ErrorMessages.CopyColumnInvalid); }
        }
        // An all-generated table still exports one empty record per visible row.
        SqlProjection[] projections = columns.Length == 0 ? [] : BindCopyCasts(source.Table.Columns, columns, columns, collation, functions, cancellationToken);
        var plan = source with { Projections = projections };
        var executor = new SqlPlanExecutor(_storage, _catalog, _indexManager, _definitions);
        return executor.CopyToAsync(plan, copy.Options, destination, statement, session, cancellationToken);
    }

    private static string CopyIdentifier(string name) => "\"" + name.Replace("\"", "\"\"", StringComparison.Ordinal) + "\"";

    // Bind actual CAST expressions against the already resolved column metadata: CHAR,
    // JSONB and application domains use SELECT's conversion and cancellation semantics.
    internal static SqlProjection[] BindCopyCasts(IReadOnlyList<SqlCatalogColumn> source, IReadOnlyList<string> columns,
        IReadOnlyList<string> labels, Collation collation, SqlFunctionEnvironment functions, CancellationToken cancellationToken)
    {
        var syntax = (SqlSelectExpression)SqlQueryRequest.FromSql("SELECT " + string.Join(", ", columns.MapToArray(column =>
            "CAST(" + CopyIdentifier(column) + " AS TEXT)"))).Statement.SqlExpression;
        var binder = new SqlExpressionEvaluator(source, null, defaultCollation: collation,
            functions: functions, cancellationToken: cancellationToken);
        return columns.MapToArray((column, i) => new SqlProjection(labels[i], null, syntax.Columns[i].Expression, DatabaseType.String)
            { Value = binder.Bind(syntax.Columns[i].Expression) });
    }

    private async Task<DatabaseResult> ExecuteCopyQueryAsync(SqlPlanExecutor executor, SqlPlan plan, SqlCopyToExpression copy,
        SqlProjection[] casts, Stream destination, SqlStatementContext statement, SqlDatabaseSession session,
        CancellationToken cancellationToken)
    {
        var names = new HashSet<string>(casts.MapToArray(p => p.Name), StringComparer.OrdinalIgnoreCase);
        foreach (string name in copy.Options.ForceQuote)
        {
            if (!names.Remove(name)) { throw new SqlExecutionException("CS01071", ErrorMessages.CopyColumnInvalid); }
        }
        statement.Metrics.BeginInternalResult();
        try
        {
            await using var result = (DatabaseResultSet)await ExecutePlanAsync(executor, plan, copy.Query!, statement,
                session, cancellationToken).ConfigureAwait(false);
            try
            {
                return await executor.CopyQueryResultAsync(result, casts, copy.Options, destination, statement, session,
                    cancellationToken).ConfigureAwait(false);
            }
            catch (Exception failure)
            {
                // Preserve the destination, encoding or cancellation failure if the
                // temporary file also fails to close during the ownership unwind.
                if (result is SqlSpilledResultSet spilled) { spilled.DisposeAfterFailure(failure); }
                throw;
            }
        }
        catch (SqlExecutionException failure) when (failure.Diagnostics[0].Code is StorageTempException.EngineQuotaCode
            or StorageTempException.StatementQuotaCode or StorageTempException.FreeSpaceCode)
        {
            // The retained result exhausted the grant and the temporary space available
            // to hold it. Integrity and device failures keep their own diagnostics.
            var refusal = SqlExecutionException.StatementMemoryBudget(_definitions.StatementMemoryBudget).At(copy.Query!.Location);
            refusal.Data[nameof(StorageTempException)] = failure;
            throw refusal;
        }
        finally { statement.Metrics.EndInternalResult(); }
    }
}

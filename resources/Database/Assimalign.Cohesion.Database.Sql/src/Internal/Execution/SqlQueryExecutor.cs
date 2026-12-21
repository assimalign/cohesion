using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;

using Assimalign.Cohesion.Database.Execution.Internal;
using Assimalign.Cohesion.Database.Language;

namespace Assimalign.Cohesion.Database.Sql.Internal;

using Assimalign.Cohesion.Database.Execution;
using Assimalign.Cohesion.Database.Indexing;
using Assimalign.Cohesion.Database.Sql.Catalog;
using Assimalign.Cohesion.Database.Sql.Language;
using Assimalign.Cohesion.Database.Sql.Storage;
using Assimalign.Cohesion.Database.Storage;
using Assimalign.Cohesion.Database.Types;
using Assimalign.Cohesion.Database.Types.Internal;

/// <summary>
/// Executes SQL statements: the planner binds the parsed AST against the catalog,
/// and the plan executor runs it against shared storage inside the session's
/// storage transaction (which owns write-ahead logging and durability).
/// </summary>
[global::System.Diagnostics.DebuggerDisplay("SqlQueryExecutor")]
[global::System.Diagnostics.DebuggerTypeProxy(typeof(global::Assimalign.Cohesion.Database.Sql.Internal.SqlQueryExecutor.DebugView))]
internal sealed partial class SqlQueryExecutor
{
    // Deterministic snapshot-versus-publication tests stop before any table binding.
    internal static Action<SqlQueryRequest>? BeforePlan { get; set; }
    internal static Action<SqlQueryRequest, SqlPlan>? AfterPlan { get; set; }
    internal static Action? BeforeCatalogCapture { get; set; }

    private readonly SqlStorage _storage;
    private readonly SqlCatalog _catalog;
    private readonly SqlIndexManager _indexManager;
    private readonly SqlBoundTableCache _definitions;

    internal SqlQueryExecutor(SqlStorage storage, SqlCatalog catalog, SqlIndexManager indexManager, SqlBoundTableCache definitions)
    {
        _storage = storage;
        _catalog = catalog;
        _indexManager = indexManager;
        _definitions = definitions;
    }

    internal static IReadOnlyDictionary<string, object?>? NormalizeParameters(IReadOnlyDictionary<string, object?>? parameters)
    {
        var normalized = ParameterBindings.Normalize(parameters, name =>
            new SqlPlanningException("CS01023", string.Format(System.Globalization.CultureInfo.CurrentCulture, ErrorMessages.NormalizeParametersSqlPlanning, name)),
            static value =>
            {
                if (value is DatabaseVector) { throw new SqlExecutionException(SqlExecutionException.UnsupportedCode, ErrorMessages.VectorParameterUnsupported); }
            });
        if (normalized is Dictionary<string, object?> snapshot)
        {
            foreach (var pair in snapshot)
            {
                if (pair.Value is DatabaseGeography geography)
                {
                    snapshot[pair.Key] = SqlSpatial.NormalizeGeography(geography);
                }
                else if (pair.Value is Array array && (array is not byte[] bytes || !ArrayElements.IsBinaryScalar(bytes)))
                {
                    snapshot[pair.Key] = SqlArray.FromParameter(array);
                }
            }
        }
        return normalized;
    }

    internal SqlCatalogSnapshot CaptureCatalogSnapshot()
    {
        BeforeCatalogCapture?.Invoke();
        return _catalog.CaptureSnapshot();
    }

    /// <summary>
    /// Executes a statement inside the statement's transaction context: the MVCC
    /// context (write stamps, visibility snapshot) and the paired storage bracket
    /// the mutations ride.
    /// </summary>
    internal Task<DatabaseResult> ExecuteAsync(SqlQueryRequest request, SqlStatementContext statement, CancellationToken cancellationToken = default,
        SqlDatabaseSession? session = null, SqlPlanCache? cache = null)
    {
        ArgumentNullException.ThrowIfNull(request);
        cancellationToken.ThrowIfCancellationRequested();

        var parameters = NormalizeParameters(request.Parameters);
        _definitions.EnsureDefinitions(cancellationToken);
        var copy = request.Statement.SqlExpression as SqlCopyToExpression;
        System.IO.Stream? destination = null;
        if (copy is not null)
        {
            destination = session?.CopyDestination(request)
                ?? throw new SqlExecutionException("CS05096", ErrorMessages.CopyStreamRequired);
            if (copy.Query is null) { return ExecuteCopyAsync(copy, statement, destination, cancellationToken); }
        }
        var definitions = session?.CurrentTransaction?.ReplacementDefinitions ?? _definitions;
        if (request.Statement.SqlExpression is SqlQueryBodyExpression or SqlInsertExpression or SqlUpdateExpression or SqlDeleteExpression or SqlMergeExpression or SqlCopyToExpression)
        { definitions = definitions.ForStatement(); }
        var functions = definitions.CaptureFunctions(out var valueSpillMode);
        BeforePlan?.Invoke(request);
        SqlPlanCache.Key key = default;
        SqlPlanCache.Binding? binding = null;
        if (cache is not null && request.Statement.SqlExpression is SqlSelectExpression select &&
            cache.TryKey(select, parameters, _catalog, functions, statement, out key))
        {
            if (cache.Find(key, _catalog) is { } entry && _catalog.BindingGeneration == key.Generation)
            {
                cancellationToken.ThrowIfCancellationRequested();
                if (entry.Plan is { } template)
                {
                    var reader = new SqlPlanExecutor(_storage, _catalog, _indexManager, definitions, valueSpillMode);
                    if ((template is not SqlSearchedJoinPlan searched || reader.MatchesStatistics(searched, entry.Probes!, statement, cancellationToken)) &&
                        _catalog.BindingGeneration == key.Generation)
                    {
                        var ready = key.Parameters.Length == 0 ? template : SqlPlanCache.BindProjection(template, parameters);
                        AfterPlan?.Invoke(request, ready);
                        statement.Metrics.IsPlanned = true;
                        return ExecutePlanAsync(reader, ready, select, statement, session, cancellationToken, cache, key, hit: true);
                    }
                }
                else { binding = entry.Source; }
            }
        }
        else { cache = null; }
        var planner = new SqlPlanner(_catalog, parameters, functions, cancellationToken, statement);
        SqlPlan plan;
        SqlProjection[]? copyCasts = null;
        bool hit = false;
        try
        {
            using var jsonPlanning = SqlJsonPathExecution.BeginPlanning(statement.Metrics, _definitions.StatementMemoryBudget, cancellationToken);
            if (binding is not null && planner.TryBindCached((SqlSelectExpression)request.Statement.SqlExpression,
                binding, key.Generation, definitions.ExpressionNestingLimit) is { } specialized)
            {
                plan = specialized;
                hit = true;
            }
            else
            {
                if (binding is not null) { planner = new SqlPlanner(_catalog, parameters, functions, cancellationToken, statement); }
                plan = planner.Plan(request.Statement.SqlExpression, statement.Snapshot, out copyCasts, definitions.ExpressionNestingLimit, definitions);
            }
        }
        catch (SqlUnsupportedQueryException exception) when (copy is null)
        {
            return Task.FromResult<DatabaseResult>(new SqlQueryResult(DatabaseResultStatus.Error, affectedCount: 0,
                [.. exception.Diagnostics]));
        }

        AfterPlan?.Invoke(request, plan);
        statement.Metrics.IsPlanned = true;
        var executor = new SqlPlanExecutor(_storage, _catalog, _indexManager, definitions, valueSpillMode, planner.UsesSqlFunctions && definitions.HasQueryFunctions);
        return copyCasts is null
            ? ExecutePlanAsync(executor, plan, request.Statement.SqlExpression, statement, session, cancellationToken, cache, key, hit)
            : ExecuteCopyQueryAsync(executor, plan, copy!, copyCasts, destination!, statement, session!, cancellationToken);
    }

    private Task<DatabaseResult> ExecutePlanAsync(SqlPlanExecutor executor, SqlPlan plan, SqlQueryExpression expression,
        SqlStatementContext statement, SqlDatabaseSession? session, CancellationToken cancellationToken,
        SqlPlanCache? cache = null, in SqlPlanCache.Key key = default, bool hit = false)
    {
        var bound = plan;
        var sequenceUsage = plan.SequenceUsage;
        if (plan is SqlSequenceScopePlan sequenceScope) { plan = sequenceScope.Input; }
        if (hit && plan is SqlSearchedJoinPlan) { statement.Metrics.MeasureSelectReads(); }
        else
        {
            using var planning = SqlJsonPathExecution.BeginPlanning(statement.Metrics, _definitions.StatementMemoryBudget, cancellationToken);
            plan = executor.Cost(plan, statement, cancellationToken, session?.ForceHeapForCoveredReads == true);
        }
        if (cache is not null)
        {
            if (!hit) { cache.Publish(key, _catalog, (SqlSelectExpression)expression, bound, plan); }
            cache.Planned?.Invoke(plan, hit);
        }
        return sequenceUsage is not null ? ExecuteSequencesAsync(executor, plan, statement, session, cancellationToken, sequenceUsage, expression.CommandType is not (SqlQueryCommandType.Create or SqlQueryCommandType.Alter or SqlQueryCommandType.Drop or SqlQueryCommandType.Truncate), expression.Location)
            : executor.ExecuteRootAsync(plan, statement, cancellationToken, session, expression.Location);
    }

    internal async Task<DatabaseResult> ExecuteSequencesAsync(SqlPlanExecutor executor, SqlPlan plan, SqlStatementContext statement,
        SqlDatabaseSession? session, CancellationToken cancellationToken, SqlSequenceUsage? usage = null, bool waitForAdmission = true, Location? rootLocation = null)
    {
        using var sequences = await SqlSequenceExecution.OpenAsync(_catalog, statement, session?.SequenceState ?? new SqlSequenceSessionState(), cancellationToken, usage ?? plan.SequenceUsage, waitForAdmission && statement.ProvisioningSchema is null).ConfigureAwait(false);
        sequences.Enter();
        return await executor.ExecuteRootAsync(plan, statement, cancellationToken, session, rootLocation).ConfigureAwait(false);
    }

    private sealed class DebugView
    {
        public DebugView(global::Assimalign.Cohesion.Database.Sql.Internal.SqlQueryExecutor value)
        {
            _ = value;
        }
    }
}

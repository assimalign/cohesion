using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;

using Assimalign.Cohesion.Database.Execution;
using Assimalign.Cohesion.Database.Language;
using Assimalign.Cohesion.Database.Types;

namespace Assimalign.Cohesion.Database.Sql.Internal;

internal sealed partial class SqlPlanExecutor
{
    // The scalar ABI is synchronous. A query invocation runs an isolated scalar subplan
    // with the original statement's MVCC snapshot, transaction instant, metrics and token.
    // The async flow, including nested callbacks, retains only its own statement.
    private static readonly AsyncLocal<FunctionExecution?> _functionExecution = new();

    private sealed record FunctionExecution(SqlPlanExecutor Owner, SqlStatementContext Statement,
        SqlPlanner.ViewImage Image, Dictionary<(SqlFunctionQuery, Collation), SqlSubqueryBinding> Queries);

    private async Task<DatabaseResult> ExecuteFunctionStatementAsync(SqlPlan plan, SqlStatementContext statement,
        CancellationToken token, SqlDatabaseSession? owner, Location? location)
    {
        var previous = _functionExecution.Value;
        // Read the catalog first. If publication intervened, the bindings now have their
        // own image. A transaction's BEGIN image serves only its system relations.
        var current = _catalog.CaptureSnapshot();
        var basis = _definitions.RetiredImage ?? current;
        statement.Metrics.CatalogSnapshot ??= basis;
        var tables = _catalog.CaptureTruncateReadSnapshot(statement.Snapshot, basis)!;
        var image = new SqlPlanner.ViewImage(tables, new SqlBindingEntry<SqlFunctionEnvironment>(_definitions.Functions));
        _functionExecution.Value = new FunctionExecution(this, statement, image, new());
        try
        {
            _expressionFlags = (byte)(_expressionFlags & ~functionStatement);
            return await ExecuteRootAsync(plan, statement, token, owner, location).ConfigureAwait(false);
        }
        finally { _functionExecution.Value = previous; }
    }

    internal static object? InvokeFunctionQuery(SqlFunctionQuery query, object?[] arguments, Collation collation,
        CancellationToken token)
    {
        var execution = _functionExecution.Value ?? throw SqlDefinitionBinder.Refuse(ErrorMessages.FunctionQueryContext);
        var owner = execution.Owner;
        if (!execution.Queries.TryGetValue((query, collation), out var binding))
        {
            binding = SqlPlanner.PlanFunctionQuery(owner._catalog, execution.Image, query, collation, new SqlPlanner.ViewBinding(), token);
            execution.Queries.Add((query, collation), binding);
        }
        var frame = new SqlSubqueryValues(scope: binding.ScopeId);
        frame.BeginRow(arguments);
        var child = owner.CreateQueryChild();
        child._subqueryValues = frame;
        child.ContainsLike = true;
        child._metrics = execution.Statement.Metrics;
        // MaterializeSubqueryAsync owns the cursors, scalar cardinality check and
        // memory reservations. Do not allow cleanup to outlive this invocation.
        try
        {
            var values = child.MaterializeSubqueryAsync(binding, execution.Statement, token).GetAwaiter().GetResult();
            return query.ArrayResult is { } cast ? SqlCastConverter.Convert(values[0], cast, token) : values[0];
        }
        finally
        {
            if (child._materializedRelations is { } relations) { child.ReleaseRelations(relations); }
            frame.ReleaseMemory();
        }
    }
}

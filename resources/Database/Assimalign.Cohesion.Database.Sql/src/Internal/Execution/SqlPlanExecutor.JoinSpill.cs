using System;
using System.Linq;

using Assimalign.Cohesion.Database.Language;
using Assimalign.Cohesion.Database.Storage;

namespace Assimalign.Cohesion.Database.Sql.Internal;

internal sealed partial class SqlPlanExecutor
{
    private bool CanSpillJoinRows(SqlJoinPlan plan, SqlDatabaseSession? owner, SqlExecutionException error)
        => error.Diagnostics[0].Code == SqlExecutionException.StatementMemoryBudgetCode
            && CanSpillJoinRows(plan, owner);

    private bool CanSpillJoinRows(SqlJoinPlan plan, SqlDatabaseSession? owner)
    {
        if (owner?.Database.Engine.TempSpace is null || !CanPipelineSelectRetention() || plan.IsDistinct) { return false; }
        for (int i = 0; i < plan.Bindings.Count; i++)
        { if (plan.Bindings[i].Source.Derived is { IsCorrelated: true }) { return false; } }
        for (int i = 0; i < plan.Steps.Count; i++)
        { if (plan.Steps[i].Hash is not { InnerExpressions: null, OuterExpressions: null }) { return false; } }
        return true;
    }

    private bool CanSpillJoinBuild(SqlJoinPlan plan, SqlHashJoinPath? keys,
        SqlDatabaseSession? owner, SqlExecutionException error)
        => keys is { InnerExpressions: null, OuterExpressions: null }
            && error.Diagnostics[0].Code == SqlExecutionException.StatementMemoryBudgetCode && CanSpillMixedJoinBuild(plan, owner);

    private static bool IsJoinTempCleanupFailure(Exception failure)
        => failure is AggregateException aggregate && aggregate.Flatten().InnerExceptions.All(error => error is StorageTempException);

    private static SqlExecutionException CloseJoinFailure(SqlStatementMetrics metrics, SqlExecutionException failure,
        bool statementRoot, Location? location)
    {
        if (statementRoot) { CloseJoinTemp(metrics, failure, location); }
        return failure;
    }

    private static void CloseJoinTemp(SqlStatementMetrics metrics, object? outcome, Location? location)
    {
        SqlMembershipVector.CloseStatement(metrics);
        if (SqlHashSpillMetrics.DetachJoinTemp(metrics) is not { } statement) { return; }
        SqlHashSpillMetrics.RefreshJoin(metrics, statement);
        var recorded = SqlHashSpillMetrics.For(metrics)!.JoinCleanupFailure;
        if (outcome is Exception initiating)
        {
            _ = DisposeHashTemp(statement, initiating);
            if (recorded is not null) { initiating.Data[nameof(SqlHashJoinSpill)] = recorded; }
            return;
        }
        if (recorded is not null)
        {
            var failure = recorded is SqlExecutionException sql ? sql
                : recorded is AggregateException aggregate ? SqlSpilledResultSet.TranslateCleanup(aggregate, location)
                : SqlSpilledResultSet.Translate((StorageTempException)recorded, location);
            if (outcome is SqlSpilledResultSet undelivered) { undelivered.DisposeAfterFailure(failure); }
            _ = DisposeHashTemp(statement, failure);
            throw failure.At(location);
        }
        if (outcome is SqlSpilledResultSet delivered && delivered.AdoptStatement(statement)) { return; }
        var cleanup = DisposeHashTemp(statement, null);
        if (cleanup is SqlExecutionException located) { throw located.At(location); }
        if (cleanup is not null) { throw cleanup; }
    }
}

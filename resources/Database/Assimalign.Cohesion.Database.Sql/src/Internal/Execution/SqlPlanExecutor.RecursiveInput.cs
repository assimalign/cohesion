using System.Collections.Generic;
using System.Runtime.CompilerServices;
using System.Threading;
using System.Threading.Tasks;

using Assimalign.Cohesion.Database.Execution;
using Assimalign.Cohesion.Database.Types;

namespace Assimalign.Cohesion.Database.Sql.Internal;

internal sealed partial class SqlPlanExecutor
{
    // A recursive SELECT materializes its output for its immediate consumer. Keep
    // that consumer's mode through suspension; nested groups and sets temporarily
    // take their own input so only the window itself receives a window spool.
    private const byte recursiveWindowInput = 8;
    private const byte excludedWindowInput = 16;
    private const byte recursiveConsumerMask = recursiveWindowInput | excludedWindowInput;
    private byte RecursiveConsumer
    {
        get => (byte)(_expressionFlags & recursiveConsumerMask);
        set => _expressionFlags = (byte)((_expressionFlags & ~recursiveConsumerMask) | value);
    }

    private Task<DatabaseResult> ExecuteRecursiveBlockingAsync(SqlPlan plan, SqlStatementContext statement, CancellationToken token)
    {
        byte previous = RecursiveConsumer;
        SqlDatabaseSession? owner = null;
        if (plan is SqlWindowAggregatePlan window && CanSpillRecursive(statement) && CanSpillWindow(window))
        { owner = statement.ExecutionSession; }
        RecursiveConsumer = plan is not SqlWindowAggregatePlan ? (byte)0 : owner is null ? excludedWindowInput : recursiveWindowInput;
        try
        {
            var result = plan switch
            {
                SqlWindowAggregatePlan stage => ExecuteWindowAggregateAsync(stage, statement, token, owner),
                SqlGroupPlan group => ExecuteGroupAsync(group, statement, token),
                _ => ExecuteSetOperationAsync((SqlSetOperationPlan)plan, statement, token),
            };
            if (!result.IsCompleted) { return CompleteRecursiveBlockingAsync(result, previous); }
            RecursiveConsumer = previous;
            return result;
        }
        catch { RecursiveConsumer = previous; throw; }
    }

    private async Task<DatabaseResult> CompleteRecursiveBlockingAsync(Task<DatabaseResult> result, byte previousConsumer)
    {
        try { return await result.ConfigureAwait(false); }
        finally { RecursiveConsumer = previousConsumer; }
    }
    // Used only while a blocking aggregate consumes its child inside the statement.
    // Final SELECT/DML results still complete before statement resources unwind.
    private async Task<DatabaseResult> RecursiveGroupInputAsync(SqlGroupPlan group, SqlStatementContext statement, CancellationToken cancellationToken)
    {
        // These native accumulators contain only a count and a numeric sum. Other
        // accumulators can retain arbitrary values or application-owned state, so
        // keep their existing completed input and account for its actual lifetime.
        bool streaming = true;
        foreach (var aggregate in group.Aggregates)
        {
            if (aggregate.Function is not (SqlCountFunction or SqlSumFunction)) { streaming = false; break; }
        }
        if (streaming)
        {
            return new RecursiveInputResultSet(((SqlRelationPlan)StatementInput(group.Input)).OutputProjections,
                ReadRecursiveQueryAsync(group.Input, _subqueryValues, statement, cancellationToken));
        }
        statement.Metrics.BeginInternalResult();
        DatabaseResultSet result;
        try { result = (DatabaseResultSet)await ExecuteAsync(group.Input, statement, cancellationToken).ConfigureAwait(false); }
        finally { statement.Metrics.EndInternalResult(); }
        if (result is SqlSpilledResultSet) { return result; }
        var input = (SqlMaterializedResultSet)result;
        var memory = RecursiveScratch!;
        long reserved = 0;
        int retained = 0;
        try
        {
            memory.Reserve(input.RowBufferBytes);
            reserved = input.RowBufferBytes;
            for (; retained < input.Rows.Count; retained++) { memory.Retain(input.Rows[retained]); }
            return input;
        }
        catch (SqlExecutionException failure) when (SqlWindowInputSpool.IsMemoryRefusal(failure) && CanSpillRecursive(statement))
        {
            // The completed rows of the input can also be read from a file, as they are when
            // the input itself found no room for them.
            SqlOperatorSpillRefusal.Record(statement.Metrics, failure);
            for (int index = 0; index < retained; index++) { memory.ReleaseRow(input.Rows[index]); }
            memory.Release(reserved);
            reserved = 0;
            return SqlOutputSpool.SpillMaterialized(input, statement.Metrics, _definitions.StatementMemoryBudget,
                statement.ExecutionSession!, ref reserved, cancellationToken);
        }
    }

    [System.Diagnostics.DebuggerDisplay("RecursiveInputResultSet")]
    [System.Diagnostics.DebuggerTypeProxy(typeof(DebugView))]
    private sealed class RecursiveInputResultSet : DatabaseResultSet
    {
        private readonly IAsyncEnumerable<object?[]> _rows;
        internal RecursiveInputResultSet(IReadOnlyList<SqlProjection> projections, IAsyncEnumerable<object?[]> rows)
        {
            var columns = new DatabaseColumn[projections.Count];
            for (int index = 0; index < columns.Length; index++)
            {
                var projection = projections[index];
                columns[index] = new DatabaseColumn
                {
                    Name = projection.Name, Ordinal = index, Type = projection.Type,
                    ElementType = projection.ElementType, MaxLength = projection.MaxLength, IsNullable = projection.IsNullable,
                };
            }
            Columns = columns; _rows = rows;
        }
        public override DatabaseResultStatus Status => DatabaseResultStatus.Success;
        public override long AffectedCount => -1;
        public override IReadOnlyList<Diagnostic> Diagnostics => [];
        public override IReadOnlyList<DatabaseColumn> Columns { get; }
        public override async IAsyncEnumerable<DatabaseRow> GetRowsAsync([EnumeratorCancellation] CancellationToken cancellationToken = default)
        {
            await foreach (var row in _rows.WithCancellation(cancellationToken).ConfigureAwait(false))
            { yield return new SqlMaterializedRow(row); }
        }
        public override ValueTask DisposeAsync() => default;
        private sealed class DebugView { public DebugView(RecursiveInputResultSet value) { _ = value; } }
    }
}

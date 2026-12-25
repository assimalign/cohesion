using System;
using System.Collections.Generic;
using System.Linq;
using System.Runtime.CompilerServices;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;

using Assimalign.Cohesion.Database.Documents.Language;
using Assimalign.Cohesion.Database.Execution;
using Assimalign.Cohesion.Database.Types;

namespace Assimalign.Cohesion.Database.Documents.Internal;

internal static partial class DocumentPlanExecutor
{
    private static async ValueTask<DatabaseResult> ExecuteSetOperationAsync(DocumentDatabase database, DocumentOperation operation,
        DocumentSetOperationPlan plan, IReadOnlyDictionary<string, object?>? parameters, CancellationToken cancellationToken,
        DocumentNestedExecutionContext? context = null)
    {
        using var owned = context is null ? new DocumentNestedExecutionContext(database, operation,
            new Dictionary<OqlSubqueryExpression, DocumentNestedQueryPlan>(), parameters, cancellationToken) : null;
        var nested = context ?? owned!;
        var memory = operation.GetStatementMemory(cancellationToken);
        using var outputMemory = memory.Reserve();
        var output = new List<object?[]>();
        await foreach (var row in StreamSetRowsAsync(database, operation, plan, parameters, nested, false, cancellationToken).ConfigureAwait(false))
        {
            nested.ConsumeWork(cancellationToken);
            outputMemory.Charge(192L + row.Cells.Length * 32L);
            var cells = new object?[row.Cells.Length];
            for (int index = 0; index < cells.Length; index++)
            {
                outputMemory.Retain(row.Cells[index]);
                cells[index] = row.Cells[index] is JsonElement json ? json.Clone() : row.Cells[index];
            }
            output.Add(cells);
        }
        var columns = new DatabaseColumn[plan.Columns.Count];
        for (int index = 0; index < columns.Length; index++)
        {
            var type = SettleColumn(output, index, plan.Columns[index].Type, cancellationToken);
            columns[index] = new DatabaseColumn { Name = plan.Columns[index].Name, Ordinal = index, Type = type };
        }
        var result = new DocumentQueryResult(columns, output, plan.Shape != DocumentSetResultShape.Columns,
            memory: memory, retainedBytes: outputMemory.Bytes);
        outputMemory.Detach();
        return result;
    }

    private static async IAsyncEnumerable<SetRow> StreamSetRowsAsync(DocumentDatabase database, DocumentOperation operation,
        DocumentSetOperationPlan plan, IReadOnlyDictionary<string, object?>? parameters, DocumentNestedExecutionContext nested,
        bool needsValue, [EnumeratorCancellation] CancellationToken cancellationToken)
    {
        if (plan.Limit == 0) { yield break; }
        bool needsInputValue = needsValue || plan.Query.Operation != OqlSetOperation.Union || !plan.Query.IsAll || plan.Query.OrderBy.Count > 0 || plan.Shape == DocumentSetResultShape.Document;
        var memory = operation.GetStatementMemory(cancellationToken);
        using var distinctMemory = memory.Reserve();
        SortedSet<JsonElement>? seen = null;
        if (!plan.Query.IsAll)
        {
            distinctMemory.Charge(128);
            seen = new SortedSet<JsonElement>(Comparer<JsonElement>.Create((left, right) =>
            {
                nested.ConsumeWork(cancellationToken);
                return DocumentExpressionEvaluator.Compare(left, right, cancellationToken);
            }));
        }
        using var rightMemory = memory.Reserve();
        SortedDictionary<JsonElement, StrongBox<long>>? rightCounts = null;
        if (plan.Query.Operation != OqlSetOperation.Union)
        {
            rightMemory.Charge(128);
            rightCounts = new SortedDictionary<JsonElement, StrongBox<long>>(Comparer<JsonElement>.Create((left, right) =>
            {
                nested.ConsumeWork(cancellationToken);
                return DocumentExpressionEvaluator.Compare(left, right, cancellationToken);
            }));
            await foreach (var row in StreamQueryRowsAsync(database, operation, plan.Right, parameters, nested, true, cancellationToken).ConfigureAwait(false))
            {
                nested.ConsumeWork(cancellationToken);
                if (rightCounts.TryGetValue(row.Value, out var count))
                { if (plan.Query.IsAll) { count.Value = checked(count.Value + 1); } }
                else
                {
                    // Own only one equality key per distinct right value; occurrences are counters.
                    rightMemory.Charge(192L + memory.ValueBytes(row.Value));
                    rightCounts.Add(row.Value.Clone(), new StrongBox<long>(1));
                }
            }
        }
        if (plan.Query.OrderBy.Count == 0)
        {
            long accepted = 0;
            await foreach (var row in InputAsync().ConfigureAwait(false))
            {
                if (!Accept(row) || accepted++ < plan.Offset) { continue; }
                yield return Shape(row);
                if (plan.Limit is long limit && accepted - plan.Offset >= limit) { yield break; }
            }
            yield break;
        }
        using var retained = memory.Reserve();
        var page = new DocumentOrderedRows<(SetRow Row, long RetainedBytes)>(plan.Query.OrderBy,
            RowsNeeded(plan.Offset, plan.Limit), () => nested.ConsumeWork(cancellationToken));
        // ORDER BY binds only the result row. Async evaluation still shares statement work,
        // but the evaluator must not capture an enclosing query's bindings.
        var evaluator = new DocumentExpressionEvaluator(null, parameters, cancellationToken,
            transactionStart: operation.TransactionStart, functions: database.Engine.Functions,
            databaseName: database.Name, operation: operation);
        await foreach (var row in InputAsync().ConfigureAwait(false))
        {
            if (!Accept(row)) { continue; }
            var keys = new object?[plan.Query.OrderBy.Count];
            long scratch = memory.Bytes - nested.RetainedBytes;
            try
            {
                for (int index = 0; index < keys.Length; index++)
                { keys[index] = await evaluator.EvaluateAsync(plan.Query.OrderBy[index].Expression, new DocumentEvaluationContext(row.Value), null, nested).ConfigureAwait(false); }
            }
            finally { memory.Release(memory.Bytes - nested.RetainedBytes - scratch); }
            if (!page.Admits(keys)) { continue; }
            if (page.TryRemoveLast(out var last)) { retained.Rewind(retained.Bytes - last.RetainedBytes); }
            long before = retained.Bytes;
            retained.Charge(256L + row.Cells.Length * 32L + keys.Length * 16L);
            retained.Retain(row.Value);
            var cells = new object?[row.Cells.Length];
            for (int index = 0; index < cells.Length; index++)
            {
                retained.Retain(row.Cells[index]);
                cells[index] = row.Cells[index] is JsonElement json ? json.Clone() : row.Cells[index];
            }
            for (int index = 0; index < keys.Length; index++)
            {
                retained.Retain(keys[index]);
                if (keys[index] is JsonElement json) { keys[index] = json.Clone(); }
            }
            page.Add((new SetRow(row.Value.Clone(), cells), retained.Bytes - before), keys);
        }
        var sorted = page.ToOrderedList();
        for (int index = (int)Math.Min(plan.Offset, sorted.Count); index < sorted.Count; index++)
        {
            cancellationToken.ThrowIfCancellationRequested();
            yield return Shape(sorted[index].Row);
        }

        bool Accept(SetRow row)
        {
            nested.ConsumeWork(cancellationToken);
            if (rightCounts is not null)
            {
                bool present = rightCounts.TryGetValue(row.Value, out var count) && count.Value > 0;
                if (present && plan.Query.IsAll) { count!.Value--; }
                if (present != (plan.Query.Operation == OqlSetOperation.Intersect)) { return false; }
            }
            if (seen is null) { return true; }
            if (!seen.Add(row.Value)) { return false; }
            distinctMemory.Charge(160L + memory.ValueBytes(row.Value));
            return true;
        }
        SetRow Shape(SetRow row) => plan.Shape == DocumentSetResultShape.Document ? new SetRow(row.Value, [row.Value]) : row;
        async IAsyncEnumerable<SetRow> InputAsync()
        {
            await foreach (var row in StreamQueryRowsAsync(database, operation, plan.Left, parameters, nested, needsInputValue, cancellationToken).ConfigureAwait(false))
            { yield return row; }
            if (plan.Query.Operation == OqlSetOperation.Union)
            {
                await foreach (var row in StreamQueryRowsAsync(database, operation, plan.Right, parameters, nested, needsInputValue, cancellationToken).ConfigureAwait(false))
                { yield return row; }
            }
        }
    }

    private static async IAsyncEnumerable<SetRow> StreamQueryRowsAsync(DocumentDatabase database, DocumentOperation operation,
        DocumentStatementPlan plan, IReadOnlyDictionary<string, object?>? parameters, DocumentNestedExecutionContext nested,
        bool needsValue, [EnumeratorCancellation] CancellationToken cancellationToken)
    {
        RuntimeHelpers.EnsureSufficientExecutionStack();
        if (plan is DocumentSetOperationPlan compound)
        {
            await foreach (var row in StreamSetRowsAsync(database, operation, compound, parameters, nested, needsValue, cancellationToken).ConfigureAwait(false))
            { yield return row; }
            yield break;
        }
        var logical = SourceLogical(plan);
        if (logical.Limit == 0) { yield break; }
        // Each top-level operand follows standalone SELECT: only its own subqueries,
        // expression sources or key bindings opt it into expression work accounting.
        // Correlated evaluations also need the current outer bindings, as nested SELECT does.
        var operandContext = nested.Bindings is not null || DocumentPlanner.HasSubquery(logical.Query, cancellationToken) ||
            plan is DocumentFieldSamplePlan ? nested : null;
        var evaluator = SourceEvaluator(database, operation, logical, parameters, cancellationToken, operandContext);
        if (!Streams(logical))
        {
            // Blocking stages belong to the operand's own semantics, not UNION ALL.
            await using var result = (DatabaseResultSet)await ExecuteSelectAsync(database, operation, plan, parameters, cancellationToken, operandContext).ConfigureAwait(false);
            await foreach (var row in result.GetRowsAsync(cancellationToken).ConfigureAwait(false))
            {
                using var active = evaluator.Memory.Reserve();
                active.Charge(384L + result.Columns.Count * 32L);
                var cells = new object?[result.Columns.Count];
                for (int index = 0; index < cells.Length; index++)
                { cells[index] = row.IsMissing(index) ? DocumentMissing.Instance : row.GetValue(index); active.Retain(cells[index]); }
                var value = needsValue ? SourceObject(logical, cells) : default;
                if (needsValue) { active.Retain(value); }
                yield return new SetRow(value, cells);
            }
            yield break;
        }
        await foreach (var row in SourcePageAsync(database, operation, plan, evaluator, parameters, operandContext, cancellationToken).ConfigureAwait(false))
        {
            using var active = evaluator.Memory.Reserve();
            var cells = await SourceProjectionAsync(logical, row, evaluator, operandContext, active).ConfigureAwait(false);
            active.Charge(384L + cells.Sum(cell => 64L + 3L * evaluator.Memory.ValueBytes(cell)));
            yield return new SetRow(needsValue ? SourceObject(logical, cells) : default, cells);
        }
    }

    private sealed record SetRow(JsonElement Value, object?[] Cells);
}

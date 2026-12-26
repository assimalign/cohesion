using System.Collections.Generic;
using System.Runtime.CompilerServices;
using System.Threading;
using System.Threading.Tasks;

using Assimalign.Cohesion.Database.Execution;

namespace Assimalign.Cohesion.Database.Documents.Internal;

internal static partial class DocumentPlanExecutor
{
    // Reads the rows of a select one after the other and keeps only what its result can still contain.
    private static async ValueTask<DatabaseResult> ExecuteSelectAsync(DocumentDatabase database, DocumentOperation operation,
        DocumentStatementPlan plan, IReadOnlyDictionary<string, object?>? parameters, CancellationToken cancellationToken,
        DocumentNestedExecutionContext? nested = null, string? writeVerb = null)
    {
        // Planning has validated every expression. An empty page never opens its input.
        if (SourceLogical(plan).Limit == 0) { return CreateResult(SourceLogical(plan), [], cancellationToken); }
        if (plan is DocumentPlan { Access: DocumentDeferredPath deferred } waiting)
        { plan = await nested!.ChooseAccessAsync(waiting, deferred, cancellationToken).ConfigureAwait(false); }
        var logical = SourceLogical(plan);
        var query = logical.Query;
        var evaluator = SourceEvaluator(database, operation, logical, parameters, cancellationToken, nested, writeVerb);
        if (plan is DocumentPlan { Access: DocumentOrderingPath { Consumed: { } consumed } } ordered)
        {
            using var page = new SelectedRows(logical, evaluator, nested, isOrdered: true, keepsRows: false, ordersById: false, cancellationToken);
            if (await TryReadOrderedAsync(database, operation, ordered, consumed, evaluator, nested, page, cancellationToken).ConfigureAwait(false))
            { return await page.CompleteAsync().ConfigureAwait(false); }
        }

        bool keepsRows = logical.IsGrouped || DocumentPlanner.HasWindows(query);
        using var rows = new SelectedRows(logical, evaluator, nested, DeliversOrder(plan, logical), keepsRows,
            ordersById: plan is DocumentPlan { Access: DocumentVectorPath }, cancellationToken);
        if (plan is DocumentPlan { Access: DocumentSpatialNearestPath or DocumentVectorPath } nearest)
        {
            if (await TryNearestPageAsync(database, operation, nearest, evaluator, nested, rows, cancellationToken).ConfigureAwait(false))
            { return await rows.CompleteAsync().ConfigureAwait(false); }
            plan = nearest with { Access = DocumentPlanner.WithoutOrder(nearest.Access) };
        }
        if (DocumentPlanner.HasWindows(query))
        { return await CompleteWindowsAsync(database, operation, plan, evaluator, parameters, nested!, rows, cancellationToken).ConfigureAwait(false); }
        if (logical.IsGrouped)
        { return await CompleteGroupsAsync(database, operation, plan, evaluator, parameters, nested, rows, cancellationToken).ConfigureAwait(false); }
        await foreach (var row in SourceMatchesAsync(database, operation, plan, evaluator, parameters, nested, rows.KeepsSources, cancellationToken).ConfigureAwait(false))
        {
            await rows.AddAsync(row).ConfigureAwait(false);
            if (rows.IsComplete) { break; }
        }
        return await rows.CompleteAsync().ConfigureAwait(false);
    }

    // Adds the documents that a nearest search or the vector graph finds. False when they do not fill the
    // page, and when the search fails: it needs more than the statement has left, or it tests the condition
    // on a document for which that is an error. The rows are read without the distance then, which decides
    // about the error, and the work of the attempt does not count.
    private static async ValueTask<bool> TryNearestPageAsync(DocumentDatabase database, DocumentOperation operation,
        DocumentPlan plan, DocumentExpressionEvaluator evaluator, DocumentNestedExecutionContext? nested, SelectedRows rows,
        CancellationToken cancellationToken)
    {
        long work = nested?.Work ?? 0;
        int restarts = evaluator.Memory.WindowRestartVisits;
        try
        {
            if (await (plan.Access is DocumentVectorPath vector
                ? TryVectorPageAsync(database, operation, plan, vector, evaluator, nested, rows, cancellationToken)
                : TrySpatialPageAsync(database, operation, plan, (DocumentSpatialNearestPath)plan.Access, evaluator, nested, rows, cancellationToken)).ConfigureAwait(false))
            { return true; }
        }
        catch (DocumentPlanningException)
        {
            // The search only saves time.
        }
        rows.Clear();
        evaluator.Memory.WindowRestartVisits = restarts;
        if (nested is not null) { nested.Work = work; }
        return false;
    }

    // Documents arrive in the order of their ids, and a ranked search delivers its own order.
    private static bool DeliversOrder(DocumentStatementPlan plan, DocumentLogicalPlan logical)
        => logical.Query.OrderBy.Count == 0 || logical.OrdersByIdentity ||
            plan is DocumentPlan { Access: DocumentSearchPath { RankOrdered: true } };

    // A group is complete when the last row has arrived. A page can project groups after that, so they are
    // paid for until the result is complete.
    private static async ValueTask<DatabaseResult> CompleteGroupsAsync(DocumentDatabase database, DocumentOperation operation,
        DocumentStatementPlan plan, DocumentExpressionEvaluator evaluator, IReadOnlyDictionary<string, object?>? parameters,
        DocumentNestedExecutionContext? nested, SelectedRows rows, CancellationToken cancellationToken)
    {
        using var retained = evaluator.Memory.Reserve();
        var groups = await ReadGroupsAsync(database, operation, plan, evaluator, parameters, nested, retained, cancellationToken).ConfigureAwait(false);
        await foreach (var row in GroupsAsync(SourceLogical(plan), groups, evaluator, nested, retained, rows.KeepsSources, cancellationToken).ConfigureAwait(false))
        {
            await rows.AddAsync(row.Document, row.Group).ConfigureAwait(false);
            if (rows.IsComplete) { break; }
        }
        return await rows.CompleteAsync().ConfigureAwait(false);
    }

    // Windows read a row more than once, so the rows, or the groups, are kept until the statement ends.
    private static async ValueTask<DatabaseResult> CompleteWindowsAsync(DocumentDatabase database, DocumentOperation operation,
        DocumentStatementPlan plan, DocumentExpressionEvaluator evaluator, IReadOnlyDictionary<string, object?>? parameters,
        DocumentNestedExecutionContext nested, SelectedRows rows, CancellationToken cancellationToken)
    {
        var logical = SourceLogical(plan);
        using var retained = evaluator.Memory.Reserve();
        using var staging = evaluator.Memory.Reserve();
        var staged = new List<StagedRow>();
        if (logical.IsGrouped)
        {
            var groups = await ReadGroupsAsync(database, operation, plan, evaluator, parameters, nested, retained, cancellationToken).ConfigureAwait(false);
            await foreach (var row in GroupsAsync(logical, groups, evaluator, nested, retained, keepsGroups: true, cancellationToken).ConfigureAwait(false))
            {
                staging.Charge(192);
                staged.Add(row);
            }
        }
        else
        {
            foreach (var row in await KeepRowsAsync(database, operation, plan, evaluator, parameters, nested, retained, cancellationToken).ConfigureAwait(false))
            {
                cancellationToken.ThrowIfCancellationRequested();
                staging.Charge(192);
                staged.Add(new StagedRow(row, null));
            }
        }
        await ApplyWindowsAsync(logical.Query, staged, evaluator, nested, staging, cancellationToken).ConfigureAwait(false);
        foreach (var row in staged)
        {
            await rows.AddAsync(row.Document, row.Group).ConfigureAwait(false);
            if (rows.IsComplete) { break; }
        }
        return await rows.CompleteAsync().ConfigureAwait(false);
    }

    // A method of its own, and not inlined: the frame of its caller would hold the reader until the
    // statement ends, and with it the whole array of a source expression.
    [MethodImpl(MethodImplOptions.NoInlining)]
    private static async ValueTask<List<DocumentEvaluationContext>> KeepRowsAsync(DocumentDatabase database, DocumentOperation operation,
        DocumentStatementPlan plan, DocumentExpressionEvaluator evaluator, IReadOnlyDictionary<string, object?>? parameters,
        DocumentNestedExecutionContext? nested, DocumentAggregateMemory.Reservation retained, CancellationToken cancellationToken)
    {
        var query = SourceLogical(plan).Query;
        var matches = new List<DocumentEvaluationContext>();
        DocumentEvaluationContext borrowed = default;
        await foreach (var row in SourceMatchesAsync(database, operation, plan, evaluator, parameters, nested, keepsRows: true, cancellationToken).ConfigureAwait(false))
        {
            matches.Add(KeepRow(query, row, evaluator, nested, retained, matches.Count == 0 ? null : matches[^1], borrowed));
            borrowed = row;
        }
        return matches;
    }
}

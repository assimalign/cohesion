using System;
using System.Collections.Generic;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;

using Assimalign.Cohesion.Database.Documents.Language;
using Assimalign.Cohesion.Database.Documents.Protocol;
using Assimalign.Cohesion.Database.Execution;

namespace Assimalign.Cohesion.Database.Documents.Internal;

// Statement-local cache owner. Uncached arrays belong to the evaluating expression;
// consumers clone and charge retained values before releasing expression scratch.
[System.Diagnostics.DebuggerDisplay("DocumentNestedExecutionContext")]
[System.Diagnostics.DebuggerTypeProxy(typeof(DocumentNestedExecutionContext.DebugView))]
internal sealed partial class DocumentNestedExecutionContext : IDisposable
{
    private readonly DocumentDatabase _database;
    private readonly DocumentOperation _operation;
    private readonly IReadOnlyDictionary<OqlSubqueryExpression, DocumentNestedQueryPlan> _plans;
    private readonly IReadOnlyDictionary<string, object?>? _parameters;
    private readonly Dictionary<OqlSubqueryExpression, JsonElement> _cache = new(ReferenceEqualityComparer.Instance);
    private readonly DocumentAggregateMemory _memory;
    private readonly DocumentAggregateMemory.Reservation _retained;
    private Dictionary<DocumentDeferredPath, DocumentStatementPlan>? _choices;
    private long _work;
    private readonly long _lookupLimit;
    private long _lookupBytes;
    private Dictionary<(Guid Collection, string Id), LinkedListNode<CachedLookup>>? _lookups;
    private LinkedList<CachedLookup>? _lookupOrder;

    internal long RetainedBytes => _retained.Bytes;
    internal long Work { get => _work; set => _work = value; }
    internal DocumentVariableBinding? Bindings { get; private set; }
    internal DocumentVariableBinding? ProjectionBindings { get; set; }
    internal DocumentVariableBinding? ProjectionBase { get; set; }

    internal bool SkipWindowCharge(DocumentWindowCharge charge) => _database.SkipWindowCharge?.Invoke(charge) == true;

    internal void ConsumeWork(CancellationToken cancellationToken)
        => ConsumeWork(_operation, _database.Engine.EngineOptions.StatementWorkBudget, ref _work, cancellationToken);

    internal static void ConsumeWork(DocumentOperation operation, long limit, ref long work, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        operation.EnsureActive();
        if (work == limit)
        { throw new DocumentPlanningException("CD05020", ErrorMessages.NestedWorkExceeded); }
        work++;
    }

    internal DocumentEvaluationContext? Lookup(Guid collection, string id,
        DocumentAggregateMemory.Reservation active, CancellationToken cancellationToken, bool chargeWork = true, bool retainRawContent = false)
    {
        if (chargeWork) { ConsumeWork(cancellationToken); }
        _lookups ??= new();
        _lookupOrder ??= new();
        if (_lookups.TryGetValue((collection, id), out var cached) &&
            (!retainRawContent || cached.Value.Result is not { RawContent.IsEmpty: true }))
        {
            _lookupOrder.Remove(cached);
            _lookupOrder.AddLast(cached);
            RetainActive(cached.Value.Result, active);
            return cached.Value.Result;
        }
        // A preceding nested join may have cached only the parsed document. A
        // DELETE RETURNING request upgrades that entry once, on this same snapshot.
        if (cached is not null) { EvictLookup(cached); }
        var memory = _operation.GetStatementMemory(cancellationToken);
        using var scratch = memory.Reserve();
        scratch.Charge(256L + 2L * id.Length);
        _operation.Session.LastQueryKeyLookups++;
        var entry = _database.Catalog.FindDocument(collection, id, _operation.Context.Snapshot);
        DocumentEvaluationContext? result = null;
        if (entry is { } found)
        {
            scratch.Charge(384L + found.Length * 3L);
            using var json = _operation.ReadDocument(found, out var content);
            scratch.Retain(json.RootElement);
            // DELETE RETURNING * also preserves the original UTF-8 image, including
            // surrounding whitespace. Nested joins in the same MERGE share this cache.
            if (retainRawContent && _database.SkipMergeCharge?.Invoke(DocumentMergeCharge.LookupContent) != true)
            { scratch.Charge(content.Length); }
            result = new DocumentEvaluationContext(json.RootElement.Clone(), found.Id, found.Version,
                retainRawContent ? content : default);
        }
        // Rows own a separate conservative reservation, even while the cache also
        // retains the representation. Eviction can therefore release only its owner.
        RetainActive(result, active);
        long bytes = scratch.Bytes;
        if (bytes <= _lookupLimit)
        {
            TrimLookups(bytes);
            memory.MarkSpare(scratch.Detach());
            memory.EvictLookup ??= EvictOldestLookup;
            var node = _lookupOrder.AddLast(new CachedLookup((collection, id), result, bytes));
            _lookups.Add((collection, id), node);
            _lookupBytes += bytes;
        }
        return result;
    }

    internal JsonElement Nest(Guid collection, string id, DocumentEvaluationContext? match,
        DocumentAggregateMemory.Reservation active, CancellationToken cancellationToken)
    {
        ConsumeWork(cancellationToken);
        _lookups!.TryGetValue((collection, id), out var node);
        if (node?.Value.Nest is { } cached) { active.Retain(cached); return cached; }
        var memory = _operation.GetStatementMemory(cancellationToken);
        active.Charge(512L + (match is { } document ? 3L * memory.ValueBytes(document.Content) : 0));
        var array = DocumentJsonValue.Array(match is { } row ? [row.Content] : []);

        // The charge for the row may have dropped the entry.
        if (node is { List: not null })
        {
            long bytes = 64L + memory.ValueBytes(array);
            if (bytes > Math.Min(memory.Remaining, _lookupLimit - node.Value.Bytes)) { EvictLookup(node); }
            else
            {
                TrimLookups(bytes);
                memory.Charge(bytes);
                memory.MarkSpare(bytes);
                _lookupBytes += bytes;
                node.Value.Bytes += bytes;
                node.Value.Nest = array;
            }
        }
        return array;
    }

    private void RetainActive(DocumentEvaluationContext? result, DocumentAggregateMemory.Reservation active)
    {
        if (result is not { } row) { return; }
        active.Charge(128);
        if (!row.RawContent.IsEmpty && _database.SkipMergeCharge?.Invoke(DocumentMergeCharge.ActiveLookupContent) != true)
        { active.Charge(row.RawContent.Length); }
        active.Retain(row.Id);
        active.Retain(row.Content);
    }

    private void TrimLookups(long incoming)
    {
        while (_lookupBytes > _lookupLimit - incoming) { EvictLookup(_lookupOrder!.First!); }
    }

    private void EvictLookup(LinkedListNode<CachedLookup> node)
    {
        _lookups!.Remove(node.Value.Key);
        _lookupOrder!.Remove(node);
        _lookupBytes -= node.Value.Bytes;
        _memory.ReleaseSpare(node.Value.Bytes);
    }

    private bool EvictOldestLookup()
    {
        if (_lookupOrder?.First is not { } oldest) { return false; }
        EvictLookup(oldest);
        return true;
    }

    internal DocumentNestedExecutionContext(DocumentDatabase database, DocumentOperation operation,
        IReadOnlyDictionary<OqlSubqueryExpression, DocumentNestedQueryPlan> plans,
        IReadOnlyDictionary<string, object?>? parameters, CancellationToken cancellationToken)
    {
        _database = database;
        _operation = operation;
        _plans = plans;
        _parameters = parameters;
        _memory = operation.GetStatementMemory(cancellationToken);
        _retained = _memory.Reserve();
        // Keep seven eighths of the grant available to sources, active rows and
        // blocking operators. Oversized entries are used without being cached.
        _lookupLimit = database.Engine.EngineOptions.StatementMemoryBudget / 8;
    }

    // A query without outer references runs once. Its array stays until the statement ends.
    internal bool KeepsResult(OqlSubqueryExpression expression) => _plans[expression].CacheForStatement;

    internal async ValueTask<object?> EvaluateAsync(OqlSubqueryExpression expression,
        DocumentVariableBinding? outer, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        _operation.EnsureActive();
        var plan = _plans[expression];
        if (plan.CacheForStatement && _cache.TryGetValue(expression, out var cached)) { return cached; }
        var memory = _operation.GetStatementMemory(cancellationToken);
        long before = memory.Bytes - RetainedBytes;
        var previous = Bindings;
        var previousProjections = ProjectionBindings;
        var previousProjectionBase = ProjectionBase;
        JsonElement array;
        try
        {
            Bindings = outer;
            ProjectionBindings = null;
            ProjectionBase = null;
            array = await MaterializeAsync(expression, plan, cancellationToken).ConfigureAwait(false);
        }
        finally
        {
            Bindings = previous;
            ProjectionBindings = previousProjections;
            ProjectionBase = previousProjectionBase;
            memory.Release(memory.Bytes - RetainedBytes - before);
        }
        if (plan.CacheForStatement)
        {
            _retained.Charge(128L + memory.ValueBytes(array));
            _cache.Add(expression, array);
        }
        else { memory.Charge(128L + memory.ValueBytes(array)); }
        return array;
    }

    // The list of a subquery that ran once for the statement. Null when the subquery runs for each
    // document, or when the statement's memory has no room for the table and the list is walked.
    internal DocumentInList? PrepareList(OqlInExpression expression, DocumentExpressionEvaluator evaluator)
    {
        if (expression.Array is not OqlSubqueryExpression subquery || !_cache.TryGetValue(subquery, out var array)) { return null; }
        var memory = evaluator.Memory;
        memory.InLists ??= new(ReferenceEqualityComparer.Instance);
        if (memory.InLists.TryGetValue(expression, out var known)) { return known; }
        DocumentInList? list = null;
        using var reservation = memory.Reserve();
        try
        {
            list = evaluator.CreateList(array, reservation);
            _retained.Adopt(reservation.Detach());
        }
        catch (DocumentPlanningException)
        {
            // The table saves time, so a statement that has no room for it goes on without it.
        }
        memory.InLists.Add(expression, list);
        return list;
    }

    // Chooses the access of a deferred path: once for the statement with the lists that subqueries supply,
    // and for each run of a subquery with the values of the documents around it.
    internal async ValueTask<TPlan> ChooseAccessAsync<TPlan>(TPlan plan, DocumentDeferredPath deferred, CancellationToken cancellationToken)
        where TPlan : DocumentStatementPlan
    {
        if (_choices is null || !_choices.TryGetValue(deferred, out var known))
        {
            known = await ChooseWithListsAsync(plan, deferred, cancellationToken).ConfigureAwait(false);
            (_choices ??= new(ReferenceEqualityComparer.Instance)).Add(deferred, known);
        }
        // Reading a few documents costs less than another choice, but it takes more of the work budget. A statement
        // must not fail because of a list that it did not write.
        int few = deferred.IsLimitedByJoin ? 1 : DocumentPlanner.FewDocuments;
        if (!deferred.HasOuterValues || known is not DocumentPlan select ||
            DocumentPlanner.Expected(DocumentPlanner.WithoutOrder(select.Access)) < few) { return (TPlan)known; }
        var evaluator = new DocumentExpressionEvaluator(null, _parameters, cancellationToken, functions: _database.Engine.Functions,
            operation: _operation, nested: this);
        return (TPlan)(DocumentStatementPlan)(Planner(cancellationToken).ChooseRunAccess(select, deferred, evaluator) ?? select);
    }

    private DocumentPlanner Planner(CancellationToken cancellationToken)
        => new(_database.Catalog, _operation.Context.Snapshot, _parameters, cancellationToken,
            functions: _database.Engine.Functions, inLists: _operation.InLists);

    private async ValueTask<DocumentStatementPlan> ChooseWithListsAsync(DocumentStatementPlan plan, DocumentDeferredPath deferred,
        CancellationToken cancellationToken)
    {
        if (deferred.Lists.Count == 0) { return (DocumentPlan)plan with { Access = deferred.Input }; }
        var evaluator = new DocumentExpressionEvaluator(null, _parameters, cancellationToken, functions: _database.Engine.Functions,
            operation: _operation, nested: this);
        foreach (var expression in deferred.Lists)
        {
            long work = _work;
            long retained = _retained.Bytes;
            var subquery = (OqlSubqueryExpression)expression.Array!;
            try
            {
                await EvaluateAsync(subquery, null, cancellationToken).ConfigureAwait(false);
                PrepareList(expression, evaluator);
                if (_plans[subquery].Plan is DocumentPlan { Logical.IsLimitOfJoin: true })
                {
                    // The statement did not write this list, so it must not fail because of it: the work and the
                    // memory stay with its rows. At most 512 ids are kept that nobody counts.
                    _work = work;
                    _retained.Rewind(retained);
                }
            }
            catch (DocumentPlanningException)
            {
                // Reading ahead is speculative. The predicate reports the error where a document reaches it.
                _work = work;
            }
        }
        return Planner(cancellationToken).ChooseAccess(plan, deferred);
    }

    private async ValueTask<JsonElement> MaterializeAsync(OqlSubqueryExpression expression,
        DocumentNestedQueryPlan plan, CancellationToken cancellationToken)
    {
        _operation.Session.LastQuerySubqueriesExecuted++;
        await using var result = (DatabaseResultSet)await DocumentPlanExecutor.ExecuteNestedQueryAsync(
            _database, _operation, plan.Plan, _parameters, cancellationToken, this).ConfigureAwait(false);
        var memory = _operation.GetStatementMemory(cancellationToken);
        using var scratch = memory.Reserve();
        var values = new List<object?>();
        scratch.Charge(128);
        await foreach (var row in result.GetRowsAsync(cancellationToken).ConfigureAwait(false))
        {
            cancellationToken.ThrowIfCancellationRequested();
            object? value;
            if (expression.Query.IsValue || plan.Plan is DocumentSetOperationPlan { Shape: DocumentSetResultShape.Document })
            { value = row.GetValue(0); }
            else if (expression.Query is OqlSelectExpression { Projections.Count: 1 } block && block.Projections[0].Expression is OqlUnaryExpression { Operator: ".*" })
            { value = row.IsMissing(0) ? DocumentMissing.Instance : row.GetValue(0); }
            else if (expression.Query is OqlSelectExpression query && DocumentRowWriter.WritesBareValue(query) &&
                row.GetValue(0) is JsonElement { ValueKind: JsonValueKind.Object } document)
            { value = document; }
            else
            {
                var members = new List<KeyValuePair<string, object?>>();
                for (int index = 0; index < result.Columns.Count; index++)
                { members.Add(new(result.Columns[index].Name, row.IsMissing(index) ? DocumentMissing.Instance : row.GetValue(index))); }
                value = DocumentJsonValue.Object(members);
            }
            scratch.Retain(value);
            values.Add(value);
        }
        // Reserve the independent array before allocating its JSON representation.
        long bytes = 384L;
        foreach (var value in values) { bytes += 64L + 3L * memory.ValueBytes(value); }
        scratch.Charge(bytes);
        return DocumentJsonValue.Array(values);
    }

    public void Dispose()
    {
        _cache.Clear();
        _choices = null;
        _lookups?.Clear();
        _lookupOrder?.Clear();
        _memory.ReleaseSpare(_lookupBytes);
        _memory.EvictLookup = null;
        _lookupBytes = 0;
        _retained.Dispose();
    }

    private sealed class CachedLookup
    {
        public CachedLookup((Guid Collection, string Id) key, DocumentEvaluationContext? result, long bytes)
        { Key = key; Result = result; Bytes = bytes; }

        public (Guid Collection, string Id) Key { get; }
        public DocumentEvaluationContext? Result { get; }
        public long Bytes { get; set; }
        public JsonElement? Nest { get; set; }
    }

    private sealed class DebugView
    {
        public DebugView(DocumentNestedExecutionContext value) { _ = value; }
    }
}

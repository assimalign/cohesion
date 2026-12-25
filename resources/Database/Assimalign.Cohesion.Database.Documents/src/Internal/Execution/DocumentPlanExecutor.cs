using System;
using System.Collections.Generic;
using System.Linq;
using System.Runtime.InteropServices;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;

using Assimalign.Cohesion.Database.Documents.Language;
using Assimalign.Cohesion.Database.Execution;
using Assimalign.Cohesion.Database.Language;
using Assimalign.Cohesion.Database.Types;

using Assimalign.Cohesion.Database.Documents.Protocol;

namespace Assimalign.Cohesion.Database.Documents.Internal;

internal static partial class DocumentPlanExecutor
{
    internal static async ValueTask<DatabaseResult> ExecuteAsync(DocumentDatabase database, DocumentOperation operation,
        OqlQueryStatement statement, IReadOnlyDictionary<string, object?>? parameters, CancellationToken cancellationToken)
    {
        operation.EnsureActive();
        cancellationToken.ThrowIfCancellationRequested();
        var error = statement.Diagnostics.FirstOrDefault(diagnostic => diagnostic.Severity == DiagnosticSeverity.Error);
        if (error is not null) { throw new DatabaseParseException(string.Format(System.Globalization.CultureInfo.CurrentCulture, ErrorMessages.QueryRequestFromOqlDatabaseParse, error.Code, error.Message), statement.Diagnostics); }
        var plan = new DocumentPlanner(database.Catalog, operation.Context.Snapshot, parameters, cancellationToken, functions: database.Engine.Functions, inLists: operation.InLists).Plan(statement.OqlExpression, operation: operation);
        return plan switch
        {
            DocumentSetOperationPlan compound => await ExecuteSetOperationAsync(database, operation, compound, parameters, cancellationToken).ConfigureAwait(false),
            DocumentNestedPlan nested => await ExecuteNestedStatementAsync(database, operation, nested, parameters, cancellationToken).ConfigureAwait(false),
            DocumentDeletePlan delete => await ExecuteDeleteAsync(database, operation, delete, parameters, cancellationToken).ConfigureAwait(false),
            DocumentUpdatePlan update => await ExecuteUpdateAsync(database, operation, update, parameters, cancellationToken).ConfigureAwait(false),
            DocumentInsertPlan insert => await ExecuteWriteAsync(database, operation, insert.Collection, insert.Statement, insert.Statement.Values, null, true, insert.Returning, parameters, cancellationToken).ConfigureAwait(false),
            DocumentInsertSelectPlan insert => await ExecuteWriteAsync(database, operation, insert.Collection, insert.Statement, insert.Statement.Values, (insert.Source, insert.KeyOrdinal, insert.ValueOrdinal), true, insert.Returning, parameters, cancellationToken).ConfigureAwait(false),
            DocumentUpsertPlan upsert => await ExecuteWriteAsync(database, operation, upsert.Collection, upsert.Statement,
                upsert.Statement.Values, upsert.Source is { } source ? (source, upsert.KeyOrdinal, upsert.ValueOrdinal) : null,
                false, upsert.Returning, parameters, cancellationToken).ConfigureAwait(false),
            DocumentSystemCollectionPlan system => ExecuteSystemCollection(database, operation, system, parameters, cancellationToken),
            DocumentPlan select => await ExecuteSelectAsync(database, operation, select, parameters, cancellationToken).ConfigureAwait(false),
            DocumentCreateCollectionPlan createCollection => await ExecuteCreateCollectionAsync(database, operation, createCollection, cancellationToken).ConfigureAwait(false),
            DocumentDropCollectionPlan dropCollection => await ExecuteDropCollectionAsync(database, operation, dropCollection, cancellationToken).ConfigureAwait(false),
            DocumentCreateIndexPlan createIndex => await ExecuteCreateIndexAsync(database, operation, createIndex, cancellationToken).ConfigureAwait(false),
            DocumentDropIndexPlan dropIndex => await ExecuteDropIndexAsync(database, operation, dropIndex, cancellationToken).ConfigureAwait(false),
            _ => throw new DocumentPlanningException("CD05001", ErrorMessages.PlanExecutorExecuteAsyncFailure, statement.OqlExpression.Location),
        };
    }

    private static async ValueTask<DatabaseResult> ExecuteSelectAsync(DocumentDatabase database, DocumentOperation operation,
        DocumentPlan plan, IReadOnlyDictionary<string, object?>? parameters, CancellationToken cancellationToken, string? writeVerb = null)
    {
        // Planning has validated every expression. An empty window never opens its input,
        // including when blocking stages or dynamic column types prevent early paging.
        if (plan.Logical.Limit == 0) { return CreateResult(plan.Logical, [], cancellationToken); }
        var query = plan.Logical.Query;
        var evaluator = new DocumentExpressionEvaluator(DocumentSourceName.Of(query), parameters, cancellationToken, writeVerb, operation.TransactionStart,
            query.Unnest.Count > 0 ? DocumentSourceName.Of(query) : null, database.Engine.Functions, database.Name, operation: operation);
        if (plan.Access is DocumentSpatialNearestPath nearest)
        {
            var page = await TrySpatialPageAsync(database, operation, plan, nearest, evaluator, cancellationToken).ConfigureAwait(false);
            if (page is not null) { return page; }
        }
        if (plan.Access is DocumentVectorPath vector)
        {
            var page = await TryVectorPageAsync(database, operation, plan, vector, evaluator, cancellationToken).ConfigureAwait(false);
            if (page is not null) { return page; }
            // A finite exploration can drain early, even without hitting a
            // bound (late discoveries). Reopen the full input at this pin.
        }
        if (plan.Access is DocumentOrderingPath { Consumed: { } consumed })
        { return await ExecuteOrderedSelectAsync(database, operation, plan, consumed, evaluator, cancellationToken).ConfigureAwait(false); }
        var candidates = await ReadCandidatesAsync(database, operation, plan.Collection, plan.Access is DocumentOrderingPath ordering ? ordering.Input : plan.Access, cancellationToken, evaluator: evaluator).ConfigureAwait(false);

        using var sourceMemory = evaluator.Memory.Reserve();
        // Catalog identities and the ordinal sort's staging arrays remain live with
        // the decoded source. Charge before cloning the first retained document.
        sourceMemory.Charge(128L + candidates.Count * 128L);
        foreach (var entry in candidates) { sourceMemory.Retain(entry.Id); }
        var matches = new List<DocumentEvaluationContext>();
        // Identity is the baseline and sort tie break. A bounded identity DESC
        // page must visit candidates in reverse identity order before filtering.
        var ordered = plan.Logical.CanStopEarly && query.OrderBy.Count == 1 && query.OrderBy[0].Descending
            ? candidates.OrderByDescending(entry => entry.Id, StringComparer.Ordinal)
            : candidates.OrderBy(entry => entry.Id, StringComparer.Ordinal);
        foreach (var entry in ordered)
        {
            if (PageComplete(plan.Logical, matches.Count)) { break; }
            cancellationToken.ThrowIfCancellationRequested();
            operation.EnsureActive();
            operation.Session.LastQueryDocumentsRead++;
            var document = database.ReadDocument(entry);
            using var json = JsonDocument.Parse(document.Content, new JsonDocumentOptions { MaxDepth = 128 });
            var context = new DocumentEvaluationContext(json.RootElement, entry.Id, entry.Version,
                query.Unnest.Count == 0 && query.Projections.Count == 1 && query.Projections[0].Expression is OqlStarExpression ? document.Content : default);
            if (query.Unnest.Count == 0)
            {
                if (evaluator.Matches(query.Predicate, context))
                {
                    RetainSource(context, sourceMemory, evaluator.Memory);
                    sourceMemory.Charge(128);
                    matches.Add(context with { Content = json.RootElement.Clone() });
                }
            }
            else
            {
                long before = sourceMemory.Bytes;
                int previousCount = matches.Count;
                RetainSource(context, sourceMemory, evaluator.Memory);
                CollectMatches(plan.Logical, context with { Content = json.RootElement.Clone() }, matches, evaluator, operation, cancellationToken, sourceMemory);
                if (matches.Count == previousCount) { sourceMemory.Rewind(before); }
            }
        }

        return ExecuteRows(plan.Logical, matches, evaluator, cancellationToken);
    }

    private static ValueTask<IReadOnlyList<DocumentCatalogEntry>> ReadCandidatesAsync(DocumentDatabase database,
        DocumentOperation operation, DocumentCollectionMetadata collection, DocumentAccessPath access, CancellationToken cancellationToken,
        DocumentNestedExecutionContext? nested = null, DocumentExpressionEvaluator? evaluator = null)
        => access switch
        {
            DocumentSpatialRangePath spatial => SpatialCandidatesAsync(database, operation, spatial, evaluator!, cancellationToken),
            DocumentSearchPath search => nested!.SearchAsync(search, collection.Id, cancellationToken),
            DocumentIndexPath seek => database.Catalog.SearchIndexAsync(collection.Id, seek.Index.Name, seek.EqualityPrefix ?? [], seek.List,
                seek.Lower?.Value, seek.Lower?.Inclusive ?? false, seek.Upper?.Value, seek.Upper?.Inclusive ?? false,
                operation.Context.Snapshot, cancellationToken),
            DocumentIdentityPath identity => ReadIdentities(database, operation, collection, identity, cancellationToken),
            DocumentIntersectionPath intersection => ReadIntersectionAsync(database, operation, collection, intersection, cancellationToken),
            _ => ValueTask.FromResult(database.Catalog.GetDocuments(collection.Id, null, operation.Context.Snapshot)),
        };

    private static ValueTask<IReadOnlyList<DocumentCatalogEntry>> ReadIdentities(DocumentDatabase database,
        DocumentOperation operation, DocumentCollectionMetadata collection, DocumentIdentityPath identity, CancellationToken cancellationToken)
    {
        operation.Session.LastQueryKeyLookups += identity.Ids.Count;
        return ValueTask.FromResult(database.Catalog.FindDocuments(collection.Id, identity.Ids, operation.Context.Snapshot, cancellationToken));
    }

    private static async ValueTask<IReadOnlyList<DocumentCatalogEntry>> ReadIntersectionAsync(DocumentDatabase database,
        DocumentOperation operation, DocumentCollectionMetadata collection, DocumentIntersectionPath intersection,
        CancellationToken cancellationToken)
    {
        IReadOnlyList<DocumentCatalogEntry>? matches = null;
        foreach (var input in intersection.Inputs)
        {
            operation.EnsureActive();
            var candidates = await ReadCandidatesAsync(database, operation, collection, input, cancellationToken).ConfigureAwait(false);
            if (matches is null) { matches = candidates; continue; }
            var merged = new List<DocumentCatalogEntry>(Math.Min(matches.Count, candidates.Count));
            int left = 0, right = 0;
            while (left < matches.Count && right < candidates.Count)
            {
                cancellationToken.ThrowIfCancellationRequested();
                operation.EnsureActive();
                int comparison = string.CompareOrdinal(matches[left].Id, candidates[right].Id);
                if (comparison == 0) { merged.Add(matches[left++]); right++; }
                else if (comparison < 0) { left++; }
                else { right++; }
            }
            matches = merged;
            if (matches.Count == 0) { break; }
        }
        return matches ?? Array.Empty<DocumentCatalogEntry>();
    }

    private static DatabaseResult ExecuteSystemCollection(DocumentDatabase database, DocumentOperation operation,
        DocumentSystemCollectionPlan plan, IReadOnlyDictionary<string, object?>? parameters, CancellationToken cancellationToken, string? writeVerb = null)
    {
        if (plan.Logical.Limit == 0) { return CreateResult(plan.Logical, [], cancellationToken); }
        var query = plan.Logical.Query;
        var evaluator = new DocumentExpressionEvaluator(DocumentSourceName.Of(query), parameters, cancellationToken, writeVerb, operation.TransactionStart,
            query.Unnest.Count > 0 ? DocumentSourceName.Of(query) : null, database.Engine.Functions, database.Name, operation: operation);
        var matches = new List<DocumentEvaluationContext>();
        using var sourceMemory = evaluator.Memory.Reserve();
        foreach (var document in DocumentSystemCollections.Enumerate(database, operation, plan, cancellationToken))
        {
            if (PageComplete(plan.Logical, matches.Count)) { break; }
            operation.EnsureActive();
            long before = sourceMemory.Bytes;
            int previousCount = matches.Count;
            RetainSource(new DocumentEvaluationContext(document), sourceMemory, evaluator.Memory);
            CollectMatches(plan.Logical, new DocumentEvaluationContext(document), matches, evaluator, operation, cancellationToken, sourceMemory);
            if (matches.Count == previousCount) { sourceMemory.Rewind(before); }
        }
        return ExecuteRows(plan.Logical, matches, evaluator, cancellationToken);
    }

    private static void CollectMatches(DocumentLogicalPlan logical, DocumentEvaluationContext source,
        List<DocumentEvaluationContext> matches, DocumentExpressionEvaluator evaluator, DocumentOperation operation, CancellationToken cancellationToken,
        DocumentAggregateMemory.Reservation sourceMemory)
    {
        if (logical.Query.Unnest.Count == 0)
        {
            if (evaluator.Matches(logical.Query.Predicate, source)) { sourceMemory.Charge(128); matches.Add(source); }
            return;
        }
        bool computed = logical.Query.Unnest.Any(binding => binding.Collection is not (OqlPathExpression or OqlParameterExpression));
        DocumentVariableBinding? borrowed = null;
        using var rows = Expand(logical.Query, source, evaluator, operation, cancellationToken).GetEnumerator();
        // Test the completed window before advancing, including within one source document.
        while (!PageComplete(logical, matches.Count) && rows.MoveNext())
        {
            if (evaluator.Matches(logical.Query.Predicate, rows.Current))
            {
                sourceMemory.Charge(128L + logical.Query.Unnest.Count * 64L);
                matches.Add(computed ? RetainBindings(logical.Query, rows.Current, evaluator, sourceMemory, null, matches, borrowed) : rows.Current);
                borrowed = rows.Current.Bindings;
            }
        }
    }

    private static void RetainSource(DocumentEvaluationContext source, DocumentAggregateMemory.Reservation reservation,
        DocumentAggregateMemory memory)
    {
        reservation.Charge(memory.ValueBytes(source.Content) + source.RawContent.Length);
        if (source.Id is not null) { reservation.Retain(source.Id); }
    }

    // Internal so tests can cancel from reads of borrowed JSON during expansion without a timer.
    internal static IEnumerable<DocumentEvaluationContext> Expand(OqlSelectExpression query, DocumentEvaluationContext source,
        DocumentExpressionEvaluator evaluator, DocumentOperation operation, CancellationToken cancellationToken)
    {
        var pending = new Stack<(DocumentEvaluationContext Row, int Next, JsonElement.ArrayEnumerator Items)>();
        var row = source;
        int next = 0;
        while (true)
        {
            cancellationToken.ThrowIfCancellationRequested();
            operation.EnsureActive();
            if (next == query.Unnest.Count) { yield return row; }
            else
            {
                var binding = query.Unnest[next];
                var value = evaluator.Evaluate(binding.Collection, row);
                if (value is JsonElement { ValueKind: JsonValueKind.Array } array && array.GetArrayLength() > 0)
                {
                    var items = array.EnumerateArray();
                    items.MoveNext();
                    pending.Push((row, next + 1, items));
                    row = row.Bind(binding.Variable, items.Current);
                    next++;
                    continue;
                }
                if (binding.IsLeft)
                {
                    row = row.Bind(binding.Variable, DocumentMissing.Instance);
                    next++;
                    continue;
                }
            }
            bool resumed = false;
            while (pending.TryPop(out var frame))
            {
                var items = frame.Items;
                if (!items.MoveNext()) { continue; }
                pending.Push((frame.Row, frame.Next, items));
                row = frame.Row.Bind(query.Unnest[frame.Next - 1].Variable, items.Current);
                next = frame.Next;
                resumed = true;
                break;
            }
            if (!resumed) { yield break; }
        }
    }

    // Use the planner's fixed result types, including function, operator and META results.
    // Synthetic UNNEST stars always produce objects; plain stars can have scalar roots.
    private static bool PageComplete(DocumentLogicalPlan logical, int matched)
        => logical.CanStopEarly &&
            logical.Limit is long limit && Math.Max(0L, matched - logical.Offset) >= limit;

    private static DatabaseResult ExecuteRows(DocumentLogicalPlan logical, List<DocumentEvaluationContext> matches,
        DocumentExpressionEvaluator evaluator, CancellationToken cancellationToken, bool ordered = false,
        HashSet<DatabaseType>?[]? observedTypes = null)
    {
        var memory = evaluator.Memory;
        long before = memory.Bytes;
        try { return ExecuteRowsCore(logical, matches, evaluator, cancellationToken, ordered, observedTypes); }
        catch
        {
            memory.Release(memory.Bytes - before);
            throw;
        }
    }

    private static DatabaseResult ExecuteRowsCore(DocumentLogicalPlan logical, List<DocumentEvaluationContext> matches,
        DocumentExpressionEvaluator evaluator, CancellationToken cancellationToken, bool ordered,
        HashSet<DatabaseType>?[]? observedTypes)
    {
        var query = logical.Query;
        var memory = evaluator.Memory;
        using var groupMemory = memory.Reserve();
        var output = new List<EvaluatedRow>();
        if (logical.IsGrouped)
        {
            var groups = new SortedDictionary<object?[], List<DocumentEvaluationContext>>(TupleComparer.Instance);
            // Alias frames share key representations, including repeated JSON views.
            // Track ownership only on this path so ordinary grouping keeps its allocation shape.
            var retainedValues = query.GroupAliases.Any(name => name is not null)
                ? new HashSet<object>(GroupValueComparer.Instance) : null;
            groupMemory.Charge(256);
            if (retainedValues is not null) { groupMemory.Charge(128); }
            if (query.GroupBy.Count == 0) { groupMemory.Charge(128); groups.Add([], matches); }
            else
            {
                foreach (var document in matches)
                {
                    cancellationToken.ThrowIfCancellationRequested();
                    var key = query.GroupBy.Select(expression => evaluator.Evaluate(expression, document)).ToArray();
                    if (!groups.TryGetValue(key, out var group))
                    {
                        groupMemory.Charge(192L + key.Length * 16L);
                        foreach (var value in key) { groupMemory.Charge(GroupValueBytes(value, retainedValues, memory)); }
                        groups.Add(key, group = []);
                    }
                    groupMemory.Charge(128);
                    var member = document;
                    for (int index = 0; index < query.GroupAliases.Count; index++)
                    {
                        if (query.GroupAliases[index] is not string name) { continue; }
                        groupMemory.Charge(64);
                        groupMemory.Charge(GroupValueBytes(key[index], retainedValues, memory));
                        member = member.Bind(name, key[index]);
                    }
                    group.Add(member);
                }
            }
            foreach (var group in groups.Values)
            {
                cancellationToken.ThrowIfCancellationRequested();
                var document = group.Count > 0 ? group[0] : default;
                long wrapperStart = groupMemory.Bytes;
                if (query.GroupAs is string groupAs)
                {
                    try
                    {
                        var array = GroupArray(query, group, memory, cancellationToken);
                        // Passing the ordinary group reservation into a materializer would
                        // make it escape, adding 32 bytes even to queries without GROUP AS.
                        groupMemory.Adopt(array.RetainedBytes);
                        document = document.Bind(groupAs, array.Value);
                    }
                    catch (DocumentPlanningException error) when (error.Diagnostics[0].Start is null && query.Location is not null)
                    { throw error.At(query.Location); }
                }
                long before = memory.Bytes;
                bool matchesHaving;
                try { matchesHaving = evaluator.Matches(query.Having, document, group); }
                finally { memory.Release(memory.Bytes - before); }
                if (matchesHaving) { Project(document, group); }
                else { groupMemory.Rewind(wrapperStart); }
            }
        }
        else
        {
            foreach (var document in matches) { cancellationToken.ThrowIfCancellationRequested(); Project(document, null); }
        }
        if (query.IsDistinct)
        {
            var seen = new SortedSet<object?[]>(TupleComparer.Instance);
            var distinct = new List<EvaluatedRow>();
            foreach (var row in output)
            {
                cancellationToken.ThrowIfCancellationRequested();
                if (seen.Add(row.Values)) { distinct.Add(row); }
                else { memory.Release(row.RetainedBytes); }
            }
            output = distinct;
        }
        if (!ordered && query.OrderBy.Count > 0)
        {
            long orderBytes = 0;
            try
            {
                foreach (var row in output)
                {
                    cancellationToken.ThrowIfCancellationRequested();
                    long before = memory.Bytes;
                    try
                    {
                        row.OrderKeys = query.OrderBy.Select((order, index) => query.IsValue && logical.ProjectedOrdering[index]
                                ? row.Values[0] : evaluator.Evaluate(order.Expression, row.Document, row.Group)).ToArray();
                    }
                    finally { memory.Release(memory.Bytes - before); }
                    memory.Charge(32L + row.OrderKeys.Length * 16L);
                    orderBytes += 32L + row.OrderKeys.Length * 16L;
                    foreach (var key in row.OrderKeys) { orderBytes += memory.Retain(key); }
                }
                output.Sort((left, right) =>
                {
                    for (int i = 0; i < query.OrderBy.Count; i++)
                    {
                        var order = query.OrderBy[i];
                        int comparison = DocumentExpressionEvaluator.CompareOrdered(left.OrderKeys[i], right.OrderKeys[i], order);
                        if (comparison != 0) { return comparison; }
                    }
                    return left.Ordinal.CompareTo(right.Ordinal);
                });
            }
            finally
            {
                foreach (var row in output) { row.OrderKeys = []; }
                memory.Release(orderBytes);
            }
        }
        return CreateResult(logical, output, cancellationToken, memory: memory, observedTypes: observedTypes);

        void Project(DocumentEvaluationContext document, IReadOnlyList<DocumentEvaluationContext>? group)
        {
            long before = memory.Bytes;
            object?[] values;
            try { values = logical.Projections.Select(projection => evaluator.EvaluateProjection(projection.Expression, document, group, DocumentRowWriter.WritesBareValue(query))).ToArray(); }
            finally { memory.Release(memory.Bytes - before); }
            AddProjectedRow(query, values, document, group, output, memory);
        }
    }

    private static void AddProjectedRow(OqlSelectExpression query, object?[] values, DocumentEvaluationContext document,
        IReadOnlyList<DocumentEvaluationContext>? group, List<EvaluatedRow> output, DocumentAggregateMemory memory)
    {
        if (query.IsValue && values[0] is DocumentMissing) { values[0] = null; }
        long bytes = 192L + values.Length * 32L;
        memory.Charge(bytes);
        if (query.Projections.Count == 1 && query.Projections[0].Expression is OqlStarExpression)
        {
            memory.Charge(document.RawContent.Length);
            bytes += document.RawContent.Length;
        }
        foreach (var value in values) { bytes += memory.Retain(value); }
        output.Add(new EvaluatedRow(values, document, group, output.Count) { RetainedBytes = bytes });
    }

    private static void OwnValues(DocumentLogicalPlan logical, object?[] values, DocumentEvaluationContext row)
    {
        for (int i = 0; i < values.Length; i++)
        {
            if (values[i] is not JsonElement json) { continue; }
            values[i] = FillsItsBuffer(logical.Query, logical.Projections[i].Expression, json, row)
                ? json.Clone() : DocumentJsonValue.Own(json);
        }
    }

    // The row pays for the entire buffer of these values, so it can share it: the row's own
    // document, a joined document, and an array or object that the statement built.
    private static bool FillsItsBuffer(OqlSelectExpression query, OqlExpression expression, JsonElement json,
        DocumentEvaluationContext row)
        => expression switch
        {
            OqlArrayExpression or OqlObjectExpression or OqlSubqueryExpression => true,
            OqlComprehensionExpression { IsFirst: false } or OqlCallExpression { Name: "ARRAY_AGG" } => true,
            OqlStarExpression when row.Bindings is not null => true,
            OqlPathExpression { Segments: [{ Name: string name }] } when name == query.GroupAs || IsJoined(query, name) => true,
            _ => row.Content.ValueKind != JsonValueKind.Undefined &&
                JsonMarshal.GetRawUtf8Value(json) == JsonMarshal.GetRawUtf8Value(row.Content),
        };

    private static bool IsJoined(OqlSelectExpression query, string name)
    {
        for (int i = 0; i < query.Bindings.Count; i++)
        {
            if (query.Bindings[i] is OqlJoinExpression && query.Bindings[i].Variable == name) { return true; }
        }
        return false;
    }

    private static DocumentQueryResult CreateResult(DocumentLogicalPlan logical, List<EvaluatedRow> output,
        CancellationToken cancellationToken, long affectedCount = -1, DocumentAggregateMemory? memory = null,
        HashSet<DatabaseType>?[]? observedTypes = null, bool ownsValues = false)
    {
        var query = logical.Query;
        var columns = new DatabaseColumn[logical.Projections.Count];
        for (int i = 0; i < columns.Length; i++)
        {
            var types = observedTypes?[i]?.ToArray() ??
                output.Select(row => GetType(row.Values[i])).Where(type => type != DatabaseType.Null).Distinct().ToArray();
            var columnType = types.Length == 0 ? logical.Projections[i].Type : types.Length == 1 ? types[0] :
                types.All(kind => kind is DatabaseType.Int64 or DatabaseType.Decimal) ? DatabaseType.Decimal : DatabaseType.Null;
            // JSON has one number kind. An Int64 header is the evidence the client uses
            // to recover long values; other numeric cells use the decimal scalar domain.
            if (columnType != DatabaseType.Int64 && types.Contains(DatabaseType.Int64))
            {
                foreach (var row in output)
                {
                    cancellationToken.ThrowIfCancellationRequested();
                    if (row.Values[i] is long integer) { row.Values[i] = (decimal)integer; }
                }
            }
            columns[i] = new DatabaseColumn { Name = logical.Projections[i].Name, Ordinal = i, Type = columnType };
        }
        // Infer and normalize column types over the complete result before slicing.
        int start = (int)Math.Min(logical.Offset, output.Count);
        int take = (int)Math.Min(logical.Limit ?? long.MaxValue, output.Count - start);
        if (start != 0 || take != output.Count)
        {
            if (memory is not null)
            {
                for (int i = 0; i < output.Count; i++)
                { if (i < start || i >= start + take) { memory.Release(output[i].RetainedBytes); } }
            }
            output = output.GetRange(start, take);
        }
        // A blocking stage holds its documents until here, so only the rows that paging
        // leaves copy their values.
        if (!ownsValues)
        {
            foreach (var row in output)
            {
                cancellationToken.ThrowIfCancellationRequested();
                OwnValues(logical, row.Values, ScansParameter(query) ? default : row.Document);
            }
        }
        bool wholeDocument = query.Projections.Count == 1 && query.Projections[0].Expression is OqlStarExpression;
        return new DocumentQueryResult(columns, output.Select(row => row.Values).ToList(),
            DocumentRowWriter.WritesBareValue(query), wholeDocument ? output.Select(row => row.Document.RawContent).ToArray() : null, affectedCount,
            memory, memory is null ? 0 : output.Sum(row => row.RetainedBytes));
    }

    private static async ValueTask<DatabaseResult> ExecuteCreateCollectionAsync(DocumentDatabase database, DocumentOperation operation,
        DocumentCreateCollectionPlan plan, CancellationToken cancellationToken)
    {
        var create = plan.Statement;
        await database.CreateCollectionCoreAsync(create.Name, create.IfNotExists, operation, cancellationToken, create.Location).ConfigureAwait(false);
        return DocumentCommandResult.Success;
    }

    private static async ValueTask<DatabaseResult> ExecuteDropCollectionAsync(DocumentDatabase database, DocumentOperation operation,
        DocumentDropCollectionPlan plan, CancellationToken cancellationToken)
    {
        var drop = plan.Statement;
        await database.DropCollectionCoreAsync(drop.Name, drop.IfExists, operation, cancellationToken, drop.Location).ConfigureAwait(false);
        return DocumentCommandResult.Success;
    }

    private static async ValueTask<DatabaseResult> ExecuteCreateIndexAsync(DocumentDatabase database, DocumentOperation operation,
        DocumentCreateIndexPlan plan, CancellationToken cancellationToken)
    {
        await PrepareIndexChangeAsync(database, operation, plan.Collection, "CREATE INDEX", cancellationToken).ConfigureAwait(false);
        if (plan.IfNotExists && database.Catalog.GetIndexes(plan.Collection.Id, operation.Context.Snapshot).Any(index => index.Name == plan.IndexName))
        { return DocumentCommandResult.Success; }
        await database.Catalog.CreateIndexAsync(plan.Collection.Id, plan.IndexName, plan.Keys, plan.IsUnique,
            plan.IncludeMissing, plan.AnalyzerId, operation.Context, cancellationToken, plan.Dimension, plan.Similarity, plan.Spatial).ConfigureAwait(false);
        return DocumentCommandResult.Success;
    }

    private static async ValueTask<DatabaseResult> ExecuteDropIndexAsync(DocumentDatabase database, DocumentOperation operation,
        DocumentDropIndexPlan plan, CancellationToken cancellationToken)
    {
        await PrepareIndexChangeAsync(database, operation, plan.Collection, "DROP INDEX", cancellationToken, plan.IfExists ? plan.IndexName : null).ConfigureAwait(false);
        if (plan.IfExists && !database.Catalog.GetIndexes(plan.Collection.Id, operation.Context.Snapshot).Any(index => index.Name == plan.IndexName))
        { return DocumentCommandResult.Success; }
        await database.Catalog.DeleteIndexAsync(plan.Collection.Id, plan.IndexName,
            operation.Context, cancellationToken).ConfigureAwait(false);
        return DocumentCommandResult.Success;
    }

    private static async ValueTask PrepareIndexChangeAsync(DocumentDatabase database, DocumentOperation operation,
        DocumentCollectionMetadata collection, string operationName, CancellationToken cancellationToken, string? absentNoOp = null)
    {
        await database.LockWriterAsync(operation.Context, cancellationToken).ConfigureAwait(false);
        if (collection != database.Catalog.FindCollection(collection.Name, database.LatestSnapshot(operation.Context)))
        {
            DatabaseTransactionAbortedException.ThrowCollectionChanged(collection.Name);
        }
        if (collection.Owner == DatabaseObjectOwner.Schema &&
            (absentNoOp is null || database.Catalog.GetIndexes(collection.Id, operation.Context.Snapshot).Any(index => index.Name == absentNoOp)))
        { throw new DatabaseObjectLockedException(collection.Name, collection.OwningSchema!, operationName); }
        if (!database.Catalog.GetDocuments(collection.Id, null, operation.Context.Snapshot)
                .SequenceEqual(database.Catalog.GetDocuments(collection.Id, null, database.LatestSnapshot(operation.Context))))
        {
            DatabaseTransactionAbortedException.ThrowDocumentsChanged(collection.Name);
        }
        if (!database.Catalog.GetIndexes(collection.Id, operation.Context.Snapshot)
                .SequenceEqual(database.Catalog.GetIndexes(collection.Id, database.LatestSnapshot(operation.Context))))
        {
            DatabaseTransactionAbortedException.ThrowIndexesChanged(collection.Name);
        }
    }

    private static DatabaseType GetType(object? value) => value switch
    {
        bool => DatabaseType.Boolean,
        long => DatabaseType.Int64,
        decimal => DatabaseType.Decimal,
        string => DatabaseType.String,
        JsonElement => DatabaseType.Json,
        _ => DatabaseType.Null,
    };

    [global::System.Diagnostics.DebuggerDisplay("EvaluatedRow")]
    [global::System.Diagnostics.DebuggerTypeProxy(typeof(global::Assimalign.Cohesion.Database.Documents.Internal.DocumentPlanExecutor.EvaluatedRow.DebugView))]
    private sealed record EvaluatedRow(object?[] Values, DocumentEvaluationContext Document, IReadOnlyList<DocumentEvaluationContext>? Group, int Ordinal)
    {
        internal object?[] OrderKeys { get; set; } = [];
        internal long RetainedBytes { get; set; }

        private sealed class DebugView
        {
            private readonly global::Assimalign.Cohesion.Database.Documents.Internal.DocumentPlanExecutor.EvaluatedRow _target;

            public DebugView(global::Assimalign.Cohesion.Database.Documents.Internal.DocumentPlanExecutor.EvaluatedRow value)
            {
                _target = value;
            }

            public object?[] Values => _target.Values;
            public global::Assimalign.Cohesion.Database.Documents.Internal.DocumentEvaluationContext Document => _target.Document;
            public global::System.Collections.Generic.IReadOnlyList<global::Assimalign.Cohesion.Database.Documents.Internal.DocumentEvaluationContext>? Group => _target.Group;
            public int Ordinal => _target.Ordinal;
        }
    }

    private sealed class TupleComparer : IComparer<object?[]>
    {
        internal static TupleComparer Instance { get; } = new();
        public int Compare(object?[]? left, object?[]? right)
        {
            if (left is null) { return right is null ? 0 : -1; }
            if (right is null) { return 1; }
            for (int i = 0; i < Math.Min(left.Length, right.Length); i++)
            {
                int comparison = DocumentExpressionEvaluator.Compare(left[i], right[i]);
                if (comparison != 0) { return comparison; }
            }
            return left.Length.CompareTo(right.Length);
        }
    }
}

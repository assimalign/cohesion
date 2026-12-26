using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;

using Assimalign.Cohesion.Database.Documents.Language;

namespace Assimalign.Cohesion.Database.Documents.Internal;

internal sealed partial class DocumentPlanner
{
    // Reuse the allocation-free expression test. A JOIN alone selects the
    // nested pipeline but does not need another binding walk.
    private static bool MayContainSearch(OqlExpression expression)
    {
        if (expression is not OqlSelectExpression query) { return expression is OqlUpdateExpression or OqlDeleteExpression; }
        if (HasSubquery(query.Predicate) || HasSubquery(query.Having) || HasSubquery(query.Source)) { return true; }
        for (int i = 0; i < query.Windows.Count; i++) { if (HasSubquery(query.Windows[i])) { return true; } }
        for (int i = 0; i < query.Projections.Count; i++) { if (HasSubquery(query.Projections[i].Expression)) { return true; } }
        for (int i = 0; i < query.OrderBy.Count; i++) { if (HasSubquery(query.OrderBy[i].Expression)) { return true; } }
        for (int i = 0; i < query.GroupBy.Count; i++) { if (HasSubquery(query.GroupBy[i])) { return true; } }
        for (int i = 0; i < query.Bindings.Count; i++) { if (HasSubquery(query.Bindings[i].Expression)) { return true; } }
        return false;
    }

    private DocumentStatementPlan BindSearch(OqlExpression statement, DocumentStatementPlan plan)
    {
        var select = statement as OqlSelectExpression;
        var (source, predicate) = statement switch
        {
            OqlUpdateExpression update => (DocumentSourceName.Of(update.Collection, update.Alias), update.Predicate),
            OqlDeleteExpression delete => (DocumentSourceName.Of(delete.Collection, delete.Alias), delete.Predicate),
            _ => (DocumentSourceName.Of(select!), select!.Predicate),
        };
        var join = plan as DocumentJoinPlan;
        var input = join?.Input ?? plan;
        var inputs = new List<DocumentSearchInput>();
        var scores = new Dictionary<OqlCallExpression, string>();
        var memory = new DocumentAggregateMemory(_catalog.IndexBuildMemoryBudget, _cancellationToken);
        Visit(predicate, filter: true, mandatory: true);
        foreach (var child in NestedChildren(statement))
        {
            if (child == predicate) { continue; }
            bool allowScore = select is not null && (select.Projections.Any(p => p.Expression == child) ||
                select.OrderBy.Any(o => o.Expression == child));
            Visit(child, allowScore: allowScore);
        }
        if (inputs.Count == 0) { return plan; }

        bool rankOrdered = false;
        int? topK = null;
        if (input is DocumentPlan { Logical: var logical } && inputs.Count == 1 && inputs[0].Mandatory &&
            predicate == inputs[0].Predicate &&
            !logical.IsGrouped && !logical.Query.IsDistinct && !HasWindows(logical.Query) && logical.Query.Bindings.Count == 0 &&
            logical.Query.OrderBy is [{ Descending: true, Expression: OqlCallExpression { Name: "SEARCH_SCORE" } }])
        {
            rankOrdered = true;
            if (logical.Limit is long limit && limit <= int.MaxValue - logical.Offset)
            { topK = (int)(limit + logical.Offset); }
        }

        DocumentStatementPlan result = input switch
        {
            DocumentPlan stored => stored with { Access = Search(stored.Access) },
            DocumentUpdatePlan update => update with { Access = Search(update.Access) },
            DocumentDeletePlan delete => delete with { Access = Search(delete.Access) },
            _ => throw new DocumentPlanningException("CD01059", ErrorMessages.SearchReceiver, statement.Location),
        };
        return join is null ? result : join with { Input = result };

        DocumentSearchPath Search(DocumentAccessPath chosen)
        {
            var access = WithoutOrder(chosen);
            if (access is DocumentIndexPath index)
            {
                // An index leaves out hits of a mandatory search where it has fewer entries.
                if (inputs.Any(search => search.Mandatory)) { access = Estimated(index); }
                else if (input is DocumentPlan stored) { access = WithoutBroadRange(stored.Logical, index); }
            }
            return new(access, inputs, scores, rankOrdered, topK, memory.Bytes) { IdentityRange = access.IdentityRange };
        }

        void Visit(OqlExpression? node, bool filter = false, bool mandatory = false, bool allowScore = false,
            DocumentBindingScope? locals = null)
        {
            if (node is null or OqlSubqueryExpression) { return; }
            _cancellationToken.ThrowIfCancellationRequested();
            System.Runtime.CompilerServices.RuntimeHelpers.EnsureSufficientExecutionStack();
            if (node is OqlCallExpression { Name: "SEARCH" } search)
            {
                if (!filter || search.Arguments[0] is not OqlPathExpression { Segments.Count: > 0 } receiver ||
                    receiver.Segments[0].Name is not string alias || DocumentBindingScope.Resolve(locals, alias, out _) is not null)
                { throw new DocumentPlanningException("CD01059", ErrorMessages.SearchReceiver, search.Location); }
                var collection = input switch
                {
                    DocumentPlan stored when alias == source => stored.Collection,
                    DocumentUpdatePlan update when alias == source => update.Collection,
                    DocumentDeletePlan delete when alias == source => delete.Collection,
                    _ => join?.Collections.FirstOrDefault(pair => pair.Key.Variable == alias && !pair.Key.IsNest).Value ?? default,
                };
                if (collection.Id == Guid.Empty || select?.Unnest.Any(binding => binding.Variable == alias) == true)
                { throw new DocumentPlanningException("CD01059", ErrorMessages.SearchReceiver, receiver.Location); }
                inputs.Add(BindSearchInput(search, alias, alias != source, collection, IndexPath(receiver, alias),
                    mandatory && alias == source, memory));
                return;
            }
            if (node is OqlCallExpression { Name: "SEARCH_SCORE" } score)
            {
                string? alias = score.Arguments switch
                {
                    [] when inputs.Count == 1 => inputs[0].Alias,
                    [OqlPathExpression { Segments: [{ Name: var name }] }] => name,
                    _ => null,
                };
                if (!allowScore || alias is null || DocumentBindingScope.Resolve(locals, alias, out _) is not null || !inputs.Any(i => i.Alias == alias))
                { throw new DocumentPlanningException("CD01060", ErrorMessages.SearchScoreReceiver, score.Location); }
                scores[score] = alias;
                return;
            }
            if (node is OqlQuantifiedExpression quantified)
            {
                Visit(quantified.Collection, filter, false, allowScore, locals);
                Visit(quantified.Predicate, filter, false, allowScore, new DocumentBindingScope(quantified.Variable, locals));
                return;
            }
            if (node is OqlComprehensionExpression comprehension)
            {
                Visit(comprehension.Collection, filter, false, allowScore, locals);
                var inner = new DocumentBindingScope(comprehension.Variable, locals);
                Visit(comprehension.Projection, filter, false, allowScore, inner);
                Visit(comprehension.Predicate, filter, false, allowScore, inner);
                return;
            }
            foreach (var child in NestedChildren(node))
            { Visit(child, filter, mandatory && node is OqlBinaryExpression { Operator: "AND" }, allowScore, locals); }
        }
    }

    // The access that finds the documents of the condition, whatever the order of the rows asks for.
    private static DocumentAccessPath WithoutOrder(DocumentAccessPath access) => access switch
    {
        DocumentOrderingPath ordering => WithoutOrder(ordering.Input),
        DocumentDeferredPath deferred => WithoutOrder(deferred.Input),
        DocumentExactSpatialPath exact => WithoutOrder(exact.Input),
        DocumentExactDistancePath exact => WithoutOrder(exact.Input),
        DocumentSpatialNearestPath or DocumentVectorPath => new DocumentScanPath { IdentityRange = access.IdentityRange },
        _ => access,
    };

    private DocumentSearchInput BindSearchInput(OqlCallExpression call, string alias, bool joined, DocumentCollectionMetadata collection,
        string? path, bool mandatory, DocumentAggregateMemory memory)
    {
        var argument = call.Arguments[1];
        string? text = argument switch
        {
            OqlLiteralExpression { Value: string value } => value,
            OqlParameterExpression parameter => new DocumentExpressionEvaluator(null, _parameters, _cancellationToken).Parameter(parameter.Name) as string,
            _ => null,
        };
        if (text is null) { throw new DocumentPlanningException("CD02029", ErrorMessages.SearchArgument, argument.Location); }
        string? requested = null;
        if (call.Arguments.Count == 3)
        {
            if (call.Arguments[2] is not OqlObjectExpression
                { Members: [{ Key: "index", Value: OqlLiteralExpression { Value: string indexName } }] })
            { throw new DocumentPlanningException("CD02029", ErrorMessages.SearchArgument, call.Arguments[2].Location); }
            requested = indexName;
        }
        memory.Charge(512L + 96L * text.Length);
        var parser = new DocumentSearchQuery(text, argument, _cancellationToken);
        var clauses = parser.Parse(path);
        foreach (var index in _catalog.GetIndexes(collection.Id, _snapshot))
        {
            if (index.AnalyzerId == 0 || requested is not null && requested != index.Name ||
                clauses.Any(term => term.Path is not null && !index.Paths.Contains(term.Path))) { continue; }
            return new DocumentSearchInput(call, alias, joined, index, parser.Compile(clauses, index, memory), mandatory);
        }
        throw new DocumentPlanningException("CD01058", string.Format(CultureInfo.CurrentCulture,
            ErrorMessages.SearchIndexRequired, collection.Name), call.Location);
    }
}

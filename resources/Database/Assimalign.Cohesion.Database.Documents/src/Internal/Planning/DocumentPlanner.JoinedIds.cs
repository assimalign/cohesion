using System;
using System.Collections.Generic;
using System.Linq;

using Assimalign.Cohesion.Database.Documents.Language;

namespace Assimalign.Cohesion.Database.Documents.Internal;

// FROM orders AS o LEFT JOIN customers AS c ON META(c).id = o.customerId WHERE c.name = 'x'
//
// An order counts only when it names a customer that the WHERE accepts, and an index can find a few of those.
// Their ids are then a list that limits the orders, as a written condition does:
// o.customerId IN (SELECT RAW META(c).id FROM customers AS c WHERE c.name = 'x'). The executor reads the list
// first and chooses the access with it. The list decides what is read. The join and the WHERE decide the rows.
internal sealed partial class DocumentPlanner
{
    private const int mostJoinedIds = 512;

    private DocumentPlan PlanFirstSource(OqlSelectExpression query,
        IReadOnlyDictionary<OqlJoinExpression, DocumentCollectionMetadata> collections, IReadOnlySet<string>? outerNames)
    {
        var plan = Plan(query, outerNames);
        Dictionary<OqlJoinExpression, OqlExpression>? conditions = null;
        Collect(query.Predicate);
        return conditions is null ? plan : LimitByJoins(plan, query, conditions, collections, outerNames);

        // What the WHERE asks of each joined document alone.
        void Collect(OqlExpression? condition)
        {
            if (condition is OqlBinaryExpression { Operator: "AND" } and) { Collect(and.Left); Collect(and.Right); return; }
            if (condition is null || FindJoin(query, ComparedSource(condition)) is not { } join) { return; }
            conditions ??= [];
            conditions[join] = conditions.TryGetValue(join, out var others) ? new OqlBinaryExpression(others, "AND", condition) : condition;
        }
    }

    private DocumentPlan LimitByJoins(DocumentPlan plan, OqlSelectExpression query, Dictionary<OqlJoinExpression, OqlExpression> conditions,
        IReadOnlyDictionary<OqlJoinExpression, DocumentCollectionMetadata> collections, IReadOnlySet<string>? outerNames)
    {
        // What the statement reads without a list.
        double read = Documents(plan);
        if (read < FewDocuments) { return plan; }
        string first = DocumentSourceName.Of(query);
        var lists = new Dictionary<string, List<(OqlJoinExpression Join, DocumentPlan Ids)>>(StringComparer.Ordinal);
        // The key of a join can belong to the document of an earlier join, so the last join comes first.
        for (int position = query.Bindings.Count - 1; position >= 0; position--)
        {
            _cancellationToken.ThrowIfCancellationRequested();
            if (query.Bindings[position] is not OqlJoinExpression { IsNest: false } join) { continue; }
            var condition = conditions.GetValueOrDefault(join);
            if (condition is null && !lists.ContainsKey(join.Variable)) { continue; }
            var owner = FindJoin(query, SourceOf(join.Expression));
            string source = owner?.Variable ?? first;
            if (!CanSeek(owner is null ? plan.Collection : collections[owner], source, join.Expression)) { continue; }
            var receiver = new OqlPathExpression([new OqlPathSegment(join.Variable, null)]);
            var select = new OqlSelectExpression(join.Collection, join.Variable, [new OqlProjection(new OqlMetaExpression([receiver], "id"), null)],
                condition, [], null, [], isDistinct: false, isValue: true);
            var logical = CreateLogicalPlan(select, _cancellationToken) with { ReadsContent = ReadsContent(select, null) };
            var ids = Limit(PlanAccess(logical, collections[join], null, null), join.Variable, null, MostOf(join));
            if (condition is null && ids.Access is not DocumentDeferredPath) { continue; }
            if (!lists.TryGetValue(source, out var limits)) { lists.Add(source, limits = []); }
            limits.Add((join, ids));
        }
        return Limit(plan, first, outerNames, null);

        // The most ids of a joined document that limit the source that names it. Null stands for the first source.
        double? MostOf(OqlJoinExpression? join)
        {
            if (join is null) { return null; }
            return FindJoin(query, SourceOf(join.Expression)) is { } owner
                ? MostIds(collections[owner], _catalog.GetDocumentCount(collections[owner].Id), collections[join], MostOf(owner), null)
                : MostIds(plan.Collection, read, collections[join], null, plan.Logical);
        }

        // The number of ids up to which reading them first costs less than what is read without them. Each id costs
        // its document, a seek and its share of the source. A source that is itself a list of ids helps up to a number
        // of rows only. A page without an order ends when it is full, which without the ids is after rows * joined / ids
        // documents.
        double MostIds(DocumentCollectionMetadata source, double documents, DocumentCollectionMetadata target, double? rows, DocumentLogicalPlan? logical)
        {
            double joined = _catalog.GetDocumentCount(target.Id);
            double each = 2 + _catalog.GetDocumentCount(source.Id) / joined;
            double most = Math.Min(mostJoinedIds, Math.Min(read, documents) / each);
            if (rows is { } useful) { most = Math.Min(most, useful * joined / documents); }
            if (logical is { Limit: { } limit } && DocumentPlanExecutor.Streams(logical)) { most = Math.Min(most, Math.Sqrt((limit + logical.Offset) * joined / each)); }
            return most;
        }

        // An id is the name of its document. For another value an index has to find the documents that hold it.
        bool CanSeek(DocumentCollectionMetadata collection, string source, OqlExpression key) => key is OqlMetaExpression { Member: "id" } ||
            key is OqlPathExpression path && IndexPath(path, source) is { } name &&
            _catalog.GetIndexes(collection.Id, _snapshot).Any(index => index.Paths.Contains(name));

        DocumentPlan Limit(DocumentPlan plan, string source, IReadOnlySet<string>? outerNames, double? rows)
        {
            if (!lists.TryGetValue(source, out var limits)) { return plan; }
            double documents = Documents(plan);
            if (documents < FewDocuments) { return plan; }
            var query = plan.Logical.Query;
            var predicate = query.Predicate;
            foreach (var (join, ids) in limits)
            {
                int most = (int)MostIds(plan.Collection, documents, ids.Collection, rows, plan.Logical);
                // The executor counts ids that wait for a list of their own.
                if (ids.Access is not DocumentDeferredPath && !(Counted(ids.Access) <= most)) { continue; }
                var subquery = new OqlSubqueryExpression(ids.Logical.Query);
                _queries!.Add(subquery, new DocumentNestedQueryPlan(ids with { Logical = ids.Logical with { MostRows = most } }, CacheForStatement: true, "JOIN", new HashSet<string>()));
                var list = new OqlInExpression(join.Expression, subquery);
                predicate = predicate is null ? list : new OqlBinaryExpression(predicate, "AND", list);
            }
            if (ReferenceEquals(predicate, query.Predicate)) { return plan; }
            var limited = new OqlSelectExpression(query.Collection, query.Alias, query.Projections, predicate, query.GroupBy, query.Having, query.OrderBy,
                query.IsDistinct, query.IsValue, query.Limit, query.Offset, query.Location, query.Unnest, source: query.Source,
                bindings: query.Bindings == query.Unnest ? null : query.Bindings, isAliasImplicit: query.IsAliasImplicit);
            var access = PlanAccess(plan.Logical with { Query = limited }, plan.Collection, outerNames, null).Access;
            if (access is DocumentDeferredPath deferred)
            {
                access = deferred with { IsLimitedByJoin = true, HasOuterValues = plan.Access is DocumentDeferredPath { HasOuterValues: true } };
            }
            return plan with { Access = access };
        }
    }

    // Now that the ids are known, they decide what is read only when they surely lead to fewer documents than the
    // conditions of the statement do. A long list was sampled, and one id can belong to most of the documents.
    private DocumentAccessPath ChooseLimitedAccess(DocumentPlan plan, DocumentDeferredPath deferred)
    {
        var written = PlanAccess(plan.Logical, plan.Collection, deferred.OuterNames, null).Access;
        var limited = PlanAccess(deferred.Logical!, plan.Collection, deferred.OuterNames, null).Access;
        // A document that an index names costs up to three times as much as the next one of the collection.
        if (CountUpTo(limited, _catalog.GetDocumentCount(plan.Collection.Id) / 3) is not { } counted) { return written; }
        return CountUpTo(written, Expected(counted)!.Value) ?? counted;
    }

    // The access with the exact number of its documents. Null when they are more than this many or nobody can count them.
    private DocumentAccessPath? CountUpTo(DocumentAccessPath access, long most)
    {
        if (access is DocumentIndexPath { Estimate: not { IsComplete: true } } path)
        { access = Counted(path, (int)Math.Min(most + 1, int.MaxValue), isSample: false); }
        return Expected(access) <= most ? access : null;
    }

    // The documents that a plan reads, or its whole collection when nobody knows them.
    private double Documents(DocumentPlan plan) => Counted(plan.Access) ?? _catalog.GetDocumentCount(plan.Collection.Id);

    private long? Counted(DocumentAccessPath access) => access switch
    {
        DocumentDeferredPath deferred => Counted(deferred.Input),
        DocumentOrderingPath ordering => Counted(ordering.Input),
        // An access that needed no comparison has not counted its documents.
        DocumentIndexPath path => Expected(Estimated(path)),
        _ => Expected(access),
    };

    // The source whose document alone a condition compares with constants. A missing document does not pass such a condition.
    private static string? ComparedSource(OqlExpression condition) => condition switch
    {
        OqlBinaryExpression { Operator: "=" or "<" or "<=" or ">" or ">=" } comparison =>
            IsConstant(comparison.Right) ? SourceOf(comparison.Left) : IsConstant(comparison.Left) ? SourceOf(comparison.Right) : null,
        OqlBetweenExpression { Negated: false } between when IsConstant(between.Lower) && IsConstant(between.Upper) => SourceOf(between.Operand),
        OqlInExpression { Negated: false } membership when DocumentExpressionEvaluator.IsFixedList(membership) => SourceOf(membership.Operand),
        OqlLikeExpression { Negated: false } like when IsConstant(like.Pattern) && (like.Escape is null || IsConstant(like.Escape)) => SourceOf(like.Operand),
        _ => null,
    };

    // The source that a value names: o in o.customerId and in META(o).id.
    private static string? SourceOf(OqlExpression value) => value switch
    {
        OqlPathExpression { Segments: [var source, _, ..] } => source.Name,
        OqlMetaExpression { Member: "id", Arguments: [OqlPathExpression { Segments: [var receiver] }] } => receiver.Name,
        _ => null,
    };

    private static OqlJoinExpression? FindJoin(OqlSelectExpression query, string? name)
    {
        for (int index = 0; index < query.Bindings.Count; index++)
        {
            if (query.Bindings[index] is OqlJoinExpression { IsNest: false } join && join.Variable == name) { return join; }
        }
        return null;
    }
}

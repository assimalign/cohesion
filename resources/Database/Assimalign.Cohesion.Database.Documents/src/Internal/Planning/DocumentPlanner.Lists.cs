using System.Collections.Generic;
using System.Linq;

using Assimalign.Cohesion.Database.Documents.Language;

namespace Assimalign.Cohesion.Database.Documents.Internal;

internal sealed partial class DocumentPlanner
{
    // Chooses the access of a plan again, now that the lists its subqueries supply have been read.
    internal DocumentStatementPlan ChooseAccess(DocumentStatementPlan plan, DocumentDeferredPath deferred) => plan switch
    {
        DocumentPlan select => PlanAccess(deferred.Logical!, select.Collection, deferred.OuterNames, null),
        DocumentUpdatePlan { Statement: var update } write => write with
        { Access = ChooseWriteAccess(write.Collection, update.Predicate, DocumentSourceName.Of(update.Collection, update.Alias)) },
        DocumentDeletePlan { Statement: var delete } write => write with
        { Access = ChooseWriteAccess(write.Collection, delete.Predicate, DocumentSourceName.Of(delete.Collection, delete.Alias)) },
        _ => plan,
    };

    private DocumentAccessPath ChooseWriteAccess(DocumentCollectionMetadata collection, OqlExpression? predicate, string alias)
    {
        var access = ChooseAccess(predicate, alias, _catalog.GetIndexes(collection.Id, _snapshot), out _, out var lists);
        return lists is null ? access : new DocumentDeferredPath(access, lists, null, null);
    }

    // The ids that the predicate allows, where it names them. No id at all also stands for a predicate
    // that no document can match. Without a name the answer is null.
    private IReadOnlyList<string>? Identities(OqlExpression? predicate, string? alias)
    {
        switch (predicate)
        {
            case OqlBinaryExpression { Operator: "AND" } and:
                var left = Identities(and.Left, alias);
                var right = Identities(and.Right, alias);
                return left is null || right is not null && right.Count < left.Count ? right : left;
            case OqlBinaryExpression { Operator: "=" } equality:
                var constant = IsIdentity(equality.Left, alias) ? equality.Right : IsIdentity(equality.Right, alias) ? equality.Left : null;
                if (constant is null || !IsConstant(constant) || !TryEvaluateBound(constant, alias, out var value)) { return null; }
                return value is string id ? [id] : [];
            // The operand is a value that is read without an error, so an empty list decides the predicate.
            case OqlInExpression { Negated: false, Operand: OqlPathExpression or OqlMetaExpression } membership:
                if (List(membership) is not { } list) { return null; }
                if (IsIdentity(membership.Operand, alias)) { return list.Scalars.OfType<string>().ToArray(); }
                return list.Scalars.Length == 0 && list.Composites.Count == 0 ? [] : null;
            default:
                return null;
        }
    }

    private static bool IsIdentity(OqlExpression expression, string? alias)
        => expression is OqlMetaExpression { Member: "id" } meta && IsLocalMetadata(meta, alias);

    // The values of a list, when no document changes them. Null as well when the statement walks the
    // list because it has no room for a table.
    private DocumentInList? List(OqlInExpression expression)
    {
        if (_inLists is not null && _inLists.TryGetValue(expression, out var prepared)) { return prepared; }
        // A statement reads its lists before it is planned. A planner on its own reads them here.
        return DocumentExpressionEvaluator.IsFixedList(expression)
            ? new DocumentExpressionEvaluator(null, _parameters, _cancellationToken).ReadList(expression, null) : null;
    }

    // Conditions whose list a subquery supplies once for the statement, where its values could name
    // documents or seek an index.
    private List<OqlInExpression>? DeferredLists(OqlExpression? predicate, string? alias, IReadOnlyList<DocumentIndexMetadata> indexes,
        IReadOnlySet<string>? variables, List<(string Path, string Operator, object Value)> predicates)
    {
        List<OqlInExpression>? lists = null;
        foreach (var conjunct in Conjuncts(predicate))
        {
            if (conjunct is not OqlInExpression { Negated: false, Array: OqlSubqueryExpression subquery } membership ||
                !_queries!.TryGetValue(subquery, out var query) || !query.CacheForStatement) { continue; }
            if (IsIdentity(membership.Operand, alias) || membership.Operand is OqlPathExpression path &&
                !IsVariablePath(path, variables) && IndexPath(path, alias) is { } name && indexes.Any(index => Reaches(index, name)))
            { (lists ??= []).Add(membership); }
        }
        return lists;

        // An index can seek a key only when equalities fix all keys before it.
        bool Reaches(DocumentIndexMetadata index, string name)
        {
            if (index.AnalyzerId != 0 || index.Dimension != 0 || index.Spatial is not null) { return false; }
            foreach (var key in index.Paths)
            {
                if (key == name) { return true; }
                if (!predicates.Exists(term => term.Path == key && term.Operator == "=")) { return false; }
            }
            return false;
        }
    }
}

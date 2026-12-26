using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.Json;

using Assimalign.Cohesion.Database.Documents.Language;

namespace Assimalign.Cohesion.Database.Documents.Internal;

internal sealed partial class DocumentPlanner
{
    // Reads the documents around the subquery whose access is chosen for one run. Their names are in the
    // scope. Null while a statement is planned.
    private DocumentExpressionEvaluator? _outer;
    private DocumentBindingScope? _outerScope;
    private Dictionary<OqlInExpression, DocumentInList?>? _outerLists;
    private DocumentAggregateMemory.Reservation? _outerTables;
    private long _documents;

    // An access that finds more documents than this is of no use, so that no more of them are counted.
    private double _most = double.MaxValue;

    // Whether a value is the same for every document that the access reads. While the access is chosen for
    // one run of a subquery, the documents around the subquery are known as well. The variable of ANY hides
    // an outer name that it repeats.
    private bool IsKnown(OqlExpression expression, string? elementVariable = null)
        => IsConstant(expression, elementVariable is not null && DocumentBindingScope.Resolve(_outerScope, elementVariable, out _) is not null ? null : _outerScope);

    // The outer names of a select, without those that an UNNEST of its own hides.
    private static DocumentBindingScope? OuterScope(IReadOnlySet<string>? outerNames, IReadOnlySet<string>? variables)
    {
        DocumentBindingScope? scope = null;
        if (outerNames is null) { return scope; }
        foreach (string name in outerNames)
        { if (variables?.Contains(name) != true) { scope = new DocumentBindingScope(name, scope); } }
        return scope;
    }

    // Chooses the access of one run of a subquery with the values of the documents around it. Null when that
    // reads more than the access which was chosen without them.
    internal DocumentPlan? ChooseRunAccess(DocumentPlan plan, DocumentDeferredPath deferred, DocumentExpressionEvaluator outer)
    {
        _outer = outer;
        using var tables = outer.Memory.Reserve();
        _outerTables = tables;
        _documents = _catalog.GetDocumentCount(plan.Collection.Id);
        // A document that an index or an id names costs two to three times as much as the next one of the
        // collection.
        _most = Math.Min(_documents / 3.0, PageMatches(deferred.Logical!, _documents) ?? double.MaxValue);
        var logical = deferred.Logical!;
        if (deferred.IsLimitedByJoin)
        {
            // The plan has the better one of the ids of joined documents and the conditions of the statement. This run
            // looks for an access that finds fewer documents than that one.
            logical = plan.Logical;
            _most = Math.Min(_most, Expected(WithoutOrder(plan.Access)) ?? double.MaxValue);
        }
        var chosen = PlanAccess(logical, plan.Collection, deferred.OuterNames, null);
        if (deferred.IsLimitedByJoin && WithoutOrder(chosen.Access) is DocumentScanPath range && !(Expected(range) <= _most)) { return null; }
        if (chosen.Access is not DocumentOrderingPath { Consumed: not null } && IsBroad(WithoutOrder(chosen.Access))) { return null; }
        // The run keeps the values that it looks for. The tables were for the choice.
        tables.Rewind(Math.Min(tables.Bytes, ListedValueBytes(WithoutOrder(chosen.Access))));
        tables.Detach();
        return chosen;
    }

    // Whether an access finds so many documents that reading the collection costs less.
    private bool IsBroad(DocumentAccessPath access)
    {
        if (access is DocumentIndexPath { Estimate: { IsComplete: false } known, IsSampled: false } path && known.EntriesExamined <= _most)
        { access = Counted(path, (int)Math.Min(_most + 1, int.MaxValue)); }
        return access is DocumentIdentityPath or DocumentIndexPath or DocumentIntersectionPath && !(Expected(access) <= Math.Max(_most, 1));
    }

    private long ListedValueBytes(DocumentAccessPath access)
    {
        IEnumerable<object> values = access switch
        {
            DocumentIdentityPath named => named.Ids,
            DocumentIndexPath { List: { } list } => list.Values,
            DocumentIntersectionPath both => both.Inputs.SelectMany(input => input.List?.Values ?? []),
            _ => [],
        };
        return values.Sum(value => 8L + _outer!.Memory.ValueBytes(value));
    }

    // Whether the documents around the subquery supply a list. The statement has read every other one.
    private bool IsOuterList(OqlInExpression expression) => _outer is not null && _inLists?.ContainsKey(expression) != true;

    // The table of a list that no document of the collection changes. A choice builds it once. Null for a
    // list with more values than there are documents, or with no room, which the condition walks.
    private DocumentInList? OuterList(OqlInExpression expression, string? elementVariable)
    {
        if (_outerLists is not null && _outerLists.TryGetValue(expression, out var known)) { return known; }
        DocumentInList? list = null;
        if (CountItems() <= _documents)
        {
            // The run needs memory as well, and long values stay for all of it.
            long room = _outer!.Memory.Remaining / 2;
            using var memory = _outer.Memory.Reserve();
            list = _outer.ReadList(expression, memory);
            if (memory.Bytes > room) { list = null; }
            if (list is not null) { _outerTables!.Adopt(memory.Detach()); }
        }
        (_outerLists ??= new(ReferenceEqualityComparer.Instance)).Add(expression, list);
        return list;

        long? CountItems()
        {
            if (expression.Array is { } array)
            {
                return IsKnown(array, elementVariable) && TryEvaluateBound(array, null, out var items) &&
                    items is JsonElement { ValueKind: JsonValueKind.Array } known ? known.GetArrayLength() : null;
            }
            foreach (var value in expression.Values) { if (!IsKnown(value, elementVariable)) { return null; } }
            return expression.Values.Count;
        }
    }

    // Whether two equalities give one path different values, so that no document matches.
    private static bool HasConflict(List<(string Path, string Operator, object Value)> terms)
    {
        for (int left = 0; left < terms.Count; left++)
        {
            if (terms[left].Operator != "=") { continue; }
            for (int right = left + 1; right < terms.Count; right++)
            {
                if (terms[right].Operator == "=" && terms[right].Path == terms[left].Path && !terms[right].Value.Equals(terms[left].Value)) { return true; }
            }
        }
        return false;
    }

    // Whether a value of an outer document decides a condition for the whole collection, as NULL does for
    // every comparison. Reading a path or an id raises no error, so no document has to be tested.
    private bool IsNeverTrue(OqlExpression? expression, string? elementVariable = null)
    {
        switch (expression)
        {
            case OqlBinaryExpression { Operator: "=" or "<" or "<=" or ">" or ">=" } comparison:
                return IsRead(comparison.Left) && IsUnknown(comparison.Right) || IsRead(comparison.Right) && IsUnknown(comparison.Left);
            case OqlBetweenExpression { Negated: false } between:
                return IsRead(between.Operand) && IsKnown(between.Lower, elementVariable) && IsKnown(between.Upper, elementVariable) &&
                    TryEvaluateBound(between.Lower, null, out var lower) && TryEvaluateBound(between.Upper, null, out var upper) &&
                    (lower is null or DocumentMissing || upper is null or DocumentMissing);
            case OqlInExpression { Negated: false, Array: { } array } membership:
                return IsRead(membership.Operand) && IsKnown(array, elementVariable) && TryEvaluateBound(array, null, out var list) && !HasValue(list);
            case OqlLikeExpression { Negated: false } like:
                return IsRead(like.Operand) && IsKnown(like.Pattern, elementVariable) && (like.Escape is null || IsKnown(like.Escape, elementVariable)) &&
                    TryEvaluateBound(like.Pattern, null, out var pattern) && pattern is not string &&
                    (like.Escape is null || TryEvaluateBound(like.Escape, null, out _));
            // An ANY in another one is left alone, because the names of both hide outer names.
            case OqlQuantifiedExpression { IsEvery: false, Collection: OqlPathExpression } any when elementVariable is null:
                foreach (var conjunct in Conjuncts(any.Predicate)) { if (IsNeverTrue(conjunct, any.Variable)) { return true; } }
                return false;
            default:
                return false;
        }

        static bool IsRead(OqlExpression operand) => operand is OqlPathExpression or OqlMetaExpression;

        static bool HasValue(object? list)
        {
            if (list is not JsonElement { ValueKind: JsonValueKind.Array } items) { return false; }
            foreach (var item in items.EnumerateArray()) { if (item.ValueKind != JsonValueKind.Null) { return true; } }
            return false;
        }

        bool IsUnknown(OqlExpression value)
            => IsKnown(value, elementVariable) && TryEvaluateBound(value, null, out var known) && known is null or DocumentMissing;
    }

    // Whether a condition compares an id, or a path that an index can seek, with a value of a document around
    // the subquery. The access is worth another choice then for each run.
    private static bool HasOuterValues(OqlSelectExpression query, IReadOnlyList<DocumentIndexMetadata> indexes,
        IReadOnlySet<string>? variables, IReadOnlySet<string>? outerNames, DocumentBindingScope? outer)
    {
        if (outer is null || query.Predicate is null) { return false; }
        string alias = DocumentSourceName.Of(query);
        var terms = Fixed(query.Predicate, null);
        foreach (var conjunct in Conjuncts(query.Predicate))
        {
            if (Compared(conjunct, null) is not { } operand) { continue; }
            if (IsIdentity(operand, alias)) { return true; }
            if (Path(operand, null) is { } path && ReachesAny(indexes, path, terms)) { return true; }
        }
        if (query.Unnest.Count == 0 && !HasArrayPredicate(query.Predicate)) { return false; }
        foreach (var scope in ArrayScopes(query.Predicate, alias, variables, query.Unnest, outerNames))
        {
            foreach (var index in indexes)
            {
                if (index.Paths.Count == 0 && SeeksElement(index, scope.Source, scope.Variable, scope.Predicate)) { return true; }
            }
        }
        return false;

        bool SeeksElement(DocumentIndexMetadata index, OqlPathExpression source, string variable, OqlExpression predicate)
        {
            string? name = IndexPath(source, alias);
            bool isKey = false;
            foreach (var key in index.Keys) { isKey |= key.ArraySource is { } array && array == name && WhenImplied(key.When, predicate, variable); }
            if (!isKey) { return false; }
            var elementTerms = Fixed(predicate, variable);
            foreach (var conjunct in Conjuncts(predicate))
            {
                if (Compared(conjunct, variable) is { } operand && Path(operand, variable) is { } path && Reaches(index, path, terms, elementTerms)) { return true; }
            }
            return false;
        }

        string? Path(OqlExpression operand, string? element) => operand is OqlPathExpression path ? TermPath(path, alias, variables, element) : null;

        // The paths that one value or a list fixes, for the keys behind them.
        List<(string Path, string Operator, object Value)> Fixed(OqlExpression predicate, string? element)
        {
            var paths = new List<(string Path, string Operator, object Value)>();
            foreach (var conjunct in Conjuncts(predicate))
            {
                if (conjunct is OqlBinaryExpression { Operator: "=" } equality)
                {
                    if (IsFixed(equality.Right, element) && Path(equality.Left, element) is { } left) { paths.Add((left, "=", left)); }
                    if (IsFixed(equality.Left, element) && Path(equality.Right, element) is { } right) { paths.Add((right, "=", right)); }
                }
                else if (conjunct is OqlInExpression { Negated: false } membership && Path(membership.Operand, element) is { } listed)
                { paths.Add((listed, "=", listed)); }
            }
            return paths;
        }

        // The side of a condition that the value of an outer document limits.
        OqlExpression? Compared(OqlExpression expression, string? element) => expression switch
        {
            OqlBinaryExpression { Operator: "=" or "<" or "<=" or ">" or ">=" } comparison =>
                IsOuter(comparison.Right, element) ? comparison.Left : IsOuter(comparison.Left, element) ? comparison.Right : null,
            OqlBetweenExpression { Negated: false } between when IsFixed(between.Lower, element) && IsFixed(between.Upper, element) &&
                !(IsConstant(between.Lower) && IsConstant(between.Upper)) => between.Operand,
            OqlLikeExpression { Negated: false } like when IsOuter(like.Pattern, element) && (like.Escape is null || IsFixed(like.Escape, element)) => like.Operand,
            OqlInExpression { Negated: false } membership when IsOuterList(membership, element) => membership.Operand,
            _ => null,
        };

        // The variable of ANY hides an outer name that it repeats.
        bool IsFixed(OqlExpression expression, string? element)
            => IsConstant(expression, element is not null && DocumentBindingScope.Resolve(outer, element, out _) is not null ? null : outer);

        bool IsOuter(OqlExpression expression, string? element) => !IsConstant(expression) && IsFixed(expression, element);

        bool IsOuterList(OqlInExpression membership, string? element)
        {
            if (membership.Array is { } array) { return IsOuter(array, element); }
            bool isOuter = false;
            foreach (var value in membership.Values)
            {
                if (!IsFixed(value, element)) { return false; }
                isOuter |= !IsConstant(value);
            }
            return isOuter;
        }
    }

    // Whether an access is known to read few documents. EXPLAIN has counted every path, and a statement
    // counts one without an alternative here, so that both say the same.
    private bool ReadsFewDocuments(DocumentAccessPath access)
    {
        access = WithoutOrder(access);
        return Expected(access is DocumentIndexPath path ? Estimated(path) : access) < FewDocuments;
    }
}

using System.Collections.Generic;

using Assimalign.Cohesion.Database.Documents.Language;

namespace Assimalign.Cohesion.Database.Documents.Internal;

internal sealed partial class DocumentPlanner
{
    // Whether a select reads a part of its documents. Their number, their ids and their versions are in the
    // catalog. A path reads a part unless its first name is known to be something else.
    private bool ReadsContent(OqlSelectExpression query, IReadOnlySet<string>? outerNames)
    {
        if (query.Bindings.Count > 0 || query.GroupAs is not null) { return true; }

        // The names of the groups count from the projections on, and in the arguments of an aggregate as well.
        string source = DocumentSourceName.Of(query);
        DocumentBindingScope? groups = null;
        for (int index = 0; index < query.GroupAliases.Count; index++)
        { if (query.GroupAliases[index] is string alias && alias != source) { groups = new DocumentBindingScope(alias, groups); } }
        for (int index = 0; index < query.Projections.Count; index++)
        { if (query.Projections[index].Expression is OqlStarExpression || Reads(query.Projections[index].Expression, groups)) { return true; } }
        if (query.Predicate is not null && Reads(query.Predicate, null)) { return true; }
        foreach (var key in query.GroupBy) { if (Reads(key, null)) { return true; } }
        if (query.Having is not null && Reads(query.Having, groups)) { return true; }
        foreach (var window in query.Windows) { if (Reads(window.Specification, groups)) { return true; } }
        foreach (var order in query.OrderBy) { if (Reads(order.Expression, groups)) { return true; } }
        return false;

        // The cases of a plain select create no iterator.
        bool Reads(OqlExpression expression, DocumentBindingScope? names)
        {
            System.Runtime.CompilerServices.RuntimeHelpers.EnsureSufficientExecutionStack();
            switch (expression)
            {
                case OqlPathExpression path:
                    string? name = path.Segments.Count == 0 ? null : path.Segments[0].Name;
                    return name is null || DocumentBindingScope.Resolve(names, name, out _) is null && outerNames?.Contains(name) != true;
                case OqlMetaExpression or OqlLiteralExpression or OqlMissingExpression or OqlParameterExpression or
                    OqlStarExpression or OqlCallExpression { Arguments: [OqlStarExpression] }:
                    return false;
                case OqlBinaryExpression binary:
                    return Reads(binary.Left, names) || Reads(binary.Right, names);
                case OqlSubqueryExpression subquery:
                    return _queries is null || !_queries.TryGetValue(subquery, out var nested) ||
                        nested.OuterNames.Contains(source) && Names(subquery.Query, source);
                case OqlComprehensionExpression comprehension:
                    var each = new DocumentBindingScope(comprehension.Variable, names);
                    return Reads(comprehension.Collection, names) || Reads(comprehension.Projection, each) ||
                        comprehension.Predicate is not null && Reads(comprehension.Predicate, each);
                case OqlQuantifiedExpression quantified:
                    return Reads(quantified.Collection, names) ||
                        Reads(quantified.Predicate, new DocumentBindingScope(quantified.Variable, names));
            }
            foreach (var child in NestedChildren(expression)) { if (Reads(child, names)) { return true; } }
            return false;
        }
    }

    // Whether a nested query names the document of an outer source other than in META. A name of its own
    // that hides the source counts as well, which costs a read and changes no row.
    private static bool Names(OqlExpression expression, string source)
    {
        System.Runtime.CompilerServices.RuntimeHelpers.EnsureSufficientExecutionStack();
        if (expression is OqlMetaExpression) { return false; }
        if (expression is OqlPathExpression { Segments.Count: > 0 } path) { return path.Segments[0].Name == source; }
        if (expression is OqlSelectExpression { Source: null } select && select.Collection == source) { return true; }
        foreach (var child in NestedChildren(expression)) { if (Names(child, source)) { return true; } }
        return false;
    }
}

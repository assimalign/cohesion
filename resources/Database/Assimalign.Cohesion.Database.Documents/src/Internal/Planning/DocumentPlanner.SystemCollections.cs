using System;
using System.Collections.Generic;
using System.Linq;

using Assimalign.Cohesion.Database.Documents.Language;

namespace Assimalign.Cohesion.Database.Documents.Internal;

internal sealed partial class DocumentPlanner
{
    private DocumentSystemCollectionPlan PlanSystemCollection(OqlSelectExpression query, string name, IReadOnlySet<string>? outerNames)
    {
        var logical = CreateLogicalPlan(query, _cancellationToken, _parameters, _functions, outerNames);
        return name == DocumentSystemCollections.Fields
            ? new DocumentFieldSamplePlan(logical, FieldCollectionFilter(logical.Query, outerNames))
            : new DocumentSystemCollectionPlan(logical, name);
    }

    private SortedSet<string>? FieldCollectionFilter(OqlSelectExpression query, IReadOnlySet<string>? outerNames)
    {
        const string column = "COLLECTION_NAME";
        string alias = DocumentSourceName.Of(query);
        SortedSet<string>? filter = null;
        DocumentExpressionEvaluator? evaluator = null;
        foreach (var conjunct in Conjuncts(query.Predicate))
        {
            _cancellationToken.ThrowIfCancellationRequested();
            var names = conjunct switch
            {
                OqlBinaryExpression { Operator: "=" } equality =>
                    EqualNames(equality.Left, equality.Right) ?? EqualNames(equality.Right, equality.Left),
                OqlInExpression { Negated: false, Array: null } list when IsCollectionName(list.Operand) &&
                    list.Values.All(value => value is OqlLiteralExpression { Value: string }) =>
                    new SortedSet<string>(list.Values.Cast<OqlLiteralExpression>().Select(value => (string)value.Value!), StringComparer.Ordinal),
                _ => null,
            };
            if (names is null) { continue; }
            if (filter is null) { filter = names; }
            else { filter.IntersectWith(names); }
        }
        return filter;

        bool IsCollectionName(OqlExpression expression)
        {
            if (expression is not OqlPathExpression path) { return false; }
            return path.Segments.Count switch
            {
                1 => path.Segments[0].Name == column && alias != column &&
                    outerNames?.Contains(column) != true && !query.Bindings.Any(binding => binding.Variable == column),
                2 => path.Segments[0].Name == alias && path.Segments[1].Name == column,
                _ => false,
            };
        }

        SortedSet<string>? EqualNames(OqlExpression field, OqlExpression operand)
        {
            if (!IsCollectionName(field) || operand is not (OqlLiteralExpression or OqlParameterExpression)) { return null; }
            object? value;
            try
            {
                value = (evaluator ??= new DocumentExpressionEvaluator(alias, _parameters, _cancellationToken)).Evaluate(operand, default);
            }
            catch (DocumentPlanningException)
            {
                // Keep a failing operand in its original evaluation position.
                return null;
            }
            var names = new SortedSet<string>(StringComparer.Ordinal);
            if (value is string text) { names.Add(text); }
            return names;
        }
    }

    private static string? DescribeCollectionFilter(DocumentSystemCollectionPlan plan, string? detail)
        => plan is DocumentFieldSamplePlan { CollectionFilter: { } names }
            ? detail + "; collection_filter=[" + string.Join(", ", names.Select(name => "'" + name.Replace("'", "''", StringComparison.Ordinal) + "'")) + "]"
            : detail;
}

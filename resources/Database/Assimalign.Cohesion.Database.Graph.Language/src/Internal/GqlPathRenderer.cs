using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Text;

namespace Assimalign.Cohesion.Database.Graph.Language.Internal;

// Like label rendering, path and scalar rendering use explicit work stacks. Source spans
// and original spellings are not syntax: all semantic children are rendered from the AST.
internal static class GqlPathRenderer
{
    internal static string Render(GqlPathPattern path) => RenderObject(path);
    internal static string RenderExpression(GqlExpression expression) => RenderObject(expression);
    internal static string RenderComposite(GqlCompositeQuery query) => RenderObject(query);

    private static string RenderObject(object path)
    {
        var builder = new StringBuilder();
        var pending = new Stack<object>();
        bool renderWrites = false;
        pending.Push(path);
        while (pending.TryPop(out var item))
        {
            switch (item)
            {
                case string text: builder.Append(text); break;
                case GqlQueryExpression query:
                    if (query.IsExplain) { builder.Append("EXPLAIN "); }
                    if (query.Composite is { } pair) { pending.Push(pair); }
                    else
                    {
                        var stages = query.Stages;
                        for (int i = stages.Count - 1; i >= 0; i--)
                        {
                            if (!renderWrites && stages[i] is GqlCallStage call)
                            { renderWrites = call.ContainsWrites(); }
                            Push(i == 0 ? null : " ", stages[i]);
                        }
                    }
                    break;
                case GqlCompositeQuery composite:
                    Push("(", composite.Left, composite.Operator switch
                    {
                        GqlCompositeOperator.UnionAll => ") UNION ALL (",
                        GqlCompositeOperator.Except => ") EXCEPT (",
                        GqlCompositeOperator.ExceptAll => ") EXCEPT ALL (",
                        GqlCompositeOperator.Intersect => ") INTERSECT (",
                        GqlCompositeOperator.IntersectAll => ") INTERSECT ALL (",
                        GqlCompositeOperator.Otherwise => ") OTHERWISE (",
                        _ => ") UNION (",
                    }, composite.Right, ")");
                    break;
                case GqlMatchStage match:
                    if (match.Clause.Predicate is { } matchPredicate) { Push(" WHERE ", matchPredicate); }
                    if (match.Clause.Search is { } search)
                    {
                        Push(" SEARCH ", Name(search.Variable), " IN (", search.Kind == GqlSearchIndexKind.FullText ? "FULLTEXT" : "VECTOR",
                            " INDEX ", Name(search.Index), " FOR ", search.Query,
                            search.Predicate is null ? null : " WHERE ", search.Predicate, search.Limit is null ? null : " LIMIT ", search.Limit,
                            ")", search.Score is null ? null : " SCORE AS " + Name(search.Score));
                    }
                    for (int i = match.Clause.Paths.Count - 1; i >= 0; i--) { Push(i == 0 ? null : ", ", match.Clause.Paths[i]); }
                    // The prefix belongs before the paths on the LIFO work stack.
                    pending.Push(match.Clause.Optional ? "OPTIONAL MATCH " : "MATCH ");
                    break;
                case GqlLetStage let:
                    for (int i = let.Bindings.Count - 1; i >= 0; i--)
                    { var binding = let.Bindings[i]; Push(i == 0 ? null : ", ", Name(binding.Alias!), " = ", binding.Expression); }
                    pending.Push("LET ");
                    break;
                case GqlFilterStage filter: Push("FILTER ", filter.Predicate); break;
                case GqlForStage loop: Push("FOR ", Name(loop.Variable), " IN ", loop.List); break;
                case GqlCallStage call:
                    Push(call.Optional ? "OPTIONAL CALL" : "CALL",
                        call.ImportAll ? " (*)" : call.Imports is null ? null : " (" + string.Join(", ", call.Imports.Select(Name)) + ")",
                        " { ", call.Body, " }");
                    break;
                case GqlCompositeStage stage: Push("(", stage.Query, ")"); break;
                case GqlNextStage: builder.Append("NEXT"); break;
                case GqlInsertStage insertion:
                    for (int i = insertion.Paths.Count - 1; i >= 0; i--) { Push(i == 0 ? null : ", ", insertion.Paths[i]); }
                    pending.Push("INSERT ");
                    break;
                case GqlMergeStage merge when renderWrites: builder.Append(GqlMergeRenderer.Render(merge)); break;
                case GqlSetStage set when renderWrites: builder.Append("SET ").Append(GqlMergeRenderer.RenderSet(set.Items)); break;
                case GqlRemoveStage remove when renderWrites:
                    builder.Append("REMOVE ").AppendJoin(", ", remove.Items.Select(item => item switch
                    {
                        GqlRemovePropertyItem property => Name(property.Variable) + "." + Name(property.Property),
                        GqlRemoveLabelsItem labels => Name(labels.Variable) + ":" + string.Join(":", labels.Labels.Select(Name)),
                        _ => "<invalid>",
                    }));
                    break;
                case GqlDeleteStage delete when renderWrites:
                    builder.Append(delete.Detach ? "DETACH DELETE " : "DELETE ").AppendJoin(", ", delete.Variables.Select(Name));
                    break;
                case GqlReturnStage result:
                    if (result.Predicate is { } resultPredicate) { Push(" WHERE ", resultPredicate); }
                    if (result.Limit is { } limit) { Push(" LIMIT ", limit); }
                    if (result.Offset is { } offset) { Push(" OFFSET ", offset); }
                    if (result.OrderBy.Count != 0)
                    {
                        for (int i = result.OrderBy.Count - 1; i >= 0; i--)
                        {
                            var sort = result.OrderBy[i];
                            Push(i == 0 ? null : ", ", sort.Expression,
                                sort.Direction == GqlSortDirection.Descending ? " DESC" : " ASC",
                                sort.NullOrdering == GqlNullOrdering.First ? " NULLS FIRST" : sort.NullOrdering == GqlNullOrdering.Last ? " NULLS LAST" : null);
                        }
                        pending.Push(" ORDER BY ");
                    }
                    if (result.GroupBy is { } grouping)
                    {
                        if (grouping.Count == 0) { pending.Push("()"); }
                        for (int i = grouping.Count - 1; i >= 0; i--) { Push(i == 0 ? null : ", ", grouping[i]); }
                        pending.Push(" GROUP BY ");
                    }
                    if (result.ReturnStar) { pending.Push("*"); }
                    else
                    {
                        for (int i = result.Projections.Count - 1; i >= 0; i--)
                        {
                            var projection = result.Projections[i];
                            // Parsed unaliased column names are normalized source text. Retain
                            // that spelling so quoting/canonicalization cannot rename a column.
                            object value = projection.Alias is null && projection.Expression.Text is { } projectionText
                                ? projectionText : projection.Expression;
                            Push(i == 0 ? null : ", ", value, projection.Alias is null ? null : " AS " + Name(projection.Alias));
                        }
                    }
                    Push(result.IsWith ? "WITH " : "RETURN ", result.SetQuantifier == GqlSetQuantifier.Distinct ? "DISTINCT " : null);
                    break;
                case GqlPathPattern pattern:
                    if (pattern.Variable is { } variable) { builder.Append(Name(variable)).Append(" = "); }
                    if (pattern.Selector is { } selector)
                    {
                        // GROUPS belongs after the optional mode and PATH token.
                        builder.Append(selector.Kind == GqlPathSelectorKind.ShortestGroups
                            ? "SHORTEST " + selector.Count.ToString(CultureInfo.InvariantCulture) : selector.ToString());
                        builder.Append(' ');
                    }
                    if (pattern.Mode is { } mode) { builder.Append(mode.ToString().ToUpperInvariant()).Append(' '); }
                    if (pattern.Selector is not null || pattern.Mode is not null) { builder.Append("PATH "); }
                    if (pattern.Selector?.Kind == GqlPathSelectorKind.ShortestGroups) { builder.Append("GROUPS "); }
                    if (pattern.Predicate is null) { Push(new PathBody(pattern)); }
                    else { Push("(", new PathBody(pattern), ")"); }
                    break;
                case PathBody body:
                    if (body.Pattern.Predicate is { } predicate) { Push(" WHERE ", predicate); }
                    if (body.Pattern.Elements is { } elements)
                    { for (int i = elements.Count - 1; i >= 0; i--) { pending.Push(elements[i]); } }
                    else
                    {
                        for (int i = body.Pattern.Nodes.Count - 1; i >= 0; i--)
                        {
                            if (i < body.Pattern.Relationships.Count) { pending.Push(body.Pattern.Relationships[i]); }
                            pending.Push(body.Pattern.Nodes[i]);
                        }
                    }
                    break;
                case GqlPathNode node: pending.Push(node.Pattern); break;
                case GqlPathRelationship edge: pending.Push(edge.Pattern); break;
                case GqlParenthesizedPathPattern group:
                    Push(" (", new PathBody(group.Pattern), ")", group.Quantifier, " ");
                    break;
                case GqlNodePattern node:
                    Push("(", node.Variable is null ? null : Name(node.Variable), Labels(node.LabelExpression, node.Labels),
                        new PropertyMap(node.Properties), node.Predicate is null ? null : " WHERE ", node.Predicate, ")");
                    break;
                case GqlRelationshipPattern edge:
                    string left = edge.Direction is GqlPatternDirection.Incoming or GqlPatternDirection.LeftOrRight ? "<-[" : "-[";
                    string right = edge.Direction is GqlPatternDirection.Outgoing or GqlPatternDirection.LeftOrRight ? "]->" : "]-";
                    // ISO excludes {0}; the admitted Cypher zero-edge spelling is inside the filler.
                    bool zero = edge.Quantifier is { Max: 0 };
                    Push(left, edge.Variable is null ? null : Name(edge.Variable),
                        Labels(edge.LabelExpression, edge.Type is null ? [] : [edge.Type]), zero ? "*0" : null,
                        new PropertyMap(edge.Properties), edge.Predicate is null ? null : " WHERE ", edge.Predicate,
                        right, zero ? null : edge.Quantifier);
                    break;
                case GqlQuantifier quantifier:
                    builder.Append('{').Append(quantifier.Min.ToString(CultureInfo.InvariantCulture));
                    if (quantifier.Max != quantifier.Min)
                    { builder.Append(','); if (quantifier.Max is { } max) { builder.Append(max.ToString(CultureInfo.InvariantCulture)); } }
                    builder.Append('}');
                    break;
                case PropertyMap map:
                    if (map.Properties.Count != 0) { Push(" ", new MapBody(map.Properties)); }
                    break;
                case MapBody map:
                    Push("}");
                    var entries = map.Properties.ToArray();
                    for (int i = entries.Length - 1; i >= 0; i--)
                    { Push(i == 0 ? null : ", ", Name(entries[i].Key), ": ", entries[i].Value); }
                    Push("{");
                    break;
                case GqlExpression expression: Expression(expression); break;
                default: builder.Append("<invalid>"); break;
            }
        }
        return builder.ToString();

        void Push(params object?[] steps)
        { for (int i = steps.Length - 1; i >= 0; i--) { if (steps[i] is { } step) { pending.Push(step); } } }

        void Arguments(IReadOnlyList<GqlExpression> arguments, string name, bool distinct = false)
        {
            Push(")");
            for (int i = arguments.Count - 1; i >= 0; i--) { Push(i == 0 ? null : ", ", arguments[i]); }
            Push(name, "(", distinct ? "DISTINCT " : null);
        }

        void Expression(GqlExpression expression)
        {
            switch (expression)
            {
                case GqlLiteralExpression literal:
                    builder.Append(literal.Value switch
                    {
                        null => "NULL", bool value => value ? "TRUE" : "FALSE",
                        string value => "'" + value.Replace("'", "''", StringComparison.Ordinal) + "'",
                        double value => Floating(value),
                        IFormattable value => value.ToString(null, CultureInfo.InvariantCulture),
                        _ => "<invalid>",
                    });
                    break;
                case GqlVariableExpression variable: builder.Append(Name(variable.Variable)); break;
                case GqlParameterExpression parameter: builder.Append('$').Append(parameter.Name); break;
                case GqlPropertyExpression property: Push(Name(property.Variable), ".", Name(property.Property)); break;
                case GqlMemberExpression member: Push("(", member.Operand, ").", Name(member.Member)); break;
                case GqlSubscriptExpression subscript: Push("(", subscript.Operand, ")[", subscript.Index, "]"); break;
                case GqlPatternComprehensionExpression pattern:
                    Push("[", pattern.Pattern, pattern.Predicate is null ? null : " WHERE ", pattern.Predicate,
                        " | ", pattern.Projection, "]");
                    break;
                case GqlExistsExpression exists:
                    Push(" }");
                    for (int i = exists.MatchClauses.Count - 1; i >= 0; i--)
                    {
                        var clause = exists.MatchClauses[i];
                        if (clause.Predicate is not null) { Push(" WHERE ", clause.Predicate); }
                        for (int j = clause.Paths.Count - 1; j >= 0; j--)
                        { Push(j == 0 ? null : ", ", clause.Paths[j]); }
                        Push(i == 0 ? null : " ", clause.Optional ? "OPTIONAL MATCH " : "MATCH ");
                    }
                    Push("EXISTS { ");
                    break;
                case GqlReduceExpression reduce:
                    Push("reduce(", Name(reduce.Accumulator), " = ", reduce.Initial, ", ", Name(reduce.Variable),
                        " IN ", reduce.List, " | ", reduce.Body, ")");
                    break;
                case GqlListPredicateExpression predicate:
                    Push(predicate.Kind.ToString().ToLowerInvariant(), "(", Name(predicate.Variable), " IN ",
                        predicate.List, " WHERE ", predicate.Predicate, ")");
                    break;
                case GqlListSliceExpression slice: Push("(", slice.Operand, ")[", slice.From, "..", slice.To, "]"); break;
                case GqlListComprehensionExpression comprehension:
                    Push("[", Name(comprehension.Variable), " IN ", comprehension.List,
                        comprehension.Predicate is null ? null : " WHERE ", comprehension.Predicate,
                        comprehension.Projection is null ? null : " | ", comprehension.Projection, "]");
                    break;
                case GqlBinaryExpression binary: Push("(", binary.Left, " " + binary.Operator + " ", binary.Right, ")"); break;
                case GqlLogicalExpression logical:
                    Push(")");
                    for (int i = logical.Operands.Count - 1; i >= 0; i--)
                    { Push(i == 0 ? null : " " + logical.Operator.ToString().ToUpperInvariant() + " ", logical.Operands[i]); }
                    Push("(");
                    break;
                case GqlUnaryExpression unary: Push("(", unary.Operator, " ", unary.Operand, ")"); break;
                case GqlIsNullExpression test: Push("(", test.Operand, test.IsNegated ? " IS NOT NULL)" : " IS NULL)"); break;
                case GqlTruthTestExpression test:
                    Push("(", test.Operand, test.IsNegated ? " IS NOT " : " IS ", test.TruthValue is null ? "UNKNOWN" : test.TruthValue.Value ? "TRUE" : "FALSE", ")");
                    break;
                case GqlInExpression membership: Push("(", membership.Operand, " IN ", membership.List, ")"); break;
                case GqlStringPredicateExpression test:
                    Push("(", test.Left, test.Operator switch { GqlStringPredicateOperator.StartsWith => " STARTS WITH ", GqlStringPredicateOperator.EndsWith => " ENDS WITH ", _ => " CONTAINS " }, test.Right, ")");
                    break;
                case GqlLabeledPredicate labeled:
                    Push("(", Name(labeled.Variable), labeled.IsNegated ? " IS NOT LABELED " : " IS LABELED ", labeled.LabelExpression.ToString(), ")");
                    break;
                case GqlListExpression list:
                    Push("]");
                    for (int i = list.Items.Count - 1; i >= 0; i--) { Push(i == 0 ? null : ", ", list.Items[i]); }
                    Push("[");
                    break;
                case GqlMapExpression map: Push(new MapBody(map.Entries)); break;
                case GqlFunctionCallExpression call:
                    string name = GqlScalarFunctions.Signatures.First(pair => pair.Value.Function == call.Function).Key;
                    if (call.Function == GqlScalarFunction.Log && call.Arguments.Count == 2) { name = "log"; }
                    if (call.IsNiladic) { builder.Append(name.ToUpperInvariant()); }
                    else { Arguments(call.Arguments, name); }
                    break;
                case GqlNamedFunctionCallExpression call: Arguments(call.Arguments, call.Name.ToString(), call.Distinct); break;
                case GqlAggregateExpression aggregate:
                    if (aggregate.Operand is null) { Push("COUNT(*)"); }
                    else { Arguments([aggregate.Operand], aggregate.Function == GqlAggregateFunction.CollectList ? "COLLECT_LIST" : aggregate.Function.ToString().ToUpperInvariant(), aggregate.Distinct); }
                    break;
                case GqlCastExpression cast:
                    Push("CAST(", cast.Operand, " AS ", cast.Target switch
                    {
                        GqlCastType.Int32 => "INT", GqlCastType.Int64 => "BIGINT", GqlCastType.Float32 => "REAL",
                        GqlCastType.Float64 => "DOUBLE PRECISION", GqlCastType.Decimal => "DECIMAL", GqlCastType.String => "STRING",
                        GqlCastType.Boolean => "BOOLEAN", GqlCastType.Date => "DATE", _ => "ZONED DATETIME",
                    }, ")");
                    break;
                case GqlCoalesceExpression coalesce: Arguments(coalesce.Operands, "COALESCE"); break;
                case GqlNullIfExpression nullIf: Arguments([nullIf.Left, nullIf.Right], "NULLIF"); break;
                case GqlCaseExpression conditional:
                    Push(" END");
                    if (conditional.Otherwise is { } otherwise) { Push(" ELSE ", otherwise); }
                    for (int i = conditional.Alternatives.Count - 1; i >= 0; i--)
                    {
                        var alternative = conditional.Alternatives[i];
                        string comparison = conditional.Operand is null || alternative.Comparison == "=" ? "" : alternative.Comparison + " ";
                        Push(" WHEN ", comparison, comparison.StartsWith("IS", StringComparison.Ordinal) ? null : alternative.When, " THEN ", alternative.Then);
                    }
                    Push("CASE ", conditional.Operand);
                    break;
                default: builder.Append("<invalid>"); break;
            }
        }
    }

    private static string Name(string name) => "\"" + name.Replace("\"", "\"\"", StringComparison.Ordinal) + "\"";
    private static string Labels(GqlLabelExpression? expression, IReadOnlyList<string> names)
        => expression is not null ? ":" + expression : names.Count == 0 ? "" : ":" + string.Join("&", names.Select(Name));
    private static string Floating(double value)
    {
        string text = value.ToString("R", CultureInfo.InvariantCulture);
        return text.Contains('.') || text.Contains('E') ? text : text + ".0";
    }

    private readonly record struct PathBody(GqlPathPattern Pattern);
    private readonly record struct PropertyMap(IReadOnlyDictionary<string, GqlExpression> Properties);
    private readonly record struct MapBody(IEnumerable<KeyValuePair<string, GqlExpression>> Properties);
}

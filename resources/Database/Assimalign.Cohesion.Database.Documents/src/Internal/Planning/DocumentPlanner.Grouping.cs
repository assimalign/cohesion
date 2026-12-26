using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Runtime.CompilerServices;
using System.Text.Json;

using Assimalign.Cohesion.Database.Documents.Language;
using Assimalign.Cohesion.Database.Types;

namespace Assimalign.Cohesion.Database.Documents.Internal;

internal sealed partial class DocumentPlanner
{
    private const int comparedAggregates = 64;

    private static DatabaseType GroupProjectionType(OqlExpression expression, OqlSelectExpression query, DocumentFunctionCatalog functions)
    {
        if (expression is OqlPathExpression { Segments.Count: 1 } path)
        {
            string? name = path.Segments[0].Name;
            if (query.GroupAs is not null && name == query.GroupAs) { return DatabaseType.Json; }
            for (int index = 0; index < query.GroupAliases.Count; index++)
            { if (query.GroupAliases[index] == name) { return StaticType(query.GroupBy[index], functions); } }
        }
        return StaticType(expression, functions);
    }

    private static bool EquivalentGroupedExpression(OqlExpression left, OqlExpression right, OqlSelectExpression query,
        IReadOnlySet<string>? variables, DocumentBindingScopes scopes)
    {
        // Do not capture a new group-frame local in ordinary planning's existing lambdas:
        // even one additional closure slot would change its pinned allocation measurements.
        var bound = scopes.FindGroup(query);
        return EquivalentExpression(left, right, query, variables, scopes, bound, bound);
    }

    // An expression that repeats a key shows the value of the key, and a path that goes on behind a key a part of it.
    private static bool IsGroupKey(OqlExpression expression, OqlSelectExpression query, IReadOnlySet<string>? variables,
        DocumentBindingScopes scopes, DocumentBindingScope? bound)
    {
        bool repeats = false;
        for (int index = 0; index < query.GroupBy.Count; index++)
        {
            var key = query.GroupBy[index];
            if (!EquivalentExpression(key, expression, query, variables, scopes, rightScope: bound)) { continue; }
            if (HaveSameDigits(key, expression)) { scopes.Grouping!.AddKey(expression, index); return true; }
            repeats = true;
        }
        // It equals the key and prints other digits, so it is computed from the row.
        if (repeats) { scopes.Grouping!.ReadsRow = true; }
        if (expression is not OqlPathExpression path) { return repeats; }
        int part = FindKeyBefore(path, query, variables, out int start);
        if (part >= 0) { scopes.Grouping!.AddKeyPart(path, part, start); }
        return part >= 0;
    }

    // Finds the key that a path begins with, and the first step of the path behind it. The caller has excluded local variables.
    private static int FindKeyBefore(OqlPathExpression path, OqlSelectExpression query, IReadOnlySet<string>? variables, out int start)
    {
        start = 0;
        for (int index = 0; index < query.GroupBy.Count; index++)
        {
            if (query.GroupBy[index] is not OqlPathExpression key || IsVariablePath(key, variables) != IsVariablePath(path, variables)) { continue; }
            int first = FirstStep(path);
            int skipped = FirstStep(key);
            int steps = key.Segments.Count - skipped;
            if (path.Segments.Count - first <= steps ||
                !path.Segments.Skip(first).Take(steps).SequenceEqual(key.Segments.Skip(skipped))) { continue; }
            start = first + steps;
            return index;
        }
        return -1;

        int FirstStep(OqlPathExpression value) => value.Segments.Count > 0 && value.Segments[0].Name == DocumentSourceName.Of(query) ? 1 : 0;
    }

    private static void AddAggregate(OqlCallExpression call, OqlSelectExpression query, IReadOnlySet<string>? variables,
        DocumentBindingScopes scopes, DocumentFunctionCatalog functions, DocumentBindingScope? bound)
    {
        var grouping = scopes.Grouping!;
        if (grouping.TryFind(call, out _)) { return; }
        // The rows of a group are read before an element of ARRAY, FIRST, ANY or EVERY has a value.
        if (!EquivalentNestedBindings(call, bound, scopes.FindGroup(query), 0))
        { throw new DocumentPlanningException("CD05001", ErrorMessages.AggregateInputVariable, call.Location); }
        if (IsDeterministic(call, functions))
        {
            // The limit keeps the planning of a select with very many aggregates linear.
            int count = Math.Min(grouping.Aggregates.Count, comparedAggregates);
            for (int index = 0; index < count; index++)
            {
                var other = grouping.Aggregates[index];
                if (EquivalentGroupedExpression(other, call, query, variables, scopes) && HaveSameDigits(other, call))
                {
                    grouping.ShareAggregate(call, index);
                    return;
                }
            }
        }
        grouping.AddAggregate(call);
    }

    // Whether two equal expressions also write their numbers alike: 1 equals 1.0, and a product shows the difference.
    private static bool HaveSameDigits(OqlExpression left, OqlExpression right)
    {
        RuntimeHelpers.EnsureSufficientExecutionStack();
        if (ReferenceEquals(left, right)) { return true; }
        if (left is OqlLiteralExpression first && right is OqlLiteralExpression second) { return Digits(first) == Digits(second); }
        return NestedChildren(left).Zip(NestedChildren(right)).All(pair => HaveSameDigits(pair.First, pair.Second));

        static string? Digits(OqlLiteralExpression literal) => literal.Value switch
        {
            JsonElement json => json.GetRawText(),
            IFormattable number => number.ToString(null, CultureInfo.InvariantCulture),
            _ => null,
        };
    }

    private static DocumentBindingScope? GroupScope(OqlSelectExpression query, IReadOnlySet<string>? unnestVariables)
    {
        if (query.GroupBy.Count == 0 || query.GroupAliases.Count != 0 && query.GroupAliases.Count != query.GroupBy.Count)
        { throw new DocumentPlanningException("CD01030", ErrorMessages.GroupBindingInvalid, query.Location); }
        var names = new HashSet<string>(StringComparer.Ordinal) { DocumentSourceName.Of(query) };
        if (unnestVariables is not null) { names.UnionWith(unnestVariables); }
        DocumentBindingScope? scope = null;
        foreach (var name in query.GroupAliases) { if (name is not null) { Add(name); } }
        if (query.GroupAs is not null) { Add(query.GroupAs); }
        return scope;

        void Add(string name)
        {
            if (string.IsNullOrEmpty(name) || !names.Add(name))
            { throw new DocumentPlanningException("CD01030", ErrorMessages.GroupBindingInvalid, query.Location); }
            scope = new DocumentBindingScope(name, scope);
        }
    }

    // GROUP AS exists only after aggregation. An aggregate's row input cannot read it;
    // a comprehension/quantifier introducing the same name still owns its local paths.
    private static void ValidateGroupArrayInput(OqlExpression expression, OqlSelectExpression query, DocumentBindingScopes scopes, DocumentFunctionCatalog functions,
        bool aggregateInput = false, DocumentBindingScope? local = null)
    {
        if (expression is OqlSubqueryExpression subquery && aggregateInput)
        {
            ValidateGroupedCaptures(subquery.Query, query, null, scopes, functions, local, null, groupArrayInput: true);
            return;
        }
        if (expression is OqlPathExpression { Segments.Count: > 0 } path && aggregateInput &&
            path.Segments[0].Name == query.GroupAs && DocumentBindingScope.Resolve(local, query.GroupAs, out _) is null)
        { throw new DocumentPlanningException("CD01031", ErrorMessages.GroupArrayAggregateInput, expression.Location); }
        if (expression is OqlComprehensionExpression comprehension)
        {
            ValidateGroupArrayInput(comprehension.Collection, query, scopes, functions, aggregateInput, local);
            var inner = scopes.Enter(comprehension, comprehension.Variable, local);
            ValidateGroupArrayInput(comprehension.Projection, query, scopes, functions, aggregateInput, inner);
            if (comprehension.Predicate is not null) { ValidateGroupArrayInput(comprehension.Predicate, query, scopes, functions, aggregateInput, inner); }
        }
        else if (expression is OqlQuantifiedExpression quantified)
        {
            ValidateGroupArrayInput(quantified.Collection, query, scopes, functions, aggregateInput, local);
            ValidateGroupArrayInput(quantified.Predicate, query, scopes, functions, aggregateInput, scopes.Enter(quantified, quantified.Variable, local));
        }
        else if (expression is OqlWindowExpression window)
        { foreach (var child in WindowChildren(window)) { ValidateGroupArrayInput(child, query, scopes, functions, aggregateInput, local); } }
        else if (expression is OqlCallExpression call)
        {
            foreach (var argument in call.Arguments) { ValidateGroupArrayInput(argument, query, scopes, functions, aggregateInput || functions.IsAggregate(call.Name), local); }
        }
        else if (expression is OqlArrayExpression array)
        { foreach (var element in array.Elements) { ValidateGroupArrayInput(element, query, scopes, functions, aggregateInput, local); } }
        else if (expression is OqlObjectExpression obj)
        { foreach (var member in obj.Members) { ValidateGroupArrayInput(member.Value, query, scopes, functions, aggregateInput, local); } }
        else if (expression is OqlBinaryExpression binary)
        {
            ValidateGroupArrayInput(binary.Left, query, scopes, functions, aggregateInput, local);
            ValidateGroupArrayInput(binary.Right, query, scopes, functions, aggregateInput, local);
        }
        else if (expression is OqlUnaryExpression unary) { ValidateGroupArrayInput(unary.Operand, query, scopes, functions, aggregateInput, local); }
        else { foreach (var child in PredicateChildren(expression)) { ValidateGroupArrayInput(child, query, scopes, functions, aggregateInput, local); } }
    }
}

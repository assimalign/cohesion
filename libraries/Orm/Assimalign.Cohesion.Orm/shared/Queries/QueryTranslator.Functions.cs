using System;
using System.Collections.Generic;
using System.Linq;
using System.Linq.Expressions;
using System.Text.RegularExpressions;

// Deviates from the repo RootNamespace rule per design decision: the ORM of each database compiles this file into its own
// assembly, and the type keeps the namespace of the library that owns it.
namespace Assimalign.Cohesion.Orm.Internal;

internal sealed partial class QueryTranslator
{
    // A database would only remove spaces.
    private static readonly string _whiteSpace = string.Concat(Enumerable.Range(0, char.MaxValue + 1).Select(code => (char)code).Where(char.IsWhiteSpace));

    private static readonly ValueNode _empty = new("''", ValueMapping.Text);

    [GeneratedRegex(@"\{\{|\}\}|\{(\d+)\}|[^{}]+")]
    private static partial Regex FormatParts { get; }

    private QueryNode TranslateCall(MethodCallExpression call)
    {
        Expression[] operands = GetOperands(call, out bool ignoresCase);
        Type owner = call.Method.DeclaringType!;
        switch (call.Method.Name)
        {
            case "Equals" when operands.Length == 2:
                return ignoresCase ? Compare(ExpressionType.Equal, ToUpper(operands[0]), ToUpper(operands[1]))
                    : Compare(ExpressionType.Equal, operands[0], operands[1], call);

            case "Contains" when operands.Length > 1 && owner != typeof(string):
                // C# passes a comparer for a type that has none of its own, such as an enum. It is null for the usual comparison.
                return operands.Length == 2 || TryEvaluate(operands[2], out object? comparer) && comparer is null
                    ? Contains(operands[0], operands[1], call) : throw NotSupported(call);

            // C# compares the bytes of two arrays with it, and only the arrays themselves with ==.
            case "SequenceEqual" when operands is [var bytes, var others] && SpanSubstitution.GetArray(bytes) is { } first && first.Type == typeof(byte[]):
                return Compare(ExpressionType.Equal, first, SpanSubstitution.GetArray(others), call);

            case "ToString" when operands.Length == 1:
                return Print(operands[0], call);

            case "GetValueOrDefault" when operands.Length == 1:
                ValueNode optional = TranslateValue(operands[0]);
                return Coalesce(optional, ToValue(new ConstantNode(Evaluate(Expression.Default(call.Type)), call.Type), optional.Mapping, call));

            case "HasFlag":
                ValueNode flags = TranslateBits("HasFlag", operands[0], operands[1], call);
                return Condition(flags.Text, flags.CanBeNull);
        }

        return owner == typeof(string) ? TranslateText(call, operands, ignoresCase)
            : owner == typeof(Enumerable) ? TranslateCollection(call, operands)
            : owner == typeof(Math) ? TranslateMath(call, operands)
            : throw NotSupported(call);

        ValueNode ToUpper(Expression operand) => Call("ToUpper", call, ValueMapping.Text, TranslateString(operand));
    }

    // An instance method is the same as a static one with the object as its first argument.
    private Expression[] GetOperands(MethodCallExpression call, out bool ignoresCase)
    {
        Expression[] operands = call.Object is null ? [.. call.Arguments] : [call.Object, .. call.Arguments];
        ignoresCase = false;
        if (operands is [.., { } last] && last.Type == typeof(StringComparison))
        {
            TryEvaluate(last, out object? comparison);
            ignoresCase = comparison is StringComparison.OrdinalIgnoreCase;
            return ignoresCase || comparison is StringComparison.Ordinal ? operands[..^1] : throw NotSupported(call);
        }

        return operands;
    }

    private static QueryNode TranslateProperty(ValueNode value, string name, Expression whole)
    {
        ValueMapping mapping = value.Mapping;
        if (mapping.StoredPath is { } path && (path == name || path.StartsWith(name + ".", StringComparison.Ordinal)))
        {
            return value with { Mapping = path == name ? mapping.Inner : mapping with { StoredPath = path[(name.Length + 1)..] } };
        }

        string? function = name switch
        {
            "Length" or "Count" when mapping.Stored.IsArray => "Count",
            _ when mapping.ToStored is not null => null,
            "Length" when mapping.Type == typeof(string) => name,
            "Year" or "Month" or "Day" or "Hour" or "Minute" or "Second" or "DayOfWeek" or "DayOfYear" or "Date" => name,
            _ => null
        };
        return function is null ? throw NotSupported(whole) : Call(function, whole, ValueMapping.Find(whole.Type)!, value);
    }

    private QueryNode TranslateText(MethodCallExpression call, Expression[] operands, bool ignoresCase)
    {
        string name = call.Method.Name;
        switch (name)
        {
            case "Concat" or "Format":
                return Concat(call);

            case "StartsWith" or "EndsWith" or "Contains":
                return FindText(name, operands[0], operands[1], ignoresCase);
        }

        ValueNode text = TranslateString(operands[0]);
        switch (name)
        {
            case "IsNullOrEmpty":
                return IsEmpty(text);

            case "IsNullOrWhiteSpace":
                return IsEmpty(Trim(name));

            case "Trim" or "TrimStart" or "TrimEnd" when operands.Length == 1:
                return Trim(name);

            case "ToLower" or "ToLowerInvariant" when operands.Length == 1:
                return Call("ToLower", call, ValueMapping.Text, text);

            case "ToUpper" or "ToUpperInvariant" when operands.Length == 1:
                return Call("ToUpper", call, ValueMapping.Text, text);

            case "Replace" when operands.Length == 3 && !ignoresCase:
            case "IndexOf" when operands.Length == 2 && !ignoresCase:
                return Call(name, call, ValueMapping.Find(call.Type)!, [text, .. operands.Skip(1).Select(TranslateString)]);

            case "Substring":
                return Call(name, call, ValueMapping.Text, [text, .. operands.Skip(1).Select(TranslateNumber)]);

            default:
                throw NotSupported(call);
        }

        ValueNode Trim(string function)
            => Call(function, call, ValueMapping.Text, text, new ValueNode(Select.Statement.AddParameter(_whiteSpace), ValueMapping.Text));
    }

    private ValueNode TranslateMath(MethodCallExpression call, Expression[] operands)
    {
        // Without an argument for it, C# rounds a half to the even number and a database away from zero.
        bool roundsAway = operands[^1].Type == typeof(MidpointRounding) && TryEvaluate(operands[^1], out object? rounding)
            && rounding is MidpointRounding.AwayFromZero;
        string name = call.Method.Name;
        return name is "Abs" or "Floor" or "Ceiling" or "Max" or "Min" || name == "Round" && roundsAway
            ? Call(name, call, ValueMapping.Find(call.Type)!, [.. (roundsAway ? operands[..^1] : operands).Select(TranslateNumber)])
            : throw NotSupported(call);
    }

    /// <summary>
    /// Finds a text at the start, at the end or anywhere in another one.
    /// </summary>
    /// <param name="name">The name of the method, such as <c>StartsWith</c>.</param>
    /// <param name="text">The text to search in.</param>
    /// <param name="part">The text to find.</param>
    /// <param name="ignoresCase">Whether upper and lower case are the same.</param>
    /// <returns>The condition.</returns>
    private partial ValueNode FindText(string name, Expression text, Expression part, bool ignoresCase);

    private ValueNode CompareText(string format, IEnumerable<Expression> operands, bool ignoresCase)
    {
        ValueNode[] values = [.. operands.Select(TranslateString)];
        return Condition(string.Format(null, format, [.. values.Select(value => ignoresCase ? Format("ToUpper", value.Operand) : value.Operand)]),
            values.Any(value => value.CanBeNull));
    }

    private ValueNode Concat(Expression expression)
    {
        // C# leaves out null.
        string[] parts = [.. GetParts(expression).Select(part => TryEvaluate(part, out object? known)
            ? Select.Statement.AddParameter(known?.ToString() ?? "") : OrEmpty(Print(part, expression)).Text)];
        return new ValueNode(Format("Concat", parts)!, ValueMapping.Text);
    }

    private IEnumerable<Expression> GetParts(Expression expression)
    {
        if (!UsesRow(expression))
        {
            return [expression];
        }

        switch (expression)
        {
            case BinaryExpression { NodeType: ExpressionType.Add } sum when sum.Type == typeof(string):
                return GetParts(sum.Left).Concat(GetParts(sum.Right));

            case UnaryExpression { NodeType: ExpressionType.Convert, Operand: var boxed } when expression.Type == typeof(object):
                return GetParts(boxed);

            case NewArrayExpression array:
                return array.Expressions.SelectMany(GetParts);

            case MethodCallExpression { Method.Name: "Concat" } concat when concat.Method.DeclaringType == typeof(string):
                return concat.Arguments.SelectMany(GetParts);

            case MethodCallExpression { Method.Name: "Format", Arguments: [var first, ..] } format
                when format.Method.DeclaringType == typeof(string) && TryEvaluate(first, out object? text) && text is string pattern:
                Expression[] arguments = [.. format.Arguments.Skip(1).SelectMany(argument => argument is NewArrayExpression array ? array.Expressions : [argument])];
                Match[] parts = [.. FormatParts.Matches(pattern).Cast<Match>()];
                // What is left over is an alignment or a format, such as {0:N2}.
                return parts.Sum(part => part.Length) != pattern.Length ? throw NotSupported(expression)
                    : parts.SelectMany(part => part.Groups[1].Success ? GetParts(arguments[int.Parse(part.Groups[1].ValueSpan)])
                        : [Expression.Constant(part.Value is "{{" or "}}" ? part.Value[1..] : part.Value)]);

            default:
                return [expression];
        }
    }

    // Turns a value into the text that C# has for it.
    private ValueNode Print(Expression expression, Expression whole)
    {
        ValueNode value = TranslateValue(expression);
        return IsText(value) ? value with { Mapping = ValueMapping.Text }
            : value.Mapping.ToStored is not null || value.Mapping.Stored.IsArray ? throw NotSupported(whole)
            : value.Mapping.Stored.IsName ? Call("NameToText", whole, ValueMapping.Text, value)
            : value.Mapping.Stored is { IsInteger: true, Element.IsEnum: false } ? Call("NumberToText", whole, ValueMapping.Text, value)
            : throw NotSupported(whole);
    }

    private QueryNode Contains(Expression source, Expression item, Expression whole)
    {
        source = SpanSubstitution.GetArray(source);
        if (!TryEvaluate(source, out object? list))
        {
            ValueNode array = TranslateValue(source);
            StoredType items = array.Mapping.Stored;
            ValueNode one = items.IsArray ? TranslateValue(item, new ValueMapping(items.Element, items.Item)).Match(array) : throw NotSupported(whole);
            EnsureSameForm(one, array, whole);
            if (one.Mapping.ToStored is not null)
            {
                throw NotSupported(whole);
            }

            // C# finds a null in a list. A database compares it with nothing, and a null among the items leaves the result open.
            return one.CanBeNull && items.HasOptionalItems ? Condition(Format("InWithNull", one.Operand, array.Operand)!, array.CanBeNull)
                : Condition(Format("In", one.Operand, array.Operand)!, one.CanBeNull || array.CanBeNull || items.HasOptionalItems);
        }

        ValueNode value = TranslateValue(item).Match(new ConstantNode(list, source.Type));
        ValueMapping mapping = value.Mapping;
        object?[] all = [.. SpanSubstitution.GetItems(list).Select(one => one is null || mapping.Type.IsInstanceOfType(one)
            ? mapping.ToSent(one) : throw NotSupported(whole)).Distinct()];
        object[] known = [.. all.OfType<object>()];
        bool findsNull = all.Length > known.Length && value.CanBeNull;
        if (known.Length == 0)
        {
            return findsNull ? IsNull(value, isNull: true, whole) : new ConstantNode(false, typeof(bool));
        }

        ValueNode found = known.Length > 1 ? FindInList(value, known)
            : Compare(ExpressionType.Equal, value, new ValueNode(Select.Statement.AddParameter(known[0]), mapping));
        return !findsNull ? found
            : Condition($"{found.Text} OR {Format("IsNull", value.Operand)}", canBeNull: false) with { IsCombination = true };
    }

    /// <summary>
    /// Finds a value in a list that is sent with the query.
    /// </summary>
    /// <param name="value">The value.</param>
    /// <param name="list">Several different values as the client sends them.</param>
    /// <returns>The condition.</returns>
    private partial ValueNode FindInList(ValueNode value, object[] list);

    private QueryNode TranslateCollection(MethodCallExpression call, Expression[] operands)
    {
        string name = call.Method.Name;
        QueryNode source = Translate(operands[0]);
        if (source is ValueNode { Mapping.Stored.IsArray: true } array && operands.Length == 1 && name is "Any" or "Count")
        {
            QueryNode count = TranslateProperty((ValueNode)source, "Count", Expression.Constant(0));
            return name == "Count" ? count : Condition($"{((ValueNode)count).Text} > 0", array.CanBeNull);
        }

        Expression? argument = null;
        if (source is not CollectionNode collection)
        {
            throw NotSupported(call);
        }

        if (operands.Length > 1)
        {
            argument = operands is [_, LambdaExpression { Parameters.Count: 1 } lambda]
                ? ExpressionSubstitution.Apply(lambda, collection.Selector ?? collection.Item) : throw NotSupported(call);
        }

        return name switch
        {
            "Where" => collection with { Filters = [.. collection.Filters, argument!] },
            "Select" => collection with { Selector = argument },
            "ToList" or "ToArray" => collection,
            "Any" or "All" or "Count" or "LongCount" or "Sum" or "Min" or "Max" or "Average" => Aggregate(collection, name, argument, call),
            _ => throw NotSupported(call)
        };
    }

    private ValueNode Aggregate(CollectionNode collection, string name, Expression? argument, Expression whole)
    {
        bool isFilter = name is "Any" or "All" or "Count" or "LongCount";
        argument ??= isFilter ? null : collection.Selector ?? throw NotSupported(whole);

        QueryTranslator items = new(new QuerySelect(Select.Statement));
        IReadOnlyList<string> keys = AddItems(items, collection, collection.Filters.Append(argument).Any(part => part is not null && UsesRow(part)), whole);
        List<Expression> filters = [.. collection.Filters];
        if (isFilter && argument is not null)
        {
            filters.Add(name == "All" ? Expression.Not(argument) : argument);
        }

        items.AddConditions(filters);

        if (name is "Any" or "All")
        {
            return FindItem(items.Select, keys, isThere: name == "Any");
        }

        ValueNode? value = isFilter ? null : name is "Min" or "Max" ? items.TranslateOrder(argument!) : items.TranslateNumber(argument!);
        int column = items.Select.AddColumn(name switch
        {
            "Sum" => (value!.Mapping.Stored.IsInteger ? Format("SumWhole", value.Text) : null) ?? $"SUM({value.Text})",
            "Min" => $"MIN({value!.Text})",
            "Max" => $"MAX({value!.Text})",
            "Average" => (value!.Mapping.Stored.IsInteger ? Format("AverageWhole", value.Text) : null) ?? $"AVG({value.Text})",
            _ => "COUNT(*)"
        });
        ValueNode result = new(Select.AddGroups(items.Select, keys, column), name is "Min" or "Max" ? value!.Mapping : ValueMapping.Find(whole.Type)!)
        {
            CanBeNull = true
        };
        return name is "Min" or "Max" or "Average" ? result : Coalesce(result, new ValueNode("0", result.Mapping));
    }

    /// <summary>
    /// Adds the items of a collection to a query of their own. It returns a group for each entity that has some, or it is
    /// nested and runs for each entity.
    /// </summary>
    /// <param name="items">The translator for the expressions about an item. It has no source yet.</param>
    /// <param name="collection">The collection.</param>
    /// <param name="usesRows">Whether one of these expressions uses an entity of this query as well.</param>
    /// <param name="whole">The expression to name in an error.</param>
    /// <returns>
    /// The values of this query that lead to a group. The first columns of the groups have the same values. A nested query has none.
    /// </returns>
    private partial IReadOnlyList<string> AddItems(QueryTranslator items, CollectionNode collection, bool usesRows, Expression whole);

    /// <summary>
    /// Finds out whether a collection has an item.
    /// </summary>
    /// <param name="items">The query for the items, with all conditions on them.</param>
    /// <param name="keys">The values that lead to a group of it.</param>
    /// <param name="isThere"><see langword="false"/> for the condition that there is none.</param>
    /// <returns>The condition.</returns>
    private partial ValueNode FindItem(QuerySelect items, IReadOnlyList<string> keys, bool isThere);

    /// <summary>
    /// Calls a function of the database.
    /// </summary>
    /// <param name="name">The name for <see cref="GetFormat"/>.</param>
    /// <param name="whole">The expression to name in an error.</param>
    /// <param name="mapping">The conversion of the result.</param>
    /// <param name="inputs">The operands. The result is null when one of them is.</param>
    /// <returns>The result.</returns>
    /// <exception cref="NotSupportedException">The database has no such function.</exception>
    private static ValueNode Call(string name, Expression whole, ValueMapping mapping, params ValueNode[] inputs)
        => new(Format(name, [.. inputs.Select(input => input.Operand)]) ?? throw NotSupported(whole), mapping)
        {
            CanBeNull = inputs.Any(input => input.CanBeNull)
        };

    private static ValueNode Coalesce(ValueNode value, ValueNode otherwise)
        => new($"COALESCE({value.Text}, {otherwise.Text})", value.Mapping) { CanBeNull = otherwise.CanBeNull };

    private static ValueNode OrEmpty(ValueNode text) => text.CanBeNull ? Coalesce(text, _empty) : text;

    private static ValueNode IsEmpty(ValueNode text) => Condition($"{OrEmpty(text).Operand} = ''", canBeNull: false);

    private static string JoinOperands(string separator, int count)
        => string.Join(separator, Enumerable.Range(0, count).Select(index => $"{{{index}}}"));

    private static bool IsText(ValueNode value)
        => value.Mapping is { ToStored: null, Stored: { IsName: false, IsArray: false, Element: var type } } && (type == typeof(string) || type == typeof(char));

    private ValueNode TranslateString(Expression expression)
        => TranslateValue(expression) is { } value && IsText(value) ? value : throw NotSupported(expression);
}

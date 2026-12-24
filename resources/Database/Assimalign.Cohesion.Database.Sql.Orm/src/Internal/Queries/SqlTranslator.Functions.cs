using System;
using System.Collections;
using System.Collections.Generic;
using System.Linq;
using System.Linq.Expressions;
using System.Text.RegularExpressions;

using Assimalign.Cohesion.Orm.Internal;

namespace Assimalign.Cohesion.Database.Sql.Orm.Internal;

internal sealed partial class SqlTranslator
{
    // SQL would only remove spaces.
    private static readonly string _whiteSpace = string.Concat(Enumerable.Range(0, char.MaxValue + 1).Select(code => (char)code).Where(char.IsWhiteSpace));

    [GeneratedRegex(@"\{\{|\}\}|\{(\d+)\}|[^{}]+")]
    private static partial Regex FormatParts { get; }

    private SqlNode TranslateCall(MethodCallExpression call)
    {
        Expression[] operands = GetOperands(call, out bool ignoresCase);
        Type owner = call.Method.DeclaringType!;
        switch (call.Method.Name)
        {
            case "Equals" when operands.Length == 2:
                return ignoresCase ? CompareText("{0} = {1}", operands, ignoresCase) : Compare(ExpressionType.Equal, operands[0], operands[1], call);

            case "Contains" when operands.Length > 1 && owner != typeof(string):
                // C# passes a comparer for a type that has none of its own, such as an enum. It is null for the usual comparison.
                return operands.Length == 2 || TryEvaluate(operands[2], out object? comparer) && comparer is null
                    ? Contains(operands[0], operands[1], call) : throw NotSupported(call);

            case "ToString" when operands.Length == 1:
                SqlValue printed = TranslateValue(operands[0]);
                return IsText(printed) ? printed
                    : printed.Mapping is { ToStored: null, Stored: { IsName: true } or { IsInteger: true, Element.IsEnum: false } }
                        ? Function($"CAST({printed.Text} AS TEXT)", ValueMapping.Text, printed) : throw NotSupported(call);

            case "GetValueOrDefault":
                SqlValue optional = TranslateValue(operands[0]);
                SqlValue otherwise = operands.Length > 1 ? TranslateValue(operands[1], optional.Mapping)
                    : ToValue(new SqlConstant(Evaluate(Expression.Default(call.Type)), call.Type), optional.Mapping, call);
                return Function($"COALESCE({optional.Text}, {otherwise.Text})", optional.Mapping, otherwise);

            case "HasFlag":
                SqlValue flags = TranslateValue(operands[0]);
                SqlValue flag = TranslateValue(operands[1], flags.Mapping);
                return flags.Mapping.Stored.IsInteger
                    ? Condition($"({flags.Operand} & {flag.Operand}) = {flag.Operand}", flags.CanBeNull || flag.CanBeNull) : throw NotSupported(call);
        }

        return owner == typeof(string) ? TranslateText(call, operands, ignoresCase)
            : owner == typeof(Enumerable) ? TranslateCollection(call, operands)
            : owner == typeof(Math) ? TranslateMath(call, operands)
            : throw NotSupported(call);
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

    private static SqlNode TranslateProperty(SqlValue value, string name, Expression whole)
    {
        ValueMapping mapping = value.Mapping;
        if (mapping.StoredPath is { } path && (path == name || path.StartsWith(name + ".", StringComparison.Ordinal)))
        {
            return value with { Mapping = path == name ? mapping.Inner : mapping with { StoredPath = path[(name.Length + 1)..] } };
        }

        string? text = name switch
        {
            "Length" or "Count" when mapping.Stored.IsArray => $"CARDINALITY({value.Text})",
            _ when mapping.ToStored is not null => null,
            "Length" when mapping.Type == typeof(string) => $"LENGTH({value.Text})",
            "Year" or "Month" or "Day" or "Hour" or "Minute" => $"EXTRACT({name.ToUpperInvariant()} FROM {value.Text})",
            "Second" => $"FLOOR(EXTRACT(SECOND FROM {value.Text}))",
            "DayOfWeek" => $"EXTRACT(DOW FROM {value.Text})",
            "DayOfYear" => $"EXTRACT(DOY FROM {value.Text})",
            "Date" => $"DATE_TRUNC('day', {value.Text})",
            _ => null
        };
        return text is null ? throw NotSupported(whole) : Function(text, ValueMapping.Find(whole.Type)!, value);
    }

    private SqlNode TranslateText(MethodCallExpression call, Expression[] operands, bool ignoresCase)
    {
        string name = call.Method.Name;
        switch (name)
        {
            case "Concat" or "Format":
                return Concat(call);

            case "StartsWith" or "EndsWith" or "Contains" when TryEvaluate(operands[1], out object? part):
                // C# has no pattern characters.
                string pattern = Regex.Replace(part?.ToString() ?? "", @"[\\%_]", @"\$0");
                pattern = (name == "StartsWith" ? "" : "%") + pattern + (name == "EndsWith" ? "" : "%");
                return CompareText("{0} LIKE {1}", [operands[0], Expression.Constant(part is null ? null : pattern, typeof(string))], ignoresCase);

            case "StartsWith" or "EndsWith" or "Contains":
                return CompareText(name switch
                {
                    "StartsWith" => "LEFT({0}, LENGTH({1})) = {1}",
                    "EndsWith" => "RIGHT({0}, LENGTH({1})) = {1}",
                    _ => "STRPOS({0}, {1}) > 0"
                }, operands, ignoresCase);
        }

        SqlValue text = TranslateString(operands[0]);
        switch (name)
        {
            case "IsNullOrEmpty":
                return Condition(text.CanBeNull ? $"COALESCE({text.Text}, '') = ''" : $"{text.Operand} = ''", canBeNull: false);

            case "IsNullOrWhiteSpace":
                string content = $"TRIM({text.Text}, {Select.Statement.AddParameter(_whiteSpace)})";
                return Condition(text.CanBeNull ? $"COALESCE({content}, '') = ''" : $"{content} = ''", canBeNull: false);

            case "Trim" or "TrimStart" or "TrimEnd" when operands.Length == 1:
                string function = name switch { "TrimStart" => "LTRIM", "TrimEnd" => "RTRIM", _ => "TRIM" };
                return Function($"{function}({text.Text}, {Select.Statement.AddParameter(_whiteSpace)})", ValueMapping.Text, text);

            case "ToLower" or "ToLowerInvariant" when operands.Length == 1:
                return Function($"LOWER({text.Text})", ValueMapping.Text, text);

            case "ToUpper" or "ToUpperInvariant" when operands.Length == 1:
                return Function($"UPPER({text.Text})", ValueMapping.Text, text);

            case "Replace" when operands.Length == 3 && !ignoresCase:
                SqlValue old = TranslateString(operands[1]);
                SqlValue replacement = TranslateString(operands[2]);
                return Function($"REPLACE({text.Text}, {old.Text}, {replacement.Text})", ValueMapping.Text, text, old, replacement);

            case "IndexOf" when operands.Length == 2 && !ignoresCase:
                SqlValue wanted = TranslateString(operands[1]);
                return Function($"STRPOS({text.Text}, {wanted.Text}) - 1", ValueMapping.Integer, text, wanted) with { IsOperation = true };

            case "Substring":
                // SQL counts from one.
                SqlValue start = TranslateNumber(Expression.Add(operands[1], Expression.Constant(1)));
                SqlValue? length = operands.Length > 2 ? TranslateNumber(operands[2]) : null;
                return Function($"SUBSTRING({text.Text}, {start.Text}{(length is null ? "" : ", " + length.Text)})", ValueMapping.Text, text, start, length ?? start);

            default:
                throw NotSupported(call);
        }
    }

    private SqlValue TranslateMath(MethodCallExpression call, Expression[] operands)
    {
        // Without an argument for it, C# rounds a half to the even number and SQL away from zero.
        bool roundsAway = operands[^1].Type == typeof(MidpointRounding) && TryEvaluate(operands[^1], out object? rounding)
            && rounding is MidpointRounding.AwayFromZero;
        string function = call.Method.Name switch
        {
            "Abs" => "ABS",
            "Floor" => "FLOOR",
            "Ceiling" => "CEILING",
            "Max" => "GREATEST",
            "Min" => "LEAST",
            "Round" when roundsAway => "ROUND",
            _ => throw NotSupported(call)
        };
        SqlValue[] values = [.. (roundsAway ? operands[..^1] : operands).Select(TranslateNumber)];
        return Function($"{function}({string.Join(", ", values.Select(value => value.Text))})", ValueMapping.Find(call.Type)!, values);
    }

    private SqlValue CompareText(string format, Expression[] operands, bool ignoresCase)
    {
        SqlValue[] values = [.. operands.Select(TranslateString)];
        return Condition(string.Format(null, format, [.. values.Select(value => ignoresCase ? $"UPPER({value.Text})" : value.Operand)]),
            values.Any(value => value.CanBeNull));
    }

    private SqlValue Concat(Expression expression)
    {
        // CONCAT leaves out null, as C# does.
        IEnumerable<string> parts = GetParts(expression).Select(part =>
        {
            if (TryEvaluate(part, out object? known))
            {
                return Select.Statement.AddParameter(known?.ToString() ?? "");
            }

            SqlValue value = TranslateValue(part);
            return IsText(value) || value.Mapping is { ToStored: null, Stored: { IsInteger: true, Element.IsEnum: false } }
                ? value.Text : throw NotSupported(part);
        });
        return new SqlValue($"CONCAT({string.Join(", ", parts)})", ValueMapping.Text);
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

    private SqlNode Contains(Expression source, Expression item, Expression whole)
    {
        // C# passes an array as a span.
        source = source switch
        {
            MethodCallExpression { Method.Name: "op_Implicit", Arguments: [var array] } => array,
            UnaryExpression { Method.Name: "op_Implicit", Operand: var array } => array,
            _ => source
        };
        if (!TryEvaluate(source, out object? list))
        {
            SqlValue array = TranslateValue(source);
            StoredType items = array.Mapping.Stored;
            SqlValue one = TranslateValue(item, new ValueMapping(items.Element, items.Item));
            return items.IsArray && one.Mapping.ToStored is null
                ? Condition($"{one.Operand} = ANY({array.Text})", one.CanBeNull || array.CanBeNull) : throw NotSupported(whole);
        }

        SqlValue value = TranslateValue(item);
        ValueMapping mapping = value.Mapping;
        StoredType stored = mapping.Stored;
        object?[] all = [.. ((IEnumerable)list!).Cast<object?>().Select(one => one is null || mapping.Type.IsInstanceOfType(one)
            ? mapping.ToSent(one) : throw NotSupported(whole)).Distinct()];
        object[] known = [.. all.OfType<object>()];
        bool findsNull = all.Length > known.Length && value.CanBeNull;
        if (known.Length == 0)
        {
            return findsNull ? IsNull(value, isNull: true, whole) : new SqlConstant(false, typeof(bool));
        }

        SqlValue found = Condition($"{value.Operand} = {(known.Length == 1 ? Select.Statement.AddParameter(known[0]) : "")}", value.CanBeNull);
        if (known.Length > 1)
        {
            string values = Select.Statement.AddParameter(stored.CreateArray(known));
            // A column with a fixed length can be equal to several different texts, and a join would repeat its row for each.
            bool isExact = stored.Sent == typeof(string) ? stored.ColumnType is null : stored.Sent != typeof(byte[]);
            found = Condition($"{(stored.IsName ? $"CAST({value.Text} AS TEXT)" : value.Operand)} = ANY({values})", value.CanBeNull) with
            {
                Search = isExact && !findsNull && !value.IsOperation ? (value.Text, values) : null
            };
        }

        return !findsNull ? found : Condition($"{found.Text} OR {value.Operand} IS NULL", canBeNull: false) with { IsCombination = true };
    }

    private SqlNode TranslateCollection(MethodCallExpression call, Expression[] operands)
    {
        string name = call.Method.Name;
        SqlNode source = Translate(operands[0]);
        if (source is SqlValue { Mapping.Stored.IsArray: true } array && operands.Length == 1 && name is "Any" or "Count")
        {
            SqlNode count = TranslateProperty((SqlValue)source, "Count", Expression.Constant(0));
            return name == "Count" ? count : Condition($"{((SqlValue)count).Text} > 0", array.CanBeNull);
        }

        Expression? argument = null;
        if (source is not SqlCollection collection)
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

    private SqlValue Aggregate(SqlCollection collection, string name, Expression? argument, Expression whole)
    {
        EntityLink link = collection.Link;
        bool isFilter = name is "Any" or "All" or "Count" or "LongCount";
        argument ??= isFilter ? null : collection.Selector ?? throw NotSupported(whole);

        // The results for all entities together are one derived table, because a subquery for each of them would scan its table each time.
        SqlTranslator items = new(new SqlSelect(Select.Statement));
        Func<SqlTranslator, EntitySource> copy = other => EntitySource.Create(other.Select, link.Target);
        IReadOnlyList<string> keys;
        IReadOnlyList<string> outer;
        EntitySource source;
        if (collection.Filters.Append(argument).Any(part => part is not null && UsesRow(part)))
        {
            // A derived table cannot see the entities around it. It finds them again and has a result for each.
            foreach (var row in Rows)
            {
                items.Rows.Add((row.Item, row.Copy(items), row.Copy));
            }

            copy = other =>
            {
                EntitySource owner = ((SqlEntity)other.Translate(collection.Owner)).Source;
                return EntitySource.Create(other.Select, link, [.. link.SourceSlots.Select(owner.GetColumn)]).Rows;
            };
            source = copy(items);
            keys = items.GetKeys();
            outer = GetKeys();
        }
        else
        {
            (source, keys) = EntitySource.Create(items.Select, link, keys: null);
            outer = [.. link.SourceSlots.Select(collection.Source.GetColumn)];
        }

        items.Rows.Add((collection.Item, source, copy));
        foreach (string key in keys)
        {
            items.Select.AddColumn(key);
            items.Select.Groups.Add(key);
        }

        foreach (Expression filter in collection.Filters)
        {
            items.AddCondition(filter);
        }

        if (isFilter && argument is not null)
        {
            items.AddCondition(name == "All" ? Expression.Not(argument) : argument);
        }

        if (name is "Any" or "All")
        {
            return Condition($"{Select.AddDerived(items.Select, outer)}.c0 IS {(name == "Any" ? "NOT " : "")}NULL", canBeNull: false);
        }

        SqlValue? value = isFilter ? null : items.TranslateValue(argument!);
        int column = items.Select.AddColumn(name switch
        {
            "Sum" => $"SUM({value!.Text})",
            "Min" => $"MIN({value!.Text})",
            "Max" => $"MAX({value!.Text})",
            "Average" => $"AVG({value!.Text})",
            _ => "COUNT(*)"
        });
        string result = $"{Select.AddDerived(items.Select, outer)}.c{column}";
        return name is "Min" or "Max" or "Average"
            ? new SqlValue(result, name == "Average" ? ValueMapping.Find(whole.Type)! : value!.Mapping) { CanBeNull = true }
            : new SqlValue($"COALESCE({result}, 0)", ValueMapping.Find(whole.Type)!);
    }

    private IReadOnlyList<string> GetKeys() => [.. Rows.SelectMany(row => row.Source.Map.Key.Select(row.Source.GetColumn))];

    private static SqlValue Function(string text, ValueMapping mapping, params SqlValue[] inputs)
        => new(text, mapping) { CanBeNull = inputs.Any(input => input.CanBeNull) };

    private static bool IsText(SqlValue value) => value.Mapping is { ToStored: null, Stored: { IsName: false, IsArray: false } stored } && stored.Sent == typeof(string);

    private SqlValue TranslateString(Expression expression)
        => TranslateValue(expression) is { } value && IsText(value) ? value : throw NotSupported(expression);
}

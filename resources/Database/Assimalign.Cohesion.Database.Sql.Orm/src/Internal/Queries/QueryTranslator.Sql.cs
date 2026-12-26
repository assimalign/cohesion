using System;
using System.Collections.Generic;
using System.Linq;
using System.Linq.Expressions;
using System.Text.RegularExpressions;

// Deviates from the repo RootNamespace rule per design decision: this completes a type of the shared Context module, which
// keeps the namespace of the library that owns it.
namespace Assimalign.Cohesion.Orm.Internal;

internal sealed partial class QueryTranslator
{
    private static partial string? GetFormat(string name, int count) => name switch
    {
        "IsTrue" => "{0} IS TRUE",
        "IsNotTrue" => "{0} IS NOT TRUE",
        "IsNull" => "{0} IS NULL",
        "IsNotNull" => "{0} IS NOT NULL",
        "IsSame" => "{0} IS NOT DISTINCT FROM {1}",
        "IsNotSame" or "IsOther" => "{0} IS DISTINCT FROM {1}",
        "Divide" => "{0} / {1}",
        // An integer is already whole here, but a ulong is a decimal in the database, and so is the sum of integers.
        "DivideWhole" => "FLOOR({0} / {1})",
        "SumWhole" => "CAST(SUM({0}) AS BIGINT)",
        // The average of integers is a decimal with more digits than the double of C#.
        "AverageWhole" => "CAST(AVG({0}) AS DOUBLE PRECISION)",
        "And" => "{0} & {1}",
        "Or" => "{0} | {1}",
        "HasFlag" => "({0} & {1}) = {1}",
        "Widen" => "CAST({0} AS BIGINT)",
        "ToDecimal" => "CAST({0} AS DECIMAL)",
        "ToDouble" => "CAST({0} AS DOUBLE PRECISION)",
        "ToSingle" => "CAST({0} AS REAL)",
        "NameToText" => "CAST({0} AS TEXT)",
        // The database prints a ulong with a fraction, such as 7.0.
        "NumberToText" => "CAST(FLOOR({0}) AS TEXT)",
        "In" => "{0} = ANY({1})",
        "InWithNull" => "ARRAY_POSITION({1}, {0}) IS NOT NULL",
        "Count" => "CARDINALITY({0})",
        "Length" => "LENGTH({0})",
        // The database returns a part of a date as a decimal.
        "Year" or "Month" or "Day" or "Hour" or "Minute" => $"CAST(EXTRACT({name.ToUpperInvariant()} FROM {{0}}) AS INTEGER)",
        "Second" => "CAST(FLOOR(EXTRACT(SECOND FROM {0})) AS INTEGER)",
        "DayOfWeek" => "CAST(EXTRACT(DOW FROM {0}) AS INTEGER)",
        "DayOfYear" => "CAST(EXTRACT(DOY FROM {0}) AS INTEGER)",
        "Date" => "DATE_TRUNC('day', {0})",
        "Concat" => $"CONCAT({JoinOperands(", ", count)})",
        "Trim" or "IsNullOrWhiteSpace" => "TRIM({0}, {1})",
        "TrimStart" => "LTRIM({0}, {1})",
        "TrimEnd" => "RTRIM({0}, {1})",
        "ToLower" => "LOWER({0})",
        "ToUpper" => "UPPER({0})",
        "Replace" => "REPLACE({0}, {1}, {2})",
        // SQL counts from one.
        "IndexOf" => "(STRPOS({0}, {1}) - 1)",
        "Substring" => count > 2 ? "SUBSTRING({0}, {1} + 1, {2})" : "SUBSTRING({0}, {1} + 1)",
        "Abs" => "ABS({0})",
        "Floor" => "FLOOR({0})",
        "Ceiling" => "CEILING({0})",
        "Round" => count > 1 ? "ROUND({0}, {1})" : "ROUND({0})",
        _ => null
    };

    // An index makes the condition as fast.
    private static partial (string Value, string List)? FindSearch(ValueNode value, ValueNode wanted) => null;

    private partial ValueNode FindText(string name, Expression text, Expression part, bool ignoresCase)
    {
        if (!TryEvaluate(part, out object? known))
        {
            return CompareText(name switch
            {
                "StartsWith" => "LEFT({0}, LENGTH({1})) = {1}",
                "EndsWith" => "RIGHT({0}, LENGTH({1})) = {1}",
                _ => "STRPOS({0}, {1}) > 0"
            }, [text, part], ignoresCase);
        }

        // C# has no pattern characters.
        string pattern = Regex.Replace(known?.ToString() ?? "", @"[\\%_]", @"\$0");
        pattern = (name == "StartsWith" ? "" : "%") + pattern + (name == "EndsWith" ? "" : "%");
        return CompareText("{0} LIKE {1}", [text, Expression.Constant(known is null ? null : pattern, typeof(string))], ignoresCase);
    }

    private partial ValueNode FindInList(ValueNode value, object[] list)
    {
        StoredType stored = value.Mapping.Stored;
        // A CHAR column has no spaces at its end next to a list, and is empty when the character is a space.
        string values = Select.Statement.AddParameter(stored.CreateArray(stored.Element == typeof(char) && list.Contains(" ") ? [.. list, ""] : list));
        // A column with a fixed length can be equal to several different texts, and a join would repeat its row for each.
        bool isExact = stored.Sent == typeof(string) ? stored.ColumnType is null : stored.Sent != typeof(byte[]);
        return Condition(Format("In", stored.IsName ? $"CAST({value.Text} AS TEXT)" : value.Operand, values)!, value.CanBeNull) with
        {
            Search = isExact && !value.IsOperation ? (value.Text, values) : null
        };
    }

    private partial IReadOnlyList<string> AddItems(QueryTranslator items, CollectionNode collection, bool usesRows, Expression whole)
    {
        EntityLink link = collection.Link;
        Func<QueryTranslator, EntitySource> copy = other => EntitySource.Create(other.Select, link.Target);
        EntitySource source;
        IReadOnlyList<string> groups;
        IReadOnlyList<string> keys;
        if (usesRows)
        {
            // A derived table cannot see the entities around it. It finds them again and has a result for each.
            foreach (var row in Rows)
            {
                items.Rows.Add((row.Item, row.Copy(items), row.Copy));
            }

            copy = other =>
            {
                EntitySource owner = ((EntityNode)other.Translate(collection.Owner)).Source;
                return EntitySource.Join(other.Select, link, [.. link.SourceSlots.Select(owner.GetColumn)]).Rows;
            };
            source = copy(items);
            groups = items.GetKeys();
            keys = GetKeys();
        }
        else
        {
            // One SELECT has the results for all entities, because one for each entity would read all items each time.
            (source, groups) = EntitySource.Join(items.Select, link, keys: null);
            keys = [.. link.SourceSlots.Select(collection.Source.GetColumn)];
        }

        items.Rows.Add((collection.Item, source, copy));
        foreach (string group in groups)
        {
            items.Select.AddColumn(group);
            items.Select.Groups.Add(group);
        }

        return keys;
    }

    private partial ValueNode FindItem(QuerySelect items, IReadOnlyList<string> keys, bool isThere)
        => Condition($"{Select.AddGroups(items, keys, column: 0)} IS {(isThere ? "NOT NULL" : "NULL")}", canBeNull: false);

    private IReadOnlyList<string> GetKeys() => [.. Rows.SelectMany(row => row.Source.Map.Key.Select(row.Source.GetColumn))];
}

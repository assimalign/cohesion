using System;
using System.Collections.Generic;
using System.Linq;
using System.Linq.Expressions;

// Deviates from the repo RootNamespace rule per design decision: this completes a type of the shared Context module, which
// keeps the namespace of the library that owns it.
namespace Assimalign.Cohesion.Orm.Internal;

internal sealed partial class QueryTranslator
{
    private const string day = "FLOOR(STR_TO_MILLIS({0}) / 86400000)";

    // A document can have a null or leave the field out, which are two different values for the database.
    private static partial string? GetFormat(string name, int count) => name switch
    {
        "IsTrue" => "IFMISSINGORNULL({0}, FALSE)",
        "IsNotTrue" => "NOT IFMISSINGORNULL({0}, FALSE)",
        "IsNull" => "{0} IS NOT VALUED",
        "IsNotNull" => "{0} IS VALUED",
        "IsSame" => "IFMISSING({0}, NULL) IS NOT DISTINCT FROM IFMISSING({1}, NULL)",
        "IsNotSame" => "IFMISSING({0}, NULL) IS DISTINCT FROM IFMISSING({1}, NULL)",
        "IsOther" => "{0} IS DISTINCT FROM {1}",
        "Divide" => "{0} / {1}",
        "DivideWhole" => "TRUNC({0} / {1})",
        // It has one kind of number.
        "ToDecimal" or "ToDouble" or "ToSingle" => "{0}",
        "In" => "{0} IN {1}",
        "InWithNull" => "ANY v IN {1} SATISFIES v IS NOT DISTINCT FROM IFMISSING({0}, NULL) END",
        "Count" => "ARRAY_LENGTH({0})",
        "Length" => "LENGTH({0})",
        // A date is a text such as 2026-03-04T05:06:07.0000000Z, and a time is the end of it.
        "Year" => GetNumber("0", 4),
        "Month" => GetNumber("5", 2),
        "Day" => GetNumber("8", 2),
        "Hour" => GetNumber("POSITION({0}, 'T') + 1", 2),
        "Minute" => GetNumber("POSITION({0}, 'T') + 4", 2),
        "Second" => GetNumber("POSITION({0}, 'T') + 7", 2),
        "Date" => "(SUBSTR({0}, 0, 10) || 'T00:00:00.0000000Z')",
        // The first of January 1970 was a Thursday.
        "DayOfWeek" => $"(({day} % 7 + 11) % 7)",
        "DayOfYear" => $"({day} - FLOOR(STR_TO_MILLIS(SUBSTR({{0}}, 0, 4) || '-01-01') / 86400000) + 1)",
        "Concat" => $"CONCAT({JoinOperands(", ", count)})",
        "Trim" or "IsNullOrWhiteSpace" => "TRIM({0}, {1})",
        "ToLower" => "LOWER({0})",
        "ToUpper" => "UPPER({0})",
        "Replace" => "REPLACE({0}, {1}, {2})",
        "IndexOf" => "POSITION({0}, {1})",
        "Substring" => count > 2 ? "SUBSTR({0}, {1}, {2})" : "SUBSTR({0}, {1})",
        "Abs" => "ABS({0})",
        "Floor" => "FLOOR({0})",
        "Ceiling" => "CEIL({0})",
        "Round" => count > 1 ? "ROUND({0}, {1})" : "ROUND({0})",
        _ => null
    };

    private static partial (string Value, string List)? FindSearch(ValueNode value, ValueNode wanted)
        => wanted.Text.StartsWith('@') ? (value.Text, $"[{wanted.Text}]") : null;

    private partial ValueNode FindText(string name, Expression text, Expression part, bool ignoresCase) => CompareText(name switch
    {
        "StartsWith" => "STARTS_WITH({0}, {1})",
        "EndsWith" => "ENDS_WITH({0}, {1})",
        _ => "CONTAINS({0}, {1})"
    }, [text, part], ignoresCase);

    private partial ValueNode FindInList(ValueNode value, object[] list)
    {
        string values = Select.Statement.AddParameter(list);
        return Condition(Format("In", value.Operand, values)!, value.CanBeNull) with { Search = (value.Text, values) };
    }

    private partial IReadOnlyList<string> AddItems(QueryTranslator items, CollectionNode collection, bool usesRows, Expression whole)
    {
        EntityLink link = collection.Link;
        (EntitySource source, EntitySource owner) = EntitySource.Create(items.Select, link);
        items.Rows.Add((collection.Item, source, _ => throw NotSupported(whole)));
        if (usesRows)
        {
            // The groups cannot see the entities around them. An item leads to the one that has it, and this one to the others.
            foreach (var row in Rows.Where(row => row.Item == collection.Owner))
            {
                items.Rows.Add((row.Item, owner, other => link.IsPair ? throw NotSupported(whole)
                    : other.Rows.First(row => row.Item == collection.Item).Source.GetReference(link.Inverse)));
            }

            if (items.Rows.Count == 1)
            {
                throw NotSupported(whole);
            }

            foreach (var row in Rows.Where(row => row.Item != collection.Owner))
            {
                items.Rows.Add((row.Item, row.Copy(items), row.Copy));
            }
        }

        // One SELECT has the results for all entities, because one for each entity would read all items each time.
        string key = collection.Source.Id;
        Select.Relate(items.Select, owner.Id, key);
        return [key];
    }

    // One of the values can be null, and then the database cannot tell that another one is not among them.
    private partial ValueNode FindItem(QuerySelect items, IReadOnlyList<string> keys, bool isThere)
    {
        ValueNode isFound = Condition($"{keys[0]} IN {items.GetDistinctList(items.Columns[0])}", canBeNull: true);
        return isThere ? isFound : Condition(Format("IsNotTrue", isFound.Operand)!, canBeNull: false);
    }

    /// <summary>
    /// Forms the number that is at a place in a text, because the database cannot convert one.
    /// </summary>
    /// <param name="start">The place of its first digit.</param>
    /// <param name="count">The number of digits.</param>
    /// <returns>The format for the number.</returns>
    private static string GetNumber(string start, int count) => $"({string.Join(" + ", Enumerable.Range(0, count)
        .Select(index => $"POSITION('0123456789', SUBSTR({{0}}, {start} + {index}, 1)) * {(int)Math.Pow(10, count - 1 - index)}"))})";
}

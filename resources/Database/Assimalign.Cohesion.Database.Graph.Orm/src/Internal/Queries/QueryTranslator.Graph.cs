using System;
using System.Collections.Generic;
using System.Linq;
using System.Linq.Expressions;

// Deviates from the repo RootNamespace rule per design decision: this completes a type of the shared Context module, which
// keeps the namespace of the library that owns it.
namespace Assimalign.Cohesion.Orm.Internal;

internal sealed partial class QueryTranslator
{
    // The database has dates only as texts, such as 2026-12-25T08:30:00.0000000Z.
    private const string year = "toInteger(substring({0}, 0, 4))";
    private const string month = "toInteger(substring({0}, 5, 2))";
    private const string day = "toInteger(substring({0}, 8, 2))";

    // For a day of the week, January and February are the last months of the year before.
    private const string yearFromMarch = $"({year} - CASE WHEN {month} < 3 THEN 1 ELSE 0 END)";

    private static partial string? GetFormat(string name, int count) => name switch
    {
        "IsTrue" => "{0} IS TRUE",
        "IsNotTrue" => "{0} IS NOT TRUE",
        "IsNull" => "{0} IS NULL",
        "IsNotNull" => "{0} IS NOT NULL",
        "IsSame" => "COALESCE({0} = {1}, {0} IS NULL AND {1} IS NULL)",
        "IsNotSame" => "NOT COALESCE({0} = {1}, {0} IS NULL AND {1} IS NULL)",
        "IsOther" => "({0} = {1}) IS NOT TRUE",
        "Divide" => "{0} / {1}",
        // An integer is already whole here, but a ulong is a decimal in the database.
        "DivideWhole" => "floor({0} / {1})",
        "ToDecimal" => "CAST({0} AS DECIMAL)",
        "ToDouble" => "CAST({0} AS FLOAT64)",
        "ToSingle" => "CAST({0} AS REAL)",
        "NumberToText" => "toString({0})",
        "Length" => "char_length({0})",
        "Year" => year,
        "Month" => month,
        "Day" => day,
        "Hour" => GetTime(fromEnd: 16),
        "Minute" => GetTime(fromEnd: 13),
        "Second" => GetTime(fromEnd: 10),
        "DayOfWeek" => $"(({yearFromMarch} * 5 / 4 - {yearFromMarch} / 100 + {yearFromMarch} / 400"
            + $" + [0, 3, 2, 5, 0, 3, 5, 1, 4, 6, 2, 4][{month} - 1] + {day}) % 7)",
        "DayOfYear" => $"([0, 31, 59, 90, 120, 151, 181, 212, 243, 273, 304, 334][{month} - 1] + {day}"
            + $" + CASE WHEN {month} > 2 AND ({year} % 4 = 0 AND {year} % 100 <> 0 OR {year} % 400 = 0) THEN 1 ELSE 0 END)",
        "Date" => "(substring({0}, 0, 10) || 'T00:00:00.0000000Z')",
        "Concat" => $"({JoinOperands(" || ", count)})",
        // Its trim removes only spaces.
        "IsNullOrWhiteSpace" => $"reduce(t = {{0}}, i IN [{string.Join(", ", Enumerable.Range(0, _whiteSpace.Length))}] | replace(t, substring({{1}}, i, 1), ''))",
        "ToLower" => "toLower({0})",
        "ToUpper" => "toUpper({0})",
        "Replace" => "replace({0}, {1}, {2})",
        "Substring" => count > 2 ? "substring({0}, {1}, {2})" : "substring({0}, {1})",
        "Abs" => "abs({0})",
        "Floor" => "floor({0})",
        "Ceiling" => "ceil({0})",
        "Round" => count > 1 ? "round({0}, {1})" : "round({0})",
        _ => null
    };

    private static partial (string Value, string List)? FindSearch(ValueNode value, ValueNode wanted)
        => !value.IsOperation && wanted is { IsOperation: false, Text: ['@', ..] parameter } ? (value.Text, parameter) : null;

    private partial ValueNode FindText(string name, Expression text, Expression part, bool ignoresCase) => CompareText(name switch
    {
        "StartsWith" => "{0} STARTS WITH {1}",
        "EndsWith" => "{0} ENDS WITH {1}",
        _ => "{0} CONTAINS {1}"
    }, [text, part], ignoresCase);

    private partial ValueNode FindInList(ValueNode value, object[] list)
    {
        string values = Select.Statement.AddParameter(list);
        return Condition($"{value.Operand} IN {values}", value.CanBeNull) with
        {
            // With a search for each key, the statement gets too long for the database at about 15,000 keys.
            Search = !value.IsOperation && list.Length <= 5000 ? (value.Text, values) : null
        };
    }

    private partial IReadOnlyList<string> AddItems(QueryTranslator items, CollectionNode collection, bool usesRows, Expression whole)
    {
        // A nested query sees the entities around it.
        items.Select.Outer = Select;
        items.Rows.AddRange(Rows);
        EntitySource source = collection.Source.Follow(items.Select, collection.Link, isOptional: false);
        items.Rows.Add((collection.Item, source, _ => source));
        return [];
    }

    private partial ValueNode FindItem(QuerySelect items, IReadOnlyList<string> keys, bool isThere)
        => Condition($"{Select.AddGroups(items, keys, column: 0)} IS {(isThere ? "NOT NULL" : "NULL")}", canBeNull: false);

    // A time has no date before it, but both end in the same way.
    private static string GetTime(int fromEnd) => $"toInteger(substring({{0}}, char_length(replace({{0}}, 'Z', '')) - {fromEnd}, 2))";
}

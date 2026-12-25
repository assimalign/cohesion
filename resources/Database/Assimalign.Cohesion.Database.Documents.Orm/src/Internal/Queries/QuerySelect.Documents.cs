using System;
using System.Collections.Generic;
using System.Linq;

// Deviates from the repo RootNamespace rule per design decision: this completes a type of the shared Context module, which
// keeps the namespace of the library that owns it.
namespace Assimalign.Cohesion.Orm.Internal;

internal sealed partial class QuerySelect
{
    private const string firstId = "META(t0).id";

    private readonly List<(string Text, QuerySelect Select, int Column)> _groups = [];
    private string? _list;
    private bool _startsFromRows;
    private bool _hasGroups;

    private bool IsCollection => Inner is null && Sources[0].StartsWith('"');

    // The database reads only the documents that a condition on the id names. What belongs to them can use the same ids.
    public partial bool TryStartFrom(string list, string value)
    {
        if (IsCollection && value == firstId)
        {
            _list ??= list;
        }

        return false;
    }

    /// <summary>
    /// Reads only the rows that have a value from a list.
    /// </summary>
    /// <param name="value">The value.</param>
    /// <param name="list">The text of the list.</param>
    public void Restrict(string value, string list)
    {
        string condition = list.StartsWith('[') ? $"{value} = {list[1..^1]}" : $"{value} IN {list}";
        if (!TryStartFrom(list, value) && !Conditions.Contains(condition))
        {
            Conditions.Add(condition);
        }

        // The groups that these rows need themselves were added before the list was known.
        if (_groups.Count > 0 && value.StartsWith("t0.", StringComparison.Ordinal))
        {
            _list ??= $"(SELECT RAW {firstId} FROM {Sources[0]} WHERE {condition})";
        }
    }

    /// <summary>
    /// Writes a list with a value of each row.
    /// </summary>
    /// <param name="value">The value.</param>
    /// <returns>The text, or <see langword="null"/> for the ids of all documents of a collection.</returns>
    public string? GetList(string value)
        => value != firstId || !IsCollection || HasPage || Conditions.Count > 0 && (_list is null || _startsFromRows)
            ? $"({ToText($"RAW {value}", isOrdered: false)})" : _list;

    /// <summary>
    /// Writes a list with the different values of a column.
    /// </summary>
    /// <param name="value">The value.</param>
    /// <returns>The text.</returns>
    public string GetDistinctList(string value) => HasPage ? $"(SELECT DISTINCT RAW k FROM ({ToText($"RAW {value}")}) AS k)"
        : $"({ToText($"DISTINCT RAW {value}", isOrdered: false)})";

    public partial string AddGroups(QuerySelect groups, IReadOnlyList<string> keys, int column)
    {
        if (Take is not null || Conditions.Count > 0 && _list is null)
        {
            StartFromRows();
        }

        _hasGroups = true;
        if (!IsCollection || keys[0] != firstId)
        {
            if (GetKeys(keys[0]) is { } list)
            {
                groups.Restrict(groups.Columns[0], list);
            }

            // It compares the key with those of all groups.
            return $"FIRST g.c{column} FOR g IN ({groups.ToText()}) WHEN g.c0 = {keys[0]} END";
        }

        string text = groups.ToText("");
        if (_groups.Find(other => other.Text == text).Select is { } known)
        {
            column = known.AddColumn(groups.Columns[column]);
            groups = known;
        }

        int index = _groups.IndexOf((text, groups, column));
        if (index < 0)
        {
            index = _groups.Count;
            _groups.Add((text, groups, column));
        }

        return $"g.a{index}";
    }

    // The database evaluates the list again for each of the groups. That is too much when the rows need groups themselves.
    private partial bool TryStartFromRows()
    {
        if (!IsCollection || _hasGroups)
        {
            return false;
        }

        _list = $"({ToText($"RAW {firstId}", isOrdered: false)})";
        _startsFromRows = true;
        return true;
    }

    // Few rows need few groups.
    private string? GetKeys(string key)
    {
        string? rows = Inner is not null ? GetSource(0) : IsCollection && _list is not null ? $"{_list} AS k JOIN {Sources[0]} ON {firstId} = k" : null;
        return rows is null || !key.StartsWith("t0.", StringComparison.Ordinal) ? null : $"(SELECT RAW {key} FROM {rows})";
    }

    /// <remarks>
    /// The database joins only documents, and only by their ids. So the ids of the documents and the results for the groups
    /// come together first, and lead to the documents then.
    /// </remarks>
    private partial string GetSource(int index)
    {
        if (index > 0)
        {
            return Sources[index];
        }

        if (Inner is not null)
        {
            return $"({Inner.ToText()}) AS t0";
        }

        if (_groups.Count == 0)
        {
            return _startsFromRows ? $"{_list} AS k JOIN {Sources[0]} ON {firstId} = k" : Sources[0];
        }

        List<string> parts = [_list is null ? $"SELECT {firstId} AS k FROM {Sources[0]}" : $"SELECT k AS k FROM {_list} AS k"];
        foreach (var results in _groups.Index().GroupBy(group => group.Item.Select))
        {
            QuerySelect select = results.Key;
            if (_list is not null)
            {
                select.Restrict(select.Columns[0], _list);
            }

            parts.Add(select.ToText(string.Join(", ", results.Select(group => $"{select.Columns[group.Item.Column]} AS a{group.Index}").Prepend($"{select.Columns[0]} AS k"))));
        }

        string values = string.Join(", ", _groups.Select((_, i) => $"MAX(x.a{i}) AS a{i}"));
        return $"(SELECT x.k AS k, {values} FROM (({string.Join(") UNION ALL (", parts)})) AS x GROUP BY x.k) AS g JOIN {Sources[0]} ON {firstId} = g.k";
    }
}

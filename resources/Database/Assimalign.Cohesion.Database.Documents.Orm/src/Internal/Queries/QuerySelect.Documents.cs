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
    }

    /// <summary>
    /// Prepares a query for something that belongs to the rows of this one. It does not read what belongs to others.
    /// </summary>
    /// <param name="items">The other query.</param>
    /// <param name="owner">Its value that leads to a row, which becomes its first column.</param>
    /// <param name="key">The same value in this query.</param>
    public void Relate(QuerySelect items, string owner, string key)
    {
        items.AddColumn(owner);
        if (GetKeys(key) is { } list)
        {
            items.Restrict(owner, list);
        }
    }

    /// <summary>
    /// Writes a list with a value of each row.
    /// </summary>
    /// <param name="value">The value.</param>
    /// <returns>The text, or <see langword="null"/> for the ids of all documents of a collection.</returns>
    public string? GetList(string value)
        => value != firstId || !IsCollection || HasPage || Conditions.Count > 0 && _list is null ? $"({ToText($"RAW {value}", isOrdered: false)})" : _list;

    /// <summary>
    /// Writes a list with the different values of a column.
    /// </summary>
    /// <param name="value">The value.</param>
    /// <returns>The text.</returns>
    public string GetDistinctList(string value) => HasPage ? $"(SELECT DISTINCT RAW k FROM ({ToText($"RAW {value}")}) AS k)"
        : $"({ToText($"DISTINCT RAW {value}", isOrdered: false)})";

    public partial string AddGroups(QuerySelect groups, IReadOnlyList<string> keys, int column)
    {
        _hasGroups = true;
        groups.Groups.Add(groups.Columns[0]);
        if (keys[0] != firstId)
        {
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

    // Everything that belongs to the rows evaluates the page again. That is too much when it needs groups.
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

    // Without DISTINCT the database would keep a value as often as it finds it.
    private string? GetKeys(string key)
    {
        if (Take is not null)
        {
            StartFromRows();
        }

        KeepRows();
        bool isId = key == firstId;
        if (isId && _list is not null)
        {
            return _list;
        }

        return (isId || key.StartsWith("t0.", StringComparison.Ordinal)) && GetRows(isFirst: true) is { } rows
            ? $"(SELECT {(isId ? "" : "DISTINCT ")}RAW {key} FROM {rows})" : null;
    }

    private partial string GetFirstSource() => Inner is not null ? $"({Inner.ToText()}) AS t0"
        : _startsFromRows ? $"{_list} AS k JOIN {Sources[0]} ON {firstId} = k" : Sources[0];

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

        if (_groups.Count == 0)
        {
            return GetFirstSource();
        }

        List<string> parts = [_list is null ? $"SELECT {firstId} AS k FROM {GetRows(isFirst: true) ?? Sources[0]}" : $"SELECT k AS k FROM {_list} AS k"];
        foreach (var results in _groups.Index().GroupBy(group => group.Item.Select))
        {
            QuerySelect select = results.Key;
            if (_list is not null)
            {
                // A condition on the id can come after the first group.
                select.Restrict(select.Columns[0], _list);
            }

            parts.Add(select.ToText(string.Join(", ", results.Select(group => $"{select.Columns[group.Item.Column]} AS a{group.Index}").Prepend($"{select.Columns[0]} AS k"))));
        }

        string values = string.Join(", ", _groups.Select((_, i) => $"MAX(x.a{i}) AS a{i}"));
        return $"(SELECT x.k AS k, {values} FROM (({string.Join(") UNION ALL (", parts)})) AS x GROUP BY x.k) AS g JOIN {Sources[0]} ON {firstId} = g.k";
    }
}

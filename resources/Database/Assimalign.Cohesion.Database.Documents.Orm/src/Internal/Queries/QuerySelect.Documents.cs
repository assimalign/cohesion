using System.Collections.Generic;
using System.Linq;

// Deviates from the repo RootNamespace rule per design decision: this completes a type of the shared Context module, which
// keeps the namespace of the library that owns it.
namespace Assimalign.Cohesion.Orm.Internal;

internal sealed partial class QuerySelect
{
    private const string firstId = "META(t0).id";

    private readonly List<(QuerySelect Select, int Column)> _groups = [];
    private string? _list;

    private bool IsCollection => Inner is null && Sources[0].StartsWith('"');

    // A condition would read all documents. The database finds a document only by a join with its id.
    public partial bool TryStartFrom(string list, string value)
    {
        if (!IsCollection || value != firstId || _list is not null && _list != list)
        {
            return false;
        }

        _list = list;
        return true;
    }

    /// <summary>
    /// Reads only the rows that have a value from a list.
    /// </summary>
    /// <param name="value">The value.</param>
    /// <param name="list">The text of the list.</param>
    public void Restrict(string value, string list)
    {
        // Only a comparison with one value can use an index.
        string condition = list.StartsWith('[') ? $"{value} = {list[1..^1]}" : $"{value} IN {list}";
        if (!TryStartFrom(list, value) && !Conditions.Contains(condition))
        {
            Conditions.Add(condition);
        }
    }

    /// <summary>
    /// Writes a list with a value of each row.
    /// </summary>
    /// <param name="value">The value.</param>
    /// <returns>The text, or <see langword="null"/> for the ids of all documents of a collection.</returns>
    public string? GetList(string value)
        => value != firstId || !IsCollection || _list is null && (Conditions.Count > 0 || HasPage) ? $"({ToText($"RAW {value}", isOrdered: false)})" : _list;

    /// <summary>
    /// Writes a list with the different values of a column.
    /// </summary>
    /// <param name="value">The value.</param>
    /// <returns>The text.</returns>
    public string GetDistinctList(string value) => HasPage ? $"(SELECT DISTINCT RAW k FROM ({ToText($"RAW {value}")}) AS k)"
        : $"({ToText($"DISTINCT RAW {value}", isOrdered: false)})";

    public partial string AddGroups(QuerySelect groups, IReadOnlyList<string> keys, int column)
    {
        string text = groups.ToText();
        if (!IsCollection || keys[0] != firstId)
        {
            // It compares the key with those of all groups.
            return $"FIRST g.c{column} FOR g IN ({text}) WHEN g.c0 = {keys[0]} END";
        }

        int index = _groups.FindIndex(other => other.Select.ToText() == text);
        if (index < 0)
        {
            index = _groups.Count;
            _groups.Add((groups, column));
        }

        return $"g.a{index}";
    }

    /// <remarks>
    /// The database joins only documents, and only by their ids. So the ids of the documents and the results for the groups
    /// come together first, and lead to the documents then.
    /// </remarks>
    private partial string GetFirstSource()
    {
        if (Inner is not null)
        {
            return $"({Inner.ToText()}) AS t0";
        }

        if (_groups.Count == 0)
        {
            return _list is null ? Sources[0] : $"{_list} AS k JOIN {Sources[0]} ON {firstId} = k";
        }

        List<string> parts = [_list is null ? $"SELECT {firstId} AS k FROM {Sources[0]}" : $"SELECT k AS k FROM {_list} AS k"];
        foreach ((int index, (QuerySelect select, int column)) in _groups.Index())
        {
            if (_list is not null)
            {
                select.Restrict(select.Columns[0], _list);
            }

            parts.Add(select.ToText($"{select.Columns[0]} AS k, {select.Columns[column]} AS a{index}"));
        }

        string results = string.Join(", ", _groups.Select((_, index) => $"MAX(x.a{index}) AS a{index}"));
        return $"(SELECT x.k AS k, {results} FROM (({string.Join(") UNION ALL (", parts)})) AS x GROUP BY x.k) AS g JOIN {Sources[0]} ON {firstId} = g.k";
    }
}

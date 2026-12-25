using System;
using System.Collections.Generic;
using System.Linq;

// Deviates from the repo RootNamespace rule per design decision: this completes a type of the shared Context module, which
// keeps the namespace of the library that owns it.
namespace Assimalign.Cohesion.Orm.Internal;

internal sealed partial class QuerySelect
{
    private readonly Dictionary<string, (int Index, QuerySelect Select)> _groups = [];
    private (QuerySelect Select, IReadOnlyList<string> Keys)? _owner;
    private (int Sources, IReadOnlyList<string> Conditions) _filter = (1, []);

    public partial bool TryStartFrom(string list, string value)
    {
        // Only a join can use an index for several values. It needs a table, and not the results of another SELECT.
        if (Inner is not null || Keys.Count > 0 || !value.StartsWith("t0.", StringComparison.Ordinal) || !Sources[0].StartsWith('"'))
        {
            return false;
        }

        Sources[0] = $"unnest({list}) AS i (k) JOIN {Sources[0]} ON {value} = i.k";
        return true;
    }

    public partial string AddGroups(QuerySelect groups, IReadOnlyList<string> keys, int column)
    {
        string value = groups.Columns[column];
        // Two entities of a row can need the same groups, and each of them another one.
        string id = $"{string.Join('\n', keys)}\n{groups.GetId()}";
        if (!_groups.TryGetValue(id, out (int Index, QuerySelect Select) known))
        {
            if (Take is not null)
            {
                StartFromRows();
            }

            // The conditions until now need no groups, so the groups can start from them.
            if (_groups.Count == 0 && Conditions.Count > 0)
            {
                _filter = (Sources.Count, [.. Conditions]);
            }

            // Only GetSource writes the groups, because more of their columns can be needed until then.
            groups._owner = (this, keys);
            known = (Sources.Count, groups);
            _groups.Add(id, known);
            Sources.Add("LEFT JOIN");
        }

        return $"t{known.Index}.c{known.Select.AddColumn(value)}";
    }

    // More columns can come, so they are not a part of it.
    private string GetId()
        => string.Join('\n', [.. Sources, .. Conditions, .. Groups, .. _groups.SelectMany(groups => groups.Value.Select.Columns.Prepend(groups.Key))]);

    // Everything that needs the rows gets the same ones, also when several have the same place in the order.
    private partial bool TryStartFromRows()
    {
        Sources[0] = $"{Statement.AddTable(ToText("t0.*"))} AS t0";
        _filter = (1, []);
        return true;
    }

    private partial string GetSource(int index)
    {
        if (index == 0)
        {
            return GetFirstSource();
        }

        return _groups.Values.FirstOrDefault(groups => groups.Index == index).Select is { } select
            ? $"LEFT JOIN ({select.ToText()}) AS t{index} ON {string.Join(" AND ", select._owner!.Value.Keys.Select((key, i) => $"t{index}.c{i} = {key}"))}"
            : Sources[index];
    }

    private string GetFirstSource()
    {
        if (Inner is not null && Sources[0].Length == 0)
        {
            string rows = Inner.ToText();
            Sources[0] = _groups.Count > 0 ? $"{Statement.AddTable(rows)} AS t0" : $"({rows}) AS t0";
        }

        return _owner is var (owner, keys) && Sources[0].StartsWith('"') ? Restrict(owner, keys) : Sources[0];
    }

    private string Restrict(QuerySelect owner, IReadOnlyList<string> keys)
    {
        (string Key, string Column)[] parts = [.. keys.Zip(Columns).Where(part => part.Second.StartsWith("t0.", StringComparison.Ordinal))];
        if (parts.Length == 0 || owner.GetRows(isFirst: parts.All(part => part.Key.StartsWith("t0.", StringComparison.Ordinal))) is not { } rows)
        {
            return Sources[0];
        }

        // The database keeps these rows in memory, and there can be very many. So they have only the keys.
        string table = Statement.AddTable($"SELECT DISTINCT {string.Join(", ", parts.Select((part, i) => $"{part.Key} AS k{i}"))} FROM {rows}");
        return $"{table} AS r JOIN {Sources[0]} ON {string.Join(" AND ", parts.Select((part, i) => $"{part.Column} = r.k{i}"))}";
    }

    // Few rows need few groups. When the rows are those of a whole table, all groups together are faster.
    private string? GetRows(bool isFirst)
    {
        string first = GetFirstSource();
        if (first.StartsWith('"') && _filter.Conditions.Count == 0)
        {
            return null;
        }

        IEnumerable<string> sources = Sources.Skip(1).Take(isFirst ? _filter.Sources - 1 : Sources.Count).Where(source => source != "LEFT JOIN").Prepend(first);
        return string.Join(' ', sources) + (_filter.Conditions.Count == 0 ? "" : $" WHERE {string.Join(" AND ", _filter.Conditions)}");
    }
}

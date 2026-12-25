using System;
using System.Collections.Generic;
using System.Linq;

// Deviates from the repo RootNamespace rule per design decision: this completes a type of the shared Context module, which
// keeps the namespace of the library that owns it.
namespace Assimalign.Cohesion.Orm.Internal;

internal sealed partial class QuerySelect
{
    private readonly Dictionary<string, string> _groups = [];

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
        string text = $"({groups.ToText()})";
        // Two entities of a row can need the same groups, and each of them another one.
        string id = string.Join(' ', keys.Append(text));
        if (!_groups.TryGetValue(id, out string? name))
        {
            name = AddSource(text, "LEFT JOIN", name => string.Join(" AND ", keys.Select((key, i) => $"{name}.c{i} = {key}")));
            _groups.Add(id, name);
        }

        return $"{name}.c{column}";
    }

    private partial string GetFirstSource() => Inner is null ? Sources[0] : $"({Inner.ToText()}) AS t0";
}

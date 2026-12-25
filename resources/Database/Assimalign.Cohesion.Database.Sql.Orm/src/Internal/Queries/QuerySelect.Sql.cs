using System;
using System.Collections.Generic;
using System.Linq;

// Deviates from the repo RootNamespace rule per design decision: this completes a type of the shared Context module, which
// keeps the namespace of the library that owns it.
namespace Assimalign.Cohesion.Orm.Internal;

internal sealed partial class QuerySelect
{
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
        int index = Sources.FindIndex(source => source.StartsWith($"LEFT JOIN {text} AS ", StringComparison.Ordinal));
        string name = index >= 0 ? $"t{index}" : AddSource(text, "LEFT JOIN",
            name => string.Join(" AND ", keys.Select((key, i) => $"{name}.c{i} = {key}")));
        return $"{name}.c{column}";
    }

    private partial string GetFirstSource() => Inner is null ? Sources[0] : $"({Inner.ToText()}) AS t0";
}

using System;
using System.Collections.Generic;
using System.Linq;

// Deviates from the repo RootNamespace rule per design decision: this completes a type of the shared Context module, which
// keeps the namespace of the library that owns it.
namespace Assimalign.Cohesion.Orm.Internal;

internal sealed partial class QueryPart
{
    /// <summary>
    /// Gets the columns with the entity, or none when a <c>Select</c> does not return it.
    /// </summary>
    public IReadOnlyList<int> Columns { get; private set; } = [];

    /// <summary>
    /// Gets the column with the position of a row, which comes last.
    /// </summary>
    public int Position { get; private set; }

    /// <summary>
    /// Gets or sets the place of the first column in the rows of the statement.
    /// </summary>
    public int Offset { get; set; }

    /// <summary>
    /// Gives each row its position, because a statement for several parts returns their rows in any order.
    /// </summary>
    public void Number()
    {
        if (Select.HasPage)
        {
            Nest(keepsColumns: true);
        }

        Position = Select.AddColumn(Select.GetNumber());
        Select.Order.Clear();
    }

    public partial EntityKey? ReadKey(QueryRow row)
    {
        object?[] values = [.. Link!.SourceSlots.Select((slot, i) => row.Read(i, Link.Source.Slots[slot].Mapping.Stored, Link))];
        return EntityKey.Create(values, [.. values.Select((_, i) => i)]);
    }

    private static partial EntitySource AddRelated(QueryPart parent, EntityLink link)
    {
        QuerySelect select = new(parent.Select.Statement);
        string[] keys = [.. link.SourceSlots.Select(slot => $"n{parent.Index}.c{parent.Columns[slot]}")];
        string parents = select.AddSource($"(SELECT DISTINCT {string.Join(", ", keys.Select((key, i) => $"{key} AS k{i}"))} FROM n{parent.Index}"
            + $" WHERE {string.Join(" AND ", keys.Select(key => $"{key} IS NOT NULL"))})");
        select.Keys = [.. keys.Select((_, i) => $"{parents}.k{i}")];
        foreach (string key in select.Keys)
        {
            select.AddColumn(key);
        }

        return EntitySource.Join(select, link, select.Keys).Rows;
    }

    private partial Func<QueryRow, (EntityMap Map, object?[] Values)?> AddValues(EntitySource source, bool isItem)
    {
        EntityMap map = source.Map;
        int[] columns = [.. Enumerable.Range(0, map.Slots.Count).Select(slot => Select.AddColumn(source.GetColumn(slot)))];
        if (isItem)
        {
            Columns = columns;
        }

        return row =>
        {
            object?[] values = new object?[columns.Length];
            for (int i = 0; i < values.Length; i++)
            {
                values[i] = row.Read(columns[i], map.Slots[i].Mapping.Stored, map.Slots[i]);
            }

            return (map, values);
        };
    }
}

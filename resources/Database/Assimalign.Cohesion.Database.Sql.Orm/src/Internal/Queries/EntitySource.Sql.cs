using System;
using System.Collections.Generic;
using System.Linq;

using Assimalign.Cohesion.Database.Sql.Orm;
using Assimalign.Cohesion.Database.Sql.Orm.Internal;

// Deviates from the repo RootNamespace rule per design decision: this completes a type of the shared Context module, which
// keeps the namespace of the library that owns it.
namespace Assimalign.Cohesion.Orm.Internal;

internal sealed partial class EntitySource
{
    public EntitySource(QuerySelect select, EntityMap map, Func<int, string> getColumn, bool isOptional = false)
    {
        Select = select;
        Map = map;
        GetColumn = getColumn;
        IsOptional = isOptional;
    }

    /// <summary>
    /// Gets the text for the value with an index.
    /// </summary>
    public Func<int, string> GetColumn { get; }

    public partial IReadOnlyList<ValueNode> Key => [.. Map.Key.Select(slot => GetValue(slot).Match(other: null))];

    public partial string Presence => GetColumn(Map.Key[0]);

    public static partial EntitySource Create(QuerySelect select, EntityMap map) => Join(select, map, "FROM", []);

    /// <summary>
    /// Adds the table of an entity.
    /// </summary>
    /// <param name="select">The <c>SELECT</c> to add it to.</param>
    /// <param name="map">The entity.</param>
    /// <param name="join">The kind of join when it is not the first source.</param>
    /// <param name="values">The values to find the rows by when it is not the first source.</param>
    /// <returns>The rows of the entity.</returns>
    public static EntitySource Join(QuerySelect select, EntityMap map, string join, IReadOnlyList<(int Slot, string Value)> values)
    {
        Dictionary<SqlOrmTable, string> names = [];
        bool isFirst = select.Sources.Count == 0;
        names[map.Table] = select.AddSource(QueryStatement.Quote(map.Table.Name), join, name =>
        {
            string[] conditions = [.. values.Select(value => $"{Column(name, value.Slot)} = {value.Value}")];
            return string.Join(" AND ", map.GetPresence(slot => Column(name, slot)) is { } present ? [.. conditions, present] : conditions);
        });
        EntitySource source = new(select, map, GetColumn, join == "LEFT JOIN");
        if (isFirst && map.GetPresence(GetColumn) is { } filter)
        {
            select.Conditions.Add(filter);
        }

        return source;

        string Column(string name, int slot) => $"{name}.{QueryStatement.Quote(map.Slots[slot].Column.Name)}";

        string GetColumn(int slot)
        {
            SqlOrmTable table = map.Slots[slot].Column.Table;
            if (!names.TryGetValue(table, out string? name))
            {
                // The key of a split table has the parts in the same order.
                name = select.AddSource(QueryStatement.Quote(table.Name), "LEFT JOIN", other => string.Join(" AND ",
                    table.Key.Zip(map.Key, (column, key) => $"{other}.{QueryStatement.Quote(column.Name)} = {GetColumn(key)}")));
                names.Add(table, name);
            }

            return Column(name, slot);
        }
    }

    /// <summary>
    /// Adds the rows that a relationship leads to.
    /// </summary>
    /// <param name="select">The <c>SELECT</c> to add them to.</param>
    /// <param name="link">The relationship.</param>
    /// <param name="keys">The values that lead to them, or <see langword="null"/> when they are the first source.</param>
    /// <returns>The rows, and for each of them the values that lead to it.</returns>
    public static (EntitySource Rows, IReadOnlyList<string> Keys) Join(QuerySelect select, EntityLink link, IReadOnlyList<string>? keys)
    {
        if (link.Join is not { } join)
        {
            EntitySource rows = Join(select, link.Target, "JOIN", keys is null ? [] : [.. link.TargetSlots.Zip(keys)]);
            return (rows, [.. link.TargetSlots.Select(rows.GetColumn)]);
        }

        string between = select.AddSource(QueryStatement.Quote(join.Name), condition: name => string.Join(" AND ",
            link.SourceColumns.Zip(keys!, (column, key) => $"{name}.{QueryStatement.Quote(column)} = {key}")));
        return (Join(select, link.Target, "JOIN", [.. link.TargetSlots.Zip(link.TargetColumns.Select(GetColumn))]),
            [.. link.SourceColumns.Select(GetColumn)]);

        string GetColumn(string column) => $"{between}.{QueryStatement.Quote(column)}";
    }

    public partial ValueNode GetValue(int slot)
    {
        string column = GetColumn(slot);
        ValueMapping mapping = Map.Slots[slot].Mapping;
        // A CHAR column drops the spaces at its end when it becomes a text, and with them a character that is a space.
        string? text = mapping.Stored.Element != typeof(char) ? null
            : mapping.Stored.IsArray ? $"ARRAY_REPLACE(CAST({column} AS TEXT[]), '', ' ')" : $"RPAD({column}, 1)";
        return new ValueNode(text ?? column, mapping)
        {
            CanBeNull = IsOptional || !Map.Slots[slot].IsRequired,
            Column = text is null ? null : column
        };
    }

    public partial EntitySource GetReference(EntityLink link)
    {
        if (!References.TryGetValue(link, out EntitySource? reference))
        {
            EntitySource? joined = null;
            reference = new EntitySource(Select, link.Target, slot =>
            {
                if (link.IsOnSource && link.TargetSlots[0] == slot)
                {
                    return GetColumn(link.SourceSlots[0]);
                }

                joined ??= Join(Select, link.Target, "LEFT JOIN", [.. link.TargetSlots.Zip(link.SourceSlots.Select(GetColumn))]);
                return joined.GetColumn(slot);
            }, IsOptional || !link.IsOnSource || !Map.Slots[link.SourceSlots[0]].IsRequired);
            References.Add(link, reference);
        }

        return reference;
    }

    public partial EntitySource Import(QuerySelect select) => new(select, Map, slot => select.Import(GetColumn(slot)), IsOptional);
}

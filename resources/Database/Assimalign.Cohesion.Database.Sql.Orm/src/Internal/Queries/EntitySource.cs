using System;
using System.Collections.Generic;
using System.Linq;

using Assimalign.Cohesion.Orm.Internal;

namespace Assimalign.Cohesion.Database.Sql.Orm.Internal;

/// <summary>
/// Gives access to the values of an entity in a <c>SELECT</c>, and joins further tables when their values are used.
/// </summary>
internal sealed class EntitySource
{
    public EntitySource(SqlSelect select, EntityMap map, Func<int, string> getColumn, bool isOptional = false)
    {
        Select = select;
        Map = map;
        GetColumn = getColumn;
        IsOptional = isOptional;
    }

    public SqlSelect Select { get; }

    public EntityMap Map { get; }

    /// <summary>
    /// Gets the text for the value with an index.
    /// </summary>
    public Func<int, string> GetColumn { get; }

    /// <summary>
    /// Gets whether there can be no entity. Its values are null then.
    /// </summary>
    public bool IsOptional { get; }

    public Dictionary<EntityLink, EntitySource> References { get; } = [];

    /// <summary>
    /// Adds the table of an entity.
    /// </summary>
    /// <param name="select">The <c>SELECT</c> to add it to.</param>
    /// <param name="map">The entity.</param>
    /// <param name="join">The kind of join when it is not the first source.</param>
    /// <param name="values">The values to find the rows by when it is not the first source.</param>
    /// <returns>The rows of the entity.</returns>
    public static EntitySource Create(SqlSelect select, EntityMap map, string join = "JOIN", IReadOnlyList<(int Slot, string Value)>? values = null)
    {
        Dictionary<SqlTable, string> names = [];
        bool isFirst = select.Sources.Count == 0;
        names[map.Table] = select.AddSource(SqlStatement.Quote(map.Table.Name), join, name =>
        {
            string[] conditions = [.. values!.Select(value => $"{Column(name, value.Slot)} = {value.Value}")];
            return string.Join(" AND ", map.GetPresence(slot => Column(name, slot)) is { } present ? [.. conditions, present] : conditions);
        });
        EntitySource source = new(select, map, GetColumn, join == "LEFT JOIN");
        if (isFirst && map.GetPresence(GetColumn) is { } filter)
        {
            select.Conditions.Add(filter);
        }

        return source;

        string Column(string name, int slot) => $"{name}.{SqlStatement.Quote(map.Slots[slot].Column)}";

        string GetColumn(int slot)
        {
            SqlTable table = map.Slots[slot].Table;
            if (!names.TryGetValue(table, out string? name))
            {
                // The key of a second table has the parts in the same order.
                name = select.AddSource(SqlStatement.Quote(table.Name), "LEFT JOIN", other => string.Join(" AND ",
                    table.Key.Zip(map.Key, (column, key) => $"{other}.{SqlStatement.Quote(column)} = {GetColumn(key)}")));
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
    public static (EntitySource Rows, IReadOnlyList<string> Keys) Create(SqlSelect select, EntityLink link, IReadOnlyList<string>? keys)
    {
        if (link.Join is not { } join)
        {
            EntitySource rows = Create(select, link.Target, values: keys is null ? null : [.. link.TargetSlots.Zip(keys)]);
            return (rows, [.. link.TargetSlots.Select(rows.GetColumn)]);
        }

        string between = select.AddSource(SqlStatement.Quote(join.Name), condition: name => string.Join(" AND ",
            link.SourceColumns.Zip(keys!, (column, key) => $"{name}.{SqlStatement.Quote(column)} = {key}")));
        return (Create(select, link.Target, values: [.. link.TargetSlots.Zip(link.TargetColumns.Select(GetColumn))]),
            [.. link.SourceColumns.Select(GetColumn)]);

        string GetColumn(string column) => $"{between}.{SqlStatement.Quote(column)}";
    }

    public SqlValue GetValue(int slot) => new(GetColumn(slot), Map.Slots[slot].Mapping) { CanBeNull = IsOptional || !Map.Slots[slot].IsRequired };

    /// <summary>
    /// Follows a relationship to one entity.
    /// </summary>
    /// <param name="link">The relationship.</param>
    /// <returns>The related entity. Its table is joined when a value other than the foreign key is used.</returns>
    public EntitySource GetReference(EntityLink link)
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

                joined ??= Create(Select, link.Target, "LEFT JOIN", [.. link.TargetSlots.Zip(link.SourceSlots.Select(GetColumn))]);
                return joined.GetColumn(slot);
            }, IsOptional || !link.IsOnSource || !Map.Slots[link.SourceSlots[0]].IsRequired);
            References.Add(link, reference);
        }

        return reference;
    }
}

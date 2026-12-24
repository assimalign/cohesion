using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;

using Assimalign.Cohesion.Orm;

namespace Assimalign.Cohesion.Database.Sql.Orm.Internal;

/// <summary>
/// Describes a row of an entity: its stored values in their tables, and the rows it leads to.
/// </summary>
/// <remarks>
/// The stored values have the indexes of the generated members. The foreign keys without a property follow them.
/// </remarks>
internal sealed class SqlEntityMap
{
    private SqlEntityMap(IOrmEntityType entity, SqlTable table, IReadOnlyDictionary<Type, EntityAccessor> accessors, IReadOnlyList<SqlTable> tables)
    {
        Entity = entity;
        Table = table;
        Accessor = accessors[entity.Type];
        SecondTables = [.. tables.Where(other => other.Entity == entity && other != table)];

        List<SqlSlot> slots = [];
        foreach (IOrmTypeMember value in entity.Values)
        {
            SqlTable place = SecondTables.Prepend(table).First(other => other.Values.Any(column => column.Value == value));
            slots.Add(CreateSlot(value.Name, place, place.GetColumn(value).Name, value.IsRequired, entity, place.GetColumn(value), accessors));
        }

        foreach (SqlForeignKey key in table.ForeignKeys.Where(key => table.FindColumn(key.Column) is null))
        {
            slots.Add(CreateSlot(key.Navigation.Name, table, key.Column, entity.Key.Contains(key.Navigation),
                key.Navigation.Target, key.TargetColumn, accessors));
        }

        Slots = slots.AsReadOnly();
        Key = [.. entity.Key.Select(part => part is IOrmEntityNavigation reference ? FindForeignKey(reference)
            : slots.FindIndex(slot => slot.Path == part.Name))];
    }

    public IOrmEntityType Entity { get; }

    public EntityAccessor Accessor { get; }

    public SqlTable Table { get; }

    public IReadOnlyList<SqlTable> SecondTables { get; }

    public IReadOnlyList<SqlSlot> Slots { get; }

    public IReadOnlyList<int> Key { get; }

    /// <summary>
    /// Gets the relationships in both directions, properties first and in the order of their indexes.
    /// </summary>
    public IReadOnlyList<SqlLink> Links { get; private set; } = [];

    /// <summary>
    /// Gets whether the row belongs to another entity, which has this one as a part.
    /// </summary>
    public bool IsPart => Table.SharedKey is not null;

    public static IReadOnlyDictionary<Type, SqlEntityMap> Create(IReadOnlyList<SqlTable> tables, IReadOnlyDictionary<Type, EntityAccessor> accessors)
    {
        var maps = tables.Where(table => table.Entity is not null && !table.IsSecond)
            .ToDictionary(table => table.Entity!.Type, table => new SqlEntityMap(table.Entity!, table, accessors, tables));
        foreach (SqlEntityMap map in maps.Values)
        {
            map.Links = [.. map.Entity.Navigations.Select((navigation, index)
                => SqlLink.Create(navigation, index, map, maps[navigation.Target.Type], tables))];
        }

        return maps;
    }

    public int FindForeignKey(IOrmEntityNavigation reference)
    {
        string column = Table.ForeignKeys.First(key => key.Navigation == reference).Column;
        return Slots.Index().First(slot => slot.Item.Table == Table && slot.Item.Column.Equals(column, StringComparison.OrdinalIgnoreCase)).Index;
    }

    /// <summary>
    /// Finds a stored value by the path of its property.
    /// </summary>
    /// <param name="path">The path, such as <c>Info.Surname</c>.</param>
    /// <returns>Its index, or <see langword="null"/> when the path leads to something else.</returns>
    public int? FindValue(string path)
        => Enumerable.Range(0, Accessor.Values.Count).Where(slot => Slots[slot].Path == path).Select(slot => (int?)slot).FirstOrDefault();

    /// <summary>
    /// Gets the stored values of a value object.
    /// </summary>
    /// <param name="path">The path of the value object.</param>
    /// <returns>Their indexes, or none when the path leads to something else.</returns>
    public IEnumerable<int> GetValues(string path)
        => Enumerable.Range(0, Accessor.Values.Count).Where(slot => Slots[slot].Path.StartsWith(path + ".", StringComparison.Ordinal));

    /// <summary>
    /// Forms the condition that a row has this entity when it is a part of another one.
    /// </summary>
    /// <param name="getColumn">Gets the text for the value with an index.</param>
    /// <returns>The condition, or <see langword="null"/> when every row has the entity.</returns>
    public string? GetPresence(Func<int, string> getColumn)
    {
        int[] own = IsPart ? [.. Enumerable.Range(0, Slots.Count).Where(slot => Slots[slot].Table == Table && !Key.Contains(slot))] : [];
        // A required value is enough to tell. Without one, the entity is there as soon as it has any value.
        int[] telling = [.. own.Where(slot => Slots[slot].IsRequired).Take(1)];
        string[] conditions = [.. (telling.Length > 0 ? telling : own).Select(slot => $"{getColumn(slot)} IS NOT NULL")];
        return conditions.Length > 1 ? $"({string.Join(" OR ", conditions)})" : conditions.FirstOrDefault();
    }

    /// <summary>
    /// Reads the stored values of an entity.
    /// </summary>
    /// <param name="entity">The entity.</param>
    /// <returns>The values in the order of <see cref="Slots"/>. A foreign key without a property has none.</returns>
    public object?[] Read(object entity)
    {
        object?[] row = new object?[Slots.Count];
        Accessor.GetValues(entity, row.AsSpan(0, Accessor.Values.Count));
        return row;
    }

    /// <summary>
    /// Reads the key of an entity. A related entity counts more than the property for its key.
    /// </summary>
    /// <param name="entity">The entity.</param>
    /// <returns>The stored key, or <see langword="null"/> when a part of it has no value.</returns>
    public EntityKey? FindKey(object entity)
    {
        object?[] row = Read(entity);
        foreach (SqlLink link in Links.Where(link => link.IsOnSource && link.Index >= 0 && Key.Contains(link.SourceSlots[0])))
        {
            if (Accessor.GetNavigation(entity, link.Index) is { } other)
            {
                row[link.SourceSlots[0]] = link.Target.FindKey(other)?.Parts[0];
            }
        }

        return EntityKey.Create(row, Key);
    }

    /// <summary>
    /// Reads the key of an entity.
    /// </summary>
    /// <param name="entity">The entity.</param>
    /// <returns>The stored key.</returns>
    /// <exception cref="InvalidOperationException">A part of the key has no value.</exception>
    public EntityKey GetKey(object entity) => FindKey(entity) ?? throw new InvalidOperationException(
        string.Format(CultureInfo.CurrentCulture, ErrorMessages.KeyMissing, Accessor.Type.Name));

    /// <summary>
    /// Refuses an object of a derived class, because its other values would be lost.
    /// </summary>
    /// <param name="entity">The entity.</param>
    /// <exception cref="InvalidOperationException">The object has another class.</exception>
    public void EnsureClass(object entity)
    {
        if (entity.GetType() != Accessor.Type)
        {
            throw new InvalidOperationException(string.Format(CultureInfo.CurrentCulture, ErrorMessages.EntityClassDiffers,
                entity.GetType().Name, Accessor.Type.Name));
        }
    }

    public override string ToString() => $"{Accessor.Type.Name} in {Table.Name}";

    private static SqlSlot CreateSlot(string path, SqlTable table, string name, bool isRequired, IOrmEntityType owner, SqlColumn column,
        IReadOnlyDictionary<Type, EntityAccessor> accessors)
    {
        OrmEntityMember member = accessors[owner.Type].Values[owner.Values.Index().First(value => value.Item == column.Value).Index];
        SqlStoredType stored = SqlStoredType.Find(member.StoredType!, column.Type)
            ?? throw new InvalidOperationException(string.Format(CultureInfo.CurrentCulture, ErrorMessages.TypeNotStored,
                owner.Type.Name, column.Value.Name, member.StoredType!.Name));
        return new SqlSlot(path, table, name, new SqlMapping(member.Type, stored)
        {
            StoredPath = member.StoredPath,
            ToStored = member.ToStored,
            FromStored = member.FromStored
        }, isRequired);
    }
}

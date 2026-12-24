using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;

using Assimalign.Cohesion.Database.Sql.Orm.Internal;

// Deviates from the repo RootNamespace rule per design decision: this completes a type of the shared Context module, which
// keeps the namespace of the library that owns it.
namespace Assimalign.Cohesion.Orm.Internal;

internal sealed partial class EntityMap
{
    /// <summary>
    /// Gets the entity's own table, which has its key and its foreign keys.
    /// </summary>
    public required SqlTable Table { get; init; }

    public required IReadOnlyList<SqlTable> SecondTables { get; init; }

    /// <summary>
    /// Gets whether the row belongs to another entity, which has this one as a part.
    /// </summary>
    public bool IsPart => Table.SharedKey is not null;

    public partial string Place => Table.Name;

    /// <summary>
    /// Creates the maps for the entities of a model.
    /// </summary>
    /// <param name="model">The model.</param>
    /// <param name="tables">Its tables.</param>
    /// <param name="accessors">The access to the objects of each class.</param>
    /// <returns>The maps by their class.</returns>
    /// <exception cref="InvalidOperationException">SQL has no type for a stored value.</exception>
    public static IReadOnlyDictionary<Type, EntityMap> Create(IOrmModel model, IReadOnlyList<SqlTable> tables,
        IReadOnlyDictionary<Type, EntityAccessor> accessors)
    {
        var maps = tables.Where(table => table.Entity is not null && !table.IsSecond)
            .ToDictionary(table => table.Entity!.Type, table => Create(table, tables, accessors));
        Connect(model, maps);
        foreach (EntityLink link in maps.Values.SelectMany(map => map.Links).Where(link => link.IsPair))
        {
            link.SetJoin(tables.First(table => table.Entity is null && table.ForeignKeys.Exists(key => key.Navigation == link.Navigation)));
        }

        return maps;
    }

    public partial IReadOnlyList<object?> GetSentKey(EntityKey key) => [.. Key.Zip(key.Parts, (slot, part) => Slots[slot].Mapping.Stored.ToSent(part))];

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

    public override string ToString() => $"{Accessor.Type.Name} in {Table.Name}";

    private static EntityMap Create(SqlTable table, IReadOnlyList<SqlTable> tables, IReadOnlyDictionary<Type, EntityAccessor> accessors)
    {
        IOrmEntityType entity = table.Entity!;
        SqlTable[] secondTables = [.. tables.Where(other => other.Entity == entity && other != table)];
        List<EntitySlot> slots = [];
        foreach (IOrmTypeMember value in entity.Values)
        {
            SqlTable place = secondTables.Prepend(table).First(other => other.Values.Any(column => column.Value == value));
            SqlColumn column = place.GetColumn(value);
            slots.Add(new EntitySlot(entity.Type, value.Name, CreateMapping(entity, column, accessors), value.IsRequired)
            {
                Table = place,
                Column = column.Name,
                Reference = place == table ? table.ForeignKeys.Find(key => key.Column.Equals(column.Name, StringComparison.OrdinalIgnoreCase))?.Navigation : null
            });
        }

        foreach (SqlForeignKey key in table.ForeignKeys.Where(key => table.FindColumn(key.Column) is null))
        {
            slots.Add(new EntitySlot(entity.Type, key.Navigation.Name, CreateMapping(key.Navigation.Target, key.TargetColumn, accessors),
                entity.Key.Contains(key.Navigation))
            {
                Table = table,
                Column = key.Column,
                Reference = key.Navigation
            });
        }

        return new EntityMap(entity, accessors[entity.Type], slots.AsReadOnly()) { Table = table, SecondTables = secondTables };
    }

    private static ValueMapping CreateMapping(IOrmEntityType owner, SqlColumn column, IReadOnlyDictionary<Type, EntityAccessor> accessors)
    {
        OrmEntityMember member = accessors[owner.Type].Values[owner.Values.Index().First(value => value.Item == column.Value).Index];
        return ValueMapping.Create(member, StoredType.Find(member.StoredType!, column.Type)
            ?? throw new InvalidOperationException(string.Format(CultureInfo.CurrentCulture, ErrorMessages.TypeNotStored,
                owner.Type.Name, column.Value.Name, member.StoredType!.Name)));
    }
}

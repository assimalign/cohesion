using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;

using Assimalign.Cohesion.Database.Sql.Orm;
using Assimalign.Cohesion.Database.Sql.Orm.Internal;

// Deviates from the repo RootNamespace rule per design decision: this completes a type of the shared Context module, which
// keeps the namespace of the library that owns it.
namespace Assimalign.Cohesion.Orm.Internal;

internal sealed partial class EntityMap
{
    /// <summary>
    /// Gets the entity's own table, which has its key and its foreign keys.
    /// </summary>
    public required SqlOrmTable Table { get; init; }

    public required IReadOnlyList<SqlOrmTable> SplitTables { get; init; }

    /// <summary>
    /// Gets whether the row belongs to another entity, which has this one as a part.
    /// </summary>
    public required bool IsPart { get; init; }

    public partial string Place => Table.FullName.ToString();

    /// <summary>
    /// Creates the maps for the entities of a model.
    /// </summary>
    /// <param name="model">The model.</param>
    /// <param name="accessors">The access to the objects of each class.</param>
    /// <returns>The maps by their class.</returns>
    /// <exception cref="InvalidOperationException">SQL has no type for a stored value.</exception>
    public static IReadOnlyDictionary<Type, EntityMap> Create(SqlOrmModel model, IReadOnlyDictionary<Type, EntityAccessor> accessors)
    {
        var maps = model.Entities.ToDictionary(entity => entity.Type, entity => Create(entity, accessors));
        Connect(model, maps);
        foreach (EntityLink link in maps.Values.SelectMany(map => map.Links).Where(link => link.IsPair))
        {
            link.SetJoin(((SqlOrmNavigation)link.Navigation).JoinTable!);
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
        int[] own = IsPart ? [.. Enumerable.Range(0, Slots.Count).Where(slot => Slots[slot].Column.Table == Table && !Key.Contains(slot))] : [];
        // A required value is enough to tell. Without one, the entity is there as soon as it has any value.
        int[] telling = [.. own.Where(slot => Slots[slot].IsRequired).Take(1)];
        string[] conditions = [.. (telling.Length > 0 ? telling : own).Select(slot => $"{getColumn(slot)} IS NOT NULL")];
        return conditions.Length > 1 ? $"({string.Join(" OR ", conditions)})" : conditions.FirstOrDefault();
    }

    public override string ToString() => $"{Accessor.Type.Name} in {Table.FullName}";

    private static EntityMap Create(SqlOrmEntity entity, IReadOnlyDictionary<Type, EntityAccessor> accessors)
    {
        ILookup<SqlOrmColumn, SqlOrmNavigation> references = entity.ForeignKeys.ToLookup(key => key.Column, key => key.Navigation);
        List<EntitySlot> slots = [];
        foreach (var (value, column) in entity.Values.Zip(entity.Columns))
        {
            slots.Add(new EntitySlot(entity.Type, value.Name, CreateMapping(entity, value, column, accessors), value.IsRequired)
            {
                Column = column,
                Reference = references[column].FirstOrDefault()
            });
        }

        foreach (SqlOrmForeignKey key in entity.ForeignKeys.Where(key => !entity.Columns.Contains(key.Column)))
        {
            SqlOrmEntity target = key.Navigation.Target;
            slots.Add(new EntitySlot(entity.Type, key.Navigation.Name, CreateMapping(target, target.Key[0], key.TargetColumn, accessors),
                entity.Key.Contains(key.Navigation))
            {
                Column = key.Column,
                Reference = key.Navigation
            });
        }

        return new EntityMap(entity, accessors[entity.Type], slots.AsReadOnly())
        {
            Table = entity.Table,
            SplitTables = [.. entity.Tables.Skip(1)],
            IsPart = entity.SharedKey is not null
        };
    }

    private static ValueMapping CreateMapping(SqlOrmEntity owner, IOrmEntityMember value, SqlOrmColumn column, IReadOnlyDictionary<Type, EntityAccessor> accessors)
    {
        OrmMemberInfo member = accessors[owner.Type].Values[owner.Values.Index().First(item => item.Item == value).Index];
        return ValueMapping.Create(member, StoredType.Find(member.StoredType!, column.Type)
            ?? throw new InvalidOperationException(string.Format(CultureInfo.CurrentCulture, ErrorMessages.TypeNotStored,
                owner.Type.Name, value.Name, member.StoredType!.Name)));
    }
}

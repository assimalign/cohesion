using System;
using System.Collections.Generic;
using System.Linq;

// Deviates from the repo RootNamespace rule per design decision: the ORM of each database compiles this file into its own
// assembly, and the type keeps the namespace of the library that owns it.
namespace Assimalign.Cohesion.Orm.Internal;

/// <summary>
/// Remembers an entity and what the database has for it. Each database can add what else a save needs.
/// </summary>
internal sealed partial class EntityEntry
{
    public EntityEntry(EntityMap map, object entity, EntityState state)
    {
        Map = map;
        Entity = entity;
        State = state;
    }

    /// <summary>
    /// Gets what <see cref="Row"/> has for the foreign key of a relationship that was never loaded nor set.
    /// </summary>
    public static object Unknown { get; } = new();

    public EntityMap Map { get; }

    public object Entity { get; }

    public EntityState State { get; set; }

    /// <summary>
    /// Gets the key of the stored row, or <see langword="null"/> when the entity is not stored.
    /// </summary>
    public EntityKey? Key { get; private set; }

    /// <summary>
    /// Gets the stored values, or <see langword="null"/> when they are not known.
    /// </summary>
    public object?[]? Row { get; private set; }

    /// <summary>
    /// Gets the relationships as they are stored: the related entity or a list of the related entities. One that was not
    /// loaded is missing here.
    /// </summary>
    public Dictionary<EntityLink, IReadOnlyList<object>> Related { get; } = [];

    /// <summary>
    /// Takes back a removal, so that the entity is what it was before.
    /// </summary>
    public void Restore() => State = Key is null ? EntityState.Added : Row is null ? EntityState.Updated : EntityState.Loaded;

    /// <summary>
    /// Takes over what the database has.
    /// </summary>
    /// <param name="key">The key of the row.</param>
    /// <param name="row">All values of the row, or <see langword="null"/> when they are not known.</param>
    public void SetStored(EntityKey key, object?[]? row)
    {
        Key = key;
        Row = row?.Any(value => value is Array) is true ? [.. row.Select(Copy)] : row;
    }

    // The entity can have the same arrays, and a change inside one of them has to be found too.
    private static object? Copy(object? value) => value switch
    {
        byte[][] items => Array.ConvertAll(items, item => (byte[])Copy(item)!),
        Array items => items.Clone(),
        _ => value
    };
}

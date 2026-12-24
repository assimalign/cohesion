using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;

// Deviates from the repo RootNamespace rule per design decision: the ORM of each database compiles this file into its own
// assembly, and the type keeps the namespace of the library that owns it.
namespace Assimalign.Cohesion.Orm.Internal;

/// <summary>
/// Describes what a save does with one entity.
/// </summary>
internal sealed partial class EntityChange
{
    // The values that follow from a relationship. Their properties get them after the save.
    private readonly HashSet<int> _assigned = [];

    public EntityChange(EntityEntry entry)
    {
        Entry = entry;
        State = entry.State;
        Row = Map.Read(Entity);
        // Without a property, a foreign key stays as it is stored until the relationship changes.
        for (int slot = Map.Accessor.Values.Count; slot < Row.Length; slot++)
        {
            Row[slot] = GetStored(slot);
        }
    }

    public EntityEntry Entry { get; }

    public EntityMap Map => Entry.Map;

    public object Entity => Entry.Entity;

    /// <summary>
    /// Gets or sets what happens to the entity. The entry itself keeps its state until the save succeeded.
    /// </summary>
    public EntityState State { get; set; }

    /// <summary>
    /// Gets the values that the row has after the save.
    /// </summary>
    public object?[] Row { get; }

    public EntityKey Key { get; private set; }

    /// <summary>
    /// Gets the indexes of the values to write.
    /// </summary>
    public IReadOnlyList<int> Written { get; private set; } = [];

    /// <summary>
    /// Gets the relationships that change, seen from the entity with the foreign key. The related entity is
    /// <see langword="null"/> when there is none any more.
    /// </summary>
    public Dictionary<EntityLink, EntityChange?> References { get; } = [];

    /// <summary>
    /// Gets whether the save has anything to do for the entity. A changed many-to-many list alone does not count.
    /// </summary>
    public bool IsChanged => State != EntityState.Loaded || Written.Count > 0 || References.Count > 0;

    /// <summary>
    /// Gets the value that the row has before the save.
    /// </summary>
    /// <param name="slot">The index of the value.</param>
    /// <returns>The value, or <see cref="EntityEntry.Unknown"/>. An entity that is not stored has none.</returns>
    public object? GetStored(int slot) => Entry.Row is { } row ? row[slot]
        : Entry.Key is { } key ? Map.Key.Zip(key.Parts).FirstOrDefault(part => part.First == slot).Second ?? EntityEntry.Unknown : null;

    /// <summary>
    /// Gives the entity another related one.
    /// </summary>
    /// <param name="reference">The relationship, for which this entity has the foreign key.</param>
    /// <param name="related">The related entity.</param>
    public void Assign(EntityLink reference, EntityChange related)
    {
        if (References.GetValueOrDefault(reference) is { } other && other != related)
        {
            throw new InvalidOperationException(string.Format(CultureInfo.CurrentCulture, ErrorMessages.RelationshipContradicts,
                Map.Accessor.Type.Name, related.Map.Accessor.Type.Name));
        }

        References[reference] = related;
    }

    /// <summary>
    /// Takes the entity away from its related one, unless it already got another one.
    /// </summary>
    /// <param name="reference">The relationship, for which this entity has the foreign key.</param>
    /// <param name="related">The entity that it was related to.</param>
    public void Release(EntityLink reference, EntityChange related)
    {
        // The application can also have set the property for the foreign key.
        int slot = reference.SourceSlots[0];
        if (slot >= Map.Accessor.Values.Count || StoredType.AreEqual(Row[slot], GetReference(reference, related.GetStored)))
        {
            References.TryAdd(reference, null);
        }
    }

    /// <summary>
    /// Removes an entity whose key names the related one that it was taken away from, because it cannot have another key.
    /// </summary>
    /// <exception cref="InvalidOperationException">The entity can only be stored with a related one.</exception>
    public void Settle()
    {
        EntityLink[] released = [.. References.Where(reference => reference.Value is null).Select(reference => reference.Key)];
        if (released.Any(reference => Map.Key.Contains(reference.SourceSlots[0])))
        {
            State = EntityState.Removed;
        }
        else if (released.FirstOrDefault(reference => Map.Slots[reference.SourceSlots[0]].IsRequired) is { } required)
        {
            throw new InvalidOperationException(string.Format(CultureInfo.CurrentCulture, ErrorMessages.RelationshipRequired,
                Map.Accessor.Type.Name, required.Target.Accessor.Type.Name, Map.Slots[required.SourceSlots[0]].Path));
        }
    }

    /// <summary>
    /// Gives the foreign keys the keys of the related entities.
    /// </summary>
    public void SetForeignKeys()
    {
        foreach ((EntityLink reference, EntityChange? related) in References)
        {
            Assign(reference.SourceSlots[0], related is null ? null : GetReference(reference, related.GetKeyPart));
        }
    }

    /// <summary>
    /// Finds the values to write, and refuses a missing or changed key.
    /// </summary>
    public void Compare()
    {
        if (State == EntityState.Removed)
        {
            // The row still has the key it was stored with.
            Key = Entry.Key.GetValueOrDefault();
            foreach (var (slot, part) in Entry.Key is null ? [] : Map.Key.Zip(Key.Parts))
            {
                Row[slot] = part;
            }

            return;
        }

        string name = Map.Accessor.Type.Name;
        Key = EntityKey.Create(Row, Map.Key) ?? throw new SaveException(OrmErrorCode.ValueMissing,
            string.Format(CultureInfo.CurrentCulture, ErrorMessages.KeyMissing, name));
        if (Entry.Key is { } stored && !stored.Equals(Key))
        {
            throw new InvalidOperationException(string.Format(CultureInfo.CurrentCulture, ErrorMessages.KeyChanged, name));
        }

        Written = [.. Enumerable.Range(0, Row.Length).Where(slot => State switch
        {
            EntityState.Added => true,
            EntityState.Loaded => !StoredType.AreEqual(Row[slot], Entry.Row![slot]),
            _ => !Map.Key.Contains(slot) && (_assigned.Contains(slot) || slot < Map.Accessor.Values.Count && Map.Accessor.HasValue(Entity, slot))
        })];
    }

    /// <summary>
    /// Refuses a missing value that every stored entity has to have.
    /// </summary>
    public void EnsureRequired()
    {
        if (State != EntityState.Removed && Written.FirstOrDefault(slot => Row[slot] is null && Map.Slots[slot].IsRequired, -1) is >= 0 and var missing)
        {
            throw new SaveException(OrmErrorCode.ValueMissing, string.Format(CultureInfo.CurrentCulture, ErrorMessages.RequiredValueMissing,
                Map.Accessor.Type.Name, Map.Slots[missing].Path));
        }
    }

    /// <summary>
    /// Takes over what the database has after the save.
    /// </summary>
    public void Accept()
    {
        object?[] current = _assigned.Count > 0 ? Map.Read(Entity) : [];
        foreach (int slot in _assigned.Where(slot => slot < Map.Accessor.Values.Count))
        {
            if (!StoredType.AreEqual(current[slot], Row[slot]))
            {
                Map.Accessor.SetValue(Entity, slot, Row[slot]);
            }
        }

        Entry.SetStored(Key, Row);
        Entry.State = EntityState.Loaded;
    }

    public override string ToString() => $"{Map.Accessor.Type.Name} {State}";

    // A foreign key has all parts of a key as one value.
    private static object? GetReference(EntityLink reference, Func<int, object?> getPart)
        => reference.TargetSlots is [var only] ? getPart(only) : EntityKey.Create([.. reference.TargetSlots.Select(getPart)],
            [.. Enumerable.Range(0, reference.TargetSlots.Count)])?.Reference;

    // The key can in turn be the foreign key to another entity, as when both have one row.
    private object? GetKeyPart(int slot)
        => References.FirstOrDefault(reference => reference.Key.SourceSlots[0] == slot) is { Key: { } reference, Value: { } related }
            ? GetReference(reference, related.GetKeyPart) : Row[slot];

    private void Assign(int slot, object? value)
    {
        if (slot < Map.Accessor.Values.Count && !StoredType.AreEqual(value, Row[slot]))
        {
            // The property cannot get the value after the save without a setter, so that has to be refused before it.
            Map.Accessor.SetValue(Entity, slot, Row[slot]);
        }

        Row[slot] = value;
        _assigned.Add(slot);
    }
}

using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;

using Assimalign.Cohesion.Orm;

namespace Assimalign.Cohesion.Database.Sql.Orm.Internal;

/// <summary>
/// Describes what a save does with one entity.
/// </summary>
internal sealed class SqlEntityChange
{
    public SqlEntityChange(SqlEntry entry)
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

    public SqlEntry Entry { get; }

    public SqlEntityMap Map => Entry.Map;

    public object Entity => Entry.Entity;

    /// <summary>
    /// Gets or sets what happens to the entity. The entry itself keeps its state until the save succeeded.
    /// </summary>
    public SqlEntryState State { get; set; }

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
    public Dictionary<SqlLink, SqlEntityChange?> References { get; } = [];

    /// <summary>
    /// Gets or sets the change of the row in the entity's own table, if there is one.
    /// </summary>
    public SqlRowChange? MainRow { get; set; }

    /// <summary>
    /// Gets the value that the row has before the save.
    /// </summary>
    /// <param name="slot">The index of the value.</param>
    /// <returns>The value, or <see cref="SqlEntry.Unknown"/>. An entity that is not stored has none.</returns>
    public object? GetStored(int slot) => Entry.Row is { } row ? row[slot]
        : Entry.Key is { } key ? Map.Key.Zip(key.Parts).FirstOrDefault(part => part.First == slot).Second ?? SqlEntry.Unknown : null;

    public object? GetSent(int slot) => Row[slot] == SqlEntry.Unknown ? null : Map.Slots[slot].Mapping.Stored.ToSent(Row[slot]);

    /// <summary>
    /// Gives the entity another related one.
    /// </summary>
    /// <param name="reference">The relationship, for which this entity has the foreign key.</param>
    /// <param name="related">The related entity.</param>
    public void Assign(SqlLink reference, SqlEntityChange related)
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
    public void Release(SqlLink reference, SqlEntityChange related)
    {
        // The application can also have set the property for the foreign key.
        int slot = reference.SourceSlots[0];
        if (slot >= Map.Accessor.Values.Count || SqlStoredType.AreEqual(Row[slot], related.GetStored(reference.TargetSlots[0])))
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
        SqlLink[] released = [.. References.Where(reference => reference.Value is null).Select(reference => reference.Key)];
        if (released.Any(reference => Map.Key.Contains(reference.SourceSlots[0])))
        {
            State = SqlEntryState.Removed;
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
        foreach ((SqlLink reference, SqlEntityChange? related) in References)
        {
            int slot = reference.SourceSlots[0];
            object? value = related?.GetKeyPart(reference.TargetSlots[0]);
            if (slot < Map.Accessor.Values.Count && !SqlStoredType.AreEqual(value, Row[slot]))
            {
                // The property gets the new key after the save. One without a setter has to be refused before it.
                Map.Accessor.SetValue(Entity, slot, Row[slot]);
            }

            Row[slot] = value;
        }
    }

    /// <summary>
    /// Finds the values to write, and refuses a missing or changed key and a missing required value.
    /// </summary>
    public void Compare()
    {
        if (State == SqlEntryState.Removed)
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
        Key = EntityKey.Create(Row, Map.Key) ?? throw new SqlSaveException(OrmErrorCode.ValueMissing,
            string.Format(CultureInfo.CurrentCulture, ErrorMessages.KeyMissing, name));
        if (Entry.Key is { } stored && !stored.Equals(Key))
        {
            throw new InvalidOperationException(string.Format(CultureInfo.CurrentCulture, ErrorMessages.KeyChanged, name));
        }

        Written = [.. Enumerable.Range(0, Row.Length).Where(slot => State switch
        {
            SqlEntryState.Added => true,
            SqlEntryState.Loaded => !SqlStoredType.AreEqual(Row[slot], Entry.Row![slot]),
            _ => !Map.Key.Contains(slot) && (References.Keys.Any(reference => reference.SourceSlots[0] == slot)
                || slot < Map.Accessor.Values.Count && Map.Accessor.HasValue(Entity, slot))
        })];
        if (Written.FirstOrDefault(slot => Row[slot] is null && Map.Slots[slot].IsRequired, -1) is >= 0 and var missing)
        {
            throw new SqlSaveException(OrmErrorCode.ValueMissing,
                string.Format(CultureInfo.CurrentCulture, ErrorMessages.RequiredValueMissing, name, Map.Slots[missing].Path));
        }
    }

    /// <summary>
    /// Takes over what the database has after the save.
    /// </summary>
    public void Accept()
    {
        object?[] current = References.Count > 0 ? Map.Read(Entity) : [];
        foreach (int slot in References.Keys.Select(reference => reference.SourceSlots[0]).Where(slot => slot < Map.Accessor.Values.Count))
        {
            if (!SqlStoredType.AreEqual(current[slot], Row[slot]))
            {
                Map.Accessor.SetValue(Entity, slot, Row[slot]);
            }
        }

        Entry.SetStored(Key, Row);
        Entry.State = SqlEntryState.Loaded;
    }

    public override string ToString() => $"{Map.Accessor.Type.Name} {State}";

    // The key can in turn be the foreign key to another entity, as when both have one row.
    private object? GetKeyPart(int slot)
    {
        SqlEntityChange change = this;
        while (change.References.FirstOrDefault(reference => reference.Key.SourceSlots[0] == slot) is { Key: { } reference, Value: { } related })
        {
            (change, slot) = (related, reference.TargetSlots[0]);
        }

        return change.Row[slot];
    }
}

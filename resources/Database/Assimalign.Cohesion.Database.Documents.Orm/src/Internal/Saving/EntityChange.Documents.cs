using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;

// Deviates from the repo RootNamespace rule per design decision: this completes a type of the shared Context module, which
// keeps the namespace of the library that owns it.
namespace Assimalign.Cohesion.Orm.Internal;

internal sealed partial class EntityChange
{
    /// <summary>
    /// Gets the id of the document.
    /// </summary>
    public string Id => Map.Id.Write(Key);

    /// <summary>
    /// Reads the keys from the property for a many-to-many relationship.
    /// </summary>
    /// <param name="link">The relationship.</param>
    /// <param name="value">The stored value of the property.</param>
    /// <returns>The keys of the related entities.</returns>
    public static IReadOnlyList<EntityKey> GetKeys(EntityLink link, object? value)
        => value is Array items ? [.. items.OfType<object>().Select(link.Target.ReadReference)] : [];

    /// <summary>
    /// Gets a value of the document as the client sends it.
    /// </summary>
    /// <param name="slot">The index of the value.</param>
    /// <returns>The value.</returns>
    /// <exception cref="InvalidOperationException">A document cannot have the value.</exception>
    public object? GetSent(int slot)
    {
        try
        {
            return Map.Slots[slot].Mapping.Stored.ToSent(Row[slot]);
        }
        catch (OverflowException error)
        {
            throw new InvalidOperationException(string.Format(CultureInfo.CurrentCulture, ErrorMessages.ValueNotStored, Map.Slots[slot], error.Message), error);
        }
    }

    /// <summary>
    /// Gets whether a property tells the keys of a many-to-many relationship.
    /// </summary>
    /// <param name="link">The relationship, for which this document has the ids.</param>
    /// <returns>Whether it does. An entity that was converted from a model can have the property without a value of its own.</returns>
    public bool HasKeys(EntityLink link) => link.FieldSlot >= 0 && (State != EntityState.Updated || Map.Accessor.HasValue(Entity, link.FieldSlot));

    /// <summary>
    /// Changes the keys in the property for a many-to-many relationship.
    /// </summary>
    /// <param name="link">The relationship, for which this document has the ids.</param>
    /// <param name="added">The keys that come to it.</param>
    /// <param name="dropped">The keys that leave it.</param>
    public void SetKeys(EntityLink link, IEnumerable<EntityKey> added, IEnumerable<EntityKey> dropped)
    {
        int slot = link.FieldSlot;
        IReadOnlyList<EntityKey> current = GetKeys(link, Row[slot]);
        EntityKey[] next = [.. current.Where(key => !dropped.Contains(key)), .. added.Except(current)];
        if (!next.SequenceEqual(current))
        {
            Array items = Array.CreateInstanceFromArrayType(Map.Slots[slot].Mapping.Stored.Type, next.Length);
            foreach ((int index, EntityKey key) in next.Index())
            {
                items.SetValue(key.Reference, index);
            }

            Assign(slot, items);
            Compare();
        }
    }
}

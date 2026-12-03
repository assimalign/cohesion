using System;
using System.Collections.Generic;
using System.ComponentModel;
using System.Globalization;

namespace Assimalign.Cohesion.Fabric;

/// <summary>
/// Stores entries assigned to a declaration map and seals them after assignment.
/// </summary>
/// <typeparam name="TValue">The type of each map entry.</typeparam>
// Deviates from the repo interface-first rule per design decision: an AppHost writes new() { ... }, so the declaration is a public concrete class.
public class DeclarationMap<TValue> : DeclarationMap, IFabricDeclarationMap<TValue>
{
    private readonly List<KeyValuePair<string, TValue>> _items = new();

    /// <summary>
    /// Sets the value of a named map entry.
    /// </summary>
    /// <param name="key">The key for the entry.</param>
    /// <exception cref="ArgumentException">The key is empty or duplicated, or the value is null.</exception>
    /// <exception cref="InvalidOperationException">The map is sealed.</exception>
    public TValue this[string key]
    {
        set
        {
            if (SealedAs is not null)
            {
                throw new InvalidOperationException(string.Format(CultureInfo.CurrentCulture, ErrorMessages.SealedDeclarationMap, SealedAs, key));
            }
            if (string.IsNullOrWhiteSpace(key))
            {
                throw new ArgumentException(ErrorMessages.EmptyDeclarationMapKey);
            }
            if (value is null)
            {
                throw new ArgumentException(string.Format(CultureInfo.CurrentCulture, ErrorMessages.NullDeclarationMapValue, key));
            }
            if (_items.Exists(item => item.Key == key))
            {
                throw new ArgumentException(string.Format(CultureInfo.CurrentCulture, ErrorMessages.DuplicateDeclarationMapKey, key));
            }
            Check(key, value);
            _items.Add(new(key, value));
        }
    }

    /// <summary>
    /// Validates a key and value before they are added.
    /// </summary>
    /// <param name="key">The key for the entry.</param>
    /// <param name="value">The value to check or record.</param>
    protected virtual void Check(string key, TValue value)
    {
    }

    IReadOnlyList<KeyValuePair<string, TValue>> IFabricDeclarationMap<TValue>.Entries() => _items;

    void IFabricDeclarationMap<TValue>.Freeze(string member) => MakeReadOnly(member);
}

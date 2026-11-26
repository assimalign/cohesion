using System;
using System.Collections;
using System.Collections.Generic;
using System.ComponentModel;
using System.Globalization;
using System.Runtime.CompilerServices;

namespace Assimalign.Cohesion.Fabric;

/// <summary>
/// Stores entries assigned to a declaration map and seals them after assignment.
/// </summary>
/// <typeparam name="TValue">The type of each map entry.</typeparam>
[CollectionBuilder(typeof(DeclarationMapFactory), nameof(DeclarationMapFactory.Create))]
// Deviates from the repo interface-first rule per design decision: an AppHost writes new() { ... }, so the declaration is a public concrete class.
public class DeclarationMap<TValue> : DeclarationMap, IEnumerable<KeyValuePair<string, TValue>>
{
    private readonly List<KeyValuePair<string, TValue>> _items = new();

    /// <summary>
    /// Sets the value of a named map entry.
    /// </summary>
    /// <param name="key">The key for the entry.</param>
    /// <exception cref="ArgumentException">The key is empty or duplicated, or the value is null.</exception>
    /// <exception cref="InvalidOperationException">The map is sealed.</exception>
    /// <exception cref="NotSupportedException">The getter is called.</exception>
    public TValue this[string key]
    {
        [Obsolete(DeclarationObsoleteMessages.Entry, true)] get => throw DeclarationObsoleteMessages.Never();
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

    /// <summary>
    /// Returns the entries recorded for use by the package.
    /// </summary>
    /// <returns>The configured entries.</returns>
    [EditorBrowsable(EditorBrowsableState.Never)]
    public IReadOnlyList<KeyValuePair<string, TValue>> Entries() => _items;

    /// <summary>Provides the generic enumeration member required for initializer syntax.</summary>
    /// <returns>This member always throws. Use <see cref="Entries"/> to inspect the map.</returns>
    /// <exception cref="NotSupportedException">The map is enumerated through its collection interface.</exception>
    IEnumerator<KeyValuePair<string, TValue>> IEnumerable<KeyValuePair<string, TValue>>.GetEnumerator()
        => throw DeclarationObsoleteMessages.Never();

    /// <summary>Provides the nongeneric enumeration member required for initializer syntax.</summary>
    /// <returns>This member always throws. Use <see cref="Entries"/> to inspect the map.</returns>
    /// <exception cref="NotSupportedException">The map is enumerated through its collection interface.</exception>
    IEnumerator IEnumerable.GetEnumerator() => throw DeclarationObsoleteMessages.Never();
}

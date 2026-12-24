using System;
using System.Collections;
using System.Collections.Generic;

// Deviates from the repo RootNamespace rule per design decision: the ORM of each database compiles this file into its own
// assembly, and the type keeps the namespace of the library that owns it.
namespace Assimalign.Cohesion.Orm.Internal;

/// <summary>
/// Identifies an entity by its stored key values.
/// </summary>
internal readonly struct EntityKey : IEquatable<EntityKey>
{
    public EntityKey(params object[] parts)
    {
        Parts = parts;
    }

    public object[] Parts { get; }

    /// <summary>
    /// Gets the value that a foreign key has for this key: its only part, or the key itself.
    /// </summary>
    public object Reference => Parts is [var part] ? part : this;

    /// <summary>
    /// Takes a key from the stored values of a row.
    /// </summary>
    /// <param name="row">The stored values.</param>
    /// <param name="slots">The positions of the key parts.</param>
    /// <returns>The key, or <see langword="null"/> when a part has no value.</returns>
    public static EntityKey? Create(IReadOnlyList<object?> row, IReadOnlyList<int> slots)
    {
        object[] parts = new object[slots.Count];
        for (int i = 0; i < parts.Length; i++)
        {
            if (row[slots[i]] is not { } part)
            {
                return null;
            }

            parts[i] = part;
        }

        return new EntityKey(parts);
    }

    /// <summary>
    /// Takes a key from the value of a foreign key.
    /// </summary>
    /// <param name="reference">The value.</param>
    /// <returns>The key that it leads to.</returns>
    public static EntityKey FromReference(object reference) => reference is EntityKey key ? key : new EntityKey(reference);

    public bool Equals(EntityKey other) => StructuralComparisons.StructuralEqualityComparer.Equals(Parts, other.Parts);

    public override bool Equals(object? obj) => obj is EntityKey other && Equals(other);

    public override int GetHashCode() => StructuralComparisons.StructuralEqualityComparer.GetHashCode(Parts);

    public override string ToString() => string.Join(", ", Parts);
}

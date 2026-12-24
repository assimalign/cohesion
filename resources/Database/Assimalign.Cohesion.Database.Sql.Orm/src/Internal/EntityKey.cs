using System;
using System.Collections;
using System.Collections.Generic;

namespace Assimalign.Cohesion.Database.Sql.Orm.Internal;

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

    public bool Equals(EntityKey other) => StructuralComparisons.StructuralEqualityComparer.Equals(Parts, other.Parts);

    public override bool Equals(object? obj) => obj is EntityKey other && Equals(other);

    public override int GetHashCode() => StructuralComparisons.StructuralEqualityComparer.GetHashCode(Parts);

    public override string ToString() => string.Join(", ", Parts);
}

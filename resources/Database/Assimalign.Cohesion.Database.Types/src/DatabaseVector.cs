using System;
using System.Diagnostics;

using Assimalign.Cohesion.Database.Types.Internal;

namespace Assimalign.Cohesion.Database.Types;

/// <summary>An immutable vector of 1 through 16,000 finite single-precision coordinates.</summary>
/// <remarks>
/// Coordinates compare lexicographically. A proper prefix sorts first. Both signs of zero
/// denote positive zero, giving each value exactly one component encoding.
/// </remarks>
[DebuggerDisplay("DatabaseVector (Dimension = {Dimension})")]
[DebuggerTypeProxy(typeof(DebugView))]
public sealed class DatabaseVector : IEquatable<DatabaseVector>, IComparable<DatabaseVector>
{
    private readonly float[] _components;

    internal DatabaseVector(float[] ownedComponents)
    {
        _components = ownedComponents;
    }

    /// <summary>Gets the number of coordinates.</summary>
    public int Dimension => _components.Length;

    /// <summary>Gets the coordinates in order as a read-only view of the owned storage.</summary>
    public ReadOnlySpan<float> Components => _components;

    /// <summary>Creates a vector with an independent copy of the supplied coordinates.</summary>
    /// <param name="components">The coordinates, in order. Negative zero is normalized to positive zero.</param>
    /// <returns>The validated vector.</returns>
    /// <exception cref="DatabaseTypeException">
    /// The dimension is outside 1 through 16,000 (CK02003), or a coordinate is NaN or infinite (CK02004).
    /// </exception>
    public static DatabaseVector Create(ReadOnlySpan<float> components)
    {
        VectorComponentEncoding.ValidateDimension(components.Length);
        float[] owned = components.ToArray();
        for (int i = 0; i < owned.Length; i++)
        {
            float value = owned[i];
            if (!float.IsFinite(value))
            {
                throw new DatabaseTypeException(ErrorMessages.VectorNonfinite);
            }

            if (value == 0f)
            {
                owned[i] = 0f;
            }
        }

        return new DatabaseVector(owned);
    }

    /// <summary>Compares coordinates lexicographically, with the shorter vector first for a common prefix.</summary>
    /// <param name="other">The vector to compare with this one. A null reference sorts first.</param>
    /// <returns>A negative value, zero, or a positive value according to the order.</returns>
    public int CompareTo(DatabaseVector? other) => other is null ? 1 : Components.SequenceCompareTo(other.Components);

    /// <summary>Compares the dimension and all coordinates for equality.</summary>
    /// <param name="other">The vector to compare with this one.</param>
    /// <returns>True when both vectors have the same dimension and equal coordinates.</returns>
    public bool Equals(DatabaseVector? other) => other is not null && Components.SequenceEqual(other.Components);

    /// <inheritdoc />
    public override bool Equals(object? obj) => obj is DatabaseVector other && Equals(other);

    /// <inheritdoc />
    public override int GetHashCode()
    {
        var hash = new HashCode();
        foreach (float value in _components)
        {
            hash.Add(value);
        }

        return hash.ToHashCode();
    }

    private sealed class DebugView
    {
        private readonly DatabaseVector _target;

        public DebugView(DatabaseVector value)
        {
            _target = value;
        }

        public int Dimension => _target.Dimension;
    }
}

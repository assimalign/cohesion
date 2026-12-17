using System;
using System.Buffers.Binary;
using System.Numerics;

namespace Assimalign.Cohesion.Database.Types.Spatial;

/// <summary>
/// A Hilbert cell in the coordinate system of its index. The default value is the first face root.
/// </summary>
public readonly record struct SpatialCell : IComparable<SpatialCell>
{
    /// <summary>
    /// The finest supported level. Each face has a single cell at level zero.
    /// </summary>
    public const int MaxLevel = 30;

    internal SpatialCell(ulong id) => Id = id;

    /// <summary>
    /// Gets the unsigned key, with face, curve prefix and level marker in decreasing significance.
    /// </summary>
    public ulong Id
    {
        get => field ^ (1UL << 60);
        private init => field = value ^ (1UL << 60);
    }

    /// <summary>
    /// Gets the number of subdivisions from the face root.
    /// </summary>
    public int Level => MaxLevel - BitOperations.TrailingZeroCount(Id) / 2;

    internal int Face => (int)(Id >> 61);
    private ulong Marker => Id & (0UL - Id);

    /// <summary>
    /// Gets the cell one level coarser, or null at a face root.
    /// </summary>
    public SpatialCell? Parent
    {
        get
        {
            if (Level == 0) { return null; }
            ulong bit = Marker << 2;
            return new SpatialCell((Id & ~(bit - 1)) | bit);
        }
    }

    /// <summary>
    /// Gets the inclusive first and last leaf keys below this cell, including itself for a leaf.
    /// </summary>
    public SpatialKeyRange LeafRange => new(Id - (Marker - 1), Id + (Marker - 1));

    /// <summary>
    /// Returns the immediate children in curve order.
    /// </summary>
    /// <returns>Four children or an empty array for a leaf.</returns>
    public SpatialCell[] Children()
    {
        ulong step = Marker >> 2;
        return step == 0 ? [] : [new(Id - 3 * step), new(Id - step), new(Id + step), new(Id + 3 * step)];
    }

    /// <summary>
    /// Tests ancestry within the same index.
    /// </summary>
    /// <param name="other">A cell to test.</param>
    /// <returns>True for this cell or one of its descendants.</returns>
    public bool Contains(SpatialCell other) => other.Id >= LeafRange.Start && other.Id <= LeafRange.End;

    /// <summary>
    /// Compares unsigned keys in scan order.
    /// </summary>
    /// <param name="other">The second cell.</param>
    /// <returns>A negative value, zero or a positive value for earlier, equal or later.</returns>
    public int CompareTo(SpatialCell other) => Id.CompareTo(other.Id);

    /// <summary>
    /// Encodes this cell as a standalone B-tree key.
    /// </summary>
    /// <returns>Eight bytes in unsigned big-endian order.</returns>
    public byte[] EncodeKey()
    {
        var bytes = new byte[sizeof(ulong)];
        BinaryPrimitives.WriteUInt64BigEndian(bytes, Id);
        return bytes;
    }
}

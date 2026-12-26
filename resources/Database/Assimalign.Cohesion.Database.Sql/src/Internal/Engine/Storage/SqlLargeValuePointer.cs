using System;
using System.Buffers;
using System.Buffers.Binary;
using System.Text;

using Assimalign.Cohesion.Database.Types;

namespace Assimalign.Cohesion.Database.Sql.Internal;

/// <summary>
/// What a row stores in the place of a column value that was moved out of it: where the value's
/// first chunk is, how long the value's row component is, and the component's CRC-32C.
/// </summary>
/// <remarks>
/// In the row the pointer is a text component under a collation no row value is written with.
/// A row stores every text under <see cref="Collation.Binary"/>, so the pointer cannot be taken
/// for a value, not even at the ordinal of a dropped column whose type is no longer known.
/// </remarks>
[global::System.Diagnostics.DebuggerDisplay("SqlLargeValuePointer ({Location}, {Length} bytes)")]
[global::System.Diagnostics.DebuggerTypeProxy(typeof(DebugView))]
internal readonly struct SqlLargeValuePointer
{
    private const int binarySize = sizeof(ulong) + sizeof(int) + sizeof(uint);

    /// <summary>
    /// The bytes the pointer takes in a row: tag, collation, 32 hexadecimal digits, terminator.
    /// </summary>
    internal const int Size = 2 + (2 * binarySize) + 2;

    internal SqlLargeValuePointer(ulong location, int length, uint checksum)
    {
        Location = location;
        Length = length;
        Checksum = checksum;
    }

    /// <summary>
    /// Gets the collation that marks a pointer.
    /// </summary>
    internal static Collation Marker => Collation.CaseInsensitive;

    /// <summary>
    /// Gets the packed location of the first chunk, or zero while the value is not stored yet.
    /// </summary>
    internal ulong Location { get; }

    /// <summary>
    /// Gets the length of the value's row component in bytes.
    /// </summary>
    internal int Length { get; }

    /// <summary>
    /// Gets the CRC-32C of the component.
    /// </summary>
    internal uint Checksum { get; }

    /// <summary>
    /// Writes the pointer as the row component it is.
    /// </summary>
    /// <param name="destination">At least <see cref="Size"/> bytes.</param>
    internal void Write(Span<byte> destination)
    {
        Span<byte> bytes = stackalloc byte[binarySize];
        BinaryPrimitives.WriteUInt64BigEndian(bytes, Location);
        BinaryPrimitives.WriteInt32BigEndian(bytes[sizeof(ulong)..], Length);
        BinaryPrimitives.WriteUInt32BigEndian(bytes[(sizeof(ulong) + sizeof(int))..], Checksum);
        destination[0] = (byte)DatabaseType.String;
        destination[1] = Marker.Id;
        Convert.TryToHexStringLower(bytes, destination[2..], out int written);
        destination.Slice(2 + written, 2).Clear();
    }

    /// <summary>
    /// Gets the text of the pointer's component.
    /// </summary>
    /// <returns>The hexadecimal digits.</returns>
    internal string ToText()
    {
        Span<byte> component = stackalloc byte[Size];
        Write(component);
        return Encoding.ASCII.GetString(component[2..^2]);
    }

    /// <summary>
    /// Reads the text of a component that carries the pointer's collation.
    /// </summary>
    /// <param name="text">The component's text.</param>
    /// <param name="pointer">The pointer when the text is one.</param>
    /// <returns><see langword="true"/> when the text names a stored value.</returns>
    internal static bool TryParse(string text, out SqlLargeValuePointer pointer)
    {
        pointer = default;
        Span<byte> bytes = stackalloc byte[binarySize];
        if (text.Length != 2 * binarySize ||
            Convert.FromHexString(text, bytes, out _, out int written) != OperationStatus.Done || written != binarySize)
        {
            return false;
        }
        pointer = new(BinaryPrimitives.ReadUInt64BigEndian(bytes), BinaryPrimitives.ReadInt32BigEndian(bytes[sizeof(ulong)..]),
            BinaryPrimitives.ReadUInt32BigEndian(bytes[(sizeof(ulong) + sizeof(int))..]));
        return pointer.Location != 0 && pointer.Length > 0;
    }

    private sealed class DebugView
    {
        public DebugView(SqlLargeValuePointer value)
        {
            _ = value;
        }
    }
}

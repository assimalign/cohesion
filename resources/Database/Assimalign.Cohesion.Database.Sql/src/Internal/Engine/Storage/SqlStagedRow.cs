using System;
using System.Buffers.Binary;

using Assimalign.Cohesion.Database.Storage.Internal;
using Assimalign.Cohesion.Database.Storage.Units;

namespace Assimalign.Cohesion.Database.Sql.Internal;

/// <summary>
/// The encoded form of a row whose values do not all fit in it: the row record, the components moved
/// out of it, and where each one's pointer is in the record.
/// </summary>
/// <remarks>
/// <para>
/// Layout: record, components, one entry per component (pointer offset, component length and
/// checksum, 4 bytes each), record length (4), component count (4). The form is always longer than
/// the largest record, and a row that fits is only its record, so the length of the array tells the
/// two apart and an ordinary row is encoded, kept and written as one array.
/// </para>
/// <para>
/// A pointer carries its value's length and checksum from the start. Its location is filled in when
/// the value is written.
/// </para>
/// </remarks>
[global::System.Diagnostics.DebuggerDisplay("SqlStagedRow ({_recordLength} bytes, {Count} values)")]
[global::System.Diagnostics.DebuggerTypeProxy(typeof(DebugView))]
internal readonly ref struct SqlStagedRow
{
    private const int trailerSize = 2 * sizeof(int);
    private const int entrySize = (2 * sizeof(int)) + sizeof(uint);

    private readonly Span<byte> _image;
    private readonly int _recordLength;

    internal SqlStagedRow(byte[] image)
    {
        _image = image;
        _recordLength = BinaryPrimitives.ReadInt32LittleEndian(_image[^trailerSize..]);
        Count = BinaryPrimitives.ReadInt32LittleEndian(_image[^sizeof(int)..]);
    }

    /// <summary>
    /// Gets the number of components moved out of the row.
    /// </summary>
    internal int Count { get; }

    /// <summary>
    /// Gets the record stored in the table's page chain.
    /// </summary>
    internal ReadOnlySpan<byte> Record => _image[.._recordLength];

    /// <summary>
    /// Gets the record of an encoded row in either form.
    /// </summary>
    /// <param name="image">The encoded row.</param>
    /// <returns>The record.</returns>
    internal static ReadOnlySpan<byte> GetRecord(byte[] image)
        => image.Length > SlottedPage.MaxRecordSize ? new SqlStagedRow(image).Record : image;

    /// <summary>
    /// Builds the form from an inline encoding.
    /// </summary>
    /// <param name="stamp">The version stamp that starts the record.</param>
    /// <param name="payload">The inline encoding after the stamp.</param>
    /// <param name="starts">Where each component starts in <paramref name="payload"/>, and its end.</param>
    /// <param name="moved">Which components to move, in the same order.</param>
    /// <param name="recordLength">The length of the record that is left.</param>
    /// <param name="movedLength">The bytes of the moved components.</param>
    /// <param name="count">The number of moved components.</param>
    /// <returns>The staged row.</returns>
    internal static byte[] Create(ReadOnlySpan<byte> stamp, ReadOnlySpan<byte> payload, ReadOnlySpan<int> starts, ReadOnlySpan<bool> moved,
        int recordLength, int movedLength, int count)
    {
        var image = new byte[checked(recordLength + movedLength + (count * entrySize) + trailerSize)];
        stamp.CopyTo(image);
        int target = stamp.Length;
        payload[..starts[0]].CopyTo(image.AsSpan(target));
        target += starts[0];
        int value = recordLength;
        var entries = image.AsSpan(recordLength + movedLength);
        for (int index = 0; index < moved.Length; index++)
        {
            var component = payload[starts[index]..starts[index + 1]];
            if (!moved[index])
            {
                component.CopyTo(image.AsSpan(target));
                target += component.Length;
                continue;
            }
            component.CopyTo(image.AsSpan(value));
            value += component.Length;
            uint checksum = Crc32C.Compute(component);
            new SqlLargeValuePointer(0, component.Length, checksum).Write(image.AsSpan(target));
            BinaryPrimitives.WriteInt32LittleEndian(entries, target);
            BinaryPrimitives.WriteInt32LittleEndian(entries[sizeof(int)..], component.Length);
            BinaryPrimitives.WriteUInt32LittleEndian(entries[(2 * sizeof(int))..], checksum);
            entries = entries[entrySize..];
            target += SqlLargeValuePointer.Size;
        }
        BinaryPrimitives.WriteInt32LittleEndian(entries, recordLength);
        BinaryPrimitives.WriteInt32LittleEndian(entries[sizeof(int)..], count);
        return image;
    }

    /// <summary>
    /// Gets a moved component.
    /// </summary>
    /// <param name="index">Its position among the moved components.</param>
    /// <returns>The component's bytes.</returns>
    internal ReadOnlySpan<byte> GetValue(int index)
    {
        int offset = _recordLength;
        for (int previous = 0; previous < index; previous++) { offset += Entry(previous).Length; }
        return _image.Slice(offset, Entry(index).Length);
    }

    /// <summary>
    /// Gets the checksum of a moved component.
    /// </summary>
    /// <param name="index">Its position among the moved components.</param>
    /// <returns>The CRC-32C the pointer carries.</returns>
    internal uint GetChecksum(int index) => Entry(index).Checksum;

    /// <summary>
    /// Completes a moved component's pointer.
    /// </summary>
    /// <param name="index">Its position among the moved components.</param>
    /// <param name="location">The packed location of its first chunk.</param>
    internal void SetLocation(int index, ulong location)
    {
        var entry = Entry(index);
        new SqlLargeValuePointer(location, entry.Length, entry.Checksum).Write(_image[entry.Pointer..]);
    }

    private (int Pointer, int Length, uint Checksum) Entry(int index)
    {
        var entry = _image[^(trailerSize + ((Count - index) * entrySize))..];
        return (BinaryPrimitives.ReadInt32LittleEndian(entry), BinaryPrimitives.ReadInt32LittleEndian(entry[sizeof(int)..]),
            BinaryPrimitives.ReadUInt32LittleEndian(entry[(2 * sizeof(int))..]));
    }

    private sealed class DebugView
    {
        public DebugView(SqlStagedRow value)
        {
            _ = value;
        }
    }
}

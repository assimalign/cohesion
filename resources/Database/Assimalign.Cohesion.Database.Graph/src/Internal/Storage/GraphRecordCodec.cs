using System;
using System.Buffers.Binary;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Runtime.InteropServices;
using System.Text;
using Assimalign.Cohesion.Database.Indexing;
using Assimalign.Cohesion.Database.Storage;
using Assimalign.Cohesion.Database.Storage.Units;
using Assimalign.Cohesion.Database.Transactions;
using Assimalign.Cohesion.Database.Types;

using Assimalign.Cohesion.Database.Graph.Protocol;

namespace Assimalign.Cohesion.Database.Graph.Internal;

internal static class GraphRecordCodec
{
    // Entity and tree registration records share one version fence during open and recovery.
    internal const byte FormatVersion = 8;

    // Set in the kind byte of an entity record that keeps parts of its body in overflow chains.
    internal const byte OverflowFlag = 0x80;

    // In a stored body, one index byte follows and names the chain that holds the value.
    internal const byte OverflowValueTag = 16;
    internal const int MaxVectorBytes = 64_005;
    internal const int MaxLogicalSize = 16 * 1024 * 1024;
    private static readonly UTF8Encoding _utf8 = new(false, true);
    internal static void EnsureFormat(ReadOnlySpan<byte> bytes, PageId? page = null, int slot = 0)
    {
        if (bytes.Length < 18)
        { throw Corrupt(page, slot, ErrorMessages.RecordTruncated, new EndOfStreamException(ErrorMessages.RecordTruncated)); }
        if (bytes[17] != FormatVersion)
        { throw UnsupportedFormat(page, slot); }
        if (bytes[16] == 3)
        {
            if (bytes.Length < 34) { throw Corrupt(page, slot, ErrorMessages.RecordTruncated); }
            ulong method = BinaryPrimitives.ReadUInt64LittleEndian(bytes.Slice(26));
            if (method > 4 || method >= 2 && (bytes.Length < 37 || bytes[^1] != 0))
            { throw Corrupt(page, slot, ErrorMessages.TextIndexKindInvalid); }
        }
    }

    internal static StorageCorruptionException UnsupportedFormat(PageId? page = null, int slot = 0)
    {
        string message = ErrorMessages.RecordFormatUnsupported;
        var format = new GraphRecordFormatException(message);
        return Corrupt(page, slot, message, format);
    }

    internal static byte[] Encode(GraphRecord record, TransactionSequence writer)
    {
        using var stream = new MemoryStream();
        using var output = new BinaryWriter(stream, _utf8, true);
        output.Write(writer.Value);
        output.Write(0UL);
        output.Write(record.Kind);
        output.Write(FormatVersion);
        output.Write(record.Id);
        output.Write(record.Revision);
        if (record.Node is { } node)
        {
            output.Write(node.Labels.Count);
            for (int i = 0; i < node.Labels.Count; i++)
            { output.Write(node.Labels[i]); output.Write(record.LabelIds![i].ToByteArray()); }
            Properties(output, node.Properties);
        }
        else if (record.Relationship is { } relationship)
        {
            output.Write(relationship.SourceId);
            output.Write(relationship.TargetId);
            output.Write(record.TypeId.ToByteArray());
            output.Write(relationship.Type);
            Properties(output, relationship.Properties);
        }
        else
        {
            output.Write(record.Label!);
            output.Write(record.PropertyKey!);
        }
        // Only a node or a relationship keeps parts of its body in overflow chains.
        if (record.Kind == 3 && stream.Length > SlottedPage.MaxRecordSize)
        {
            throw new GraphElementTooLargeException(string.Format(CultureInfo.CurrentCulture,
                ErrorMessages.IndexDefinitionTooLarge, stream.Length, SlottedPage.MaxRecordSize));
        }
        EnsureLogicalSize(stream.Length);
        return stream.ToArray();
    }

    private static void EnsureLogicalSize(long length)
    {
        if (length > MaxLogicalSize) { throw new GraphElementTooLargeException(ErrorMessages.GraphLogicalSize); }
    }

    internal static GraphRecord Decode(ReadOnlyMemory<byte> bytes, PageId? page = null, int slot = 0)
    {
        EnsureFormat(bytes.Span, page, slot);
        try
        {
            // Bytes past one record were assembled by the store itself, not lent by a page.
            using var stream = bytes.Length > SlottedPage.MaxRecordSize && MemoryMarshal.TryGetArray(bytes, out var owned)
                ? new MemoryStream(owned.Array!, owned.Offset, owned.Count, false) : new MemoryStream(bytes.ToArray(), false);
            using var input = new BinaryReader(stream, _utf8);
            input.ReadUInt64(); input.ReadUInt64();
            byte kind = input.ReadByte();
            if (input.ReadByte() != FormatVersion) { throw UnsupportedFormat(page, slot); }
            ulong id = input.ReadUInt64();
            ulong revision = input.ReadUInt64();
            GraphRecord record;
            switch (kind)
            {
                case 1:
                    int count = Count(input, 17, page, slot);
                    var labels = new string[count];
                    var labelIds = new Guid[count];
                    for (int i = 0; i < count; i++)
                    {
                        labels[i] = input.ReadString();
                        labelIds[i] = new Guid(input.ReadBytes(16));
                        if (labelIds[i] == Guid.Empty) { throw Corrupt(page, slot, ErrorMessages.LabelIdInvalid); }
                    }
                    record = new GraphRecord(kind, id, new StoredGraphNode(id, Array.AsReadOnly(labels), Properties(input, page, slot)), LabelIds: labelIds);
                    break;
                case 2:
                    ulong source = input.ReadUInt64(), target = input.ReadUInt64();
                    var typeId = new Guid(input.ReadBytes(16));
                    if (typeId == Guid.Empty) { throw Corrupt(page, slot, ErrorMessages.RelationshipTypeIdInvalid); }
                    record = new GraphRecord(kind, id, Relationship: new StoredGraphRelationship(id,
                        source, target, input.ReadString(), Properties(input, page, slot)), TypeId: typeId);
                    break;
                case 3:
                    record = new GraphRecord(kind, id, Label: input.ReadString(), PropertyKey: input.ReadString());
                    break;
                default: throw Corrupt(page, slot, ErrorMessages.RecordKindInvalid);
            }
            if (id == 0 || stream.Position != stream.Length) { throw Corrupt(page, slot, ErrorMessages.RecordPayloadInvalid); }
            return record with { Revision = revision };
        }
        catch (Exception error) when (error is DatabaseTypeException or EndOfStreamException or DecoderFallbackException or FormatException or ArgumentException or OverflowException)
        {
            throw Corrupt(page, slot, string.Format(CultureInfo.CurrentCulture, ErrorMessages.RecordDecodeFailed, error.Message), error);
        }
    }

    private static StorageCorruptionException Corrupt(PageId? page, int slot, string message, Exception? inner = null)
        => page is { } id ? new StorageCorruptionException(id, slot, message, inner)
            : new StorageCorruptionException(message);

    // A list is allocated by its count, so the count is held against the bytes that follow it.
    private static int Count(BinaryReader input, int minimumSize, PageId? page, int slot)
    {
        int count = input.ReadInt32();
        if (count < 0 || count > (input.BaseStream.Length - input.BaseStream.Position) / minimumSize) { throw Corrupt(page, slot, ErrorMessages.RecordCountInvalid); }
        return count;
    }

    private static void Properties(BinaryWriter output, IReadOnlyDictionary<string, object?> properties)
    {
        output.Write(properties.Count);
        foreach (var property in properties.OrderBy(pair => pair.Key, StringComparer.Ordinal))
        {
            ArgumentException.ThrowIfNullOrWhiteSpace(property.Key);
            output.Write(property.Key);
            switch (property.Value)
            {
                case null: output.Write((byte)0); break;
                case bool value: output.Write((byte)1); output.Write(value); break;
                case string value:
                    // Every valid UTF-8 string occupies at least its UTF-16 code-unit count.
                    // Refuse certainly oversized properties before allocating their encoded bytes.
                    EnsureLogicalSize(output.BaseStream.Position + value.Length);
                    output.Write((byte)2); output.Write(value); break;
                case sbyte value: output.Write((byte)3); output.Write(value); break;
                case byte value: output.Write((byte)4); output.Write(value); break;
                case short value: output.Write((byte)5); output.Write(value); break;
                case ushort value: output.Write((byte)6); output.Write(value); break;
                case int value: output.Write((byte)7); output.Write(value); break;
                case uint value: output.Write((byte)8); output.Write(value); break;
                case long value: output.Write((byte)9); output.Write(value); break;
                case ulong value: output.Write((byte)10); output.Write(value); break;
                case decimal value: output.Write((byte)11); output.Write(value); break;
                case double value when double.IsFinite(value): output.Write((byte)12); output.Write(value); break;
                case float value when float.IsFinite(value): output.Write((byte)13); output.Write(value); break;
                case DatabaseVector vector:
                    byte[] encoded = DatabaseValueCodec.EncodeComponent(vector);
                    output.Write((byte)14);
                    output.Write(encoded.Length);
                    output.Write(encoded);
                    break;
                case GraphPoint point:
                    output.Write((byte)15);
                    output.Write(point.Srid);
                    output.Write(point.Z.HasValue ? (byte)3 : (byte)2);
                    output.Write(point.X);
                    output.Write(point.Y);
                    if (point.Z is { } z) { output.Write(z); }
                    break;
                case DatabaseGeometry or DatabaseGeography or Array: throw new GraphUnsupportedPropertyException();
                default: throw new ArgumentException(ErrorMessages.GraphRecordCodecPropertiesArgument);
            }
            EnsureLogicalSize(output.BaseStream.Length);
        }
    }

    private static GraphPoint ReadPoint(BinaryReader input, PageId? page, int slot)
    {
        int srid = input.ReadInt32();
        byte dimension = input.ReadByte();
        if (dimension is not (2 or 3)) { throw Corrupt(page, slot, ErrorMessages.RecordPayloadInvalid); }

        double x = input.ReadDouble();
        double y = input.ReadDouble();
        double? z = dimension == 3 ? input.ReadDouble() : null;
        var point = GraphPoint.Create(srid, x, y, z);

        // Stored ordinates must already be canonical, including the sign of zero.
        if (!SameBits(x, point.X) || !SameBits(y, point.Y) || !SameBits(z, point.Z))
        { throw Corrupt(page, slot, ErrorMessages.RecordPayloadInvalid); }
        return point;

        static bool SameBits(double? stored, double? actual)
            => stored.HasValue == actual.HasValue &&
               BitConverter.DoubleToInt64Bits(stored.GetValueOrDefault()) == BitConverter.DoubleToInt64Bits(actual.GetValueOrDefault());
    }

    private static DatabaseVector ReadVector(BinaryReader input, PageId? page, int slot)
    {
        int length = input.ReadInt32();
        if (length is < 9 or > MaxVectorBytes || length > input.BaseStream.Length - input.BaseStream.Position)
        { throw Corrupt(page, slot, ErrorMessages.RecordPayloadInvalid); }
        byte[] bytes = input.ReadBytes(length);
        if (bytes[0] != (byte)DatabaseType.Vector) { throw Corrupt(page, slot, ErrorMessages.RecordPayloadInvalid); }
        return (DatabaseVector)DatabaseValueCodec.DecodeComponent(bytes)!;
    }

    private static IReadOnlyDictionary<string, object?> Properties(BinaryReader input, PageId? page, int slot)
    {
        int count = Count(input, 2, page, slot);
        var properties = new Dictionary<string, object?>(StringComparer.Ordinal);
        for (int i = 0; i < count; i++)
        {
            string key = input.ReadString();
            object? value = input.ReadByte() switch
            {
                0 => null, 1 => input.ReadBoolean(), 2 => input.ReadString(), 3 => input.ReadSByte(), 4 => input.ReadByte(),
                5 => input.ReadInt16(), 6 => input.ReadUInt16(), 7 => input.ReadInt32(), 8 => input.ReadUInt32(),
                9 => input.ReadInt64(), 10 => input.ReadUInt64(), 11 => input.ReadDecimal(), 12 => input.ReadDouble(), 13 => input.ReadSingle(),
                14 => ReadVector(input, page, slot), 15 => ReadPoint(input, page, slot),
                _ => throw Corrupt(page, slot, ErrorMessages.RecordScalarTagInvalid)
            };
            if (value is double number && !double.IsFinite(number) || value is float single && !float.IsFinite(single))
            {
                throw Corrupt(page, slot, ErrorMessages.RecordScalarNotFinite);
            }
            properties.Add(key, value);
        }
        return new System.Collections.ObjectModel.ReadOnlyDictionary<string, object?>(properties);
    }

    // Leaves the 8-byte node identity within the 1,024-byte B+Tree key.
    internal const int MaximumKeyPrefix = 1016;

    // The index key of a property value. A string past the longest prefix is keyed by its
    // beginning, so an entry is a candidate that ScalarEquals confirms against the stored value.
    internal static IndexKey Key(object? value)
    {
        var writer = new DatabaseKeyWriter();
        return value switch
        {
            null => IndexKey.From(writer.AppendNull()),
            bool boolean => IndexKey.From(writer.AppendBoolean(boolean)),
            string text => IndexKey.From(writer.AppendBinary(Encoding.BigEndianUnicode.GetBytes(KeyText(text, out _)))),
            decimal or byte or sbyte or short or ushort or int or uint or long or ulong or double or float
                => IndexKey.From(writer.AppendFloat64(NumberKey(value))),
            DatabaseVector or GraphPoint or DatabaseGeometry or DatabaseGeography or Array => throw new GraphUnsupportedPropertyException(),
            _ => throw new ArgumentException(ErrorMessages.IndexScalarUnsupported, nameof(value))
        };
    }

    // Whether Key takes a value, so that an exact index can hold it.
    internal static bool IsIndexed(object? value) => value switch
    {
        null or bool or string => true,
        double number => double.IsFinite(number),
        float number => float.IsFinite(number),
        _ => IsNumber(value),
    };

    internal static int KeyLength(object? value)
    {
        if (value is not string text) { return value is null ? 1 : value is bool ? 2 : 9; }
        KeyText(text, out int length);
        return length;
    }

    // The longest beginning whose key fits, and that key's length. The binary encoding adds
    // three bytes and escapes every zero byte of the UTF-16BE text.
    private static string KeyText(string text, out int length)
    {
        length = 3;
        for (int i = 0; i < text.Length; i++)
        {
            int size = Encoded(text[i]);
            if (length + size <= MaximumKeyPrefix) { length += size; continue; }

            // The encoding would replace the first half of a surrogate pair cut in two.
            if (char.IsLowSurrogate(text[i])) { length -= Encoded(text[--i]); }
            return text[..i];
        }
        return text;

        static int Encoded(char character) => 2 + (character <= 255 ? 1 : 0) + ((character & 255) == 0 ? 1 : 0);
    }

    // Float64 is a candidate projection: large integers/nearby decimals may share a key.
    // Equality is checked against the original scalar before materializing a result.
    private static double NumberKey(object value)
    {
        double number = Convert.ToDouble(value, CultureInfo.InvariantCulture);
        if (!double.IsFinite(number)) { throw new ArgumentException(ErrorMessages.GraphRecordCodecNumberKeyArgument, nameof(value)); }
        return number == 0 ? 0d : number;
    }

    internal static bool ScalarEquals(object? left, object? right)
    {
        if (IsNumber(left) && IsNumber(right))
        {
            return left is float or double || right is float or double
                ? Convert.ToDouble(left, CultureInfo.InvariantCulture).Equals(Convert.ToDouble(right, CultureInfo.InvariantCulture))
                : Convert.ToDecimal(left, CultureInfo.InvariantCulture) == Convert.ToDecimal(right, CultureInfo.InvariantCulture);
        }
        return Equals(left, right);
    }

    private static bool IsNumber(object? value) => value is decimal or byte or sbyte or short or ushort or int or uint or long or ulong or double or float;

    // A property name as a stored map spells it, so a reader finds it without decoding the others.
    internal static byte[] PropertyName(string name)
    {
        using var stream = new MemoryStream();
        using var output = new BinaryWriter(stream, _utf8, true);
        output.Write(name);
        return stream.ToArray();
    }

    // The end of the length-prefixed string at an offset. The walkers below rely on span bounds
    // checks: a damaged length ends in an argument or index failure.
    internal static int SkipString(ReadOnlySpan<byte> bytes, int offset)
    {
        uint length = 0;
        for (int shift = 0; shift < 35; shift += 7)
        {
            byte part = bytes[offset++];
            length |= (uint)(part & 127) << shift;
            if (part < 128) { return End(bytes, offset, (int)length); }
        }
        throw new ArgumentOutOfRangeException(nameof(bytes));
    }

    // The end of the value whose tag is at an offset.
    internal static int SkipValue(ReadOnlySpan<byte> bytes, int offset)
    {
        byte tag = bytes[offset++];
        return tag switch
        {
            2 => SkipString(bytes, offset),
            14 => End(bytes, offset + 4, BinaryPrimitives.ReadInt32LittleEndian(bytes[offset..])),
            _ => End(bytes, offset, tag switch
            {
                0 => 0,
                1 or 3 or 4 or OverflowValueTag => 1,
                5 or 6 => 2,
                7 or 8 or 13 => 4,
                9 or 10 or 12 => 8,
                11 => 16,
                15 => bytes[offset + 4] == 3 ? 29 : 21,
                _ => -1,
            }),
        };
    }

    // The end of the labels of a node or of the type name of a relationship, where the
    // property map starts.
    internal static int SkipNames(ReadOnlySpan<byte> bytes)
    {
        if (Kind(bytes) == 2) { return SkipString(bytes, NamesStart(bytes)); }
        int offset = NamesStart(bytes) + 4;
        for (int i = BinaryPrimitives.ReadInt32LittleEndian(bytes[(offset - 4)..]); i > 0; i--)
        { offset = End(bytes, SkipString(bytes, offset), 16); }
        return offset;
    }

    // The record header, and for a relationship its two endpoints and its type identity.
    internal static int NamesStart(ReadOnlySpan<byte> bytes) => Kind(bytes) == 2 ? 66 : 34;

    internal static byte Kind(ReadOnlySpan<byte> bytes) => (byte)(bytes[16] & ~OverflowFlag);

    private static int End(ReadOnlySpan<byte> bytes, int offset, int length)
    {
        if (length < 0 || length > bytes.Length - offset) { throw new ArgumentOutOfRangeException(nameof(length)); }
        return offset + length;
    }
}

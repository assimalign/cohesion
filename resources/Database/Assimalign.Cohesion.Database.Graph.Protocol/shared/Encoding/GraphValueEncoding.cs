using System;
using System.Buffers.Binary;
using System.Collections;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.IO;
using System.Text;

using Assimalign.Cohesion.Database.Protocol;
using Assimalign.Cohesion.Database.Types;

// Deviates from the repo RootNamespace rule per design decision: linked encoding logic keeps its owning namespace in both assemblies.
namespace Assimalign.Cohesion.Database.Graph.Protocol.Internal;

/// <summary>Encodes Graph composite values, exact Decimal bits and scalar DatabaseValueCodec components.</summary>
/// <remarks>This wire format is independent of index keys.
/// Lists decode to object arrays; maps decode to read-only ordinal string dictionaries.
/// Only a result carries nodes, relationships and paths. Each one counts as one value.</remarks>
internal static class GraphValueEncoding
{
    /// <summary>The maximum nested container depth (a root value has depth zero).</summary>
    public const int MaxDepth = 64;
    /// <summary>The maximum total values, including the root, in one encoded value.</summary>
    public const int MaxValueCount = 65_536;
    /// <summary>The maximum encoded size of one value or row.</summary>
    public const int MaxPayloadLength = 16_777_216;

    private static readonly UTF8Encoding _utf8 = new(false, true);

    /// <summary>
    /// Encodes one scalar, list or map of a request with explicit runtime type tags.
    /// </summary>
    /// <param name="value">The value to encode.</param>
    /// <returns>The complete encoded value.</returns>
    /// <exception cref="DatabaseTypeException">A type or format bound is unsupported.</exception>
    internal static byte[] Encode<TMessages>(object? value)
        where TMessages : struct, IGraphEncodingMessages
    {
        Measure<TMessages>(value);
        using var stream = new MemoryStream();
        using var writer = new BinaryWriter(stream, _utf8, leaveOpen: true);
        int count = 0;
        try { Write<TMessages>(writer, value, 0, ref count, new DatabaseKeyWriter(32)); }
        catch (EncoderFallbackException error)
        { throw new DatabaseTypeException(TMessages.CompositeMalformed, error); }
        return stream.ToArray();
    }

    /// <summary>Decodes one bounded composite component.</summary>
    /// <param name="payload">The complete component.</param>
    /// <param name="entities">Whether the component belongs to a result, which can carry nodes, relationships and paths.</param>
    /// <returns>The decoded value with scalar runtime types preserved.</returns>
    /// <exception cref="ProtocolException">The component is malformed or exceeds a bound.</exception>
    internal static (object? Value, bool ContainsVector, bool ContainsArray, bool ContainsSpatial) Decode<TMessages>(ReadOnlySpan<byte> payload, bool entities = false)
        where TMessages : struct, IGraphEncodingMessages
    {
        if (payload.Length > MaxPayloadLength) { throw new ProtocolException(TMessages.CompositeMalformed); }
        var state = new ReadState { Count = 1, Entities = entities };
        var remaining = payload;
        try
        {
            object? value = Read<TMessages>(ref remaining, 0, ref state);
            if (!remaining.IsEmpty) { throw new ProtocolException(TMessages.CompositeMalformed); }
            return (value, state.ContainsVector, state.ContainsArray, state.ContainsSpatial);
        }
        catch (Exception error) when (error is DatabaseTypeException or ArgumentException or OverflowException)
        { throw new ProtocolException(TMessages.CompositeMalformed, error); }
    }

    // Only a result that is written measures the content of an entity. In process an entity is one value of fixed size.
    internal static int Measure<TMessages>(object? value, bool entities = false, IGraphMeasuredValues? measured = null)
        where TMessages : struct, IGraphEncodingMessages
    {
        var state = new MeasureState { Entities = entities, Measured = measured };
        try { return Measure<TMessages>(value, 0, ref state); }
        catch (EncoderFallbackException error) { throw new DatabaseTypeException(TMessages.CompositeMalformed, error); }
    }

    private static int Measure<TMessages>(object? value, int depth, ref MeasureState state)
        where TMessages : struct, IGraphEncodingMessages
    {
        if (depth > MaxDepth || ++state.Count > MaxValueCount) { throw new DatabaseTypeException(TMessages.CompositeLimit); }
        state.Deepest = Math.Max(state.Deepest, depth);
        long size;
        if (value is IReadOnlyDictionary<string, object?> || value is IList && value is not byte[])
        { size = MeasureContainer<TMessages>(value, depth, ref state); }
        else if (value is DatabaseVector vector) { size = 1 + GraphTypedEncoding.Size(vector); }
        else if (value is GraphPoint point) { size = 1 + GraphTypedEncoding.Size(point); }
        else if (state.Entities && value is GraphNode node) { size = 1 + NodeLength<TMessages>(node); }
        else if (state.Entities && value is GraphRelationship relationship) { size = 1 + RelationshipLength<TMessages>(relationship); }
        else if (state.Entities && value is GraphPath path) { size = 1 + PathLength<TMessages>(path); }
        else { size = value is decimal ? 17 : ScalarLength<TMessages>(value) + (value is byte or ushort or uint or ulong ? 0 : 5L); }
        if (size > MaxPayloadLength) { throw new DatabaseTypeException(TMessages.CompositeLimit); }
        return (int)size;
    }

    private static long MeasureContainer<TMessages>(object value, int depth, ref MeasureState state)
        where TMessages : struct, IGraphEncodingMessages
    {
        if (state.Measured is { } measured && measured.TryGetSize(value, state.Entities, out var known))
        {
            if (known.Depth > MaxDepth - depth || known.Values - 1 > MaxValueCount - state.Count)
            { throw new DatabaseTypeException(TMessages.CompositeLimit); }
            state.Count += known.Values - 1;
            state.Deepest = Math.Max(state.Deepest, depth + known.Depth);
            return known.Bytes;
        }
        // A kept size covers the container itself and everything below it.
        int before = state.Count - 1, deepest = state.Deepest;
        state.Deepest = depth;
        long size = 5;
        if (value is IReadOnlyDictionary<string, object?> map)
        {
            if (map.Count > MaxValueCount - state.Count) { throw new DatabaseTypeException(TMessages.CompositeLimit); }
            foreach (var entry in map)
            { size += 4L + _utf8.GetByteCount(entry.Key) + Measure<TMessages>(entry.Value, depth + 1, ref state); }
        }
        else
        {
            var list = (IList)value;
            if (list.Count > MaxValueCount - state.Count) { throw new DatabaseTypeException(TMessages.CompositeLimit); }
            foreach (var child in list) { size += Measure<TMessages>(child, depth + 1, ref state); }
        }
        if (size <= MaxPayloadLength)
        { state.Measured?.KeepSize(value, state.Entities, new((int)size, state.Count - before, state.Deepest - depth)); }
        state.Deepest = Math.Max(deepest, state.Deepest);
        return size;
    }

    private static long NodeLength<TMessages>(GraphNode node)
        where TMessages : struct, IGraphEncodingMessages
    {
        long size = 12;
        foreach (string label in node.Labels) { size += 4L + _utf8.GetByteCount(label); }
        return size + PropertiesLength<TMessages>(node.Properties);
    }

    private static long RelationshipLength<TMessages>(GraphRelationship relationship)
        where TMessages : struct, IGraphEncodingMessages
        => 28L + _utf8.GetByteCount(relationship.Type) + PropertiesLength<TMessages>(relationship.Properties);

    private static long PathLength<TMessages>(GraphPath path)
        where TMessages : struct, IGraphEncodingMessages
    {
        if (!IsConnected(path.Nodes, path.Relationships)) { throw new DatabaseTypeException(TMessages.CompositeMalformed); }
        long size = 4;
        foreach (var node in path.Nodes) { size += NodeLength<TMessages>(node); }
        foreach (var relationship in path.Relationships) { size += RelationshipLength<TMessages>(relationship); }
        return size;
    }

    private static long PropertiesLength<TMessages>(IReadOnlyDictionary<string, object?> properties)
        where TMessages : struct, IGraphEncodingMessages
    {
        long size = 4;
        foreach (var property in properties)
        {
            if (property.Value is IList and not byte[] or IReadOnlyDictionary<string, object?> or GraphNode or GraphRelationship or GraphPath)
            { throw new DatabaseTypeException(TMessages.CompositeRequired); }
            var state = new MeasureState();
            size += 4L + _utf8.GetByteCount(property.Key) + Measure<TMessages>(property.Value, 0, ref state);
        }
        return size;
    }

    // A path has one relationship between each pair of neighboring nodes, in either direction.
    private static bool IsConnected(IReadOnlyList<GraphNode> nodes, IReadOnlyList<GraphRelationship> relationships)
    {
        if (nodes.Count == 0 || relationships.Count != nodes.Count - 1) { return false; }
        for (int i = 0; i < relationships.Count; i++)
        {
            var (from, to) = (relationships[i].From, relationships[i].To);
            if (!(from == nodes[i].Id && to == nodes[i + 1].Id || to == nodes[i].Id && from == nodes[i + 1].Id)) { return false; }
        }
        return true;
    }

    internal static int ScalarLength<TMessages>(object? value)
        where TMessages : struct, IGraphEncodingMessages
    {
        long size = value switch
        {
            null => 1, bool or sbyte or byte => 2, short or ushort => 3, int or float or uint => 5,
            long or double or ulong => 9,
            string text => 4L + _utf8.GetByteCount(text) + ZeroCount(text),
            byte[] bytes => 3L + bytes.Length + ZeroCount(bytes),
            GraphNode or GraphRelationship or GraphPath => 1, // In-process results may contain entities.
            decimal number => DecimalLength(number),
            DatabaseGeometry or DatabaseGeography => DatabaseValueCodec.EncodeComponent(value).Length,
            DatabaseVector vector => GraphTypedEncoding.Size(vector) + 1,
            GraphPoint point => GraphTypedEncoding.Size(point) + 1,
            DateOnly => 5, TimeOnly or TimeSpan => 9, DateTime => 10, DateTimeOffset => 11, Guid => 17,
            _ => throw new DatabaseTypeException(TMessages.CompositeRequired),
        };
        if (size > MaxPayloadLength) { throw new DatabaseTypeException(TMessages.CompositeLimit); }
        return (int)size;
    }

    // Database.Types/Internal/KeyComponentEncoding.cs:238-278,347-376: sign, exponent,
    // significant decimal digits and terminator; measure without allocating an encoded value.
    private static int DecimalLength(decimal value)
    {
        if (value == 0m) { return 2; }
        Span<char> text = stackalloc char[64];
        Math.Abs(value).TryFormat(text, out int written, provider: System.Globalization.CultureInfo.InvariantCulture);
        int first = 0, last = written - 1;
        while (text[first] is '0' or '.') { first++; }
        while (text[last] is '0' or '.') { last--; }
        int digits = last - first + 1;
        for (int i = first; i <= last; i++) { if (text[i] == '.') { digits--; } }
        return 4 + digits;
    }

    private static int ZeroCount(string text) { int count = 0; foreach (char c in text) { if (c == 0) { count++; } } return count; }
    private static int ZeroCount(byte[] bytes) { int count = 0; foreach (byte b in bytes) { if (b == 0) { count++; } } return count; }

    internal static void Write<TMessages>(BinaryWriter writer, object? value, int depth, ref int count, DatabaseKeyWriter scalarWriter, bool entities = false)
        where TMessages : struct, IGraphEncodingMessages
    {
        if (depth > MaxDepth || ++count > MaxValueCount)
        { throw new DatabaseTypeException(TMessages.CompositeLimit); }
        switch (value)
        {
            case Array array when array.Rank != 1 || array.GetLowerBound(0) != 0:
                throw new DatabaseTypeException(TMessages.CompositeRequired);
            case IReadOnlyDictionary<string, object?> map:
                if (map.Count > MaxValueCount - count) { throw new DatabaseTypeException(TMessages.CompositeLimit); }
                writer.Write((byte)2); writer.Write(map.Count);
                foreach (var entry in map)
                {
                    int size = _utf8.GetByteCount(entry.Key);
                    if (size > MaxPayloadLength - writer.BaseStream.Length - 4) { throw new DatabaseTypeException(TMessages.CompositeLimit); }
                    writer.Write(size); writer.Write(_utf8.GetBytes(entry.Key));
                    Write<TMessages>(writer, entry.Value, depth + 1, ref count, scalarWriter, entities);
                }
                break;
            case IList list when value is not byte[]:
                if (list.Count > MaxValueCount - count) { throw new DatabaseTypeException(TMessages.CompositeLimit); }
                writer.Write((byte)1); writer.Write(list.Count);
                foreach (var item in list) { Write<TMessages>(writer, item, depth + 1, ref count, scalarWriter, entities); }
                break;
            case byte number: writer.Write((byte)3); writer.Write(number); break;
            case ushort number: writer.Write((byte)4); writer.Write(number); break;
            case uint number: writer.Write((byte)5); writer.Write(number); break;
            case ulong number: writer.Write((byte)6); writer.Write(number); break;
            case DatabaseVector vector:
                scalarWriter.Reset();
                scalarWriter.AppendVector(vector);
                writer.Write((byte)8);
                writer.Write(scalarWriter.Length);
                writer.Write(scalarWriter.WrittenSpan);
                break;
            case GraphPoint point:
                Span<byte> coordinates = stackalloc byte[GraphTypedEncoding.Size(point)];
                GraphTypedEncoding.Write(coordinates, point);
                writer.Write((byte)9);
                writer.Write(coordinates);
                break;
            case decimal number:
                writer.Write((byte)7);
                Span<int> bits = stackalloc int[4];
                decimal.GetBits(number, bits);
                foreach (int part in bits) { writer.Write(part); }
                break;
            case GraphNode node when entities:
                writer.Write((byte)10);
                WriteNode<TMessages>(writer, node, scalarWriter);
                break;
            case GraphRelationship relationship when entities:
                writer.Write((byte)11);
                WriteRelationship<TMessages>(writer, relationship, scalarWriter);
                break;
            case GraphPath path when entities:
                writer.Write((byte)12); writer.Write(path.Nodes.Count);
                foreach (var node in path.Nodes) { WriteNode<TMessages>(writer, node, scalarWriter); }
                foreach (var relationship in path.Relationships) { WriteRelationship<TMessages>(writer, relationship, scalarWriter); }
                break;
            default:
                scalarWriter.Reset(); AppendScalar<TMessages>(scalarWriter, value);
                writer.Write((byte)0); writer.Write(scalarWriter.Length); writer.Write(scalarWriter.WrittenSpan);
                break;
        }
        if (writer.BaseStream.Length > MaxPayloadLength) { throw new DatabaseTypeException(TMessages.CompositeLimit); }
    }

    private static void WriteNode<TMessages>(BinaryWriter writer, GraphNode node, DatabaseKeyWriter scalarWriter)
        where TMessages : struct, IGraphEncodingMessages
    {
        writer.Write(node.Id.Value);
        writer.Write(node.Labels.Count);
        foreach (string label in node.Labels) { WriteText(writer, label); }
        WriteProperties<TMessages>(writer, node.Properties, scalarWriter);
    }

    private static void WriteRelationship<TMessages>(BinaryWriter writer, GraphRelationship relationship, DatabaseKeyWriter scalarWriter)
        where TMessages : struct, IGraphEncodingMessages
    {
        writer.Write(relationship.Id.Value);
        writer.Write(relationship.From.Value);
        writer.Write(relationship.To.Value);
        WriteText(writer, relationship.Type);
        WriteProperties<TMessages>(writer, relationship.Properties, scalarWriter);
    }

    private static void WriteProperties<TMessages>(BinaryWriter writer, IReadOnlyDictionary<string, object?> properties, DatabaseKeyWriter scalarWriter)
        where TMessages : struct, IGraphEncodingMessages
    {
        writer.Write(properties.Count);
        foreach (var property in properties)
        {
            WriteText(writer, property.Key);
            int count = 0;
            Write<TMessages>(writer, property.Value, 0, ref count, scalarWriter);
        }
    }

    private static void WriteText(BinaryWriter writer, string text)
    {
        byte[] bytes = _utf8.GetBytes(text);
        writer.Write(bytes.Length); writer.Write(bytes);
    }

    // Keep the original binary pattern, including CLR arrays assignable to byte[].
    // A list in a scalar-only column has no Graph representation.
    internal static void AppendScalar<TMessages>(DatabaseKeyWriter writer, object? value)
        where TMessages : struct, IGraphEncodingMessages
    {
        if (value is byte[] bytes) { writer.AppendBinary(bytes); }
        else if (value is Array) { throw new DatabaseTypeException(TMessages.CompositeRequired); }
        else { DatabaseValueCodec.Append(writer, value); }
    }

    private struct MeasureState
    {
        internal bool Entities;
        internal IGraphMeasuredValues? Measured;
        internal int Count;
        internal int Deepest;
    }

    private struct ReadState
    {
        internal int Count;
        internal bool Entities;
        internal bool ContainsVector;
        internal bool ContainsArray;
        internal bool ContainsSpatial;
    }

    private static object? Read<TMessages>(ref ReadOnlySpan<byte> payload, int depth, ref ReadState state)
        where TMessages : struct, IGraphEncodingMessages
    {
        if (depth > MaxDepth || state.Count > MaxValueCount || payload.IsEmpty)
        { throw new ProtocolException(TMessages.CompositeMalformed); }
        byte tag = payload[0]; payload = payload[1..];
        if (tag == 0)
        {
            int length = Length<TMessages>(ref payload);
            object? scalar = DatabaseValueCodec.DecodeComponent(payload[..length]);
            // Only a scalar envelope can carry a SQL array. GQL lists also decode to CLR arrays.
            state.ContainsVector |= scalar is DatabaseVector;
            state.ContainsSpatial |= scalar is DatabaseGeometry or DatabaseGeography;
            state.ContainsArray |= payload[0] == (byte)DatabaseType.Array;
            payload = payload[length..];
            return scalar;
        }
        if (tag is >= 3 and <= 6)
        {
            int size = 1 << (tag - 3);
            if (payload.Length < size) { throw new ProtocolException(TMessages.CompositeMalformed); }
            object number = tag switch { 3 => (object)payload[0], 4 => BinaryPrimitives.ReadUInt16LittleEndian(payload),
                5 => BinaryPrimitives.ReadUInt32LittleEndian(payload), _ => BinaryPrimitives.ReadUInt64LittleEndian(payload) };
            payload = payload[size..]; return number;
        }
        if (tag == 7)
        {
            if (payload.Length < 16) { throw new ProtocolException(TMessages.CompositeMalformed); }
            int flags = BinaryPrimitives.ReadInt32LittleEndian(payload[12..]);
            int scale = (flags >> 16) & 0xff;
            if ((flags & 0x7f00ffff) != 0 || scale > 28) { throw new ProtocolException(TMessages.CompositeMalformed); }
            decimal number = new(BinaryPrimitives.ReadInt32LittleEndian(payload), BinaryPrimitives.ReadInt32LittleEndian(payload[4..]),
                BinaryPrimitives.ReadInt32LittleEndian(payload[8..]), flags < 0, (byte)scale);
            payload = payload[16..];
            return number;
        }
        if (tag is 8 or 9) { return GraphTypedEncoding.Read<TMessages>(ref payload, tag == 8); }
        if (tag is >= 10 and <= 12 && state.Entities)
        {
            return tag switch
            {
                10 => ReadNode<TMessages>(ref payload, ref state),
                11 => ReadRelationship<TMessages>(ref payload, ref state),
                _ => (object)ReadPath<TMessages>(ref payload, ref state),
            };
        }
        if (tag is not (1 or 2) || payload.Length < 4) { throw new ProtocolException(TMessages.CompositeMalformed); }
        int items = BinaryPrimitives.ReadInt32LittleEndian(payload); payload = payload[4..];
        // Check counts, minimum bytes and depth before any container allocation.
        if (items < 0 || items > MaxValueCount - state.Count || items > payload.Length / (tag == 2 ? 5 : 1) ||
            items > 0 && depth == MaxDepth)
        { throw new ProtocolException(TMessages.CompositeMalformed); }
        state.Count += items;
        if (tag == 1)
        {
            var list = new object?[items];
            for (int i = 0; i < items; i++) { list[i] = Read<TMessages>(ref payload, depth + 1, ref state); }
            return list;
        }
        var map = new Dictionary<string, object?>(items, StringComparer.Ordinal);
        for (int i = 0; i < items; i++)
        {
            string key = ReadText<TMessages>(ref payload);
            object? value = Read<TMessages>(ref payload, depth + 1, ref state);
            if (!map.TryAdd(key, value)) { throw new ProtocolException(TMessages.CompositeMalformed); }
        }
        return new ReadOnlyDictionary<string, object?>(map);
    }

    private static GraphNode ReadNode<TMessages>(ref ReadOnlySpan<byte> payload, ref ReadState state)
        where TMessages : struct, IGraphEncodingMessages
    {
        ulong id = ReadIdentity<TMessages>(ref payload);
        var labels = new string[Count<TMessages>(ref payload, 4)];
        for (int i = 0; i < labels.Length; i++) { labels[i] = ReadText<TMessages>(ref payload); }
        return new(new(id), labels, ReadProperties<TMessages>(ref payload, ref state));
    }

    private static GraphRelationship ReadRelationship<TMessages>(ref ReadOnlySpan<byte> payload, ref ReadState state)
        where TMessages : struct, IGraphEncodingMessages
    {
        ulong id = ReadIdentity<TMessages>(ref payload);
        ulong from = ReadIdentity<TMessages>(ref payload);
        ulong to = ReadIdentity<TMessages>(ref payload);
        string type = ReadText<TMessages>(ref payload);
        return new(new(id), type, new(from), new(to), ReadProperties<TMessages>(ref payload, ref state));
    }

    private static GraphPath ReadPath<TMessages>(ref ReadOnlySpan<byte> payload, ref ReadState state)
        where TMessages : struct, IGraphEncodingMessages
    {
        var nodes = new GraphNode[Count<TMessages>(ref payload, 16)];
        for (int i = 0; i < nodes.Length; i++) { nodes[i] = ReadNode<TMessages>(ref payload, ref state); }
        var relationships = new GraphRelationship[Math.Max(nodes.Length - 1, 0)];
        for (int i = 0; i < relationships.Length; i++) { relationships[i] = ReadRelationship<TMessages>(ref payload, ref state); }
        return IsConnected(nodes, relationships) ? new(nodes, relationships) : throw new ProtocolException(TMessages.CompositeMalformed);
    }

    // A property is a scalar, a vector or a point. Refusing the container and entity tags here
    // also keeps a hostile payload from nesting entities without a bound.
    private static IReadOnlyDictionary<string, object?> ReadProperties<TMessages>(ref ReadOnlySpan<byte> payload, ref ReadState state)
        where TMessages : struct, IGraphEncodingMessages
    {
        int count = Count<TMessages>(ref payload, 5);
        var properties = new Dictionary<string, object?>(count, StringComparer.Ordinal);
        for (int i = 0; i < count; i++)
        {
            string key = ReadText<TMessages>(ref payload);
            if (payload.IsEmpty || payload[0] is 1 or 2 or > 9 || !properties.TryAdd(key, Read<TMessages>(ref payload, 0, ref state)))
            { throw new ProtocolException(TMessages.CompositeMalformed); }
        }
        return properties;
    }

    private static ulong ReadIdentity<TMessages>(ref ReadOnlySpan<byte> payload)
        where TMessages : struct, IGraphEncodingMessages
    {
        if (payload.Length < 8) { throw new ProtocolException(TMessages.CompositeMalformed); }
        ulong id = BinaryPrimitives.ReadUInt64LittleEndian(payload);
        payload = payload[8..];
        return id == 0 ? throw new ProtocolException(TMessages.CompositeMalformed) : id;
    }

    private static string ReadText<TMessages>(ref ReadOnlySpan<byte> payload)
        where TMessages : struct, IGraphEncodingMessages
    {
        int length = Length<TMessages>(ref payload);
        string text = _utf8.GetString(payload[..length]);
        payload = payload[length..];
        return text;
    }

    // Checks a count against the bytes that are left before anything is allocated for it. As an unsigned number a negative count is too large.
    private static int Count<TMessages>(ref ReadOnlySpan<byte> payload, int minimumSize)
        where TMessages : struct, IGraphEncodingMessages
    {
        if (payload.Length < 4) { throw new ProtocolException(TMessages.CompositeMalformed); }
        int count = BinaryPrimitives.ReadInt32LittleEndian(payload);
        payload = payload[4..];
        return (uint)count > payload.Length / minimumSize ? throw new ProtocolException(TMessages.CompositeMalformed) : count;
    }

    private static int Length<TMessages>(ref ReadOnlySpan<byte> payload)
        where TMessages : struct, IGraphEncodingMessages
    {
        if (payload.Length < 4) { throw new ProtocolException(TMessages.CompositeMalformed); }
        int size = BinaryPrimitives.ReadInt32LittleEndian(payload); payload = payload[4..];
        if (size < 0 || size > payload.Length) { throw new ProtocolException(TMessages.CompositeMalformed); }
        return size;
    }
}

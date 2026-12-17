using System;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Text;

using Assimalign.Cohesion.Database.Transactions;
using Assimalign.Cohesion.Database.Types;

using Assimalign.Cohesion.Database.Graph.Catalog;
using Assimalign.Cohesion.Database.Graph.Storage;
using Assimalign.Cohesion.Database.Storage.Units;

namespace Assimalign.Cohesion.Database.Graph.Internal;

internal static class GraphCatalogCodec
{
    internal const byte FormatVersion = 9;
    internal const int MaxFullTextProperties = 127;

    private static readonly UTF8Encoding _utf8 = new(false, true);

    internal static byte[] Encode(CatalogRecord record, TransactionSequence writer)
    {
        int size = GetEncodedSize(record);
        using var stream = new MemoryStream(size);
        using var binary = new BinaryWriter(stream, _utf8, leaveOpen: true);
        binary.Write(writer.Value);
        binary.Write(0UL);
        binary.Write(record.Kind);
        binary.Write(FormatVersion);
        binary.Write(record.Id.ToByteArray());
        WriteString(binary, record.Name);
        if (record.Kind <= 2)
        {
            binary.Write((byte)record.Owner);
            WriteString(binary, record.OwningSchema);
        }
        else if (record.Property is { } property)
        {
            binary.Write(property.Type is { } type ? (byte)type : byte.MaxValue);
            binary.Write(property.Required ? (byte)1 : (byte)0);
        }
        else if (record.Index is { } index)
        {
            WriteString(binary, index.Properties[0]);
            binary.Write((byte)index.Kind);
            if (index.Kind == GraphIndexKind.Vector)
            {
                binary.Write((byte)index.ElementKind);
                binary.Write(index.Dimension!.Value);
                binary.Write((byte)index.Similarity!.Value);
            }
            else if (index.Kind == GraphIndexKind.Point)
            {
                var extent = index.Extent!;
                binary.Write((byte)index.ElementKind);
                binary.Write(extent.MinX);
                binary.Write(extent.MinY);
                binary.Write(extent.MaxX);
                binary.Write(extent.MaxY);
            }
            else if (index.Kind == GraphIndexKind.FullText)
            {
                binary.Write((byte)index.ElementKind);
                WriteString(binary, index.Analyzer);
                binary.Write(index.DefinitionIds.Count - 1);
                foreach (var id in index.DefinitionIds.Skip(1)) { binary.Write(id.ToByteArray()); }
                binary.Write(index.Properties.Count - 1);
                foreach (var key in index.Properties.Skip(1)) { WriteString(binary, key); }
            }
        }
        else if (record.Constraint is { } constraint)
        {
            WriteString(binary, constraint.PropertyKey);
            binary.Write(constraint.Type is { } type ? (byte)type : byte.MaxValue);
        }
        else if (record.GraphType?.IsClosed == true)
        {
            binary.Write((byte)1);
        }
        else if (record.NodeType is { } node)
        {
            binary.Write(node.ImpliedLabels.Count);
            foreach (string label in node.ImpliedLabels) { WriteString(binary, label); }
            WriteProperties(binary, node.Properties);
        }
        else if (record.EdgeType is { } edge)
        {
            WriteString(binary, edge.SourceNodeType);
            WriteString(binary, edge.TargetNodeType);
            WriteProperties(binary, edge.Properties);
        }
        if (stream.Length > SlottedPage.MaxRecordSize)
        {
            throw new GraphElementTooLargeException(string.Format(CultureInfo.CurrentCulture,
                ErrorMessages.CatalogRecordTooLarge, stream.Length, SlottedPage.MaxRecordSize));
        }
        return stream.ToArray();
    }

    internal static int GetEncodedSize(CatalogRecord record)
    {
        Validate(record);
        long size = EncodedSize(record);
        if (size > SlottedPage.MaxRecordSize)
        {
            throw new GraphElementTooLargeException(string.Format(CultureInfo.CurrentCulture,
                ErrorMessages.CatalogRecordTooLarge, size, SlottedPage.MaxRecordSize));
        }
        return (int)size;
    }

    internal static CatalogRecord Decode(ReadOnlySpan<byte> bytes, Assimalign.Cohesion.Database.Storage.PageId page, int slot)
    {
        try { return Decode(bytes); }
        catch (GraphCatalogException error) when (error.Diagnostics[0].Code != "CG06019")
        {
            var corruption = new Assimalign.Cohesion.Database.Storage.StorageCorruptionException(page, slot, error.Message, error);
            throw new GraphCatalogException("CG06006", corruption.Message, corruption) { IsConflict = error.IsConflict, IsCallerError = error.IsCallerError };
        }
    }

    internal static CatalogRecord Decode(ReadOnlySpan<byte> bytes)
    {
        try
        {
            using var stream = new MemoryStream(bytes.ToArray(), writable: false);
            using var reader = new BinaryReader(stream, _utf8);
            reader.ReadUInt64();
            reader.ReadUInt64();
            byte kind = reader.ReadByte();
            byte version = reader.ReadByte();
            if (version != FormatVersion)
            {
                throw new GraphCatalogException("CG06019", string.Format(CultureInfo.CurrentCulture, ErrorMessages.CatalogFormatUnsupported, version));
            }
            var id = new Guid(reader.ReadBytes(16));
            string name = ReadString(reader) ?? throw new GraphCatalogException("CG06006", ErrorMessages.GraphCatalogCodecDecodeGraphCatalog2);
            CatalogRecord result;
            if (kind is 1 or 2)
            {
                var owner = (DatabaseObjectOwner)reader.ReadByte();
                string? schema = ReadString(reader);
                result = kind == 1
                    ? new CatalogRecord(label: new GraphLabelMetadata(id, name, owner, schema))
                    : new CatalogRecord(relationshipType: new GraphRelationshipTypeMetadata(id, name, owner, schema));
            }
            else if (kind == 3)
            {
                byte type = reader.ReadByte();
                byte required = reader.ReadByte();
                if (required > 1)
                {
                    throw new GraphCatalogException("CG06006", ErrorMessages.GraphCatalogCodecDecodeGraphCatalog3);
                }
                result = new CatalogRecord(property: new GraphPropertyKeyMetadata(id, name,
                    type == byte.MaxValue ? null : (DatabaseType)type, required == 1));
            }
            else if (kind == 4)
            {
                result = new CatalogRecord(index: ReadIndex(reader, id, name));
            }
            else if (kind == 5)
            {
                string property = ReadString(reader) ?? throw new GraphCatalogException("CG06006", ErrorMessages.GraphCatalogCodecDecodeGraphCatalog4);
                byte type = reader.ReadByte();
                result = new CatalogRecord(constraint: new GraphConstraintMetadata(id, name, property,
                    type == byte.MaxValue ? null : (DatabaseType)type));
            }
            else if (kind is 6 or 7 or 8)
            {
                if (id != GraphCatalog.GraphTypeId || kind == 6 && name != "CURRENT")
                { throw new ArgumentException(ErrorMessages.GraphTypeRecordInvalid); }
                if (kind == 6)
                {
                    bool closed = stream.Position < stream.Length;
                    if (closed && reader.ReadByte() != 1) { throw new ArgumentException(ErrorMessages.GraphTypeRecordInvalid); }
                    result = new CatalogRecord(graphType: GraphTypeDeclaration.Create().WithMode(closed));
                }
                else if (kind == 7)
                {
                    int count = ReadCount(reader);
                    var labels = new string[count];
                    for (int i = 0; i < count; i++) { labels[i] = ReadString(reader)!; }
                    result = new CatalogRecord(nodeType: GraphNodeTypeDeclaration.Create(name, labels, ReadProperties(reader)));
                }
                else
                {
                    string source = ReadString(reader)!;
                    string target = ReadString(reader)!;
                    result = new CatalogRecord(edgeType: GraphEdgeTypeDeclaration.Create(name, source, target, ReadProperties(reader)));
                }
            }
            else
            {
                throw new GraphCatalogException("CG06006", string.Format(System.Globalization.CultureInfo.CurrentCulture, ErrorMessages.GraphCatalogCodecDecodeGraphCatalog5, kind));
            }
            Validate(result);
            if (stream.Position != stream.Length)
            {
                throw new GraphCatalogException("CG06006", ErrorMessages.GraphCatalogCodecDecodeGraphCatalog6);
            }
            return result;
        }
        catch (Exception error) when (error is IOException or ArgumentException or OverflowException)
        {
            throw new GraphCatalogException("CG06006", ErrorMessages.GraphCatalogCodecDecodeGraphCatalog7, error);
        }
    }

    private static GraphIndexMetadata ReadIndex(BinaryReader reader, Guid id, string name)
    {
        string firstKey = ReadKey(reader);
        var method = (GraphIndexKind)reader.ReadByte();
        if (!Enum.IsDefined(method)) { throw new GraphCatalogException("CG06006", ErrorMessages.TextIndexKindInvalid); }
        if (method is GraphIndexKind.Exact or GraphIndexKind.Text) { return new GraphIndexMetadata(id, name, firstKey, method); }

        var element = (GraphIndexElementKind)reader.ReadByte();
        if (!Enum.IsDefined(element)) { throw new GraphCatalogException("CG06006", ErrorMessages.TextIndexKindInvalid); }
        if (method == GraphIndexKind.Point)
        {
            var extent = new GraphPointExtent(reader.ReadDouble(), reader.ReadDouble(), reader.ReadDouble(), reader.ReadDouble());
            return new GraphIndexMetadata(name, method, element, [id], [firstKey], null, extent: extent);
        }
        if (method == GraphIndexKind.Vector)
        {
            int dimension = reader.ReadInt32();
            var similarity = (GraphVectorSimilarity)reader.ReadByte();
            return new GraphIndexMetadata(name, method, element, [id], [firstKey], null, dimension, similarity);
        }
        string? analyzer = ReadString(reader);

        // Counts exclude the first owner and key. Leave room for the key count after the fixed-width IDs.
        int owners = reader.ReadInt32();
        if (owners < 0 || 16L * owners + sizeof(int) > reader.BaseStream.Length - reader.BaseStream.Position)
        { throw new GraphCatalogException("CG06006", ErrorMessages.GraphCatalogCodecDecodeGraphCatalog7); }
        var ids = new Guid[owners + 1];
        ids[0] = id;
        for (int i = 1; i < ids.Length; i++) { ids[i] = new Guid(reader.ReadBytes(16)); }

        int keys = reader.ReadInt32();
        if (keys < 0 || keys >= MaxFullTextProperties || keys * sizeof(int) > reader.BaseStream.Length - reader.BaseStream.Position)
        { throw new GraphCatalogException("CG06006", ErrorMessages.GraphCatalogCodecDecodeGraphCatalog7); }
        var properties = new string[keys + 1];
        properties[0] = firstKey;
        for (int i = 1; i < properties.Length; i++) { properties[i] = ReadKey(reader); }
        return new GraphIndexMetadata(name, method, element, ids, properties, analyzer);

        static string ReadKey(BinaryReader reader)
        {
            string? key = ReadString(reader);
            if (string.IsNullOrWhiteSpace(key))
            { throw new GraphCatalogException("CG06006", ErrorMessages.GraphCatalogCodecDecodeGraphCatalog7); }
            return key;
        }
    }

    internal static void Validate(CatalogRecord record)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(record.Name);
        if (record.Id == Guid.Empty)
        {
            throw new ArgumentException(ErrorMessages.GraphCatalogCodecValidateArgument);
        }
        if (record.Kind <= 2 && (record.Owner is not (DatabaseObjectOwner.Adhoc or DatabaseObjectOwner.Schema)
            || (record.Owner == DatabaseObjectOwner.Schema && string.IsNullOrWhiteSpace(record.OwningSchema))
            || (record.Owner == DatabaseObjectOwner.Adhoc && record.OwningSchema is not null)))
        {
            throw new ArgumentException(ErrorMessages.GraphCatalogCodecValidateArgument2);
        }
        if (record.Property?.Type == DatabaseType.Array || record.Constraint?.Type == DatabaseType.Array)
        {
            throw new GraphCatalogException("CG06006", ErrorMessages.GraphCatalogCodecValidateArgument3);
        }
        if (record.Property?.Type is { } type && (byte)type > (byte)DatabaseType.JsonBinary && type is not (DatabaseType.Vector or DatabaseType.Geometry))
        {
            throw new ArgumentException(ErrorMessages.GraphCatalogCodecValidateArgument3);
        }
        if (record.Index is { } index)
        {
            foreach (string key in index.Properties) { ArgumentException.ThrowIfNullOrWhiteSpace(key); }
            if (!Enum.IsDefined(index.Kind) || !Enum.IsDefined(index.ElementKind) || index.DefinitionIds.Contains(Guid.Empty) ||
                index.DefinitionIds.Distinct().Count() != index.DefinitionIds.Count ||
                index.Properties.Distinct(StringComparer.Ordinal).Count() != index.Properties.Count ||
                index.Kind == GraphIndexKind.Point && (index.DefinitionIds.Count != 1 || index.Properties.Count != 1 ||
                    index.Extent is not { Valid: true }) ||
                index.Kind == GraphIndexKind.Vector && (index.DefinitionIds.Count != 1 || index.Properties.Count != 1 ||
                    index.Dimension is not (>= 1 and <= 2000) || index.Similarity is not { } metric || !Enum.IsDefined(metric)) ||
                index.Kind == GraphIndexKind.FullText && (index.Analyzer is not ("simple" or "english") || index.Properties.Count > MaxFullTextProperties))
            { throw new ArgumentException(ErrorMessages.TextIndexKindInvalid); }
        }
        if (record.Constraint is { } constraint)
        {
            ArgumentException.ThrowIfNullOrWhiteSpace(constraint.Name);
            ArgumentException.ThrowIfNullOrWhiteSpace(constraint.PropertyKey);
            if (constraint.Type is { } constraintType && (byte)constraintType > (byte)DatabaseType.JsonBinary && constraintType is not (DatabaseType.Vector or DatabaseType.Geometry))
            {
                throw new ArgumentException(ErrorMessages.GraphCatalogCodecValidateArgument3);
            }
        }
    }

    private static void WriteString(BinaryWriter writer, string? value)
    {
        if (value is null)
        {
            writer.Write(-1);
            return;
        }
        byte[] bytes = _utf8.GetBytes(value);
        writer.Write(bytes.Length);
        writer.Write(bytes);
    }

    private static void WriteProperties(BinaryWriter writer, System.Collections.Generic.IReadOnlyList<GraphPropertyTypeDeclaration> properties)
    {
        writer.Write(properties.Count);
        foreach (var property in properties)
        {
            WriteString(writer, property.Name);
            writer.Write((byte)property.Type);
            writer.Write(property.Required ? (byte)1 : (byte)0);
        }
    }

    private static long EncodedSize(CatalogRecord record)
    {
        long size = 34L + StringSize(record.Name);
        if (record.Kind <= 2) { return size + 1 + StringSize(record.OwningSchema); }
        if (record.Property is not null) { return size + 2; }
        if (record.Index is { } index)
        {
            size += StringSize(index.Properties[0]) + 1;
            if (index.Kind == GraphIndexKind.Point) { return size + 33; }
            if (index.Kind == GraphIndexKind.Vector) { return size + 6; }
            if (index.Kind != GraphIndexKind.FullText) { return size; }
            foreach (var key in index.Properties.Skip(1)) { size += StringSize(key); }
            return size + 9 + StringSize(index.Analyzer) + 16L * (index.DefinitionIds.Count - 1);
        }
        if (record.Constraint is { } constraint) { return size + StringSize(constraint.PropertyKey) + 1; }
        if (record.NodeType is { } node)
        {
            size += 4;
            foreach (string label in node.ImpliedLabels) { size += StringSize(label); }
            return size + PropertySize(node.Properties);
        }
        if (record.EdgeType is { } edge)
        { return size + StringSize(edge.SourceNodeType) + StringSize(edge.TargetNodeType) + PropertySize(edge.Properties); }
        return record.GraphType?.IsClosed == true ? size + 1 : size;

        static long PropertySize(System.Collections.Generic.IReadOnlyList<GraphPropertyTypeDeclaration> properties)
        {
            long size = 4;
            foreach (var property in properties) { size += StringSize(property.Name) + 2; }
            return size;
        }
        static long StringSize(string? value) => 4L + (value is null ? 0 : _utf8.GetByteCount(value));
    }

    private static GraphPropertyTypeDeclaration[] ReadProperties(BinaryReader reader)
    {
        int count = ReadCount(reader);
        var properties = new GraphPropertyTypeDeclaration[count];
        for (int i = 0; i < count; i++)
        {
            string name = ReadString(reader)!;
            var type = (DatabaseType)reader.ReadByte();
            byte required = reader.ReadByte();
            if (required > 1) { throw new ArgumentException(ErrorMessages.GraphTypeRecordInvalid); }
            properties[i] = GraphPropertyTypeDeclaration.Create(name, type, required == 1);
        }
        return properties;
    }

    private static int ReadCount(BinaryReader reader)
    {
        int count = reader.ReadInt32();
        if (count < 0 || count > (reader.BaseStream.Length - reader.BaseStream.Position) / 4)
        { throw new ArgumentException(ErrorMessages.GraphTypeRecordInvalid); }
        return count;
    }

    private static string? ReadString(BinaryReader reader)
    {
        int length = reader.ReadInt32();
        if (length == -1)
        {
            return null;
        }
        if (length < 0 || length > reader.BaseStream.Length - reader.BaseStream.Position)
        {
            throw new GraphCatalogException("CG06006", ErrorMessages.CatalogCodecReadStringGraphCatalog);
        }
        return _utf8.GetString(reader.ReadBytes(length));
    }
}


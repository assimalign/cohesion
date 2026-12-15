using System;
using System.Buffers.Binary;
using System.Globalization;
using System.IO;
using System.Text;

using Assimalign.Cohesion.Database.Transactions;

namespace Assimalign.Cohesion.Database.Blob.Internal;

internal static class BlobCatalogCodec
{
    private static readonly UTF8Encoding _utf8 = new(false, true);

    internal static byte[] Encode(CatalogRecord record, TransactionSequence writer)
    {
        using var stream = new MemoryStream();
        using var binary = new BinaryWriter(stream, _utf8, leaveOpen: true);
        binary.Write(writer.Value);
        binary.Write(0UL);
        binary.Write((byte)(record.Container is not null ? 1 : 2));
        binary.Write((byte)1);
        if (record.Container is { } container)
        {
            binary.Write(container.Id.ToByteArray());
            WriteString(binary, container.Name);
            binary.Write((byte)container.Owner);
            WriteString(binary, container.OwningSchema);
        }
        else
        {
            var blob = record.Blob!.Value;
            binary.Write(blob.ContainerId.ToByteArray());
            WriteString(binary, blob.Name);
            binary.Write(blob.Length);
            WriteString(binary, blob.ContentType);
            binary.Write(blob.ETag);
            WriteTime(binary, blob.CreatedAt);
            WriteTime(binary, blob.ModifiedAt);
            binary.Write(blob.Checksum);
            binary.Write(blob.HeadLocation);
        }
        return stream.ToArray();
    }

    internal static CatalogRecord Decode(ReadOnlySpan<byte> bytes, Assimalign.Cohesion.Database.Storage.PageId page, int slot)
    {
        try { return Decode(bytes); }
        catch (BlobCatalogException error)
        {
            if (error.IsFormatRefusal)
            {
                throw new BlobCatalogException("CB06006", string.Format(CultureInfo.CurrentCulture,
                    ErrorMessages.CatalogFormatRefusalLocation, (long)page, slot, error.Message), error)
                { IsFormatRefusal = true };
            }
            var corruption = new Assimalign.Cohesion.Database.Storage.StorageCorruptionException(page, slot, error.Message, error);
            throw new BlobCatalogException("CB06006", corruption.Message, corruption);
        }
    }

    internal static CatalogRecord Decode(ReadOnlySpan<byte> bytes)
    {
        try
        {
            // Decode from the existing record buffer, including the variable-length fields.
            ReadBytes(ref bytes, RecordVersionStamp.HeaderSize);
            byte kind = ReadBytes(ref bytes, sizeof(byte))[0];
            byte version = ReadBytes(ref bytes, sizeof(byte))[0];
            if (version != 1)
            {
                throw new BlobCatalogException("CB06006", string.Format(CultureInfo.CurrentCulture,
                    ErrorMessages.CatalogFormatUnsupported, version)) { IsFormatRefusal = true };
            }
            const int identityLength = 16;
            if (bytes.Length < identityLength)
            {
                throw new BlobCatalogException("CB06006", ErrorMessages.BlobCatalogCodecDecodeBlobCatalog);
            }
            var id = new Guid(ReadBytes(ref bytes, identityLength));
            string name = ReadString(ref bytes) ?? throw new BlobCatalogException("CB06006", ErrorMessages.BlobCatalogCodecDecodeBlobCatalog2);
            CatalogRecord result;
            if (kind == 1)
            {
                var owner = (DatabaseObjectOwner)ReadBytes(ref bytes, sizeof(byte))[0];
                string? schema = ReadString(ref bytes);
                if (owner is not (DatabaseObjectOwner.Adhoc or DatabaseObjectOwner.Schema)
                    || (owner == DatabaseObjectOwner.Schema && string.IsNullOrWhiteSpace(schema)))
                {
                    throw new BlobCatalogException("CB06006", ErrorMessages.BlobCatalogCodecDecodeBlobCatalog3);
                }
                result = new CatalogRecord(new BlobContainerMetadata(id, name, owner, schema), null);
            }
            else if (kind == 2)
            {
                long length = BinaryPrimitives.ReadInt64LittleEndian(ReadBytes(ref bytes, sizeof(long)));
                string? contentType = ReadString(ref bytes);
                ulong etag = BinaryPrimitives.ReadUInt64LittleEndian(ReadBytes(ref bytes, sizeof(ulong)));
                var created = ReadTime(ref bytes);
                var modified = ReadTime(ref bytes);
                uint checksum = BinaryPrimitives.ReadUInt32LittleEndian(ReadBytes(ref bytes, sizeof(uint)));
                ulong head = BinaryPrimitives.ReadUInt64LittleEndian(ReadBytes(ref bytes, sizeof(ulong)));
                if (length < 0 || ((length == 0) != (head == 0)))
                {
                    throw new BlobCatalogException("CB06006", ErrorMessages.BlobCatalogCodecDecodeBlobCatalog4);
                }
                result = new CatalogRecord(null, new BlobCatalogEntry(id, name, length, contentType, etag, created, modified, checksum, head));
            }
            else
            {
                throw new BlobCatalogException("CB06006", string.Format(System.Globalization.CultureInfo.CurrentCulture, ErrorMessages.BlobCatalogCodecDecodeBlobCatalog5, kind));
            }
            if (id == Guid.Empty || string.IsNullOrWhiteSpace(name) || !bytes.IsEmpty)
            {
                throw new BlobCatalogException("CB06006", ErrorMessages.BlobCatalogCodecDecodeBlobCatalog6);
            }
            return result;
        }
        catch (Exception error) when (error is IOException or ArgumentException or OverflowException)
        {
            throw new BlobCatalogException("CB06006", ErrorMessages.BlobCatalogCodecDecodeBlobCatalog7, error);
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

    private static ReadOnlySpan<byte> ReadBytes(ref ReadOnlySpan<byte> bytes, int length)
    {
        if (length > bytes.Length)
        {
            throw new EndOfStreamException();
        }
        var field = bytes[..length];
        bytes = bytes[length..];
        return field;
    }

    private static string? ReadString(ref ReadOnlySpan<byte> bytes)
    {
        int length = BinaryPrimitives.ReadInt32LittleEndian(ReadBytes(ref bytes, sizeof(int)));
        if (length == -1)
        {
            return null;
        }
        if (length < 0 || length > bytes.Length)
        {
            throw new BlobCatalogException("CB06006", ErrorMessages.BlobCatalogCodecReadStringBlobCatalog);
        }
        return _utf8.GetString(ReadBytes(ref bytes, length));
    }

    private static void WriteTime(BinaryWriter writer, DateTimeOffset time)
    {
        writer.Write(time.UtcTicks);
        writer.Write(checked((short)time.Offset.TotalMinutes));
    }

    private static DateTimeOffset ReadTime(ref ReadOnlySpan<byte> bytes)
    {
        var utc = new DateTimeOffset(BinaryPrimitives.ReadInt64LittleEndian(ReadBytes(ref bytes, sizeof(long))), TimeSpan.Zero);
        short offsetMinutes = BinaryPrimitives.ReadInt16LittleEndian(ReadBytes(ref bytes, sizeof(short)));
        return utc.ToOffset(TimeSpan.FromMinutes(offsetMinutes));
    }
}

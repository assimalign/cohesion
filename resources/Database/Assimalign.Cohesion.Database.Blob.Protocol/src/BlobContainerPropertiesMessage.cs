using System;

using Assimalign.Cohesion.Database.Blob.Protocol.Internal;
using Assimalign.Cohesion.Database.Protocol;

namespace Assimalign.Cohesion.Database.Blob.Protocol;

/// <summary>
/// Carries the name and ownership of one container.
/// </summary>
public readonly struct BlobContainerPropertiesMessage
{
    private const byte adhoc = 0;
    private const byte schema = 1;

    /// <summary>
    /// Creates a row message for the given container properties.
    /// </summary>
    /// <param name="properties">The name and ownership of the container.</param>
    public BlobContainerPropertiesMessage(BlobContainerProperties properties)
    {
        Properties = properties;
    }

    /// <summary>
    /// Gets the container properties carried by this row.
    /// </summary>
    public BlobContainerProperties Properties { get; }

    /// <summary>
    /// Encodes the container name, owner byte, and schema name for a schema-owned container.
    /// </summary>
    /// <returns>The complete row payload.</returns>
    /// <exception cref="ProtocolException">The name or ownership is malformed.</exception>
    public byte[] Encode()
    {
        var properties = Properties ?? throw new ProtocolException(ErrorMessages.ContainerPropertiesRequired);
        string? owningSchema = properties.OwningSchema;
        byte owner = properties.Owner switch
        {
            "Adhoc" when owningSchema is null => adhoc,
            "Schema" when !string.IsNullOrWhiteSpace(owningSchema) => schema,
            _ => throw new ProtocolException(ErrorMessages.ContainerOwnerInvalid),
        };

        int nameLength = BlobProtocolPayload.GetStringByteCount(properties.Name, allowEmpty: false);
        int schemaLength = owningSchema is null ? 0 : BlobProtocolPayload.GetStringByteCount(owningSchema, allowEmpty: false);
        byte[] payload = new byte[sizeof(int) + nameLength + sizeof(byte) +
            (owningSchema is null ? 0 : sizeof(int) + schemaLength)];
        int position = BlobProtocolPayload.WriteString(payload, properties.Name, nameLength);
        payload[position++] = owner;
        if (owningSchema is not null)
        {
            BlobProtocolPayload.WriteString(payload.AsSpan(position), owningSchema, schemaLength);
        }
        return payload;
    }

    /// <summary>
    /// Decodes a single container listing row.
    /// </summary>
    /// <param name="payload">The complete row payload.</param>
    /// <returns>The decoded row.</returns>
    /// <exception cref="ProtocolException">The payload is malformed.</exception>
    public static BlobContainerPropertiesMessage Decode(ReadOnlySpan<byte> payload)
    {
        int position = 0;
        string name = BlobProtocolPayload.ReadString(payload, ref position, allowEmpty: false);
        if (position == payload.Length || payload[position] is not (adhoc or schema))
        {
            throw new ProtocolException(ErrorMessages.ContainerOwnerInvalid);
        }

        bool schemaOwned = payload[position++] == schema;
        string? owningSchema = schemaOwned ? BlobProtocolPayload.ReadString(payload, ref position, allowEmpty: false) : null;
        if (schemaOwned && string.IsNullOrWhiteSpace(owningSchema))
        {
            throw new ProtocolException(ErrorMessages.ContainerOwnerInvalid);
        }
        BlobProtocolPayload.RequireEnd(payload, position);
        return new(new BlobContainerProperties { Name = name, Owner = schemaOwned ? "Schema" : "Adhoc", OwningSchema = owningSchema });
    }
}

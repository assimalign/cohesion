using System;

using Assimalign.Cohesion.Database.Blob.Protocol.Internal;
using Assimalign.Cohesion.Database.Protocol;

namespace Assimalign.Cohesion.Database.Blob.Protocol;

/// <summary>
/// Requests aggregate statistics for one container in the handshake database.
/// </summary>
public readonly struct BlobGetContainerStatisticsMessage
{
    /// <summary>
    /// Creates a request for the named container.
    /// </summary>
    /// <param name="container">The ordinal, case-sensitive container name.</param>
    public BlobGetContainerStatisticsMessage(string container)
    {
        Container = container;
    }

    /// <summary>
    /// Gets the ordinal, case-sensitive container name.
    /// </summary>
    public string Container { get; }

    /// <summary>
    /// Encodes the container name.
    /// </summary>
    /// <returns>The complete request payload.</returns>
    /// <exception cref="ProtocolException">The name is malformed.</exception>
    public byte[] Encode()
    {
        int length = BlobProtocolPayload.GetStringByteCount(Container, allowEmpty: false);
        var payload = new byte[sizeof(int) + length];
        BlobProtocolPayload.WriteString(payload, Container, length);
        return payload;
    }

    /// <summary>
    /// Decodes the container name.
    /// </summary>
    /// <param name="payload">The complete request payload.</param>
    /// <returns>The decoded request.</returns>
    /// <exception cref="ProtocolException">The payload is malformed.</exception>
    public static BlobGetContainerStatisticsMessage Decode(ReadOnlySpan<byte> payload)
    {
        int position = 0;
        string name = BlobProtocolPayload.ReadString(payload, ref position, allowEmpty: false);
        BlobProtocolPayload.RequireEnd(payload, position);
        return new(name);
    }
}

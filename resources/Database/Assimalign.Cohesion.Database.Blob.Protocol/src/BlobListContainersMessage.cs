using System;

using Assimalign.Cohesion.Database.Blob.Protocol.Internal;
using Assimalign.Cohesion.Database.Protocol;

namespace Assimalign.Cohesion.Database.Blob.Protocol;

/// <summary>
/// Requests a container listing for the database selected at handshake.
/// </summary>
public readonly struct BlobListContainersMessage
{
    /// <summary>
    /// Encodes the empty request payload.
    /// </summary>
    /// <returns>The empty payload.</returns>
    public byte[] Encode() => Array.Empty<byte>();

    /// <summary>
    /// Decodes a container listing request.
    /// </summary>
    /// <param name="payload">The complete request payload.</param>
    /// <returns>The listing request.</returns>
    /// <exception cref="ProtocolException">The payload is nonempty.</exception>
    public static BlobListContainersMessage Decode(ReadOnlySpan<byte> payload)
    {
        BlobProtocolPayload.RequireEnd(payload, 0);
        return default;
    }
}

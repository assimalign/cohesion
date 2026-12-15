using System;

using Assimalign.Cohesion.Database.Protocol;

namespace Assimalign.Cohesion.Database.KeyValuePair.Protocol;

/// <summary>
/// Requests the registered scalar function signatures for the database selected at startup.
/// </summary>
public readonly struct KeyValueListFunctionsMessage
{
    /// <summary>
    /// Encodes the empty request payload.
    /// </summary>
    /// <returns>The empty payload.</returns>
    public byte[] Encode() => [];

    /// <summary>
    /// Decodes the listing request.
    /// </summary>
    /// <param name="payload">The complete request payload.</param>
    /// <returns>The listing request.</returns>
    /// <exception cref="ProtocolException">The payload is nonempty.</exception>
    public static KeyValueListFunctionsMessage Decode(ReadOnlySpan<byte> payload)
    {
        if (!payload.IsEmpty)
        {
            throw new ProtocolException(ErrorMessages.ListFunctionsPayloadNotEmpty);
        }

        return default;
    }
}

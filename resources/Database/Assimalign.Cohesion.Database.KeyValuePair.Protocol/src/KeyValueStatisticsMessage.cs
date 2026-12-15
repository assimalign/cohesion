using System;

using Assimalign.Cohesion.Database.Protocol;

namespace Assimalign.Cohesion.Database.KeyValuePair.Protocol;

/// <summary>
/// Requests live entry statistics for the database selected at startup.
/// </summary>
public readonly struct KeyValueStatisticsMessage
{
    /// <summary>
    /// Encodes the empty request payload.
    /// </summary>
    /// <returns>The empty payload.</returns>
    public byte[] Encode() => [];

    /// <summary>
    /// Decodes the statistics request.
    /// </summary>
    /// <param name="payload">The complete request payload.</param>
    /// <returns>The statistics request.</returns>
    /// <exception cref="ProtocolException">The payload is nonempty.</exception>
    public static KeyValueStatisticsMessage Decode(ReadOnlySpan<byte> payload)
    {
        if (!payload.IsEmpty)
        {
            throw new ProtocolException(ErrorMessages.StatisticsPayloadNotEmpty);
        }

        return default;
    }
}

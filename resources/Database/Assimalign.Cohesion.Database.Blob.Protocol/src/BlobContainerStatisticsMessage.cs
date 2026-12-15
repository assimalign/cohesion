using System;
using System.Buffers.Binary;

using Assimalign.Cohesion.Database.Blob.Protocol.Internal;
using Assimalign.Cohesion.Database.Protocol;

namespace Assimalign.Cohesion.Database.Blob.Protocol;

/// <summary>
/// Carries the aggregate statistics of the requested container.
/// </summary>
public readonly struct BlobContainerStatisticsMessage
{
    /// <summary>
    /// Creates a response with the given statistics.
    /// </summary>
    /// <param name="statistics">The aggregate statistics of the requested container.</param>
    public BlobContainerStatisticsMessage(BlobContainerStatistics statistics)
    {
        Statistics = statistics;
    }

    /// <summary>
    /// Gets the statistics carried by the response.
    /// </summary>
    public BlobContainerStatistics Statistics { get; }

    /// <summary>
    /// Encodes the count, total content bytes, and the UTC timestamp when the count is positive.
    /// </summary>
    /// <returns>The complete response payload.</returns>
    /// <exception cref="ProtocolException">The statistics are malformed.</exception>
    public byte[] Encode()
    {
        var statistics = Statistics ?? throw new ProtocolException(ErrorMessages.ContainerStatisticsInvalid);
        int length = statistics.LastModified.HasValue ? 3 * sizeof(long) : 2 * sizeof(long);
        if (statistics.BlobCount < 0 || statistics.TotalBytes < 0 ||
            (statistics.BlobCount == 0 && statistics.TotalBytes != 0) ||
            (statistics.BlobCount > 0) != statistics.LastModified.HasValue)
        {
            throw new ProtocolException(ErrorMessages.ContainerStatisticsInvalid);
        }

        var payload = new byte[length];
        BinaryPrimitives.WriteInt64BigEndian(payload, statistics.BlobCount);
        BinaryPrimitives.WriteInt64BigEndian(payload.AsSpan(sizeof(long)), statistics.TotalBytes);
        if (statistics.LastModified is { } modified)
        {
            BinaryPrimitives.WriteInt64BigEndian(payload.AsSpan(2 * sizeof(long)), modified.UtcTicks);
        }
        return payload;
    }

    /// <summary>
    /// Decodes one container statistics response.
    /// </summary>
    /// <param name="payload">The complete response payload.</param>
    /// <returns>The decoded response.</returns>
    /// <exception cref="ProtocolException">The payload is malformed.</exception>
    public static BlobContainerStatisticsMessage Decode(ReadOnlySpan<byte> payload)
    {
        int position = 0;
        long count = BlobProtocolPayload.ReadInt64(payload, ref position);
        long bytes = BlobProtocolPayload.ReadInt64(payload, ref position);
        if (count < 0 || bytes < 0 || (count == 0 && bytes != 0))
        {
            throw new ProtocolException(ErrorMessages.ContainerStatisticsInvalid);
        }

        DateTimeOffset? modified = null;
        if (count > 0)
        {
            long ticks = BlobProtocolPayload.ReadInt64(payload, ref position);
            if (ticks < 0 || ticks > DateTime.MaxValue.Ticks)
            {
                throw new ProtocolException(ErrorMessages.ContainerStatisticsInvalid);
            }
            modified = new DateTimeOffset(ticks, TimeSpan.Zero);
        }
        BlobProtocolPayload.RequireEnd(payload, position);
        return new(new BlobContainerStatistics { BlobCount = count, TotalBytes = bytes, LastModified = modified });
    }
}

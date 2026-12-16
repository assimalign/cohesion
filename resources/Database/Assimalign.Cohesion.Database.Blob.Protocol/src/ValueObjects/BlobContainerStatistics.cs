using System;

namespace Assimalign.Cohesion.Database.Blob.Protocol;

/// <summary>
/// Aggregate statistics for the blobs visible in one container at the reader's snapshot.
/// </summary>
public sealed class BlobContainerStatistics
{
    /// <summary>
    /// Gets the number of visible blobs.
    /// </summary>
    public long BlobCount { get; init; }

    /// <summary>
    /// Gets the total content length of the visible blobs, in bytes.
    /// </summary>
    public long TotalBytes { get; init; }

    /// <summary>
    /// Gets the latest modification time among the visible blobs, or null for an empty container.
    /// </summary>
    public DateTimeOffset? LastModified { get; init; }
}

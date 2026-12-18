using System;

namespace Assimalign.Cohesion.Database.Blob.Internal;

/// <summary>
/// Describes a complete blob version and references the head of its immutable chunk chain.
/// </summary>
/// <param name="ContainerId">The containing container's stable identity.</param>
/// <param name="Name">The case-sensitive blob name.</param>
/// <param name="Length">The complete content length in bytes.</param>
/// <param name="ContentType">The declared media type, or null.</param>
/// <param name="ETag">The opaque version tag.</param>
/// <param name="CreatedAt">The original creation time.</param>
/// <param name="ModifiedAt">The time this version was written.</param>
/// <param name="Checksum">
/// The CRC-32C of the complete content bytes (Castagnoli, reflected polynomial
/// <c>0x82F63B78</c>, initial value <c>0xFFFFFFFF</c>, final XOR <c>0xFFFFFFFF</c>).
/// </param>
/// <param name="HeadLocation">The encoded head chunk location; zero for empty content.</param>
internal readonly record struct BlobCatalogEntry(
    Guid ContainerId,
    string Name,
    long Length,
    string? ContentType,
    ulong ETag,
    DateTimeOffset CreatedAt,
    DateTimeOffset ModifiedAt,
    uint Checksum,
    ulong HeadLocation);

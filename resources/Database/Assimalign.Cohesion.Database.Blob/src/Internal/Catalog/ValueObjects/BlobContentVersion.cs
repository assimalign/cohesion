using System;

namespace Assimalign.Cohesion.Database.Blob.Internal;

/// <summary>
/// What the catalog keeps in memory for each stored version of a blob: its
/// <see cref="BlobCatalogEntry"/> without the container and the name, which it holds once for all
/// versions.
/// </summary>
/// <param name="Length">The length of the content in bytes.</param>
/// <param name="ContentType">The declared media type, or null.</param>
/// <param name="ETag">The opaque version tag.</param>
/// <param name="CreatedAt">The original creation time.</param>
/// <param name="ModifiedAt">The time this version was written.</param>
/// <param name="Checksum">The checksum of the content.</param>
/// <param name="HeadLocation">The packed location of the first chunk of the content, or zero without content.</param>
internal readonly record struct BlobContentVersion(
    long Length,
    string? ContentType,
    ulong ETag,
    DateTimeOffset CreatedAt,
    DateTimeOffset ModifiedAt,
    uint Checksum,
    ulong HeadLocation);

namespace Assimalign.Cohesion.Database.Documents.Internal;

/// <summary>
/// What the catalog keeps in memory for each stored version of a document: its
/// <see cref="DocumentCatalogEntry"/> without the collection and the id, which it holds once for all
/// versions.
/// </summary>
/// <param name="Version">The number of the version.</param>
/// <param name="HeadLocation">The packed location of the first chunk of the content.</param>
/// <param name="Length">The length of the content in bytes.</param>
/// <param name="Checksum">The checksum of the content.</param>
internal readonly record struct DocumentContentVersion(ulong Version, ulong HeadLocation, int Length, uint Checksum);

namespace Assimalign.Cohesion.Database.Indexing;

/// <summary>
/// The catalog identity of a vector index and its fixed metadata page.
/// </summary>
/// <param name="OwnerId">The unique storage page owner reserved for the structure.</param>
/// <param name="Name">The catalog name.</param>
/// <param name="RootPageId">The fixed metadata page.</param>
public sealed record HnswIndexRegistration(ulong OwnerId, string Name, long RootPageId);
